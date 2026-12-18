# Audio engine review — 2026-12-02 (0.9.34)

> Status: findings 1–5 were implemented in 0.9.35; finding 7 was resolved in
> 0.9.43 by the transparent SRC profile. Finding 6 remains on the backlog.
> This document is the original review record.

Scope: `GraphEngine`, output pump, source capture/jitter buffers,
`FormatConverter`, `MixerGroupBus`, `OutputWaveBuffer`, timeline render and
the audio configuration optimizer. This was a static review plus the built-in
benchmarks and DSP/transparency tests; no DSP algorithm was changed in this
pass.

## What is already strong

- The graph renderer is a single thread with MMCSS Critical priority,
  `timeBeginPeriod(1)` and AboveNormal priority. It leases an immutable
  compiled snapshot and never takes the structure lock while rendering.
- Graph edits compile off the audio thread; old snapshots retire on the
  thread pool. Output pumps are driven by device consumption instead of a
  fixed sleep.
- SPSC rings, capture jitter buffers, drift resampling and underrun
  crossfades are in place. Per-block allocations are effectively zero.
- DSP is 61/61, effects 74/74, and the transparency probe reports 44.1→48k
  THD+N −88.1 dB with alias −180 dBFS; 96→48k THD+N −139.3 dB with alias
  −67.8 dBFS.

## Benchmarks

Built-in graph benchmark, unpaced test sinks, 3 seconds:

| Graph | Throughput | Process CPU time | Allocated |
|---|---|---|---|
| 8 sources → 4 outputs | ~37.1M frames/s | 4.99 cores | 11.5 KiB/s |
| 32 sources → 8 outputs | ~37.9M frames/s | 9.01 cores | 0.1 KiB/s |
| 64 sources → 16 outputs | ~29.3M frames/s | 16.98 cores | 0.1 KiB/s |

The “cores” figure is total process CPU time, and the benchmark uses one
unpaced pump thread per output, so it measures throughput/headroom rather
than a single real-time render thread. The useful signal is that allocation
stays near zero and throughput remains high until the output count dominates.

## Findings, highest value first

### 1. `MixerGroupBus` lookups sit on the audio path — high

Every `SourceState.Read`, `OutputState.Render` contribution and output mix
calls `MixerGroupBus.Gain/Muted/Solo`. Each call does a
`ConcurrentDictionary<string, State>.TryGetValue` with a string key. With 64
sources and 16 outputs that is hundreds of dictionary probes per 5 ms block,
plus string hashing and branches.

Recommendation: resolve a group-state reference when compiling, or keep a
per-compiled-group cache (gain/mute/solo) and refresh it when a group version
changes. Group edits are rare, so the real-time path could read plain fields.
Expected: more headroom with many grouped nodes/outputs; no behavior change.

### 2. Resampler coefficient tables are duplicated — medium/high memory

`FormatConverter.InitializeResampler` builds a 63 × 1024 `float` table
(about 258 KB) plus a 16,384-frame history for every converter that needs
rate conversion. Every 44.1 kHz or 96 kHz source gets its own identical
table.

Recommendation: cache coefficient tables by cutoff/tap count in a static
immutable cache and share them across converters. The table is read-only
after construction. Expected: lower startup memory and build time for
mixed-rate sessions, no audio change.

### 3. Resampler kernel and destination writes — medium CPU

The inner convolution is scalar (63 taps × 2 channels) and appends each
sample with `List<float>.Add`. The capture scratch list is reused, but the
per-sample `Add` and bounds checks remain.

Recommendation: reserve capacity, write into a `CollectionsMarshal.AsSpan`
slice with `SetCount`, and trim once per chunk; optionally use a SIMD dot
product for the 63-tap kernel. Same coefficients and output. Gains grow with
the number of 44.1/96 kHz sources.

### 4. `OutputState.Render` repeats per-block scans — medium/low

The output mix is scanned for non-finite values, passed through ClipGuard,
scanned/clipped again, then scanned for RMS. It also computes two square
roots and two `log10` calls per block.

Recommendation: combine the post-mix finite/clip scan with the sum-of-squares
pass after ClipGuard, and derive dB from the mean square once. The pre-guard
scan can be removed if ClipGuard already sanitizes non-finite values. Small
but repeated per output and block.

### 5. Timeline render still walks tracks while stopped — low/medium

`TimelineService.RenderBlock` clears a block per track and scans solos even
when the transport is stopped. With many tracks this is wasted work on the
audio thread.

Recommendation: track a “silent” state per track and skip clearing/walking
once its gain is zero and no fade is active. Keep returning silence.

### 6. Audio optimizer coverage — medium reliability

`AudioConfigOptimizer` tests the default output with a quiet tone and six
candidate timing profiles. It does not exercise a capture path or a routed
graph, so the winning profile can still behave differently with a live
microphone and effects.

Recommendation: optionally include a short capture + two-node graph phase,
or report per-device results. This is a reliability improvement, not a CPU
optimization.

### 7. High-rate resampler alias — optional quality

96→48 kHz alias measured −67.8 dBFS versus −180 dBFS for 44.1→48 kHz. This
is acceptable but the weakest point in the transparency report. Raising taps
or adjusting the cutoff for large downsampling ratios would improve it at
some CPU/latency cost. Do this only with listening tests and a latency
budget check.

## Suggested order

1. Mixer-group cache (largest real-time win, moderate implementation risk).
2. Shared resampler coefficient tables (safe memory/startup win).
3. Span/SIMD resampler writes (CPU win, math unchanged).
4. Output-state single-pass metering/clipping (small, safe).
5. Idle timeline skip (small, needs care around fades).
6. Optimizer coverage (separate reliability item).
7. High-rate resampler quality (quality pass, listen first).

## Non-goals

- No change to the graph’s single-render-thread model.
- No change to the compiled-snapshot lease/retire design.
- No VST3 isolation change; process isolation is intentional.
- No network audio change; voice encryption remains a separate backlog item.
