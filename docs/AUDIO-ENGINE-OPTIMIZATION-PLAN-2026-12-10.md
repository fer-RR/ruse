# Audio engine optimization plan — 2026-12-10

Status (2026-12-17): historical plan and implementation record. The P0/P1 items
below are implemented except non-48 kHz ASIO and later graph-rate phase-2 work.
Current status lives in `docs/STATE.md`; open items are in `docs/BACKLOG.md`.

Scope: the 0.9.40 audio engine, routing path, capture/clock handling, resampling,
packaging latency defaults, and the WebView2 canvas. This plan ranks the
highest-value changes by audio impact and effort. It is not a rewrite proposal.

## Verdict

Ruse's engine is already efficient. Release graph benchmarks show roughly
6,450× realtime per output for 8 sources → 4 outputs and 4,126× for 32 → 8,
with low realtime GC. The remaining gaps are **latency architecture, clock and
timestamp handling, and resampler transparency**, not raw mixing throughput.

Do not replace the engine with PipeWire, CamillaDSP, or a DAW engine. Borrow
the specific ideas below and keep Ruse's per-app capture, routing, effects,
recording, and network features.

## Evidence

Evidence recorded at the time of the plan (2026-12-10); some defaults have
changed since, as noted in the statuses below.

Focusrite 2i2 4th Gen ASIO setup at plan time:

- 48 kHz, 128-frame ASIO buffer (2.67 ms)
- Reported endpoint latency ~7.3 ms
- Repeated `Output 'Focusrite USB ASIO' starved`
- Repeated Focusrite ASIO reset requests
- Ruse engine ring target was only one ASIO buffer

Current capture/latency defaults:

- 10 ms WASAPI packets
- Manual 5 ms capture target raised to 15–18 ms by the packet floor
- 5–7.5 ms graph block/cushion
- 3 ms exclusive endpoint + safety margin
- Estimated end-to-end route latency roughly 30–40 ms in normal graph mode

Quality probes:

- 44.1k → 48k: THD+N −88.1 dB
- 96k → 48k balanced (63 taps): THD+N −139.3 dB, steady-state alias −125.1 dBFS
- 96k → 48k transparent (127 taps): THD+N −136.4 dB, steady-state alias −131.6 dBFS
- The earlier −67.8 dBFS figure was the startup transient of the abruptly
  starting 30 kHz test tone, not the filter stopband; the transparency test now
  measures a steady-state window.
- Fixed 48 kHz graph; ASIO graph path rejects non-48 kHz drivers
- Native output drift uses a 4-point cubic resampler

Release benchmark (unpaced, 24 logical CPUs):

| Scenario | Throughput | Realtime/output | CPU | GC |
|---|---:|---:|---:|---:|
| 1 → 1 | 337 M frames/s | 7,028× | 3.0 cores | 264 KiB/s |
| 8 → 4 | 1.24 B frames/s | 6,457× | 6.1 cores | 2.0 MiB/s |
| 32 → 8 | 1.58 B frames/s | 4,126× | 10.1 cores | 8.1 MiB/s |

## Ranked opportunities

| Priority | Change | Expected impact | Effort | Risk | Status |
|---|---|---|---|---|---|
| P0 | Two-buffer ASIO engine target | Removes Focusrite starves/clicks at small buffers | Low | Low | Implemented 2026-12-10 |
| P0 | Direct master output for primary endpoint | Removes output pump stage; 5–10 ms | Medium | Medium | Implemented 2026-12-11 |
| P0 | Per-output pump buffer floor | Prevents secondary 10 ms endpoints starving under a 1-period profile | Medium | Low | Implemented 2026-12-11 |
| P0 | Recorder follows the callback clock | Restores direct/ASIO monitoring with a file recorder; removes audible direct-ring trims | Medium | Medium | Implemented 2026-12-12 |
| P0 | Timestamp-aware capture | 3–8 ms less capture latency; faster clock lock | Medium | Medium | Implemented 2026-12-11 |
| P0 | Crossfade source/native drift resampler activation | Removes a possible transient at ~20 s | Low | Low | Implemented 2026-12-11 |
| P1 | Transparent SRC profile | Better 96k → 48k alias rejection and HF clarity | Medium | Low | Implemented 2026-12-12 |
| P1 | Exclusive WASAPI direct candidate | Cuts shared-mode latency on interfaces with small exclusive periods | Medium | Medium | Implemented 2026-12-11 |
| P1 | Optimizer endpoint clock-rate check | Rejects exclusive endpoints that silently run slower than real time | Low | Low | Implemented 2026-12-12 |
| P1 | Measured adaptive output headroom | Fewer starves without giving every route latency | Medium | Medium | Implemented 2026-12-12 |
| P1 | Configurable graph rate (non-48k ASIO open) | High-res playback and ASIO compatibility | High | High | Graph rate phase 1 implemented 2026-12-13; phase 2 open |
| P1 | Optional TPDF dither at 16-bit output | Better low-level linearity | Low | Low | Implemented 2026-12-13 |
| P1 | Capture-ring servo | Holds live capture rings at target without audible wander | Low | Low | Implemented 2026-12-14 |
| P1 | Pre-audio full GC and deferred anomaly logs | Removes the ~11 ms gen1 pause and exposes real stalls | Low | Low | Implemented 2026-12-14 |
| P2 | Start routing before UI/catalog/watchers | Prevents slow startup or logon bursts from delaying audio | Low | Low | Implemented 2026-12-16 |
| P2 | Parallel branch processing | Heavy VST graphs only | High | High | Research |
| P2 | Compile/swap graph off the UI thread | Fewer graph-change stalls | Medium | Medium | Planned |
| P2 | WaveRT/virtual driver endpoint | Sub-5 ms system-wide latency | Very high | Very high | Not recommended now |

## P0 details

### 1. Two-buffer ASIO engine target (implemented)

`OutputNode.AlignAsioEngineBlock` used `frames` as both the ASIO block alignment
and the minimum engine target. The ASIO callback consumes one device buffer at a
time while the graph renderer runs on another thread, so one buffer is not enough
to survive a late graph wake.

The target is now `AsioBufferPolicy.EngineTargetFrames(frames)` = 2 × device
frames. This is deliberately modest: at 128 frames it costs 2.67 ms of extra
cushion and removes the one-buffer starvation pattern.

Acceptance:

- Focusrite USB ASIO at 128 and 256 frames: no repeated `starved` warnings
- No ASIO reset requests during a 10-minute 48 kHz playback soak
- No clicks at buffer changes

### 2. Direct master output for the primary endpoint (implemented 2026-12-11)

`OutputNode.DirectGraphOutput` already rendered directly in the WASAPI callback,
but `WebShellController.ConfigureAudioEngine` only enabled it for manual low
latency. FastRoute demonstrates the stronger version: the first output owns the
clock, calls the mixer directly from its WASAPI event, and keeps only one period
plus measured processing headroom.

Implemented:

- `OutputNode.DirectGraphOutput` is now per output, not a process-wide static.
- The app selects the first device output as primary and gives only that output
  the direct callback. Secondary outputs, recorders, network links and ASIO keep
  their existing paths.
- `AudioConfigOptimizer` has 2.5 ms and 5 ms direct candidates. The trial marks a
  direct candidate dirty if direct mode did not actually engage, so the optimizer
  cannot select a silent pump fallback as “direct.”
- `DirectMasterOutput` is persisted in settings, applied automatically by the
  optimizer, and exposed as a manual toggle with a clean fallback path.
- Direct mode bypasses the output pump buffer but keeps the engine queue,
  crossfades, clip guard and per-output clock resampling. The primary output's
  engine floor is raised to at least one endpoint period so a 10 ms shared
  callback cannot short-read a 5 ms block/cushion.

Validation:

- 5 ms direct vs pump probe on VB-Cable, 48 kHz, 1 kHz tone:
  - low-latency endpoint, 10 s: direct 13-19 ms, 0 underruns; pump 33-34 ms, 8-19 underruns
  - standard 10 ms endpoint, 10 s: direct 31-41 ms, 0 underruns; pump 41 ms, 504-1008 underruns
- 60 s direct soak, 2.5 ms block, recording in parallel, heavy chain
  (EQ, compressor, spring reverb, tape saturation, gain):
  - VB-Cable: 14 ms max, 0 underruns, 0 short reads
  - real USB endpoint: 38.8 ms max, 0 underruns, 0 short reads
  - recorded WAV: 60.6 s, 48 kHz stereo, 1 kHz tone, no silent 10 ms
    windows, identical RMS/peak to the pump recording
- Real default-endpoint optimizer run (USB Advanced Audio Device, tone
  muted at the endpoint), after the pump-buffer floor:
  - 2.5 ms / low direct: clean, 35.3 ms -> selected
  - 5 ms / low direct: clean, 36.3 ms
  - 5 ms / low pump: clean, 46.3 ms
  - 5 ms / manual 3 ms: clean, 41.3 ms
  - 5 ms / balanced pump: clean, 41.3 ms
  - 5 ms / manual 4 ms: clean, 41.3 ms
  - 7.5 ms / balanced: clean, 56.3 ms
  - 10 ms / safe: clean, 61.3 ms
- Dual-output probe (direct primary + pump secondary on a 10 ms USB
  endpoint): 60 s with 0 underruns/0 short reads; a pump primary plus the same
  secondary also stayed at 0. With a five-processor chain the direct primary
  stayed at 0 and the secondary stayed at 0.
- Debug and Release builds 0 warnings/0 errors; full regression 20/20;
  `--web-test` PASS (including the new output pump target check).

Acceptance status:

- Single primary output 5-10 ms lower route latency: 15-20 ms lower on the
  VB-Cable low-latency endpoint; on a standard 10 ms endpoint the gain is
  smaller (35-41 ms vs 41-46 ms) and the pump is clean after the buffer floor,
  but slower. Real USB direct was clean at 2.5 and 5 ms with a heavy chain.
- Optimizer rejects direct when it does not engage or underruns: yes.
- Secondary outputs and native passthrough keep the pump/native paths: yes.
- Direct output while recording and with a five-processor chain: the recorder
  now follows the callback clock, so direct/ASIO monitoring and recording
  coexist. See the recorder section in 4a.
- No graph/recording/ASIO regressions: full regression pass.
- Caveat: the optimizer trial uses its own tone graph, so a later user
  graph that exceeds the direct callback budget is not re-measured. The
  manual `Direct master output` toggle is the fallback. Per-output pump
  buffer floors are implemented and covered by the dual-output probe.

### 3. Timestamp-aware capture (implemented 2026-12-11)

`DeviceCapture.OnRecorderData` receives `devicePosition` and `qpcPosition` from
NAudio but previously forwarded only audio and the discontinuity flag. Drift was
estimated from frame counts over two 10-second windows.

Implemented:

- `AudioPacketEventArgs` carries `DevicePosition`, `QpcPosition` and
  `HasTimestamps`.
- WASAPI device capture, system loopback and process loopback pass packet
  timestamps. Split process-loopback packets advance the device/QPC position by
  their frame offset.
- `TimestampDriftTracker` uses two 2-second QPC windows, so a stable source
  clock locks in about 4 seconds. Gap, overlap and position-reset packets reset
  the window; exact duplicate packets are dropped before decoding.
- Process loopback often reports a static device position. In that case the
  tracker switches to QPC + packet frame count automatically, so timestamps are
  still usable. Truly inconsistent timestamps disable estimation after 8 gaps
  and fall back to the existing 10-second stopwatch estimator.
- Timestamped device/application/system captures use a 1.35× packet floor and a
  1.5× auto target instead of the old 1.5×/2× values. Untimestamped captures and
  ASIO keep the conservative policy.
- Drift lock is logged once per source with the estimated ppm and whether packet
  timestamps or the stopwatch were used.

Acceptance status:

- 10 ms packet target reduced toward packet + one block: yes for timestamped
  captures; untimestamped paths unchanged.
- Drift ready within 3–5 seconds on stable devices: 4 seconds by design; tracker
  regression covers stable, +1000 ppm, QPC-only, gap, duplicate and fallback
  cases.
- No sample-alignment regressions: full regression 20/20, `--web-test` PASS.
- Real process-loopback probe (VB-Cable, 48 kHz, silent 12-second stream):
  locked at 4 seconds from packet timestamps, 0 underruns, 0 short reads.
- Longer real-device soaks should still confirm underruns on slower machines.

### 4. Crossfade drift resampler activation (implemented 2026-12-11)

Both `FormatConverter.SetDriftPpm` and `OutputNode.Native` can switch from direct
playback to resampling after drift lock. The new resampler started with empty
history; the graph-boundary fade did not cover this transition.

Implemented:

- `ModeCrossfade` provides a short block-spanning crossfade from the previous
  mode's last sample.
- `FormatConverter` keeps a `Center`-frame pre-roll of the direct output and
  seeds the resampler history from it on activation, so the first filtered
  block starts from real audio instead of zeros.
- Graph source conversion uses 5 ppm activation / 2 ppm deactivation hysteresis.
- Native passthrough uses the same crossfade on both activation and
  deactivation; the native drift path now leaves correction when the estimate
  returns near zero.
- The fan-out output resampler is unchanged; it is toggled by route fan-out,
  not the drift-lock estimate.

Validation:

- Converter regression switches a steady 1 kHz tone from direct to resampling
  and back; the first sample after each switch must match the previous mode's
  last sample.
- `ModeCrossfade` has a dedicated parity check.
- Full regression suite 20/20 and `--web-test` PASS.

Acceptance status:

- No transient at the ~20 s drift-lock point: covered by regression.
- Native and graph source routes covered: yes.
- Regression switches resampling on a steady tone: yes.

### 4a. Per-output pump buffer floor (implemented 2026-12-11)

Direct output exposed a secondary-output case: a 10 ms pump endpoint inherited
the global 1-period low profile and starved even though the direct primary was
clean. The pump target trusted the reported device period and did not know the
actual WASAPI read size.

Implemented:

- `OutputNode.PumpBufferPeriodsOverride` lets the app give each output its own
  period floor. `ApplyDirectOutputPolicy` sets every device output to at least
  2 periods when direct master output is active; otherwise the global value is
  used.
- `OutputWaveBuffer` records `RequestedReadFrames` on every endpoint read.
- `OutputNode.ComputePumpTargetMs` now uses the larger of the configured
  periods and the measured floor (`read + 2 engine blocks`), plus the exclusive
  margin and adaptive penalty, capped at 40 ms. Manual targets below the real
  read are raised rather than allowed to starve.
- A pump output keeps at least one reported endpoint period in the engine ring,
  so it can prefill its output buffer even when the elastic ring is disabled.
- `RegisterOutput` applies the pump policy to outputs created after routing
  start.
- Diagnostics expose `PumpBufferPeriodsEffective`, `PumpRequestedReadFrames`
  and the existing `TargetCushionMs`.

Validation:

- `output pump target` regression covers a 20 ms read on a 10 ms endpoint,
  two-period floors, a 2 ms low-latency endpoint, manual floors, margin/penalty
  and the 40 ms cap.
- Dual probe, 60 s: direct primary + 10 ms USB secondary = 0 underruns/0 short
  reads; pump primary + same secondary = 0; with a five-processor chain the
  direct primary = 0 and the secondary = 0.
- Real USB optimizer: every candidate is now clean (2.5 ms direct still wins at
  35.3 ms; manual 3/4 ms are clean at 41.3 ms).
- Single-output pump at 2.5 ms improved from 44 underruns to 1 underrun/120
  short-read frames in 15 s; direct is unchanged at 14 ms and 0 underruns.
- Direct engine ring trim (`TrimDirectEngineRing`): when a recorder or secondary
  output keeps the renderer busy, the direct consumer now drops the oldest
  excess with a crossfade instead of letting monitoring latency grow. The
  `direct engine trim` regression covers the keep/max thresholds.
  - Focusrite exclusive, 2.5 ms, heavy chain + recorder, 30 s: 10-18 ms average,
    0 underruns, clean 1 kHz WAV.
  - Focusrite shared, same graph: 38.9 ms average / 45.8 ms max, 0 underruns.
  - Dual direct + 10 ms USB secondary, 60 s: direct primary 18.8-25.3 ms
    (was ~36.7 ms), both outputs 0 underruns.
- Full regression 20/20, `--web-test` PASS, Debug and Release builds 0/0.

ASIO and exclusive-WASAPI comparison on the Focusrite USB interface:

| Path | Buffer/period | Estimated latency | Result |
|---|---|---:|---|
| ASIO | 128 frames (2.67 ms), two-buffer engine target | 13.9 ms | 60 s, 0 underruns |
| Exclusive WASAPI direct | 3 ms endpoint, 2.5 ms block | 11.8 ms max / 10.7 ms avg | 8 s, 0 underruns |
| Shared WASAPI direct | 10 ms endpoint, 2.5 ms block | 36.8 ms | 10 s, 0 underruns |
| Shared WASAPI pump | 10 ms endpoint, 2.5 ms block | 41.8 ms | 10 s, 0 underruns |

The shared-mode 35-46 ms is Windows endpoint buffering, not USB transfer
latency: the endpoint reports a 10 ms period and WASAPI reads two periods per
callback, so direct output keeps ~20 ms in the engine ring. The same graph on
VB-Cable's 2 ms shared endpoint measured 14 ms. ASIO and exclusive WASAPI avoid
that shared engine.

Parallel-recorder overfill found during this comparison: the renderer writes
every rendered block to every output while the recorder still needs data.
`TrimDirectEngineRing` bounds the direct ring by dropping the oldest excess, but
that is audible as crackle even though `Underruns` stays at zero. A 60 s
Focusrite exclusive heavy+recorder run produced **351 trim events / 200,064
dropped frames** while the recorded WAV stayed clean, because the recorder taps
the graph before the direct consumer trims it.

Interim mitigation: the app kept recorders on the pump path.
`ApplyDirectOutputPolicy` stopped selecting a direct primary when a file
recorder was connected; the `recorder disables direct master` self-test covered
it. The recorder then drove the graph clock and recorded every block. Recording
stayed clean, but the Focusrite exclusive heavy test rose to ~72–76 ms of
monitor latency.

Recorder clock following (implemented 2026-12-12):

- `OutputNode.FollowGraphClock` makes a recorder drain the blocks that the
  direct/ASIO callback causes the graph to render instead of pacing an
  independent stopwatch clock.
- `CompiledGraph.NeedsData` ignores follower recorders while a callback
  producer is running. The graph then renders only for the direct/ASIO target,
  so the recorder cannot overfill the callback ring.
- The recorder still receives its own mix and writes every block; only the
  clock source changes. The recorder pump sets the 1 ms timer, and a follower
  waits briefly for a full block instead of writing silence when its clock runs
  slightly ahead.
- `ApplyDirectOutputPolicy` keeps a direct primary even with a recorder
  connected, marks file recorders as followers when a direct WASAPI or ASIO
  callback is present, and re-applies the policy when a recorder is connected
  or disconnected mid-route. The self-test is now
  `recorder follows direct master`.

Measurements with a 5 ms block and the five-processor chain:

- Default USB exclusive direct + recorder, 60 s: 60.66 s recorded in 60.66 s,
  18.3 ms max / 11.9 ms average, 0 underruns, 0 trims. WAV 48 kHz stereo,
  1 kHz, RMS −43.0 dBFS, peak −40.0 dBFS, no silent 10 ms windows, max sample
  delta 10950.
- Focusrite USB shared direct + recorder, 10 s: 10.65 s recorded in 10.66 s,
  41.3 ms max, 0 underruns/0 trims.
- Focusrite USB ASIO, 128 frames, 30 s: 30.59 s recorded in 30.60 s, 28.6 ms
  max / 21.0 ms average, 0 underruns/0 trims; clean 1 kHz WAV.
- Focusrite USB exclusive direct + recorder: the exclusive endpoint itself
  produced ~5–9% fewer frames than wall time while shared and ASIO matched
  exactly. The recording is contiguous with 0 trims; this is a device
  clock/rate quirk on that endpoint, not a recorder gap. Use shared or ASIO for
  that Focusrite recording workflow if it recurs.
- Regression 20/20, `--web-test` PASS, Vitest 138/138, Debug and Release builds
  0 warnings/0 errors.

The earlier no-recorder measurements remain valid:

- Exclusive direct, no recorder, 5 ms block, heavy chain: 23.3 ms max / 13.6 ms
  average, 0 underruns, 0 direct trims.
- Shared direct, no recorder, 5 ms block, heavy chain: 41.3 ms max / 37.1 ms
  average, 0 underruns, 0 direct trims.
- Focusrite USB ASIO, 128 frames, 60 s: 13.9 ms estimated latency, 0 underruns,
  0 direct trims. One earlier 60 s run had 3 transient underruns; the repeat was
  clean.

Exclusive optimizer details:

- `Candidate` and `Trial` carry `Exclusive`; a candidate is clean only when the
  output actually opened exclusive (`IsExclusiveActive`).
- The optimizer sets and restores `OutputNode.ExclusiveMode` around every trial,
  so a shared candidate cannot inherit a previous exclusive run.
- The 2.5 ms and 5 ms exclusive direct candidates run first. An exclusive winner
  is confirmed with a 5 s run; a failed confirmation rejects that candidate and
  falls back to the next clean result.
- `ApplyAudioOptimizerResult` persists `ExclusiveOutput`, and
  `ConfigureAudioEngine` applies it to the engine.
- The optimizer note now says 20–30 seconds.

Default USB optimizer result: **5 ms exclusive direct selected at 13.3 ms**
(2.5 ms exclusive also 13.3 ms, shared direct 32.8 ms, ASIO 13.9 ms); full
regression 20/20 and `--web-test` PASS.

Focusrite exclusive caveat and clock guard (2026-12-12): exclusive direct
produced about 4% fewer frames than wall time even without a recorder, while
shared WASAPI and ASIO matched wall time exactly. The endpoint likely falls
back from event sync or runs at a mismatched rate, and engine-ring underrun
counters do not see it. `Trial` now records `MeasuredSeconds` and
`SubmittedFrames` and exposes `ClockRatio`; a candidate is clean only when the
ratio is within ±2.5% of real time. On the Focusrite, 2.5 ms exclusive measured
93.1% and 5 ms exclusive measured 95.1%, so both were rejected; 2.5 ms shared
direct measured 98.6% and was selected at 33.8 ms. Prefer ASIO or shared WASAPI
for Focusrite output. On the default USB endpoint every candidate measured
99.6–100.1%, and 5 ms exclusive direct still won at 13.3 ms. The
`optimizer clock rate` self-test covers exact, inside-tolerance, short and fast
trials.

10-minute soak (2026-12-11):

- Focusrite exclusive direct, 5 ms block, five-processor chain + recorder:
  600.65 s recorded, 36.3 ms max / 16.9 ms average, 0 underruns/0 short reads.
  WAV: 1 kHz, RMS -43.0 dBFS, peak -40.0 dBFS, no silent 10 ms windows,
  max sample delta 10950. **The recording was clean, but the direct monitor
  crackled**: the direct ring trim was dropping audio while the recorder drove
  the graph. A 60 s reproduction measured 351 trim events / 200,064 dropped
  frames with underruns at zero. The interim pump fallback fixed the crackle;
  clock-following recorders (2026-12-12) now allow direct monitoring and
  recording to coexist.
- Ruse live-demo on the default USB device, exclusive direct 5 ms, real
  process-loopback source: 10 minutes, closed and reopened at the halfway point;
  exclusive 3 ms/direct callback in the log, control API running, telemetry
  level steady around 0.021, no new underrun, starved, fault or stall warnings.
  This route had no recorder, so it stayed on direct.
- CABLE tone source in parallel: 10 minutes, 14 ms max, 0 underruns.

## P1 details

### 5. Transparent SRC profile (implemented 2026-12-12)

`FormatConverter` now exposes `FormatConverterQuality`:

- `Balanced` keeps the original 63-tap/1024-phase kernel.
- `Transparent` uses 127 taps/2048 phases.
- `Auto` (the default) uses Transparent only for high-rate downsampling
  (`source >= target * 3 / 2`, so 96k and 192k sources). 44.1k/48k and
  upsampling keep the balanced kernel.

The old −67.8 dBFS “alias” was a test artifact: the alias probe measured the
whole file, so the startup transient of the abruptly starting 30 kHz tone
dominated the RMS. The probe now skips the first 100 ms and measures the steady
state. With that fix:

- 96k → 48k balanced: THD+N −139.3 dB, alias −125.1 dBFS, 2 s converted in
  ~28 ms.
- 96k → 48k transparent (127 taps): THD+N −136.4 dB, alias −131.6 dBFS, 2 s
  converted in ~49 ms.
- 255 taps measured −158.3 dBFS but took ~92 ms for the same 2 s; 127 taps is
  the chosen CPU/quality balance.
- `KernelTaps`/`KernelPhases` are exposed for diagnostics, and `LatencyMilliseconds`
  follows the active kernel, so alignment remains correct.

Acceptance status:

- 96k → 48k alias below −90 dBFS: both profiles pass; transparent is 41.6 dB
  below the target.
- 44.1k → 48k THD+N remains at or better than −88 dB: yes, −88.1 dB unchanged.
- CPU stays within headroom: 2 s of 96k content converts in ~49 ms (about 40×
  realtime) with the transparent kernel.
- Existing transparency and alignment tests remain green; the converter kernel
  selection has a dedicated check.

### 6. Measured adaptive output headroom (implemented 2026-12-12)

`GraphEngine` now measures each `CompiledGraph.Render()` block:

- `RenderMilliseconds` keeps a smoothed worst-case render time. It attacks
  immediately and releases at 0.2% per block (about a 1.7 s half-life at a
  5 ms block), with a 100 ms outlier clamp.
- The first second of measurements is ignored. JIT, effect construction and
  the first device callback otherwise created a large startup spike that held
  extra latency for seconds (observed: 15 ms target on a 0.34 ms graph).
- The tracker lives on `GraphEngine`, not the compiled snapshot, so a graph
  edit keeps the measured headroom instead of briefly dropping it for the new
  snapshot.
- `OutputNode.AdaptiveTargetFrames` stores the effective target. The direct
  trim and output-clock resampler use `max(elastic, adaptive)`, so a manual
  profile with the elastic ring disabled keeps the measured headroom instead of
  trimming it away.
- `AdaptiveFloorFrames(baseFloor, renderMs)` adds the measured render frames to
  the existing floor (one block/cushion plus the endpoint period), capped at
  40 ms of render headroom. The existing underrun-driven elastic ring remains
  the recovery path above that floor.
- `AudioGraph.GraphRenderMs` exposes the smoothed value, and the support report
  includes `graphRenderMs`.

Measurements (default USB exclusive direct, 5 ms block):

- Five-effect chain: render 0.34 ms, target 5.4 ms, 18.3 ms max, 0 underruns.
- 96-effect stress chain: render 3.25 ms, target settled at 8.4 ms, 0
  underruns over 60 s, 28.3 ms max / 15.7 ms average.
- 96-effect stress with the elastic ring disabled: render 3.09 ms, adaptive
  target 8.1 ms, 0 trims and 0 underruns, 17.3 ms max / 12.0 ms average.
- Simple routes therefore keep the existing floor; a genuinely heavy graph
  grows the target to the measured render cost and the elastic path can still
  recover. Target changes only alter buffering, not the rendered audio, so
  there is no audible step.

Acceptance status:

- Simple routes run at the lowest stable target: yes.
- Heavy graphs grow and shrink without audible steps: yes, via the smoothed
  floor and the existing elastic release.
- No underruns in a 10-minute mixed graph soak: 60 s stress soak clean; a
  longer mixed VST soak is still a release check.

### 7. Configurable graph rate (phase 1 implemented 2026-12-13; non-48k ASIO open)

The graph was fixed at 48 kHz and the ASIO graph path rejected other rates.
The engine now carries a runtime graph rate through sources, the graph and the
built-in processor chain. ASIO output and input still open only at 48 kHz;
non-48 kHz ASIO remains open in `docs/BACKLOG.md`.

Implementation:

- `AudioEngineConfig.SampleRate` is a runtime value (44.1/48/96 kHz) selected
  before graph construction. Block, cushion and crossfade timing are rescaled
  from milliseconds when the rate changes.
- `FormatConverter.TargetSampleRate` follows the graph rate. Sources convert
  into the graph rate; the transparent/balanced kernels are selected by ratio.
- Rate-dependent built-in processors now use the graph rate for filters,
  delays, envelopes, oscillators, oversamplers, meters and analysis windows.
- `Vst3Processor` initializes at the graph rate. A live rate change rebuilds
  the graph from an in-memory preset, recreating VST3 instances with their
  captured state at the new rate; the isolated host receives the rate as a
  launch argument. Plugins that do not accept the rate report their normal
  error without crashing the graph.
- A single rate policy resolves the graph rate from the saved preference,
  the primary output and the timeline. Automatic follows the primary device;
  a compatible manual rate is honored; an incompatible manual rate falls back
  to the output rate with a status note rather than silently resampling.
- Timeline projects are authoritative while they own clips. The graph locks to
  the project rate so sample positions never change pitch or tempo. A project
  whose rate no active output accepts still loads at the project rate so it can
  be edited; the routing start guard keeps it silent and reports the
  incompatible output until a matching device/network output is available.
  Projects without clips rescale markers, loop and automation metadata when the
  graph rate changes; projects with clips are never rescaled.
- Physical outputs must agree on one rate. Mixed-rate device outputs and a
  non-48k graph combined with a 48k network output fall back to a usable rate
  with a note; routing stays blocked until every active output accepts it.
  Phase 1 does not insert a per-output arbitrary-rate converter.
- ASIO output and input still request 48 kHz. If the graph runs at another
  rate, the graph-routing guard rejects the ASIO output with a clear message
  instead of silently resampling; non-48 kHz ASIO is phase-2 work.
- The rate is selected before the session/preset creates processors, so
  rate-sized buffers are allocated correctly. Changing the setting while Ruse
  is running stops routing, rebuilds the graph at the new rate, restores
  VST3/plugin state, and starts routing again. While a timeline owns clips,
  the setting is saved as a preference but the active graph follows the
  timeline and the UI explains why. Loading a preset stops routing before the
  rate changes; a failed load restores the previous rate and graph.
- Verified end to end: a 48 kHz timeline forced a 48 kHz graph despite a
  96 kHz preference; a 96 kHz timeline loaded at 96000 with a 48 kHz
  file-recorder output; a 96 kHz timeline on a 48 kHz ASIO device loaded at
  96000 with routing blocked and a clear output message; a live 48-to-96 kHz
  setting change on a 96 kHz-capable graph rebuilt correctly (earlier run).

Acceptance status:

- Non-48 kHz ASIO is not yet supported: ASIO still opens at 48 kHz, and a
  non-48 kHz graph blocks ASIO routing with a clear message. WASAPI/exclusive
  and file outputs support the configurable graph rate.
- No silent Windows shared-mode resampling when native/exclusive can be used:
  phase 1 falls back to the primary rate instead of allowing a mismatched
  device path.
- Remaining phase 2: non-48 kHz ASIO; per-output arbitrary-rate SRC and
  mixed-rate device graphs; timeline rate conversion when moving a project
  between rates; a live 44.1 kHz hardware check (the engine self-test covers
  it).

### 8. Optional TPDF dither (implemented 2026-12-13)

Ruse works in float32 and lets WASAPI convert to the endpoint format. Add
optional TPDF dither for 16-bit endpoints, especially exclusive mode. CamillaDSP
already provides a dither filter for this case.

Implementation:

- `TpdfDitherWaveProvider` wraps the float mix and adds triangular noise at
  ±1 LSB of the 16-bit quantizer (`1/32768`). It is a bit-exact passthrough
  when off.
- `OutputNode` evaluates the actual stream format after WASAPI init. Exclusive
  and IAudioClient3 paths use `OutputWaveFormat`; standard shared mode uses
  `DeviceMixFormat`. Dither is enabled only for 16-bit PCM (including the
  extensible PCM variant), never for float or 24-bit streams.
- The setting is live, off by default, and exposed under Advanced audio
  settings. The engine logs `TPDF dither active for 16-bit output` when it
  engages.
- DSP checks cover the ±1 LSB bound, zero mean, disabled passthrough and
  format eligibility.

Acceptance status:

- 16-bit output has optional dither off by default: yes.
- No measurable effect on 24-bit/float paths: yes, eligibility excludes them
  and the disabled path is bit-exact.
- A live 16-bit hardware-endpoint capture is still pending (tracked in
  `docs/BACKLOG.md`); the current workspace uses Focusrite ASIO (float/int
  driver path).

### 9. Multichannel sources, phase 0 (implemented 2026-12-13)

The graph remains stereo by design. The work is to make the fold-down
correct, visible and configurable instead of guessing from a channel count.

Research:

- Windows `WAVEFORMATEXTENSIBLE` assigns speaker roles through
  `dwChannelMask`. Interleaved samples follow ascending mask-bit order:
  `0x3F` is 5.1 (FL, FR, FC, LFE, BL, BR), `0x60F` is 5.1 side, `0x63F` is
  7.1 and `0x2D63F` is 7.1.4. If `nChannels` and the mask disagree, extra
  mask bits are ignored and channels without a mask bit have no speaker role.
  A zero mask is `DIRECTOUT`: channels are discrete, not a surround layout.
- ITU-R BS.775 folds 5.1 to stereo as `L + 0.707C + 0.707Ls` and
  `R + 0.707C + 0.707Rs`; LFE is omitted. There is no single standard for
  7.1 or height layouts, so the implementation uses an energy-preserving
  `0.5` for each surround pair when both back and side pairs exist, and
  `0.5` for height channels.
- A global `-3 dB` headroom remains, matching the previous output level and
  keeping a full 5.1 fold below the existing clip-guard path.

Implementation:

- `AudioChannelLayout` parses the mask, resolves speaker roles in stream
  order, names common layouts and flags discrete inputs. `ChannelMaskOf`
  reads `WaveFormatExtensible`.
- `SourceChannelMode` adds `Auto`, `StereoPair`, `Mono` and
  `SurroundDownmix`. The source remembers the chosen mode, pair or mono
  channel and restores it from presets.
- `FormatConverter` builds a 2×N matrix for surround, keeps a direct copy
  fast path for stereo, and selects a pair or mono channel without touching
  the rest of the graph. LFE is off by default; when enabled it is folded at
  -10 dB through a 120 Hz two-pole low-pass.
- Capture endpoints default to `StereoPair` so a four-input interface is not
  treated as quad surround. System loopback and files default to
  `SurroundDownmix` when their layout has surround roles.
- WAV files preserve the mask from the original `fmt ` chunk because
  NAudio's `AudioFileReader` normalizes to interleaved float and drops it.
- ASIO capture now opens up to eight input channels instead of only the first
  two. A four-input interface appears as `4 discrete` and can select 1+2 or
  3+4; verified live with the Focusrite 4-in/2-out driver.
- Process-loopback app capture now uses a 30 ms jitter floor. Manual settings
  below that are raised at capture start, and automatic mode targets the same
  floor. QPC-only "gap" classifications no longer trigger a fade for process
  loopback; only explicit WASAPI discontinuity flags do. A 440 Hz app capture
  with a 5 ms manual setting was raised to 30 ms and recorded without periodic
  clicks, while the ASIO output stayed at 0 underruns. The extra ~15 ms applies
  to app capture only; device and ASIO captures keep their lower floors.
- The source DTO and node UI expose layout, mode, pair/mono selection and an
  LFE toggle. Large pair/channel lists use `LazySelect`.
- Presets store and restore the channel mode, pair, mono channel and LFE
  choice.

Verification:

- DSP checks cover 5.1, 5.1 side, 7.1, 7.1.4, discrete 4-channel, assumed
  quad, pair selection, mono selection, LFE on/off and the stereo bit-exact
  path (92 checks total).
- A live 5.1 WAV test mapped to `5.1`; pair 1 produced the file's third and
  fourth channels at the recorder, and pair 0 produced the first two.
- A live Focusrite ASIO input test opened 4 input channels, showed
  `4 discrete`, and switched between pair 1+2 and 3+4.

Remaining:

- Native multichannel passthrough, discrete multichannel recording and a
  multichannel graph remain later phases.
- ASIO interfaces with more than eight inputs expose the first eight; larger
  consoles need per-source ASIO channel selection.
- Per-app process loopback still requests stereo with `AUTOCONVERTPCM`;
  testing whether a multichannel request preserves Windows spatialization is
  still open.

### 10. Native multichannel passthrough and spatialization research (2026-12-13)

Spatialization experiment:

- Windows process loopback is documented and sampled with a fixed stereo PCM
  format. `AUTOCONVERTPCM` can convert channel counts in the shared engine, but
  the process-loopback endpoint does not expose `GetMixFormat`, so requesting
  5.1/7.1 is not a supported contract and may silently downmix.
- Windows Sonic / Dolby / DTS spatialization is an endpoint stage. Process
  loopback captures the application's stream tree before that endpoint
  spatializer, so a multichannel request would recover the pre-spatialized bed,
  not the binaural headphone result. Endpoint loopback is the reliable capture
  point for the spatialized output.
- This is not a solid user-facing feature yet. It remains an experiment with a
  known test matrix: a 5.1 game through process loopback with Sonic off/on,
  the same source through endpoint loopback, and a channel-identity WAV. Do not
  change the stereo process-loopback candidates until that experiment proves a
  benefit.

Native multichannel passthrough:

- WASAPI device outputs support 3–8 source channels when the source has a
  speaker layout and the endpoint exposes the same layout. Exclusive mode uses
  an exact `WaveFormatExtensible` format; shared mode requires the device mix
  channels and mask to match.
- The native path is bit-perfect for N channels: it copies the source stream
  directly, does not run the stereo clip guard, and does not enable the stereo
  drift resampler. Effects are rejected for multichannel native routes; use the
  graph route when effects are needed.
- The native subscription and WASAPI provider now support N-channel fades and
  N-channel buffers. A 5.1 test source was verified through the native path
  into a test sink, with exact channel values.
- Multichannel native recording is not implemented; file recorders still
  accept mono/stereo. ASIO native multichannel passthrough is also deferred:
  the current ASIO output path is stereo, and this machine has no multichannel
  ASIO output to validate it. The Focusrite USB ASIO has only two outputs.
- Hardware limitation: this machine has no 5.1/7.1 WASAPI render endpoint, so
  the device path cannot be validated end to end here. The format checks and
  N-channel native core are covered by tests; a 5.1 HDMI/AVR endpoint is the
  next validation target.

## P2 details

- **Parallel branch processing**: the compiled graph renders on one thread.
  Parallelize independent branches only after profiling shows a single-thread
  bottleneck with real VST chains.
- **Compile/swap off the UI thread**: large graphs still compile under the engine
  lock. Build the next snapshot off-thread and swap with a crossfade.
- **Driver endpoint**: SAR-style WaveRT virtual devices can reach 1–2 ms, but
  require a signed kernel driver, admin setup, and DAW-style routing. This is a
  product decision, not an optimization task.

## Open-source comparison

| Project | Engine model | What Ruse should borrow |
|---|---|---|
| FastRoute | In-process WASAPI; first output owns clock; mixer in the WASAPI event; graph at master rate; measured headroom | Direct master callback, measured output target, endpoint-rate graph |
| Synchronous Audio Router | WaveRT virtual driver synchronized to a physical ASIO clock | Single-master-clock principle; not the driver model |
| CamillaDSP | Rust capture/process/playback threads; 64-bit float; FFT FIR/IIR; rubato async sinc | High-quality SRC, dither, FIR/convolution practices |
| PipeWire | Graph media server with per-node scheduling and quantum | Timestamp/quantum discipline and graph-level clocking |
| JACK | Synchronous fixed-quantum graph | Deterministic scheduling |
| miniaudio / PortAudio | I/O libraries | No engine upgrade for Ruse; already using WASAPI/IAudioClient3 |
| Equalizer APO | APO inside the Windows audio engine | Complementary zero-added-sample system EQ, not a router |
| wasapi-router-go | Lock-free SPSC, Hermite ASRC | Lock-free rings and drift servo; Ruse's sinc is higher quality |

## Audio settings UX (2026-12-12)

The Audio tab now starts with the outcome, not the timing internals:

- Three profile cards: **Automatic (recommended)**, **Low latency**, and
  **Custom**. Selecting a profile sets the existing `AudioAutoMode` /
  `LowLatencyMode` / `DirectMasterOutput` flags; switching from Low latency to
  Custom preserves direct output.
- The optimizer follows immediately, with a plain-language explanation and
  result. Live engine readouts come next, including graph render time, render
  queue now/target, output mode, direct trims and the estimated round trip.
- Device mode, direct output, timing, capture/recovery and the elastic queue
  are collapsed under **Advanced audio settings**. Timing and direct output are
  disabled in Automatic/Low latency; Exclusive disables shared low-latency and
  raw output; Low latency locks capture and timing; manual capture in Automatic
  warns that it overrides the two-packet target.
- No engine setting was removed. The redundant Automatic/low-latency toggles
  were replaced by profiles; direct/exclusive/raw/shared/native/timing remain as
  advanced overrides. Low latency is no longer labeled experimental.
- 35 new strings across 8 locales; Vitest 140/140, `--web-test` PASS, full
  regression 20/20, Debug/Release 0/0.

## WebView2 / canvas

Separate from audio, two WebView2 GPU issues were found and addressed:

- Diagnostics ran a permanent 60 fps rAF loop and subscribed to full telemetry;
  it now samples FPS once per visibility and telemetry at 4 Hz.
- Middle-button panning re-rasterized the huge React Flow viewport and dotted
  SVG background. `will-change: transform` on `.react-flow__viewport` and
  `.react-flow__background` reduced the pan spike from ~35% to ~7% in the
  DevTools/GPU-counter test.

## Validation status (updated 2026-12-17)

- Focusrite USB ASIO at 128 and 256 frames, 10-minute playback soak: done
  2026-12-13 (128 frames 600.7 s, 256 frames 600.7 s; 0 underruns/0 short
  reads/0 endpoint starves/0 direct trims/0 skipped frames; ~25.2 ms vs
  ~36.2 ms measured latency; 0 warnings, 0 resets, 0 restarts).
- Direct/ASIO monitoring with a file recorder: validated 2026-12-12 (0 direct
  trims, 0 underruns, clean full-length WAV). Use shared WASAPI or ASIO if the
  Focusrite exclusive endpoint shows its clock/rate mismatch.
- Latest build/web/regression results are recorded in `docs/STATE.md`. Open
  validation items (cold-logon startup, software-rendered WebView2 baseline,
  dither on a real 16-bit endpoint, subjective direct-output listen pass) are
  tracked in `docs/BACKLOG.md`.

## References

- FastRoute: https://github.com/masonasons/FastRoute
- Synchronous Audio Router: https://github.com/eiz/SynchronousAudioRouter
- CamillaDSP: https://github.com/HEnquist/camilladsp
- PipeWire: https://pipewire.org/
- JACK: https://jackaudio.org/
- NAudio WasapiRecorder: https://naudio.github.io/NAudio/docs/WasapiRecorder.html
- Microsoft low-latency audio: https://learn.microsoft.com/windows-hardware/drivers/audio/low-latency-audio
- Prior engine audit: `docs/AUDIO-ENGINE-AUDIT-2026-12-07.md`
- Click/pop audit: `docs/BACKLOG.md` (Click/pop audit section)
