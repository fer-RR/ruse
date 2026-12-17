# Backlog

Keep this short. Nothing is started unless noted.

## Startup path and release 0.9.42 — 2026-12-16

- [x] Request launch routing immediately after session restore, before catalog
  refresh, device watchers, MIDI setup and the first UI publish. The engine no
  longer waits for WebView2 or the dispatcher; launch routing no longer uses an
  `ApplicationIdle` gate (startup yield is `Background`, routing starts
  directly). Warm launch: ~1.52 s to graph rate, ~1.95 s to ASIO running (was
  ~1.7 s to graph rate).
- [x] Added `[startup]` log traces for controller construction, WebView2
  environment/control ready, UI ready wait, libraries, session restore,
  routing request, catalog refresh, watchdogs, MIDI, UI publish and control
  server. Used to trace the 2026-12-16 slow launch (12.2 s after logon, an
  11.25 s gap between ASIO warm-up and graph start).
- [x] Cleaned Windows autostart on the test machine (not app code): emptied
  HKCU Run, disabled one iTunesHelper HKLM entry, NVIDIA/OneDrive update tasks,
  three SoftLanding tasks and all Edge/Chrome helper tasks; backups under
  `%TEMP%\opencode\startup*-backup-2026-12-16.reg`. One SoftLanding task under
  SID `-1003` remains enabled (access denied even elevated); PowerToys Autorun
  stays enabled.
- [ ] Validate the startup path after a real cold logon: confirm graph rate is
  reached in ~2 s and no logon burst holds up routing.
- [ ] Add an automated convergence and no-overshoot test for the capture-ring
  servo (extract the controller logic behind `SourceNode.Servo.cs`).
- [ ] Reduce output-clock estimate wobble (±80–150 ppm on this machine); the
  capture servo absorbs it with <0.2 cent pitch wobble, but the estimate should
  be steadier and is worth a dedicated look.
- [ ] Tighten render-gap logging so normal renderer idle pauses while the
  output ring is full (`Graph renderer paused ~6 ms` every ~5 s) do not spam
  the log; only log true stalls.
- Validation for 0.9.42: Release/Debug builds 0/0, typecheck/locale/build
  clean, `--web-test` PASS (no package built yet; tag `v0.9.42` builds it).

## Latency, capture clock and VST isolation — 2026-12-14

- [x] Automatic ASIO profile runs the graph at the device buffer (128 frames /
  2.67 ms) and keeps one block plus two device periods in the render ring.
  Worst output latency at 48 kHz/128 frames went from 23.3 ms to 17.9 ms.
- [x] Diagnostics show the live capture backlog and only count routed sources
  in the round trip; the old figure added the 30 ms configured cap.
- [x] Capture-ring servo: a slow 10 Hz proportional/integral term on the fill
  error steers the existing drift resampler to hold the ring at 20 ms (app
  loopback) or the configured buffer (devices), bounded to ±250 ppm and
  disabled without consumers or before drift lock. Replaces the unbounded
  5–24 ms wander.
- [x] Timestamp drift window widened to 4 s; the output clock window starts on
  the first real callback, skips its frames, ignores the first two windows and
  is clamped to ±200 ppm.
- [x] Isolated VST3 host: event-driven MMCSS worker, six-block handoff with a
  bounded wait, 16-slot pool; instrument handoff latency no longer delays other
  routes. Host misses on the Focusrite went from ~34/s to 0.
- [x] Pre-audio full GC avoids the ~11 ms gen1 pause that used to starve the
  output ~11 s after launch. Added deferred logs for graph render pauses,
  ASIO callback gaps, renderer wake waits and isolated VST3 misses.
- [x] Diagnostics allocation cleanup (reused sets, cached format label, no
  per-tick LINQ/growable snapshot); GPU sampling stays at 1 Hz.
- Validation: Vitest 147/147, Debug/Release/analyzers 0/0, `--web-test` PASS,
  full regression 20/20, local package 0.9.41 built (86 licenses, 0 problems).

## Node UI and per-frame pass — 2026-12-13

Goal: fewer DOM nodes and no idle animation work, without changing how the
audio engine runs.

- [x] File-player nodes now keep only the file, transport, output and progress
  controls visible. Root/target note, fine tune, tape, speed, loop, restart,
  analyze, stems, lyrics, sing and stem settings live behind an `Advanced`
  disclosure. A closed node is 64 elements instead of 294; with 20 file players
  the document dropped from 7,719 to 3,100 elements.
- [x] Added `LazySelect`, a native select that mounts only the selected option
  until the picker opens. Opening mounts the full list in the same gesture
  (`flushSync` + `showPicker`); outside pointerdown, Escape, blur or change
  collapse it again. The 128-note root list and the target/speed/output selects
  use it, so the default document has 43 options instead of 3,723.
- [x] `SpectrumView` redraws only while the displayed bars are still
  interpolating or a config/palette change marks it dirty. Once settled it stops
  the rAF loop; the next telemetry update wakes it. Silent or stopped spectrum
  nodes no longer clear and repaint their canvas at 30 fps.
- [x] The minimap visibility gate now subscribes to the viewport and node stores
  instead of polling every 250 ms. An idle canvas does no periodic scanning.
- [x] Audited the remaining visualizers and shell timers: waveform and
  spectrogram draw on data changes, the diagnostics FPS meter samples in 1 s
  bursts every 5 s, cable/connector animations are user settings and are
  disabled by the low-performance profile, and meters subscribe through leaf
  components.
- [x] Measured uncapped UI headroom with the unsupported Chromium flags
  `--disable-frame-rate-limit --disable-gpu-vsync`. Idle stays around 60-70
  rAF/s because nothing invalidates; a forced continuous zoom renders about
  440 fps (2.2 ms p50), and a trivial compositor animation reaches about
  4,200 rAF/s. The 60 fps reading is vsync, not a render-cost ceiling. The
  flags are test-only; idle uncapping would just burn power.
- Validation: Vitest 147/147, typecheck clean, production build clean,
  `--web-test` PASS, full regression 20/20, Debug and Release builds 0/0. Live
  session with 25 nodes: 60 FPS idle (16.58 ms p50), 3,100 elements, running
  audio 0 underruns/0 skipped frames, ~20.2 ms latency, ~4.8% CPU.

## Shared icon sprite — 2026-12-13

- [x] Replaced every `lucide-react` import in the app with generated
  `components/icons` wrappers. One hidden `<svg>` in `main.tsx` defines 85
  `<symbol>`s; every icon instance is now `<svg><use href="#ruse-icon-…"/></svg>`
  and the path/circle data exists once per unique icon.
- [x] `scripts/generate-icon-sprite.mjs` resolves Lucide aliases through the
  package export map, emits only icons the app imports, and regenerates
  `iconData.ts` plus `index.tsx`. Run it with `npm run generate-icons` after
  adding an icon.
- [x] DOM: 3,100 → 2,967 elements. Paths 583 → 219, circles 247 → 29, rects
  55 → 25; the document now has 385 `<use>` and 85 `<symbol>`. File-player
  nodes dropped from 64 to 54 elements each. Top tags are now `span` 604,
  `div` 452, `button` 413, `svg` 388, `use` 385.
- [x] The Lucide barrel no longer pulls 2,506 icon modules through Vite:
  transformed modules fell from 2,358 to 166 and the production build from
  ~537 ms to ~268 ms. Total icon JS dropped from ~381 KB raw / ~108 KB gzip
  (index + icons chunk) to ~377 KB / ~104 KB with the 85 symbols inlined.
- Validation: 385/385 uses resolve to a symbol, 0 zero-area icons, and a
  reload produced no React warnings or console errors. 60 FPS idle, audio
  running with 0 underruns/skipped frames. Vitest 147/147, typecheck and
  production build clean.

## Support report follow-up — 2026-12-12

- [x] Fixed the restored-canvas auto-fit loop. The fit effect was keyed on
  `graph.version`, so any graph publish (volume, mute, app session, frame,
  catalog) re-armed the 250 ms/1200 ms timers and the late retry pulled the
  view back. The fit is now scheduled once when the first non-empty graph
  appears; later graph publishes do not re-arm it, and pan/zoom/node drag/
  connect/pane click cancel the retry. Programmatic fit events are guarded.
- [x] Reviewed the 2026-12-10 “crash” bundle. It is Ruse 0.9.36; the log shows
  repeated starts with no exception, routing running with 0 nodes, and a missing
  default input (Core Audio `0x80070490`). This matches the startup crash when
  routing starts on launch, fixed in `6729982` and shipped in 0.9.40. The bundle
  has no WER report or crash dump for that date; a fresh 0.9.40 bundle is needed
  if it recurs.
- [x] Fixed silent VST3 sessions after restore. Ruse loaded the saved plugin
  state, then replayed the captured parameter map. OB-Xd exposes 2,080
  "MIDI CC" mapping slots; replaying the zeroed map after the state left the
  synth silent even though MIDI reached it. A valid state now wins and the
  parameter map is only a fallback when no state exists. Isolated crash
  recovery also ignores MIDI-CC learn slots.
- [x] Fixed ASIO short reads/pops on Focusrite USB at 128 frames. The direct
  output ring was trimmed to two 128-frame device buffers (256 frames) while
  the graph produces 240-frame blocks, leaving only 16 frames of slack. The
  floor now keeps one graph block plus two device buffers (496 frames), and a
  short read also triggers one elastic growth step. `ShortReadFrames` stayed
  flat over an 8 s test where it previously climbed on every note.
- [x] Diagnostics FPS is resampled after 300 ms and every 5 s while visible;
  the old single sample on panel open could report a stale 5 FPS. Live
  renderer checks measured 60 FPS idle and ~51 FPS while zooming with all VST
  parameter rows visible.
- [x] Virtualized large VST parameter lists. OB-Xd was mounting all 2,162
  sliders inside the node even though only part of the list was visible; the
  canvas document had ~19k elements and slowed down when the node entered
  view. Rows are now windowed by scroll position (17 mounted at a time), and
  the list has its own scroll area. The same rendering path still serves
  smaller effect chains.
- Validation: Vitest 140/140, `--web-test` PASS, full regression 20/20,
  Debug/Release 0/0.

## Audio settings simplification — 2026-12-12

Goal: make the audio engine approachable for the average user without removing
useful control.

- [x] Replace the separate Automatic and "experimental" low-latency toggles with
  three profile cards: Automatic (recommended), Low latency, and Custom. Cards
  are first in the Audio tab, followed by the optimizer and engine readouts.
- [x] Move device mode, direct output, timing, capture/recovery and the elastic
  queue under a collapsed native `Advanced audio settings` disclosure.
- [x] Add live readouts for processing block, graph render time, render queue
  now/target, output mode, direct trims, endpoint and estimated round trip.
  Warnings appear when render exceeds one block, underruns are detected, or
  direct monitoring trims; a "Show live values" action enables diagnostics.
- [x] Add conflict handling: timing is locked in Automatic/Low latency; direct
  output is disabled there and enabled only in Custom; Exclusive disables
  shared low-latency and raw output; Low latency locks capture and timing;
  manual capture in Automatic warns that it overrides the two-packet target;
  the exclusive safety margin only appears with exclusive output.
- [x] No engine setting was removed from the model. The redundant profile
  toggles were replaced, and direct/exclusive/raw/shared/native/timing remain
  available as advanced overrides. Low latency is no longer labeled
  experimental.
- Validation: 35 new strings added to all 8 locales; Vitest 140/140,
  `--web-test` PASS, full regression 20/20, Debug/Release 0/0.

## Low-end / no-GPU rendering — 2026-12-10

Goal: keep Ruse responsive on machines with software rendering or weak
integrated graphics. The audio engine already runs separately; this is UI paint
and React work.

- [x] Replace React Flow's SVG `Background` with a tiled CSS dot layer
  (`DottedBackground`). It subscribes to the viewport store and writes style
  values directly to the DOM, so panning no longer re-renders a React component
  or rebuilds SVG pattern attributes.
- [x] Remove the permanent `will-change` hint from the dotted field. Keep it only
  on the transformed viewport and the actively dragged node.
- [x] Split node telemetry into body and chrome fields. `RuseNode` keeps the
  same chrome object across level, note and speech ticks, so those updates no
  longer re-render every visible node.
- [x] `StatusBar` subscribes to the small UI telemetry store instead of the full
  per-node meter stream.
- [x] `RouteHintOverlay` samples telemetry at 2 Hz and stops sampling when there
  is no unconnected source.
- [x] `MiniMapGate` checks visibility four times per second instead of scanning
  every node on every pan frame.
- [x] Isolate the zoom percentage in `ZoomReadout`, so zooming no longer
  re-renders `GraphCanvas`.
- [x] `AudioLatencySummary` samples at 2 Hz while the Settings dialog is open.
- [x] Automatic low-effects profile when WebGL is unavailable, reports a
  software renderer (SwiftShader, WARP, llvmpipe, Basic Render Driver), the
  device reports 4 GB or less, or the machine has only two cores. It strips
  node shadows, edge glow, signal glow, connector animation and edge-flow
  animation through `data-perf="low"` without changing saved settings.
- [x] Move body subscriptions into their own components. DB meters, loudness,
  spectrum, spectrogram, waveform, note detector, mixer meters, metronome,
  transcription and translation views now subscribe themselves instead of
  re-rendering the whole node chrome.
- [ ] Measure pan/zoom CPU and frame time on a real software-rendered WebView2
  profile. The current pass was verified with the demo graph in Chromium and a
  forced `data-perf="low"`; a real no-GPU run still needs a baseline.
- [ ] Consider delta telemetry frames or a lower telemetry rate for large
  graphs; the backend still serializes all meters at 10 Hz while active.

## Audio engine optimization plan — 2026-12-10

Full plan, evidence and open-source comparison:
`docs/AUDIO-ENGINE-OPTIMIZATION-PLAN-2026-12-10.md`.

- [x] ASIO engine ring keeps two device buffers instead of one. Fixes the
  Focusrite 128-frame starvation/reset pattern; regression check added.
- [x] Diagnostics no longer runs a permanent 60 fps rAF loop or repaints at the
  full telemetry rate.
- [x] Canvas viewport and dotted background are composited layers, removing the
  middle-button pan rasterization spike.
- [x] Direct master output for the primary endpoint, with measured 2.5/5 ms
  direct candidates in the audio optimizer. Only the first device output uses
  the direct callback; secondary outputs, recorders, network and ASIO keep their
  existing paths. VB-Cable probe: 5 ms direct 18 ms vs pump 33 ms, 0 underruns.
  Real USB optimizer picked 2.5 ms direct at 35.3 ms; 60 s direct soaks with a
  five-processor chain and parallel recording stayed at 0 underruns.
- [x] Per-output pump buffer periods. Each output now has
  `PumpBufferPeriodsOverride`; direct/low profiles set it to at least 2 periods
  for every device output, while a non-direct output uses the global value. The
  pump target also uses the actual WASAPI read size (`OutputWaveBuffer`
  `RequestedReadFrames`) plus two engine blocks, and a pump output keeps at
  least one reported endpoint period in the engine ring. This fixes the
  1-period secondary starvation even with the elastic ring disabled. Dual probe
  (direct primary + 10 ms USB secondary, 60 s): 0 underruns/0 short reads; pump
  primary + secondary also 0; the real optimizer now finds every candidate
  clean and still selects 2.5 ms direct.
- [x] Bound the direct output's engine ring when another output keeps the graph
  renderer busy. The direct consumer trims to `max(elastic target, direct floor,
  block) + block` and allows two more blocks before dropping the oldest excess
  with a crossfade. The trim protects monitoring latency, but it is audible as
  crackle when a recorder drives the graph: a 60 s Focusrite exclusive
  heavy+recorder run produced 351 trim events / 200,064 dropped frames with
  underruns at zero. The immediate mitigation kept recorders on the pump path;
  clock-following recorders now replace that fallback.
- [x] Let a recorder follow the direct/ASIO callback clock instead of pacing its
  own render clock. `OutputNode.FollowGraphClock` drains the blocks the graph
  renders for the callback output, and `NeedsData` ignores follower recorders
  while a callback producer runs, so a recorder can no longer overfill the
  direct/ASIO ring and force trims. `ApplyDirectOutputPolicy` keeps direct
  monitoring with a recorder connected, marks file recorders as followers when
  a direct WASAPI or ASIO output is present, and re-applies the policy when a
  recorder is connected or disconnected mid-route. The self-test is now
  `recorder follows direct master`. Validation (5 ms block, five-processor
  chain): default USB exclusive direct + recorder 60.66 s in 60.66 s, 18.3 ms
  max / 11.9 ms average, 0 underruns/0 trims, clean 1 kHz WAV with no silent
  windows; Focusrite USB shared direct + recorder 10.65 s in 10.66 s, 41.3 ms
  max, 0 trims; Focusrite USB ASIO 128 frames + recorder 30.59 s in 30.60 s,
  28.6 ms max / 21.0 ms avg, 0 underruns/0 trims, clean WAV. Regression 20/20,
  `--web-test` PASS, Vitest 138/138, Debug/Release 0/0.
- [x] Recheck the Focusrite USB exclusive WASAPI clock against wall time. On
  this machine the exclusive endpoint produced ~5-9% fewer frames than wall
  time while shared mode and ASIO matched exactly; recordings stayed contiguous
  with 0 trims. Direct-only also produced ~10.19 s in ~10.64 s, so the endpoint
  itself is short, not the recorder. Use shared or ASIO for that workspace until
  the endpoint/rate setting is confirmed.
- [x] Add a clock-rate guard to `AudioConfigOptimizer` trials. `Trial` records
  the measurement seconds and `EngineSubmittedFrames` delta and exposes
  `ClockRatio`; `Clean` requires 97.5-102.5% of real time, and the fallback
  ranking prefers clock-stable trials. The optimizer result DTO carries the
  ratio and stability. Focusrite exclusive 2.5 ms/5 ms measured 93.1%/95.1% and
  were rejected; shared direct 2.5 ms measured 98.6% and was selected at
  33.8 ms. Default USB candidates measured 99.6-100.1% and 5 ms exclusive still
  won at 13.3 ms. Added the `optimizer clock rate` self-test.
- [x] Add an exclusive WASAPI direct candidate to the audio optimizer.
  `Candidate`/`Trial` now carry `Exclusive`; `Clean` requires the trial to have
  actually opened exclusive. The optimizer sets/restores `OutputNode.ExclusiveMode`
  per trial, writes `ExclusiveOutput` in the applied settings, and confirms an
  exclusive winner with a 5 s run before applying it (falling back to the next
  clean candidate if confirmation fails). Candidates: 2.5 ms and 5 ms exclusive
  direct. Default USB optimizer: 5 ms exclusive selected at 13.3 ms (2.5 ms
  exclusive also 13.3 ms, shared direct 32.8 ms, ASIO 13.9 ms); full regression
  20/20 and `--web-test` PASS. 10-minute soak: Focusrite exclusive + heavy +
  recorder 600.65 s, 0 underruns/0 short reads, clean 1 kHz WAV, but the direct
  monitor crackled from 351 direct-ring trims in 60 s; the app now uses the pump
  path when a recorder is connected. Ruse live-demo on default USB exclusive
  (no recorder) stayed at a steady level through a close/reopen.
- [x] Use capture QPC/device timestamps for gap handling, faster drift lock and
  a lower capture jitter target. `TimestampDriftTracker` locks in ~4 s from two
  2-second windows; duplicate packets are dropped; QPC-only mode covers process
  loopback's static device position; inconsistent timestamps fall back to the
  stopwatch estimator. Timestamped captures use a 1.35× floor and 1.5× auto
  target.
- [x] Crossfade source/native drift-resampler activation and deactivation
  (`ModeCrossfade`, pre-roll history seeding, 5/2 ppm hysteresis). Regression
  switches a steady tone from direct to resampling and back.
- [x] Transparent SRC profile for 96k -> 48k content. `FormatConverterQuality`
  adds `Balanced` (63 taps/1024 phases) and `Transparent` (127/2048); `Auto`
  uses the transparent kernel for high-rate downsampling (source >= 1.5x
  target) and keeps balanced for 44.1/48k and upsampling. The transparency
  probe now measures a steady-state window instead of the startup transient:
  96k->48k balanced alias -125.1 dBFS, transparent -131.6 dBFS; 2 s converts
  in ~28 ms and ~49 ms. 255 taps reached -158.3 dBFS at ~92 ms but was not
  chosen. The converter self-test now checks kernel selection.
- [x] Measured adaptive output headroom per route. `GraphEngine` measures each
  render block into a smoothed worst-case value (immediate attack, slow release,
  100 ms clamp, 1 s startup warmup) and adds it to the existing block/cushion
  and endpoint floor, capped at 40 ms. The elastic underrun ring remains the
  recovery path. `AudioGraph.GraphRenderMs` and the support report expose the
  measured value. `AdaptiveTargetFrames` carries the effective target so the
  direct trim and output-clock resampler still honor it when the elastic ring
  is disabled. Validation: five-effect chain 0.34 ms render / 5.4 ms target /
  18.3 ms max / 0 underruns; 96-effect stress chain 3.25 ms render / 8.4 ms
  target / 0 underruns over 60 s; the same stress with the elastic ring off
  held 8.1 ms adaptive / 0 trims / 0 underruns. Regression 20/20, `--web-test`
  PASS, Vitest 138/138, Debug/Release 0/0.
- [x] Focusrite USB ASIO 128/256-frame 10-minute playback soak. Looped file
  playback through the ASIO callback: 60/60 samples each, 0 underruns, 0 short
  reads, 0 endpoint starves, 0 direct trims, 0 skipped frames, 3 loop wraps.
  128 frames held ~25.2 ms measured latency; 256 frames held ~36.2 ms. No
  `starved`, driver reset or ASIO restart lines; only one informational
  capture-clock line per run.
- [x] Optional TPDF dither for 16-bit output. `TpdfDitherWaveProvider` adds
  triangular noise at ±1 LSB and is a bit-exact passthrough when off.
  `OutputNode` checks the actual stream/mix format after WASAPI init and only
  enables dither for 16-bit PCM; float and 24-bit streams are untouched. The
  setting is live, off by default, and sits in Advanced audio settings. DSP
  checks cover bounds, mean, bypass and format eligibility (77 checks).
- [x] Configurable graph rate / non-48k ASIO, phase 1. `AudioEngineConfig.SampleRate`
  is now a runtime 44.1/48/96 kHz value selected before session/preset
  construction; source conversion and rate-dependent built-in processors follow
  it. ASIO accepts a driver rate that matches the graph. Automatic follows the
  primary device; a compatible manual rate is honored and an incompatible one
  falls back with a status note. Changing the setting rebuilds the graph from
  an in-memory preset, recreating VST3 instances at the new rate and restoring
  their state; the isolated VST3 host receives the rate as a launch argument.
  A timeline with clips locks the graph to its project rate. A project whose
  rate no active output accepts still loads at the project rate; routing stays
  blocked with a clear output message until a matching output is available.
  Mixed-rate outputs fall back to a usable rate with a note and the same
  routing guard. Empty timeline metadata is rescaled when the graph rate
  changes. 48 kHz lock, 96 kHz timeline + 48 kHz recorder, 96 kHz timeline on
  a 48 kHz device, and live rate reload were verified. Per-output
  arbitrary-rate SRC, mixed-rate graphs and timeline rate conversion remain
  phase 2.
- [x] Multichannel sources, phase 0. Added WAVEFORMATEXTENSIBLE channel-mask
  parsing, layout-aware 5.1/7.1/height downmix, discrete-vs-surround defaults,
  per-source stereo-pair/mono/surround modes, optional LFE with a 120 Hz
  low-pass, WAV mask preservation, preset persistence and source-node
  controls. DSP checks cover 5.1, 5.1 side, 7.1, 7.1.4, discrete pairs, mono,
  LFE and the stereo bit-exact path (92 checks). A live 5.1 file test verified
  pair selection; a live Focusrite ASIO input test opened 4 input channels and
  switched between pair 1+2 and 3+4.
- [x] Process-loopback capture stability. App capture now keeps a 30 ms jitter
  floor (manual lower values are raised), and QPC-only gap classifications no
  longer trigger a fade. A 5 ms manual ffplay capture was raised to 30 ms and
  recorded without periodic clicks; ASIO output remained at 0 underruns.
- [x] Native multichannel passthrough for matching WASAPI layouts. Sources
  with 3–8 channels and a speaker mask can bypass the stereo graph into an
  exclusive/shared endpoint with the same layout. Multichannel native routes
  reject effects and stay bit-perfect; the 5.1 native path is covered by an
  exact-value test sink. No 5.1/7.1 hardware endpoint is available here, and
  ASIO native multichannel output remains deferred because the Focusrite has
  two outputs.
- [ ] Spatialization experiment: test process loopback vs endpoint loopback
  with Windows Sonic/Dolby on a known 5.1 game. Current research says process
  loopback captures the pre-spatialized bed, so do not change the stereo
  capture candidates until proven.
- [ ] Multichannel native recording and ASIO multichannel native passthrough.
- [x] Session durability. The graph autosaves every 15 seconds when its
  serialized state changes, saves immediately before hiding to the tray and before the tray menu Exit, and
  skips autosave when a node is temporarily unavailable so a good session is
  not replaced by a partial one. Closing the window to the tray is no longer
  treated as a shutdown for session persistence.
- [ ] Research parallel branch rendering for heavy VST graphs.
- [ ] Move graph compile/swap off the UI thread.

## Full application review — 2026-12-08

- [x] Completed a cross-cutting review of audio, effects, VST3, MIDI, UI/UX,
  performance, security and CI. Findings and phased plan:
  `docs/FULL-APP-REVIEW-2026-12-08.md`.
- [x] Phase 0 release blockers: compressor make-up sign, VST3 host lifecycle,
  ring-clear race/native prefill, C# PR CI, release tag check, chat/updater
  decisions. Details in the review report's Phase 0 status.
- [x] Decision (2026-12-08): keep LAN chat on the trusted-LAN model; defer
  Authenticode verification until signed release artifacts and a pinned
  publisher identity exist.
- [x] Phase 1 audio/DSP stability: deferred parameter application, non-finite
  fault containment, runtime latency recompiles, block-size fixes, direct/ASIO
  teardown, source-clock caching, MIDI output/queue and recording-anchor fixes.
  Remaining: live MIDI sub-block scheduling and dedicated elastic/ASIO
  regressions. Details in the review report's Phase 1 status.
- [x] Phase 2 UX/accessibility: contrast/target/name fixes, startup fallback,
  error-boundary details and host logging, lazy Settings chunk, selectable
  diagnostics, responsive mixer overlay, media-listbox/menu/canvas keyboard
  paths, and an RTL/user-event/axe component-test harness.
  Remaining: full Lighthouse/axe pass at 80/100/150% and broader component
  coverage. Details in the review report's Phase 2 status.
- [x] Lyrics MVP (2026-12-08): user-triggered LRCLIB lookup with tag/filename
  metadata, exact-duration matching, local cache, line-synced panel tied to the
  file player position, offset nudging, `.lrc` import and remove. Docs:
  `docs/LYRICS.md`.
- [x] Lyrics refinement (2026-12-08): movable panel with persisted placement,
  word-level highlighting from enhanced LRC and LRCLIB word-synced Lyricsfiles,
  and word-sync preference in search results.
- [x] Local-first lyrics (2026-12-08): sidecar `.lrc`/`.txt`/Lyricsfile,
  `Lyrics` subfolder, `Documents\Ruse\Lyrics` names, embedded tag lyrics and
  stem source-folder lookup run before LRCLIB. A sidecar can therefore be
  downloaded once and never fetched again.
- [x] Stem metadata (2026-12-08): every stem folder keeps a `metadata.json`
  with source tags, identifiers, duration, source path and model; WAV/FLAC
  stems also receive embedded title/artist/album/comment tags. Lyrics lookup
  uses this sidecar to find lyrics saved next to the original song.
- [ ] Lyrics refinement next: choose between multiple LRCLIB matches and
  optional Whisper alignment for plain lyrics.

## Maintenance refactor — 2026-12-07

- [x] Split `WebShellController.Graph.cs` (4,086 lines) into focused source,
  VST3, node-control, connection and routing partials.
- [x] Split `WebShellController.Persistence.cs` into preset, preset-apply,
  session, settings, transcription, translation and maintenance partials.
- [x] Split `WebShellController.Timeline.cs` into core, editing, transport,
  recording, bounce and arrangement partials.
- [x] Extract file-player, network, text-note and volume controls from
  `RuseNode.tsx` into `NodeSourceControls.tsx`, with shared formatters in
  `nodeFormat.ts`.
- [x] Make transcription/translation disposal non-blocking: cancel, then
  release the token from a worker continuation instead of waiting 1.5–3 s on
  the caller thread. A replacement reader waits up to the same grace period
  before draining the tap, so the dispatcher never blocks and the old reader
  still exits first in the normal case.
- [x] Upgrade Vite 6→8 (Rolldown), `@vitejs/plugin-react` 4→6,
  TypeScript 5.7→7, React Flow 12→13 and lucide-react 0.468→1.88.
- [x] Replace the TypeScript compiler API in `check-locales.mjs` with
  `oxc-parser`; TypeScript 7 no longer ships the old AST API.
- [x] Move chunking to `build.rolldownOptions` +
  `output.codeSplitting.groups`; `manualChunks` is deprecated.
- [x] Use React Flow changeset helpers in `GraphCanvas`
  (`getByType`, `add`, `remove`) instead of rebuilding change arrays.
- [x] Adopt `LucideProvider` defaults and remove 93 repeated `size={14}`
  icon props.
- [x] Run `tsc --checkers 4` in the build and add a Web UI PR workflow
  (typecheck, locales, build, Vitest).
- [x] Pilot `experimental.bundledDev` (opt-in with `RUSE_BUNDLED_DEV=1`):
  dev ready 215→181 ms, cold load 613→187 ms, edit + reload 381→165 ms,
  requests 100→8, blocking long tasks 383→169 ms. Keep opt-in until the
  feature leaves experimental.
- [x] Audio audit: stop feeding engine/native starvation into the output
  cushion (it drained the same buffer), let the elastic queue grow by up to
  three blocks, enable it in Auto, raise the endpoint ring to 80 ms, and
  separate endpoint starvation. Details:
  `docs/AUDIO-ENGINE-AUDIT-2026-12-07.md`.
- [ ] Audio follow-ups: per-output underrun breakdown, show the actual WASAPI
  mode/fallback per output, longer optimizer confirmation with a routed graph,
  and a separate native-passthrough prefill target.
- [ ] Split the remaining `App.tsx` shell and `TimelinePanel.tsx`. Both are
  now mostly orchestration over already-extracted components and hooks.
- [ ] `OutputNode.Stop` still joins its pump for up to 5 s on the caller
  thread. Keep this until a safe cross-thread teardown/ownership handoff is
  designed; failed stops already retry on the thread pool.

## MIDI transport control — 2026-12-06

- [x] Add global MIDI bindings for timeline play/pause, stop, record,
  rewind, forward, loop, metronome and routing start/stop.
- [x] Add an **MCU preset** for channel 1 notes 91–95 and 86 (rewind, forward,
  stop, play, record, loop).
- [x] Consume transport notes before MIDI recording and VST3 routing so MCU
  buttons do not play notes on an instrument.
- [x] Add right-click MIDI learn on the timeline Play/Pause, Stop, Record and
  Loop buttons without permanent toolbar badges.
- [x] Add an optional MIDI output and MCU transport LED feedback for Play,
  Stop, Record and Loop, including a state snapshot when the output opens.
- [x] Allow a separate transport/MCU input so a keyboard can stay on the main
  input port while the controller's DAW port handles transport buttons.
- [ ] Add general multi-device input for more than one keyboard or controller
  port at a time.
- [ ] Add motorized fader, LCD/scribble-strip and meter feedback.

## Audiogram photo import — 2026-12-05

- [x] Add a pure Web UI **Import audiogram photo** flow to the hearing
  profile node: upright image preview, two reference lines per axis, manual
  threshold marking, optional red/blue marker detection, editable point table,
  and handoff to the existing CSV/JSON review and half-gain profile.
- [x] Keep the flow local and dependency-free: HTML image preview, percentage
  overlays, canvas-based colour detection, and the existing audiogram model.
- [ ] Add zoom/rotate controls for phone photos and PDF/TIFF page import.
- [ ] Add optional Windows OCR/grid auto-calibration.
- [ ] Consider a permissively licensed ONNX symbol detector only after a
  consented training-data strategy exists.

## Voice cloning and audio formats — 2026-12-05

- [x] Add **Pocket TTS** (CC-BY-4.0 weights, CPU, English) through the existing
  sherpa-onnx host. The node exposes the built-in Bria/Loona references and a
  **Reference voice** picker for a custom PCM WAV.
- [x] Voice imports require explicit consent, are copied to
  `Documents\Ruse\Voices`, and round-trip through presets, undo/redo and the
  graph DTO.
- [x] Add **KittenTTS Nano 0.8** (Apache-2.0, English, eight voices) as an
  ultra-light fallback. The download also fetches the pinned English lexicon
  its sherpa-onnx tokenizer needs.
- [x] Add M4A/AAC and WMA export through Media Foundation; `--record-test`
  verifies every recorder format.
- [x] Add Ogg Vorbis import through NAudio.Vorbis/NVorbis in the shared
  `AudioFileDecoder`; Opus remains unsupported and now fails with a clear
  message instead of an obscure decoder error.
- [ ] Evaluate ZipVoice once its checkpoint licence is clarified.
- [ ] Add MOSS-TTS-Nano or Qwen3-TTS VoiceDesign as an optional heavier host.
- [ ] Remove KokoroSharp/PiperSharp after Pocket/Kokoro/VITS latency parity;
  move Piper voices to sherpa-onnx VITS.
- [ ] Strip the demucs host to WAV/raw PCM and remove the unused libnyquist
  codecs.

## VST3 instrument classification — 2026-12-04

- [x] Add a **Use as instrument** override for VST3 plugins that report an audio
  input. OB-Xd 2.20 ("OB-Xd Legacy") has 2-in/2-out, so `OwnAudioVst` classifies
  it as an effect even though it is a synth. The override enables MIDI input,
  Record MIDI/take and timeline generator use, and round-trips through presets.
- [ ] Consider automatic synth detection (behavioral MIDI/audio probe) or a class
  metadata fallback; keep the explicit override as the escape hatch.

## Neural stem separation — 2026-12-04

- [x] File-player **Stems** panel with an on-demand, SHA-256-pinned HTDemucs
  4-source model download, a lazy native demucs.cpp host and offline separation.
- [x] Import vocals/drums/bass/other as file players in a frame; cancel
  kills the process and removes temporary files.
- [x] Cap workers by duration so the upstream driver cannot overrun its 1.5 s
  overlap on short files.
- [x] Add a stem-model manager with 4-source and 6-source models, delete,
  re-download, karaoke, 44.1/48 kHz export, WAV/FLAC and a persistent output
  folder.
- [x] Auto-connect stems to the original destinations, mute the original and
  keep the whole operation in one undo step.
- [ ] Consider GPU/ONNX inference or a fixed upstream driver; CPU separation is
  several minutes for a full track.
- [ ] Component-test the stem panel. Backend self-tests cover worker capping,
  output naming, model definitions, safe folder names, auto-connect settings,
  frame containment and undo/redo.

## MIDI editor usability — 2026-12-03

- [x] Add horizontal time zoom, vertical pitch zoom, Fit and Ctrl/Alt wheel
  zoom.
- [x] Add an in-editor transport, live playhead and follow mode. Play
  auto-saves the current notes before starting so edits are auditioned.
- [x] Add bar/beat ruler labels, time-signature-aware bar lines, triplet/dotted
  snap values, quantize strength and selected-only quantization.
- [x] Extend the editor to the full MIDI note range instead of hiding notes
  outside A0–C8.
- [x] Add a velocity lane, marquee selection, draw/select tools, drag-create,
  copy/cut/paste, transpose and arbitrary CC lanes.
- [x] Virtualize notes and controller points by visible time/pitch, memoize note
  rows, use a selection `Set`, track dirty state with a flag, shallow-copy undo
  snapshots and coalesce drag updates to animation frames.
- [ ] Add multi-clip/ghost-note editing and a note-properties panel for exact
  channel/length values.
- [ ] Add scale highlighting, chord tools, humanize, split/join/legato and
  mid-note mute.
- [ ] Add automated component tests for pointer interactions; the math helpers
  and dense-grid policy now have unit coverage.

## Application capture recovery — 2026-12-03

- [x] Subscribe to `AudioSessionManager.OnSessionCreated` on every active
  render endpoint from one long-lived watcher thread. New audio sessions
  retarget matching app sources immediately instead of waiting for the 750 ms /
  4 s catalog scan.
- [x] Watch `Process.Exited` for each application source. After a PID exits,
  poll process names at 200 ms for 30 s only; stop on replacement, retarget, or
  timeout so a closed app does not cause an indefinite background scan.
- [x] Reattach existing app sources regardless of `FollowPlayingApps`; that
  setting now only controls auto-adding new apps.
- [x] Resolve a missing saved `ProcessName` from a live PID when the session is
  restored.
- [x] Regression checks for keeping a live PID, finding a replacement, ignoring
  a missing process, and reading the current process identity.
- [ ] Decide whether to keep a saved application source whose process is not
  running when the session loads. Today it is skipped, so only auto-add can
  recreate it later instead of reconnecting the existing route. Keeping it
  faulted would need an explicit idle visual state.
- [ ] Add a short capture pre-roll ring so an app that starts playing before its
  session event is processed cannot lose the first few milliseconds. A replay
  of pre-roll in a live monitor path needs a latency decision first.
- [ ] Consider an elevated-only `Win32_ProcessStartTrace` path for instant
  process-start notification; the API requires administrator rights, so it
  cannot be the default for a normal-user app.

## Timeline + MIDI audit — 2026-12-02

- [x] MIDI clock tempo updates no longer create an undo snapshot every
  250 ms; clock-derived tempo changes bypass history while manual tempo edits
  still record one.
- [x] MIDI device reconnects compare the selected device name
  case-insensitively, matching the availability check.
- [x] Restored MIDI bindings clamp channel and event number; NRPN keeps its
  14-bit address range.
- [x] MIDI clock tempo still follows the clock at 4 Hz, but the full project
  snapshot and post now happen at most once a second instead of four times.
- [x] Timeline MIDI scheduling stops when the track gate closes, so notes are
  not restarted during the fade after a fader reaches zero.
- [x] NRPN data entry is tracked per channel, expires after one second, and no
  longer swallows plain CC 6/38 for the rest of the session.
- [x] MIDI clock and transport callbacks isolate per-plugin failures, matching
  the existing tempo/transport sync path.
- [x] The MIDI editor keeps nudged lane points on the last valid sample
  (`length - 1`) instead of letting the engine drop them at the clip end.
- [ ] Decide whether adding a timeline track or changing the loop region should
  be undoable. Both currently clear redo but do not push an undo step.
- [ ] Coalesce track-fader undo snapshots during a long drag; the UI sends at
  50 ms, which can still create many history entries.
- [ ] Raise or batch the 512-event MIDI scheduler scratch for pathological
  dense clips.
- [ ] Bake MIDI walks every note and controller for every block; index the
  sorted event list instead for long, dense clips.
- [x] Stream timeline audio from disk instead of decoding every clip into RAM
  on load. Files over 30 seconds now use a reused PCM cache plus background
  block prefetch; short clips stay in RAM.
- [ ] Decide whether to raise the 10-minute per-clip cap. Recordings, imports
  and consolidations longer than that are rejected today.
- [ ] Stream pitched/granular clips directly; they currently rehydrate to the
  in-memory path when pitch is applied.
- [ ] Add an explicit size limit or clear-cache action for
  `%TEMP%\Ruse\audio-cache` if very long sessions fill the temp drive.
- [ ] Decide whether to expose a WASAPI stream category (`Media`, `Movie`,
  `Communications`, etc.); raw output is now available as an advanced option.
  The API options and Windows 10 caveats are recorded in
  `docs/WASAPI-WINDOWS10-2026-12-02.md`.
- [x] Virtualize the MIDI editor note grid; a long, dense clip renders one DOM
  element per note. The editor now culls by visible time and pitch, renders
  memoized note rows, uses a selection Set, coalesces drags to animation frames
  and stores shallow undo snapshots.
- [ ] Consider disk-backed undo snapshots. Metadata could be spilled to
  `%TEMP%\Ruse` and audio rehydrated from `SourcePath`, but undo latency and
  cleanup must be designed first; RAM-aware step trimming is the current
  safeguard.

## Audio engine review — 2026-12-02

- [x] Cache `MixerGroupBus` gain/mute/solo per compiled source, contribution
  and output, refreshing only on a group version change instead of hashing a
  string key every block.
- [x] Share `FormatConverter` coefficient tables by cutoff/tap count.
- [x] Write resampler output into a `Span`/`SetCount` slice instead of
  per-sample `List.Add`.
- [x] Merge `OutputState.Render` finite/clip/RMS passes and compute dB from
  the mean square once; skip zero-gain contributions with no delay.
- [x] Skip timeline track clearing/walking while stopped and already silent;
  publish a zero block without rescanning it.
- [ ] Extend `AudioConfigOptimizer` with an optional capture + routed-graph
  phase; it currently tests only a tone on the default output.
- [ ] Evaluate 96→48 kHz resampler alias (−67.8 dBFS in the transparency
  probe) with a higher tap count or cutoff tune-up, after listening tests.

## Audio cache review — 2026-12-02

- [ ] Replace `OutputContribution`/`NodeInput` heap objects with struct arrays
  or parallel arrays to remove pointer chasing from the mix/process loops.
- [ ] Move live gain/mute/solo/group controls into a small hot snapshot and
  consider cache-line padding if a profile shows false sharing.
- [ ] Size `FormatConverter` history to the expected capture block instead of
  always starting at 16,384 frames.
- [ ] Measure L1/L2/L3 misses with PerfView/ETW or VTune before and after each
  layout change.

## UI memoization follow-ups — 2026-12-02

- [x] Memoize node-only controls (`VolumeControl`, network input/output,
  text note, DeepFilterNet, TTS, VST3, translator, synth and noise profile)
  and `NetworkChat` so telemetry ticks do not re-render them.
- [x] `RouteHintOverlay` no longer scans nodes on every drag frame; detection
  now depends on a stable source signature from the server graph while the
  bubble still follows live positions.
- [ ] `Toolbar`/`StatusBar` and the settings dialog tabs still receive inline
  callbacks; memoizing them would help status/telemetry-driven App renders.

## Canvas interactions — 2026-12-02

- [x] Memoize `RuseNode`, `RuseEdge`, `FrameLayer` and `TimelinePanel` so
  dragging a node does not re-render canvas contents or the whole timeline.
- [x] Drop node shadows and edge filters while the pointer is down, keep the
  existing glow suppression, and promote the dragged node to its own layer.
- [x] Derive the graph node count and output list from the server graph instead
  of the per-frame drag state.
- [x] Isolate the `ReactFlow` subtree from the App shell: node state now lives
  in `graphStore`, so dragging only re-renders `GraphCanvas`.
- [x] Add settings for `Canvas shadows` and `Cable glow`, alongside the
  existing cable physics, cable animation and connector animation toggles.
- [ ] Profile cable physics on a large graph; cap or auto-disable it past a
  cable budget if needed.
- [x] Coalesce position changes to animation frames; drag updates the node
  store at most once per frame.
- [x] Evaluated `getCoalescedEvents` for the cable preview. The dispatched
  pointer event already carries the newest coalesced position and the line
  redraws once per frame, so sampling the coalesced list adds work without a
  visual gain.

## Network chat — 2026-12-02

- [x] Text chat takes the host address and a host-created passcode. A blank
  host passcode generates an eight-character code; the guest must know it.
- [x] The passcode is never sent in clear: a per-connection nonce is proved
  with PBKDF2-HMAC-SHA256 and constant-time comparison, in both directions.
  Passcodes are not written to the session or preset.
- [x] Each link uses direction-specific AES-256-GCM keys derived from the
  verified proofs and nonce; plaintext or tampered frames close the link.
- [x] Decision (2026-12-08): keep the LAN protocol unchanged. The passcode is
  not sent, but the proofs travel over the wire, so a passive LAN observer can
  derive the keys. Treat chat as trusted-LAN only; the UI no longer claims
  confidentiality.
- [ ] Replace the proof-derived key exchange with a PAKE or ephemeral X25519
  handshake if chat is ever exposed beyond a trusted LAN.
- [x] A completed connection writes the real peer address back to the link and
  the session/preset, so the last used IP is restored on launch.
- [ ] Add per-address backoff after repeated failed passcodes if chat is ever
  exposed beyond a trusted LAN.
- [ ] Keep the chat accept loop responsive when a peer stalls during the 5 s
  handshake, so one connection cannot hold up the next.
- [ ] Add WAN mode: NAT traversal/relay for chat and voice, instead of relying
  on manual port forwarding and a public IP.
- [ ] Encrypt the voice UDP path with its own per-link key; it is still
  plaintext and must stay behind a VPN/tunnel on the internet.

## Click/pop audit — 2026-12-01

- [x] Live capture jitter buffer: 20 ms prefill, hold near target, 5 ms
  crossfaded trim, and crossfades on WASAPI `DataDiscontinuity`.
- [x] Native passthrough reads the faded subscription; starvation tails fade
  out/in and backlog trims crossfade instead of hard steps.
- [x] Engine-ring, endpoint-ring and drift-resampler underruns fade both ways;
  route starts fade in; exclusive outputs keep at least two endpoint periods.
- [x] Drift gating: two stable 10 s windows, re-seed on an outlier window, no
  stale global output ppm, NaN until ready.
- [x] Tape saturation normalizes `ReadWow`; Pitch shift recreates its vocoder
  when Quality/Oversampling changes; DSP regressions for both.
- [x] Sustained low-latency GC while routing.
- [x] Regressions: capture jitter buffer, output wave fade shape, tape wow
  range, pitch quality switch.
- [x] Network address selection prefers a physical, default-route adapter
  (Hyper-V/WSL/VPN adapters are listed but not selected when a physical LAN
  exists); the support report lists every candidate with its adapter name.
- [x] Exposed the capture buffer (Auto/manual), exclusive safety margin and
  dropout crossfade in Settings > Audio; added capture buffer and estimated
  internal latency to the latency overview.
- [x] Corrected direct-mode wording and behavior: the engine render queue is
  still used (and remains configurable); only the separate output pump buffer
  is bypassed.
- [x] Settings regression: the three new values survive the AppSettings JSON
  and the bridge SettingsDto round-trip.
- [x] Latency audit: internal budget is capture (Auto = two packets; 20 ms for
  a 10 ms USB mic, 10 ms for a low-latency endpoint), engine queue (2 blocks),
  output buffer (device periods + exclusive margin) and endpoint period.
  Effects add their own latency on top.
- [x] Fade the first block of every rebuilt graph from the last sample the
  previous graph submitted, so connecting or disconnecting a route no longer
  steps the waveform.
- [ ] Crossfade compiled snapshots when an effect's latency changes (pitch
  shift 43/85 ms, harmonizer, RNNoise/DeepFilterNet, compressor lookahead).
- [ ] Smooth third-party room-reverb Size and harmonizer mode transitions.
- [ ] Fade the output out on route stop as well as in on start.

## Audio engine audit — 2026-11-30

- [x] Tape saturation DC offset: the biased tanh left ~0.064 mean on a 0.5
  sine; added a 5 Hz DC blocker and a DSP regression (now ~4e-6).
- [x] Granular delay now spawns grains sample-accurately instead of once per
  block, raises the grain pool from 4 to 12, and uses a true dry/wet crossfade
  instead of adding dry at full level.
- [x] Dynamic EQ detector now smooths power (RMS) instead of full-wave
  rectified amplitude, reducing low-band envelope ripple.
- [x] Direct output gain is ramped per block; `AudioFaultLog` is warmed off the
  audio thread; MIDI panic is allocation-free on the render thread; output
  drift resampling is Catmull-Rom instead of linear.
- [x] Harmonizer dry/voice/level and Tape tone changes are smoothed.
- [x] `RefreshModifiers` recompiles once instead of once per output.
- [x] Offline bounce clones now switch AutoTune/Harmonizer (including nested
  chain processors) to synchronous pitch analysis. Added a DSP regression.
- [x] MIDI panic uses the existing concurrent maps without `.Values`
  snapshots and is allocation-free on the render thread.
- [x] Source starvation and engine/direct short reads fade instead of cutting.
  Output solo now ramps through this path.
- [x] `VariableDelayLine` crossfades delay changes; mixer pan/width and
  upstream gain changes are ramped.
- [x] Compressor lookahead changes now crossfade between the old and new delay
  taps, so the reported latency and the internal delay stay aligned.
- [x] Exciter and Tape run their dry path through a matching oversampler, so
  partial mixes no longer carry the IIR oversampler phase residual.
- [x] Output solo now ramps instead of cutting instantly.
- [ ] Split the large audio files (`OutputNode`, `GraphEngine`, `SourceNode`,
  `AudioGraph`) and add real-device soak/listening tests.

## Effects pass follow-up — 2026-11-29

- [x] Fixed Moog ladder: real 2x oversampling, 96 kHz filter coefficients.
- [x] Fixed compressor stereo detector: per-channel HPF + linked max detector;
  added an out-of-phase regression.
- [x] Flushed plate reverb tank/diffuser/predelay recursive state on block
  boundaries.
- [x] Added 2x oversampling to the exciter tanh stage.
- [x] Haas widener now uses fractional delay interpolation.
- [x] Sidechain ducker releases its remembered key level when the key link
  disappears.
- [x] Added and registered **Harmonizer**, **Dynamic EQ**, **Spring reverb**,
  **Leslie / rotary**, **Tape saturation** and **Granular delay**. Catalog 74.
- [x] Harmonizer delays its dry path by the phase-vocoder latency; without it
  the default dry + voice mix arrived as a 21 ms slapback. Added a dry-path
  alignment regression to the DSP suite.
- [x] Moog, Exciter and Tape report the oversampler's 2-sample latency, and
  Exciter/Tape delay their dry path by the same amount so partial mixes do not
  comb. The naudio oversampler is IIR, so a sub-sample phase difference remains
  below Nyquist; a matching allpass would be needed for exact alignment.
- [x] Dynamic EQ smooths frequency, Q, threshold, ratio, attack, release and
  range over about 20 ms, so edits no longer step between blocks.
- [x] Dynamic EQ now uses per-sample envelope detection with per-band Cut/Boost
  direction and an optional Sidechain detector mode; added boost/sidechain
  regressions. Detection is still band-based when Sidechain is not selected.
- [x] Harmonizer gained Low latency and Formant (Signalsmith Stretch) quality
  modes, a Formant control, and an Input/Sidechain key source. All voices use
  the same dry-latency alignment; external key math has a regression.
- [x] Spring reverb gained Tank size and Drip (dispersion) controls; a physical
  waveguide A/B remains a listening task.
- [x] Granular delay gained Feedback, Reverse grains, and tempo-synced division
  (delay follows the project tempo via `ITempoAwareProcessor`).
- [ ] Granular sync is rate/division based, not phase-locked to the transport
  position; a transport-position channel would be needed for bar-aligned grains.
- [x] Leslie now has separate horn/drum rotors with independent rates,
  crossover and acceleration.
- [x] Tape saturation gained Wow/flutter, Head bump and Compression controls.
- [x] ClipGuard stays in the catalog: it remains the true-peak look-ahead
  safety stage, while Limiter is the brickwall user effect.
- [x] Added an oversampled-saturation alias regression (Tape vs naive tanh).
  Real-device listening checks remain manual.
- [x] Localized the new effect names and parameter labels/options across the 8
  Web UI locales; parameter labels and choices now pass through `t()`.
- [x] Bumped to 0.9.27, added `docs/RELEASE-0.9.27.md`, and raised the README
  built-in effect count from 68 to 74.

## 2026-11-29 audit follow-up

- [x] Graph compile/mutate race reviewed: every structural `AudioGraph` mutator
  is UI-dispatcher affine in production, and `GraphEngine.Invalidate` now
  compiles under the engine lock. The 2026-11-29 effects pass additionally
  wraps structural mutators in `WithEngineLock` for the non-affine test paths
  and builds parallel wrappers per snapshot.
- [x] P3 quality: hidden spectrum now stops its animation frame loop; sidebar
  library rows use group semantics instead of nested buttons; telemetry keeps
  stable snapshot/meter identities when values are unchanged; control rate
  limiting now has separate pre-auth and token-scoped buckets.
- [x] Add a general PR CI workflow: `.github/workflows/pr.yml` runs web
  typecheck/build/tests and Windows .NET analyzer build plus NuGet dependency
  audit on pull requests and pushes to `main` (the release workflow still
  handles tags/manual dispatch).

## Effects quality pass - 2026-11-25

- [x] Added **Plate reverb**: diffused, modulated eight-line FDN with predelay,
  size, decay, damping, diffusion, modulation, width and mix.
- [x] Replaced the NAudio compressor with a stereo-linked feed-forward design:
  soft knee, peak/RMS detector, sidechain high-pass, optional lookahead and
  the existing preset parameter names.
- [x] Dropped Zita-Rev1 from consideration: it is GPL-2.0 and conflicts with
  the donationware constraint. The clean-room plate keeps the reverb work
  permissive.
- [x] Added **RNNoise** as a built-in effect (BSD-3 native model, MIT wrapper),
  with 10 ms frame latency and a dry/wet mix.
- [x] Added **Pitch shift (Stretch)** using the MIT Signalsmith Stretch native
  wrapper, with pitch, formant and mix controls.
- [x] Timeline clip stretch now uses Signalsmith Stretch directly, with the
  phase-vocoder resample path as a fallback.
- [x] Added an optional **DeepFilterNet3** pack: pinned runtime/model download,
  native 48 kHz speech cleanup, 40 ms latency, install/remove UI and a node
  warning when the model is absent. Catalog is 68.
- [x] Fixed compressor clicks: smoothed fractional lookahead delay and
  per-sample smoothing for threshold, ratio, knee, makeup, mix, sidechain HPF
  and peak/RMS detector changes; added a lookahead-change regression.
- [x] Reviewed remaining NAudio dynamics/modulation: keep Limiter, Gate,
  De-esser, AGC, Transient shaper, Chorus, Flanger, Phaser and Tremolo.
  `CompressorEffect` is unused. Future work: expose multiband crossovers and
  per-band bypass.
- [x] Signed-ID watermark research: do not embed a watermark in live audio.
  Recommend an export-only signed provenance manifest (WAV `bext`/sidecar or
  C2PA), not LSB/phase/echo/spread-spectrum payloads.
- [ ] Implement an export-only signed provenance manifest (WAV metadata and
  sidecar JSON/signature; optional C2PA).

## Doppler + spectrogram phase 1 - 2026-11-25

- [x] Added **Doppler**: physical pass-by with a Catmull-Rom fractional delay,
  distance gain, equal-power pan, loop fades, speed/closest/doppler/level/mix/
  width/direction controls and a pitch-direction regression test.
- [x] Spectrogram quality modes **Standard/High/Ultra** (4096/8192/16384-point
  windows, 1536/1600/2048 hop), MIT **FftFlat** real FFT, Blackman-Harris for
  High/Ultra, and a floor down to -140 dB.
- [x] Spectrogram phase 2: High 512 bands and Ultra 1024 bands, base64 byte
  deltas, and a WebGL2 data renderer with a Canvas2D fallback and linear
  vertical filtering.
- [x] Targeted empty-catch cleanup: routing-stop failures and invalid VST3
  state log warnings; lifecycle cleanup stays silent.
- [x] Remaining-findings pass: codec/base64 and ring-slot unit tests, React
  vendor chunk split below the 500 KB warning, duplicate inline codec removed.
- [x] Spectrogram phase 3a: configurable column history (128/256/512/1024),
  including native/tap-worker and telemetry capacity updates.
- [x] Spectrogram phase 3b partial: taller 512/1024-band view (340/440 px)
  and two-copy ring snapshots instead of per-column copies.
- [ ] Spectrogram phase 3c: reassigned or constant-Q analysis, a higher-rate
  (20-30 Hz) visible-only channel, and eager full-snapshot sync. Offscreen
  spectrogram drawing now pauses; the protocol and DSP changes remain.
- [x] Doppler phase 2a: elevation (vertical pass-by distance) and air absorption
  with a distance-dependent one-pole low-pass; default pass-by behavior and
  controls are unchanged.
- [x] Doppler phase 2b: free 3D mode with Position X/Y/Z and Velocity X/Y/Z,
  distance/pan/delay from the listener at the origin, and block-rate air
  absorption. The default pass-by mode is unchanged.

## Dubbing latency + speech runtime - 2026-11-25

- [x] `Speech latency` setting with `Balanced` and `Dubbing (faster)` modes.
  Dubbing shortens VAD pre-roll/hangover/max segment and tightens the ASR, MT
  and TTS thread budget.
- [x] Persistent isolated TTS host (`--serve`): the Supertonic model stays loaded
  across clauses and speak commands instead of reloading per request. Selecting
  the model warms the host in the background; a warm first clause measured
  477 ms after an 867 ms model load.
- [x] Qwen translation receives the previous source/translation as context;
  translation memory still handles exact repeats.
- [x] `ruse.log` now records speech ASR, MT and TTS latency, including first
  clause time.
- [x] Hidden telemetry polls at 250 ms in dubbing mode so background TTS does not
  wait a full second.
- Validation: 0-warning build, regression 19/19, Web UI 70/70; persistent host
  smoke-tested with warmup and two sequential Supertonic requests; app
  `--tts-test` PASS.
- [x] Default TTS moved to Kokoro (MIT wrapper / Apache-2.0 model). Supertonic
  (OpenRAIL) and Piper (GPL/voice licenses) remain opt-in.
- [ ] Streaming ASR/commit controller: start with Vosk `SetWords(true)` plus a
  `StreamingTranscriptCommitter` (longest-common-prefix stabilization), keeping
  Whisper as the final authority.
- [ ] Word-level dubbing scheduler: needs word timestamps first; add word cues
  and then a clause-level scheduler before per-word time fitting.

## Quick wins applied — 2026-11-24

- [x] UI hot paths: idle playhead posts stop when paused; node volume and
  parameter sliders coalesce at 20 Hz with a final flush; language dictionaries
  load per-language instead of one eager 575 KB chunk; `<html lang>` follows the
  interface language; WebView2 drops to the low-memory target when hidden.
- [x] Whisper output filter: no-speech/low-confidence and repeated 4-gram
  hallucinations are dropped, with a regression check.
- [x] MIDI edges: note-offs at an exact clip end now schedule, generator tracks
  panic when muted/soloed/gained out, timeline MIDI honors the node channel
  filter, and every VST3 processor in a node receives MIDI (live, timeline and
  preview).
- [x] Timeline audio: 1 ms declick at clip edges, 2 ms gain smoothing for
  generator/instrument tracks, and offline bounce/freeze now applies effect
  automation and writes the exact requested length.
- Validation: 0-warning build, regression 19/19, Web UI 70/70.

## Phase 0/1 continuation — 2026-11-24

- [x] Audio-thread publication: live gain/pan/delay/mute fields are volatile,
  mixer-group state publishes one immutable snapshot, and VST3 MIDI uses
  separate render and UI single-producer rings (merged by sample offset).
- [x] VST3 timeline transport: play/pause/stop/seek/tempo now update tempo and
  transport state on all VST3 processors in transport-following nodes. PPQ,
  bar/beat and time signature remain blocked by the OwnAudioVst API.
- [x] MIDI learn accepts pitch bend (14-bit normalized) and persists it as
  `bend`; a regression check covers bind/apply.
- [x] TTS: mono TTS output now uses the 63-tap polyphase converter with a
  drained flush; streaming Kokoro/Piper downloads run model preflight; batch
  playback keeps a bounded two-clause synthesis runway to avoid silent gaps.
- [x] Count-in: recording disk preflight now happens before the count, leaving
  only recorder setup between the last click and the start.
- [x] Speech reliability: `SpeechTap` waits for its consumer lock instead of
  dropping a whole block, and continuous speech longer than 15 s now splits at
  the quietest 32 ms frame in the last 2 s instead of a fixed sample. Dropped
  tap samples now advance VAD timestamps so captions stay aligned.
- [x] Count-in startup: routing, outputs and generator sources are prepared
  before the count, so the last click is followed by recorder setup only.
- [x] UI: the generic parameter list is memoized separately from node telemetry,
  so 10 Hz meters no longer re-render every parameter control.
- [x] MIDI learn: NRPN (CC 99/98/6/38) is bound as a 14-bit address/value and
  persists as `nrpn`.
- Deferred/architectural: word timestamps/captions, React Compiler, visualizer
  DPR, relative-encoder and takeover learn, app-side output SRC/ASIO, AEC,
  persistent Piper, and grid-phased count-in (the metronome is free-running).

## TTS improvements — 2026-11-24

- [x] Fast-start, sentence-aware chunk planning (`SpeechText.TtsClauses`): long
  sentences start with a short natural chunk (<=40 chars) and later chunks stay
  up to 140 chars; short sentences remain whole for prosody.
- [x] Streaming Kokoro/Piper and batch TTS use the planner, reducing host calls
  and time-to-first-audio.
- [x] Kokoro/Piper prewarm when a TTS node is added or its model is selected.
- [x] Normalized CJK punctuation handling in `SpeechText` with escaped code
  points instead of mojibake-prone literals.
- [x] TTS language support: per-node Auto/English/Português/Español/Français/
  Deutsch/Italiano/日本語/한국어/简体中文 selection, heuristic auto-detection,
  persisted in presets/history, and a guard when the chosen model cannot speak
  the language.
- [x] Supertonic receives `GenerationConfig.extra["lang"]` (previously always
  defaulted to English), which fixes Portuguese and the other 30 languages.
- [x] Kokoro streaming exposes Portuguese voices (`pf_dora`, `pm_alex`,
  `pm_santa`) plus Spanish/French/Italian/Japanese/Chinese/Hindi defaults and
  auto-selects a matching voice when the language changes.
- [x] Voice/language polish: changing language or model immediately syncs and
  clamps the voice, unsupported languages reset to Auto, and the UI only lists
  languages the selected model supports.
- Validation: 0-warning build, regression 19/19, Web UI 70/70.

## Startup lazy loading — 2026-11-24

- [x] Effect metadata is no longer built by instantiating all ~63 processors at
  startup. It is built in the background on the first chain-editor open, cached,
  and created probe instances are disposed.
- [x] Vulkan probing and GPU native configuration run only when GPU use is
  enabled; CPU-only sessions skip Vulkan. LLama native config is initialized on
  the first translation model load.
- [x] VST3 scanning no longer runs at startup. The VST3 section starts collapsed
  and scans when expanded; the explicit rescan/refresh buttons still force it.
- [x] MIDI hot-plug monitoring starts only while MIDI input is enabled.
- [x] Application, sample and media scans warm on first sidebar hover/focus;
  periodic app scans wait until then unless Follow playing apps is enabled.
- [x] Routing warms the application catalog when application sources exist, and
  searching the library requests a VST3 scan.
- [x] Timeline context menus measure their rendered size, clamp inside the
  viewport, and scroll only when taller than the window.
- [x] Coverage: context-menu clamping, deferred effect probes, on-demand effect
  parameter build, deferred VST3 scan, and the default-collapsed VST3 section.
- [x] Instrument gating: a VST3 instrument stays live while the timeline is
  stopped even if it owns MIDI tracks; removing the last generator track now
  restores its gate instead of leaving it muted.
- Validation: 0-warning build, regression 19/19, Web UI 70/70.


## Phase 2 progress — 2026-11-24

- [x] Streaming translation: Qwen tokens are published to the existing
  translated-partial slot at ~12 Hz (80 ms), anti-prompt markers are trimmed,
  and the final text still goes through `CleanTranslation`.
- [x] Offline render parity: timeline bounce/freeze now clones VST3 effects and
  instruments into isolated hosts running synchronous offline mode, schedules
  MIDI clips to those instruments, applies instrument gates and automation, and
  trims the master chain latency. MIDI clips no longer require a separate bake.
- [x] Loop-aware MIDI recording: event positions now come from the timeline
  playhead instead of wall clock, and recording auto-finalizes at the loop end
  (one pass) from the MIDI thread via the dispatcher.
- Remaining Phase 2 work is architectural: timeline disk streaming, sub-block
  live MIDI timing, streaming Whisper partials, overdub across multiple loop
  passes, better time-stretch, Windows MIDI Services, and app-side output
  SRC/ASIO.

## Processing Sound review (2026-11-18)

- [x] Reviewed all six Processing Sound effects and JSyn sources. No
  efficiency port needed; Ruse's delay/Freeverb already exceed them.
- [x] Added the two missing filters: **Band-pass** (`bandpass`) and
  **All-pass** (`allpass`), both on the shared biquad path. Catalog is 63.
  DSP and effects tests cover both.
- [x] Added **Settings > Appearance > Motion** with Follow Windows / Reduce
  motion / Full motion, overriding the Windows preference in either direction.
- [x] Checked Processing Sound `BeatDetector` and `PitchDetector`. BeatDetector
  is a boolean energy-spike detector with no BPM output and no Ruse consumer;
  Ruse's NoteDetector is already stronger than Processing's PitchDetector, so
  neither was ported.

## Audit handoff — 0.9.14 (2026-11-17)

Full findings: `docs/AUDIT-2026-11-17.md`. Fix one at a time, P0 first.

### Manual pass — 2026-11-17

All other P0 checks passed. Two findings fixed:

- [x] Hearing profile amplified residual hiss when the source was silent.
  Root cause: per-app loopback requested 16-bit PCM, and Windows' dither floor
  (~-90 dBFS) was boosted by the hearing EQ/gain. Capture now tries 32-bit PCM
  first (silent test = exact zero) with 16-bit fallback. Added an optional
  noise gate (default off; `-60 dBFS`, 5 ms attack, 250 ms release).
- [x] Preset save/load directory drifted to the last browsed folder. User
  content now lives under `Documents\Ruse` (`Presets`, `Recordings`, `Samples`,
  `Exports`); preset dialogs always start in `Presets`, and Settings > Info
  shows/opens the user folder.

### P0 fix order

Status: all 13 steps implemented (2026-11-17). Gates passed; manual UI-scale
and real-device review still pending. Audit item numbers in brackets.

1. [x] [1] Validate preset/timeline paths before any open (shared trusted-path
   helper; guard `SourceNode` construction and `TimelineService.LoadClip`).
2. [x] [2] Validate a preset before `ClearGraph`/`ClearHistory`; sanitize
   null/indices/kinds and apply only after success.
3. [x] [3] Atomic settings/session/chains/templates writes (`.tmp` + replace +
   `.bak`, surfaced errors).
   - **Gate:** 0-warning build, `--preset-test`, `--selftest`, UI tests,
     full regression. Passed.
4. [x] [4] `OutputNode.Start`: all fallible setup inside try; `_running` only
   after success.
5. [x] [6] `Route` subscription lifetime: no lazy recreation after dispose.
6. [x] [5] Output/native pump fault containment: log, silence the block, keep
   the process alive.
   - **Gate:** fanout/record/chain/align tests, live graph test, targeted
     self-tests. Passed.
7. [x] [9] TTS provider cancellation/disposal (Kokoro jobs, Piper process and
   caches).
8. [x] [8] Bound `TtsStreamCapture` and add TTS queue backpressure.
9. [x] [10] One TTS host per text for non-streaming models.
   - **Gate:** `--tts-test` per backend, cancel/delete tests, UI tests. Passed
     (Kokoro streaming; supertonic batch = 3 clauses through one host).
10. [x] [12] Tray prompt X/Escape/backdrop cancels instead of quitting.
11. [x] [13] Confirm active recorders on clear/frame-with-nodes deletion.
12. [x] [7] Global Space/shortcut guard: `defaultPrevented`, buttons/checks,
    `dialog[open]`/shared modal state, active-surface scoping.
13. [x] [11] Responsive shell at minimum window and 80-150% UI scale.
    - **Gate:** full regression, UI tests, manual 80/100/150% and
      minimum-window pass; update `docs/STATE.md`. Automated gates passed;
      manual UI-scale pass pending.

### P1 fix order

Work in this order; security/data loss first, then runtime correctness, then
speech lifecycle, then UI/performance. Audit bullets below remain the full list.

1. Data loss/security:
   - [x] MIDI preset min/max clamped to the parameter range and sorted.
   - [x] Auto-started fixed-path recorders no longer overwrite an existing take.
   - [x] Network outputs in imported presets are skipped instead of silently
     sending to the stored host.
   - [x] Application sources validate the stored PID/name and re-bind by a
     unique matching process or active audio session instead of following a
     reused PID.
   - [x] Update TOCTOU: re-hash the locked package and re-extract a fresh
     verified stage at apply time; the helper rejects non-update source/log
     paths and targets without an existing `Ruse.exe`.
   - [x] Pin/verify OPUS and streaming TTS models: 70 OPUS file hashes are
     pinned, Kokoro verifies the v2.0.0 model, and Piper uses a pinned
     executable archive plus pinned voice ONNX/JSON hashes.
2. Audio correctness and leaks:
   - [x] Hearing profile reports limiter latency only while the limiter is on.
   - [x] Native passthrough outputs no longer create unused graph
     subscriptions; a lagging native endpoint trims backlog above 200 ms.
   - [x] Native passthrough outputs get private copies of ordinary processors
     (taps/shared plugins stay attached), parameters sync from the modifier,
     and retired instances are disposed off the render path.
   - [x] Clock drift uses a 10 s window with a 2 ppm deadband. Sources that
     reach exactly one device use that device's filtered ppm; fan-out outputs
     use a per-output variable-rate interpolator that consumes directly from
     the existing engine ring, so no extra block buffer is added.
   - [x] Mixer input delay updates the live compiled chain; regression now
     changes delay after compile and checks the delayed impulse.
   - [x] Network input restart no longer revives old threads; `IsRunning`
     requires both receiver and pump threads and `SourceNode` reports it.
   - [x] Failed-stop teardown retries in the background; output resources are
     disposed when the pump finally exits.
   - [x] Source disposal is deferred through the engine snapshot even when the
     caller thinks no route changed, so a live render lease cannot read a
     disposed source.
   - [x] Graph rebuild no longer joins tap workers while holding `_sync`;
     old graph teardown runs on the thread pool.
3. Speech lifecycle:
   - [x] VAD/tap reading is decoupled from Whisper/translation inference through
     a bounded segment channel, so a slow model no longer stops tap draining.
   - [x] Session replacement disposes the old reader before starting the new
     one; transcription leaves its CTS alive if a native worker has not exited.
   - [x] Clear increments a session/tap generation, resets VAD origin and drops
     in-flight transcripts/partials.
   - [x] Restore CJK sentence splitting and clauses/tests (no whitespace needed).
   - [x] Dispose translation `StatelessExecutor` when a session ends; OPUS engine
     cache owns its own model lifetimes.
   - [x] Model cache locks, OPUS delete during translation, GPU probes: loads
     and disposals now happen outside the shared lock, OPUS drop takes the
     inference gate, and probes pass `--gpu` with a GPU-aware cache key.
   - [x] Vosk delete cancels its download, disposes the cached model and retries
     file removal after the last recognizer releases it.
   - [x] TTS pipeline test only selects the streaming provider for
     Kokoro/Piper, has cancellation timeouts and rejects empty output.
4. UI/performance:
   - [x] Edge selection is retained and cable Delete works.
   - [x] Graph shortcuts are scoped to the focused surface; Tidy reads the
     current link snapshot instead of a stale render capture.
   - [x] Control API keeps the latest graph snapshot even with no clients, so
     a late WebSocket resync is current.
   - [x] Timeline cut/paste uses a host-side clip snapshot (metadata + decoded
     audio), so cut clips can be pasted after removal and cross-track; verified
     through snapshot → remove → paste in the timeline regression.
   - [x] UI-scale reflow, contrast token, keyboard canvas access and an accessible
      "Group with..." mixer menu; dragging still works.
   - [x] Telemetry global notifications are change-gated and TTS text polling no
     longer copies cue arrays.
   - [x] Group-fader writes are coalesced to one animation frame and host
     group changes publish per-node state instead of rebuilding the graph.
     Timeline playhead moved to a DOM overlay; the canvas redraw is rAF-coalesced
     and skips the playhead, with memoized sticky labels. Reviewed by code path
     and covered by UI/regression tests.

- **P1:** native passthrough ownership/clock/limiter; mixer delay latency;
  tap/inference decoupling; CTS/session/model lifecycle; CJK segmentation;
  model hashes/probes; control resync; updater TOCTOU; edge selection/shortcut
  scope/timeline cut-paste; contrast/keyboard access; group fader/node-state
  performance.
- **P2:** see audit file; includes remaining persistence, UI, i18n, a11y and
  performance items.
- **Not quick fixes:** native inference cancellation, signed updater, full
  screen-reader graph/timeline parity, cross-layer timeline clipboard,
  responsive-layout architecture, Roaming model migration.

## Before next feature work

- Commit and release the post-0.9.11 work as **0.9.12**: performance/architecture
  pass, network stop fix, UI scale, timeline vertical zoom and
  2D panning, translation and layout hardening.
- Manually review the Vesper theme and interface scale (80–150%) on a live
  routed session.
- Test timeline vertical zoom and 2D panning with many tracks and automation
  lanes.
- Test network input stop/restart and long-running capture.
- Run live translation/OPUS-MT tests, review `--demo` screenshots, and test
  translator/VST3 nodes with real microphones, noisy routes and the installed
  `ring-out`, `rnnoise` and `DirtyFilterPlus` plugins.
- Sync `work` when the user asks.

## DSP

- Phase 0 guardrails are in place: `--dsp-test` checks primitives and
  `--effects-test` enforces per-effect CPU budgets.
- Phase 1 is in: Moog ladder, auto-wah, frequency shifter, bandlimited test
  tone with pink/brown noise, and an RMS sidechain detector.
- Phase 2 is in: 16-band sidechain vocoder and string resonator.
- Phase 3 is in: formant/vowel filter, reverse delay, waveset, phase
  distortion, phaser vibrato, and a selectable AMDF pitch tracker.
- Remaining optional item: A/B Zita/ReverbSC against the current FDN reverb.
  Reimplement the math in C#; do not copy Soundpipe/Csound/FAUST source.

## Performance follow-ups

- ASIO support is removed for now. WASAPI device changes use Core Audio
  notifications.

## Visualizers

- Spectrum and spectrogram now use 256 log bands from the 4096-point FFT, with
  peak-bin levels and a -100..-30 dB display default.
- Waveform tap shows a triggered 256-sample window (5.3 ms) with peak dBFS and
  clip markers. Optional: hold, a longer window, or a per-channel view.
- Spectrogram is incremental with 256 columns (~8.2 s). Consider 20 Hz
  telemetry or RAF column scrolling only if smoother motion is needed.
- Avoid decorative modes (particles, glitch, `shadowBlur`, `getImageData`
  scrolling) unless the UI cost is justified.

## Control API

- Local CORS, a 600-request/minute loopback rate limit, and write-request audit
  logging are in place.
- UI editor for persisted `ControlId` aliases; currently auto-generated and
  settable via `PATCH /api/v1/nodes/{id}`.
- Optional read endpoints for links/frames; current API is node/parameter/
  transport focused.

## Noise suppression

- Calibrate the static profile against the live noise level so a quiet
  recording does not under-remove.
- Optional per-channel profiles, profile preview, and background analysis.
- Current design: adaptive NAudio suppressor plus a static 257-tap FIR built
  from the loaded noise-floor profile.

## Performance / GPU

- Vulkan is shipped and selectable; CPU remains the default with automatic
  fallback.
- Optional CUDA pack: Whisper CUDA (~240 MB) plus LLamaSharp CUDA (~230 MB).
  Packaging and driver/CUDA testing dominate.
- A user reported a large GPU speedup, but results depend on the GPU. Keep CPU
  default until there is a broader per-GPU matrix for Whisper small/medium/large
  and Qwen 0.5B/1.5B/3B.

## Localization

- First terminology pass done for de/es/fr/it/ja/ko/pt-BR/zh-CN (UI labels,
  mixer/timeline terms, TTS and network strings).
- Native review for es/fr/de/it/ja/ko/zh-CN; technical terms first.
- Translate native status/history text and engine errors.
- RTL support and optional Windows language auto-detection.

## Speech and translation

- Disk/RAM preflight before large downloads; move recognition into the child
  worker.
- Optional glossary/proper-noun list and translation memory.
- OPUS-MT: English to Japanese/Korean models, Qwen quality/latency benchmark,
  per-pair recommendations.
- Source-dependent target-language policy.

## VST3

- Shared-memory audio transport for the isolated host is in place; the named
  pipes remain for control/lifetime and the watchdog restart path is the
  fallback.
- Capture editor-only state before a watchdog kill. The isolated proxy now
  caches a state snapshot every ~2 s while the editor is open; a true last-
  instant capture before a hung host is killed still needs a safe nonblocking
  channel.
- Editor parameter changes are polled into node sliders while the editor is
  open; editor-only state is cached about every 2 s during the same poll.
- Isolated-host restarts now reuse the most recent cached editor state instead
  of the original load state.
- VST3 state can be saved and loaded as a per-plugin `.rusevstpreset` file.
- VST3 nodes are forced into the isolated host in the app; the in-process path
  remains only for CLI/self-tests. The isolate toggle is locked on.
- The first editor open now activates the native editor window above WebView2.
- Invalid VST3 data bundles without a runnable binary are filtered from the
  catalog. Automatic `ResolveAsync` startup probing remains removed.
- VST3 instruments can be dropped on the timeline as instrument tracks. A
  `Record take` action captures the live output through that node and bakes it
  into an audio clip, then bypasses the live instrument.
- Phase 2 MIDI is in: record MIDI from the controller into an editable clip,
  draw/edit notes in a piano-roll dialog (snap, quantize, multi-select, duplicate,
  velocity, audition, undo/redo, unsaved-changes guard), schedule notes during
  playback per loop-aware chunk, and bake a MIDI clip offline through the
  isolated VST3 host into an audio clip.
  MIDI clips persist in sessions/presets and follow split/duplicate/copy/trim.
  Preset reload remaps instrument generator tracks and automation targets to the
  recreated modifier nodes. Offline bake compensates the plugin-reported latency.
  MIDI scheduling uses a per-clip sorted event index, the piano roll has labelled
  notes and a live status, and the MIDI timelines live in focused partial files.
- Count-in before record is in: a timeline toggle (with the existing beat count)
  makes audio and MIDI takes run a metronome count-in first, with cancellation
  on Stop/Pause/clear.
- CC/pitch-bend MVP is in: CC and 14-bit pitch bend are recorded (8 ms/value
  thinning), scheduled, persisted, split/trimmed with notes, and baked offline.
  The piano roll edits one controller lane at a time: pitch bend, CC1 mod,
  CC7 volume, CC11 expression or CC64 sustain. Sustain behavior comes from the
  plugin; pitch bend is not a MIDI-learn source yet.
- Deferred MIDI follow-ups:
  - Single-step undo for a bake needs a coordinated graph+timeline transaction
    (the bake track owns a graph source node).
  - Per-node MIDI input routing (select which device/channel feeds which
    instrument) is a product decision; today all MIDI-enabled nodes receive input
    and recording follows the node's channel filter.
  - Multi-lane editing and controller-item selection in the piano roll.
- Optional 32-bit bridge. VST2 stays unsupported. CLAP is a future option.
- VST3 MIDI input is in: raw notes/CC reach MIDI-enabled VST3 nodes, node
  gain/mute can be learned, and MIDI clock/tempo plus start/stop/continue drive
  VST3 transport and routing. Events travel with the audio block, so the only
  latency is the existing graph/isolated-host block.
- Per-node MIDI channel filters and transport-follow opt-out are in.
- Hardware MIDI note-off parsing is fixed; all-notes-off panic is sent when a
  filter, device, transport, or MIDI-enabled state changes.
- MIDI Start/Continue/Stop now drive timeline playback, and MIDI clock updates
  timeline tempo. MIDI transport still starts/stops live routing as well.
- VST3 instrument nodes are in: the scanner lists instruments separately, they
  load as no-input modifiers, receive MIDI, and render into the normal graph.
  MIDI-only plugins still need MIDI output events, which the host does not
  expose.
- Added `Ruse Test MIDI`, a built-in pseudo-device that emits clock, notes, CC
  and transport for testing without hardware.
- End-to-end VST3 instrument rendering validated in-process and through the
  isolated host with Surge XT, Dexed, TAL-NoiseMaker, OB-Xd and Odin2.
- Fixed isolated MIDI loss when render blocks are dropped, stale MIDI after
  bypass/idle, queue overflow reporting, idle-host audio-thread shutdown, and a
  shutdown block on an unresponsive VST3 control pipe.
- Automatic `ResolveAsync` metadata probing was removed after it caused startup
  hangs while loading plugins. Runtime detection still corrects nodes after
  load; a future deep probe must run out-of-process with a timeout.
- Sidechain links now have key level, polarity and mute controls, stored in
  presets and undo history. This applies to Ruse's managed processors.
- VST3 sidechain remains blocked by `OwnAudioVst 2.1.0`: the wrapper exposes one
  flat stereo audio buffer and no input-bus enumeration/activation. A patched
  native host is required before Ruse can route into a VST3 auxiliary bus.

## Audio and nodes

- Mixer color groups now have a separate gain/mute/solo stage that preserves
  member faders. Group insert chains remain.
- Graphic EQ: presets, per-band reset, optional live spectrum behind curve.
- Frame templates: rename/delete/thumbnail and refresh after external edits.
- Per-output asynchronous clock resampling is in: each device output and the
  network receiver gently adjust their ratio to hold the queue. Real-device
  multi-output clock soak remains.
- Persist native-chain link flags across sessions and presets.
- Re-add ASIO only with a native, callback-safe host and real loopback testing.
  Plan: `docs/ASIO-PLAN-2026-12-06.md` (NAudio.Asio 3.3.0 duplex callback,
  shared `AsioHost`, output → duplex → 64-frame phases). Local blocker: the
  only registered driver (`Realtek ASIO`) fails `ASIOInit` when the Realtek
  endpoint is not the default; FlexASIO is installed but needs an active
  Realtek/USB render endpoint. As of 2026-12-07 the Realtek and USB endpoints
  enumerate `NotPresent` and only VB-Cable is active, so hardware re-validation
  is pending.
  Implemented: catalog (including unavailable drivers with their error),
  bounded-wait STA host, shared duplex runner, output/input backend, device
  catalog/persistence, engine-block alignment plus reset/buffer-change
  re-alignment, `--asio-test` with fake-session lifecycle/reset/retry tests.
  Pending: real-device playback/loopback and Phase 3 (64-frame engine), gated
  on that measurement.
- ASIO channel mapping is fixed to output pair 1/2 and input pair 1/2. Add
  selectable pairs and multi-channel routing. One ASIO output and one ASIO
  input node per driver (the driver is exclusive; route the existing node).
- Realtek ASIO requires the Realtek Speakers endpoint to be the Windows
  default playback device (otherwise `ASIOInit` fails with `ASE_NotPresent`).
  Measured with the correct default: 304-frame buffer (6.33 ms), ~14 ms output
  latency, one startup underrun in 30 s. Surface the hint in the UI and prefer
  FlexASIO or a native USB interface for sub-10 ms testing.
- Never keep a WASAPI Realtek output and Realtek ASIO on the same endpoint:
  Windows Error Reporting recorded `APPCRASH` in `rthdasio64.dll` 3.1.15.3
  (`c0000005` at `0x74d9`) after the WASAPI recovery/property dialog reset the
  endpoint. Ruse now refuses the configuration, blocks adding the second
  output, skips WASAPI recovery while ASIO runs, and faults a stalled ASIO
  callback.
- Native ONNX runtime copy is isolated: `Microsoft.ML.OnnxRuntime` 1.31.1 and
  `org.k2fsa.sherpa.onnx.runtime.win-x64` 2.0.1 both ship `onnxruntime.dll`
  (1.31.1 vs 1.28.2). `BuildTtsHost` now removes the parent
  `BaseOutputPath`/`OutputPath`/`OutDir` properties so the TTS host builds to
  its own folder; the app root keeps 1.31.1 and `tts-host` keeps 1.28.2.
  Alternate-output builds were verified after the change.
- A 2.5 ms low-latency mode with the smallest render cushion is available behind
  an experimental toggle; long soak tests, real-device validation and 128-frame
  device testing remain.
- Realtime residuals: graph render faults are logged by a deferred
  `AudioFaultLog`; isolated VST3 uses a lock-free slot handoff; output rings
  trim overfill with a crossfade. `NetworkPcmCapture` now polls non-blocking,
  disposes the socket immediately on stop, and slices the pump wait so shutdown
  latency is bounded; a job object remains a last resort only if a real driver
  still wedges a thread. The in-process VST3 path is now CLI/self-test only;
  production VST3 nodes use the isolated host.
- `SourceNode` decode scratch can still grow for capture packets above 16384
  samples; verify large 96 kHz/multichannel devices.
- `AudioFileRecorder.Stop` joins the writer for 2 s; on a failing disk it can
  time out. Keep the writer alive and surface the error rather than disposing
  from another thread.
- File-recorder silence auto-stop now uses a millisecond field with a 100 ms
  minimum and can be turned off. Detection still runs on the 100 ms telemetry
  tick.
- VST3 MIDI instruments are forced through the isolated host in the app.
  In-process hosting remains only for CLI/self-tests.

## App, onboarding and platform

- Per-app route memory is in: removing an app source saves its outgoing
  cables, and Settings > Behavior can restore them when the app is added again.
- Pick which instance to follow when several processes share a name.
- Permanent intentional-monitoring flag per route.
- Better virtual-cable setup helper.
- Tray: start-minimized and live icon updates.
- Re-check WebView render tier in Settings > Info.
- Release notes and richer thread/device diagnostics.
- Noise calibration now has a countdown and cancel; profile preview remains.
- Window restore is clamped to the current monitor work area.
- Dragged nodes are clamped to the visible graph canvas. Pure clamp helper is
  covered by Web UI tests.
- Dragging one node onto another auto-connects a compatible cable, and a library
  item dropped onto a node connects the same way. Duplicate cables and loops are
  skipped; both directions are covered by Web UI and regression checks.
- Support endpoint still needs abuse hardening: rate limits, size check before
  Base64 decode, private Drive folder, and no raw attachment emails.
