# Audio engine optimization plan — 2026-12-10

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

Current Focusrite 2i2 4th Gen ASIO setup:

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
- 96k → 48k: THD+N −139.3 dB, alias −67.8 dBFS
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
| P0 | Direct master output for primary endpoint | Removes output pump stage; 5–10 ms | Medium | Medium | Planned |
| P0 | Timestamp-aware capture | 3–8 ms less capture latency; faster clock lock | Medium | Medium | Planned |
| P0 | Crossfade source/output drift resampler activation | Removes a possible transient at ~20 s | Low | Low | Planned |
| P1 | Transparent SRC profile | Better 96k → 48k alias rejection and HF clarity | Medium | Low | Planned |
| P1 | Measured adaptive output headroom | Fewer starves without giving every route latency | Medium | Medium | Planned |
| P1 | Configurable graph rate / non-48k ASIO | High-res playback and ASIO compatibility | High | High | Planned |
| P1 | Optional TPDF dither at 16-bit output | Better low-level linearity | Low | Low | Planned |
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

### 2. Direct master output for the primary endpoint

`OutputNode.DirectGraphOutput` already renders directly in the WASAPI callback,
but `WebShellController.ConfigureAudioEngine` only enables it for manual low
latency. FastRoute demonstrates the stronger version: the first output owns the
clock, calls the mixer directly from its WASAPI event, and keeps only one period
plus measured processing headroom.

Recommended step: add a measured 5 ms direct candidate to
`AudioConfigOptimizer` and prefer direct output when its clean-run test passes.
Keep the existing pump path for secondary outputs and native passthrough.

Acceptance:

- Single primary output: 5–10 ms lower route latency than the pump path
- Optimizer still rejects direct mode when a plugin chain exceeds the callback
  budget
- No regressions in graph mutation, recording, or ASIO paths

### 3. Timestamp-aware capture

`DeviceCapture.OnRecorderData` receives `devicePosition` and `qpcPosition` from
NAudio but currently forwards only audio and the discontinuity flag. Drift is
estimated from frame counts over two 10-second windows.

Use packet timestamps to:

- detect exact gaps and duplicates instead of relying only on fades
- reduce the conservative capture jitter floor
- lock source clock drift in seconds instead of ~20 seconds
- improve phase consistency between independently captured sources

Acceptance:

- 10 ms packet capture target can be reduced toward packet + one small block
- Drift ready within 3–5 seconds on stable devices
- No new sample-alignment regressions in the live alignment tests

### 4. Crossfade drift resampler activation

Both `FormatConverter.SetDriftPpm` and `OutputNode.Native` can switch from direct
playback to resampling after drift lock. The new resampler starts with empty
history; the graph-boundary fade does not cover this transition.

Add a short crossfade or fade-in when enabling/disabling the drift path.

Acceptance:

- No transient at the ~20 s drift-lock point
- Native and graph routes both covered
- Add a regression that switches resampling on a steady tone

## P1 details

### 5. Transparent SRC profile

The 63-tap/1024-phase converter is efficient and passes the current thresholds,
but 96k → 48k alias is about −67.8 dBFS for a 30 kHz test tone. A “Transparent”
profile should use 127/255 taps or an established resampler
(r8brain/libsamplerate/rubato-style sinc). Keep the current converter as the
default balanced profile.

Acceptance:

- 96k → 48k alias below −90 dBFS at the current test frequency
- 44.1k → 48k THD+N remains at or better than −88 dB
- CPU stays within the available headroom on a 24-thread desktop
- Existing transparency and alignment tests remain green

### 6. Measured adaptive output headroom

Replace the fixed output target with one period plus measured worst-case graph
render time, with a floor and a recovery path. FastRoute's model is the reference.

Acceptance:

- Simple routes run at the lowest stable target
- Heavy VST routes grow and shrink without audible steps
- No underruns in a 10-minute mixed graph soak

### 7. Configurable graph rate / non-48k ASIO

The graph is fixed at 48 kHz and the ASIO graph path explicitly rejects other
sample rates. FastRoute uses the master output rate; CamillaDSP makes the rate
configurable.

Recommended sequence:

1. Permit a 44.1/48/96 kHz graph rate for single-output graphs.
2. Keep 48 kHz for multi-output graphs until per-output rate handling exists.
3. Use native passthrough for simple routes at the source rate.

Acceptance:

- A 96 kHz ASIO interface can use effects at 96 kHz, or reports a clear
  unsupported-route message without breaking routing
- No silent Windows shared-mode resampling when native/exclusive can be used

### 8. Optional TPDF dither

Ruse works in float32 and lets WASAPI convert to the endpoint format. Add
optional TPDF dither for 16-bit endpoints, especially exclusive mode. CamillaDSP
already provides a dither filter for this case.

Acceptance:

- 16-bit output has optional dither off by default
- No measurable effect on 24-bit/float paths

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

## WebView2 / canvas

Separate from audio, two WebView2 GPU issues were found and addressed:

- Diagnostics ran a permanent 60 fps rAF loop and subscribed to full telemetry;
  it now samples FPS once per visibility and telemetry at 4 Hz.
- Middle-button panning re-rasterized the huge React Flow viewport and dotted
  SVG background. `will-change: transform` on `.react-flow__viewport` and
  `.react-flow__background` reduced the pan spike from ~35% to ~7% in the
  DevTools/GPU-counter test.

## Validation checklist for the next session

1. Focusrite USB ASIO at 128 and 256 frames, 10-minute playback soak.
2. Confirm no `starved` or ASIO reset logs.
3. Measure true round-trip with a loopback cable or the existing live alignment
   harness before claiming a latency number.
4. Run `--web-test`, `--selftest`, `--transparency-test`, and the full
   `scripts/regress-ruse.ps1` suite.
5. Re-run the 8→4 and 32→8 Release benchmarks after any hot-path change.
6. Check WebView2 GPU idle and panning with Diagnostics open and closed.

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
