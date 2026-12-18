# Audio cache review — 2026-12-02

Historical review; suggestions still open are tracked in `docs/BACKLOG.md`.

Scope: how the real-time audio path uses L1/L2/L3 cache and main memory, and
which changes could reduce cache misses without changing DSP behavior. This is
a layout/working-set review; no hardware cache counters were available in this
environment. Use PerfView/ETW or VTune before and after a change to confirm.

## What is already cache-friendly

- The canonical block is 240 frames × 2 channels × 4 bytes = 1,920 bytes.
  A source block, a modifier block and the shared scratch buffers fit in L1/L2
  for small graphs and stay in L3 for larger ones.
- Stereo is interleaved, so left/right samples are adjacent. Hot mixing loops
  are contiguous index loops over `float[]`/`Span<float>`.
- `CompiledGraph` shares `_scratchTemp`, `_scratchSidechain`, `_scratchDry`,
  `_scratchInput` and `_scratchMix` across nodes/outputs. `NodeState` keeps only
  its own `_block`, not five private copies.
- Source/output rings are preallocated SPSC float buffers; reads/writes are
  contiguous two-part copies with no per-block allocation.
- The compiled snapshot keeps hot audio state separate from UI-only node data
  (titles, presets, process identifiers).

## Working-set estimate

- 64 sources + 64 modifiers: about 128 × 1.9 KB ≈ 243 KB of block data. This
  exceeds typical 256 KB-1 MB L2 slices but fits desktop L3.
- Each output contributes references to a `List<OutputContribution>`; the
  contributions are separate heap objects. An all-to-all 64 × 16 graph has
  1,024 contribution objects plus list references (tens of KB), and every mix
  walks that pointer graph.
- Resampler history is 16,384 frames × 2 × 4 bytes = 128 KB per converter,
  plus a ~258 KB coefficient table (now shared by cutoff).
- Subscriber rings add one contiguous buffer per consumer; the samples are
  copied from source blocks into rings for native/direct paths.

## Findings

### 1. Contributions and node inputs are pointer-heavy — highest cache value

`OutputState.Contributions` is a `List<OutputContribution>` of reference
objects, and `NodeState.Inputs`/`SidechainKeys` are `List<NodeInput>` of
reference objects. Each mix/process step follows references to scattered heap
objects before reaching the contiguous audio block.

Recommendation: replace these with arrays of value structs, or parallel arrays
(source index, modifier index, gain, applied gain, delay reference). Keep the
audio blocks in the same order as the processing order. This removes pointer
chasing, shrinks the hot working set, and lets the prefetcher see the next
contribution. It is a layout-only change; the mixing math stays identical.

### 2. Hot control fields share cache lines with cold UI state — medium

`SourceNode` and `ModifierNode` mix hot fields (`Gain`, `Muted`, `Solo`,
`GroupKey`, `TimelineGate`, `MixObserver`) with titles, paths, process IDs and
other cold UI data. A fader or mute write from the UI can invalidate a line
that the audio thread is reading for unrelated hot fields.

Recommendation: move the live controls into a small hot snapshot object (or a
padded struct) referenced by the compiled state, and keep cold metadata on the
node. If false sharing shows up in a profile, pad the control block to a cache
line on x86 (64 bytes) and keep UI-written and audio-read fields on separate
lines. Do not hardcode a cache-line size across architectures without a
measured benefit.

### 3. Zero-gain contributions still copied the block — fixed in 0.9.35

`OutputState.Render` copied a source/modifier block and ran an `AddScaled` even
when the gain had already reached zero. It now skips that contribution when
gain and applied gain are both zero and no alignment delay is active. This
removes needless memory traffic for muted/disabled links while preserving
delay-line timing.

### 4. Resampler history is the largest per-stream buffer — medium

Every resampling converter owns a 16,384-frame history (128 KB) plus the shared
coefficient table. The kernel needs only 63 taps; the large history exists to
absorb large capture blocks. With many 44.1/96 kHz sources this can dominate
L2/L3.

Recommendation: start with a smaller history sized to the maximum expected
capture block plus the kernel, and grow only if a larger block arrives. Also
keep the coefficient table shared (done). Measure both startup memory and
first-packet allocation before changing the initial size.

### 5. Output mix and ring copies are bandwidth-bound — monitor, do not over-optimize

Per block the engine copies: capture → subscription ring → source block →
node block(s) → output mix → endpoint ring → device buffer. With many outputs
and high fan-out, this is mostly sequential memory traffic, which the cache
handles well. Avoid adding extra copies; prefer in-place spans and shared
scratch buffers. The existing design already does this.

### 6. Effect chains are interface-dispatched — low/medium

Each `NodeState` walks an `IAudioProcessor[]` chain. Heterogeneous effects need
virtual dispatch; the instruction cache cost is usually smaller than the DSP
math. Keep chains short and avoid per-block allocations inside processors.
Do not replace this with a monolithic switch without measurements.

### 7. Block size is the main cache/CPU trade-off — already exposed

A 2.5 ms block halves the working set and starts effects sooner but doubles
per-block overhead. A 5 ms block is the default and a good L1/L2 fit. A 10 ms
block reduces overhead but increases the live working set and latency. The
existing Automatic/Manual timing controls cover this; don't add a hidden
third tuning path.

## Measurement plan

1. Baseline with `Ruse.exe --bench` at 8/4, 32/8 and 64/16, plus PerfView/ETW
   sampling on a real routing session.
2. Add counters for L1/L2/L3 misses and memory bandwidth if VTune is available.
3. Change one layout item at a time (contributions, then inputs, then control
   snapshots) and compare throughput, long-frame count and CPU time.
4. Keep the DSP/transparency/effects tests green after each step.
5. Do not trade cache wins for extra latency or a larger per-block allocation.

## Suggested order

1. Struct-of-arrays for output contributions (largest pointer-chasing win).
2. Struct-of-arrays for node inputs/sidechain keys.
3. Hot control snapshot / false-sharing padding if a profile shows it.
4. Resampler history sizing.
5. Re-profile before touching effect dispatch or ring copies.
