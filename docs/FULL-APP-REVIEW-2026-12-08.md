# Full application review — 2026-12-08

Status: complete historical review (updated 2026-12-17). This was a read-only
review plus five safe fixes made while reviewing, revision `88eb4c3`.
Phase 0-2 fixes and later work landed in 0.9.39-0.9.43; remaining follow-ups
are tracked in `docs/BACKLOG.md`.

Scope: `Ruse.App`, `Ruse.Engine`, `Ruse.TtsHost`, the Web UI, build/CI,
packaging and docs. Review methods: five parallel code deep dives, static
searches, Debug/Release builds, frontend build/tests, full 20-test regression,
Release benchmarks, Lighthouse, an opt-in analyzer build, and NuGet/npm
vulnerability/outdated scans.

Hardware context: Ryzen 9 5900X, 24 logical processors, Realtek/FlexASIO
available. No physical USB ASIO soak and no comprehensive third-party VST3
matrix were possible in this pass.

## Executive summary

The architecture is strong for a desktop audio router: a single leased graph
renderer, SPSC rings, MMCSS audio threads, isolated VST3 host, pinned model
downloads, loopback-only control API with a token, and strict WebView2 origin
controls. The codebase is large but internally consistent.

The release blockers are not architectural. They are concentrated in:

1. **DSP correctness:** compressor make-up gain is inverted; live DSP objects
   are mutated from UI/API threads; NaN can latch in recursive state.
2. **VST3 lifecycle:** restart loops can be unbounded, the control watchdog can
   kill legitimate long state operations, event callbacks are unguarded, and
   child hosts can outlive the app.
3. **Audio engine edge cases:** a ring-clear race, underrun response gaps for
   native/manual profiles, and an elastic-queue baseline that survives restarts.
4. **Security/engineering gates:** chat encryption is observable, the updater
   trusts an unsigned binary, and C# has no PR CI, analyzers or unit-test
   baseline.
5. **UI polish:** several accessibility violations, an encoding regression in
   two components, and a keyboard shortcut conflict.

## Scorecard

| Area | Status | Reason |
|---|---|---|
| Audio engine | Amber | Strong core; ring-clear race and native underrun gap |
| Nodes/effects | Amber/Red | Compressor sign bug; live mutation and NaN latching |
| VST3 | Red | Restart loop, timeout inversion, unguarded events, orphan hosts |
| MIDI | Amber | Timebase and output queue issues; no timestamp offsets |
| UI/UX | Amber | Good overall; contrast, target-size, names, keyboard gaps |
| Frontend performance | Green/Amber | Good isolation; eager Settings bundle and 10 Hz node renders |
| Architecture/security | Amber/Red | Good controls; chat/updater/CI gaps |
| Quality gates | Red | No C# PR CI, analyzers, unit tests or coverage |

## Measurements

- C#: 335 files, 89,110 lines.
- TypeScript/TSX: 132 files, 36,340 lines.
- Frontend tests: 20 files, 111 tests. Only 3 component tests.
- Regression suite: 20 tests, all pass.
- Debug/Release: 0 warnings, 0 errors with default settings.
- `AnalysisLevel=latest-all`: **1,535 warnings** (CA2000, CA2213, CA5390,
  CA1859, CA1812 and others). Analyzers are not enabled in normal builds.
- Frontend build: initial `index` 408 KB, `flow` 254 KB, `react` 201 KB,
  CSS 205 KB; lazy timeline/dialog chunks are separate.
- Lighthouse: Accessibility **0.92**, Best Practices **1.00**. Failures:
  color contrast, accessible-name mismatch, touch target size.
- Release benchmark (3 s, unpaced):
  - Mixer 1→1: 171M frames/s, 0.0 KiB/s GC.
  - Mixer 8→4: 338M frames/s, 6.5 KiB/s GC.
  - Mixer 32→8: 241M frames/s, 7.8 KiB/s GC.
  - Graph 1→1: 342M frames/s, 266 KiB/s GC.
  - Graph 8→4: 1.20B frames/s, 2.0 MB/s GC.
  - Graph 32→8: 1.49B frames/s, 8.1 MB/s GC.
- `dotnet list package --vulnerable`: none.
- Outdated: KokoroSharp 0.8.5, OnnxRuntime 1.32.0, ML.Tokenizers 3.0.0,
  WebView2 1.0.4370.26, SharpCompress 0.50.12, OwnAudioVst 2.1.1,
  sherpa-onnx 2.0.3.
- No `global.json`, no `packages.lock.json`, no Dependabot/Renovate,
  no `SECURITY.md`/`CONTRIBUTING.md`.

## Findings

### DSP and effects

**DSP-1 (Critical): compressor make-up gain has the wrong sign.**
`CompressorProcessor.cs:317-318` uses
`10^((_gainReductionDb + _currentMakeupDb) / -20)`. That makes make-up
attenuate by the same amount instead of compensating it. Correct:
`10^((_currentMakeupDb - _gainReductionDb) / 20)`. Add a unity test
(GR=6, makeup=6 → gain≈1) and audition presets that use make-up.

**DSP-2 (Critical): live DSP objects are mutated from UI/API threads.**
`GraphEngine.Compiled.cs:470-508` compiles from the same `modifier.Processors`
instances that the UI edits. `WebShellController.Control.cs:339` calls
`parameter.Set(...)` directly on the request thread. Setters touch state used
by the render thread: EQ band coefficients, NAudio effect properties,
DeepFilterNet native setters, pitch-shift engine swapping, multiband bands.
This can tear coefficients, produce NaN, allocate on the render thread or
crash native code. Publish values into a lock-free command/snapshot and apply
at block boundaries; double-buffer configs that allocate.

**DSP-3 (Critical/High): NaN/Inf in recursive state is permanent.**
`DenormalMath.Flush` only compares magnitude; NaN is never flushed. A single
bad sample can poison reverb tanks, compressor envelopes, FIR history and
loudness state until manual reset. Sanitize state per block or reset the
affected processor on the first non-finite block.

**DSP-4 (High): fault containment is all-or-nothing.**
`GraphEngine.CompiledNodes.cs:551-560` latches one `_chainFaulted` flag for the
whole modifier; a transient failure bypasses every effect until recompilation.
`OutputNode.Routes.Process` has no per-effect guard, and the native path clears
the whole mix on one fault. Catch per effect, bypass only the failing instance,
expose a reload/reset action, and preserve the dry path.

**DSP-5 (High): runtime latency changes are not re-aligned.**
Compressor lookahead, pitch quality/oversampling, limiter oversampling, FIR
noise profiles and hearing limiter toggle all change reported latency while
the graph's compensation delays stay fixed. This causes comb filtering or drift
on parallel routes and inaccurate PDC. Make latency immutable per instance or
trigger a crossfaded recompile on change.

**DSP-6 (High): block-size assumptions and allocations.**
`ParallelChainProcessor.cs:76-81` allocates `_dry` inside `Process` for blocks
over 8192 interleaved floats. `StretchPitchProcessor.cs:101-103` clamps to 8192
and silently drops the remainder. `BiquadProcessor` derives channels from
`samples.Length/frames` while most processors assume exactly stereo
`frames*2`. Define one invariant, assert it in debug, and pre-size scratch.

**DSP-7 (High/Medium): 257-tap noise-suppression FIR runs per sample.**
`NoiseSuppressionProcessor.cs:233-255` does ~25M MAC/s on the render thread;
loading a profile also changes reported latency. Move to overlap-save FFT or a
worker with fixed latency, and re-align on profile change.

**DSP-8 (Medium): sidechain release is effectively minutes.**
`SidechainDuckerProcessor.cs:126-128` applies a per-sample release coefficient
once per block. Use `release^frames` or a block-rate coefficient.

**DSP-9 (Medium): per-sample transcendental math and full-buffer scans.**
Compressor `Log10/Pow` per frame; Plate/Spring reverb scan tens of thousands of
floats per block for denormals. Cache gain computation and flush only recursive
state.

**DSP-10 (Medium): meter/analysis allocations and locks.**
`SpectrogramProcessor` allocates under its lock and copies up to 1 MB during
snapshots; `FftAnalyzer` allocates each hop. This runs on the tap worker rather
than the render loop, but causes GC/jitter and can block snapshots. Preallocate,
double-buffer, and keep quality changes off the lock.

**DSP-11 (Medium): convolution IR swap and cloning.**
`ConvolutionReverbProcessor.cs:66-89` replaces the effect without disposing the
old one, and per-route cloning reloads and re-normalizes the same IR for every
route. Share immutable kernels, dispose replacements, cache by path/mtime.

**DSP-12 (Medium): catalog edge cases.**
Duplicate `TypeId` registration is silently ignored; legacy
`pitch-shift-hq` returns an instance that disagrees with its descriptor; route
cloning falls back to sharing a template on serialization failure. Log
duplicates, make legacy IDs descriptors, and fail closed to bypass/dry.

**DSP-13 (Low): ClipGuard and smoothing.**
`ClipGuard.cs:125-135` has `stackalloc` inside a per-frame loop (CA2014);
`ParameterSmoothing.Move` snaps for steps below `1e-6`; `ModifierNode`
read-modify-writes a volatile field. See the analyzer output for the full list.

### Audio engine

**AE-1 (High): `FloatRingBuffer.Clear()` can race a live reader.**
`SourceNode.Start()` resets subscriptions on the UI thread
(`SourceNode.Capture.cs:67-71`), while the graph may still be reading. Clearing
indices while a reader has a stale read/write pair can expose ~1 second of old
audio and a loud burst. Make clear a consumer-side operation, use a generation
counter, or drain via `Skip` only when stopped.

**AE-2 (High): native/manual profiles lost automatic underrun mitigation.**
The recent fix correctly stopped raising the output cushion for engine
starvation, but `RegisterUnderrun` now only logs. Native passthrough bypasses
the elastic graph queue, and manual profiles with `ElasticRing=false` have no
adaptive path. Add a capped native/source-specific cushion (separate from the
endpoint target) or make ElasticRing default/automatic.

**AE-3 (Fixed in `88eb4c3`): elastic baseline survived restarts.**
`Start()` reset `Underruns` but not `ElasticUnderrunMark`/`ElasticTargetFrames`,
so the elastic queue could stay disabled after routing restarts. Reset all
elastic fields in `Start`; add a stop/start + starvation regression.

**AE-4 (Medium): `Underruns` conflates engine, pump-late and endpoint events.**
One stall can increment twice while the pump loops, inflating elastic growth
and optimizer rejection. Use one count per starvation episode and separate
engine/pump/endpoint counters.

**AE-5 (Medium): direct-mode teardown order.**
`Stop()` clears the engine, resampler and clip guard before stopping/disposing
the WASAPI callback. Direct callback can observe reset state. Stop the player
first, then clear; ASIO already does this.

**AE-6 (Medium): ASIO callback allocation and rate assumptions.**
`_directMix` is first allocated in the ASIO callback. `StartAsio` accepts the
driver rate but the graph/ring is 48 kHz; a reset that changes rate is not
re-aligned. Pre-size scratch in `StartAsio`, validate 48000 or add SRC, and
revalidate on latency/reset.

**AE-7 (Medium): per-second source-clock refresh allocates and resets fan-out.**
`UpdateSourceClocks` runs every second from the UI timer and allocates
dictionaries/lists/sets; it also resets the output resampler whenever called.
Recompute only on routing change or clock-ready transitions, and reuse buffers.

**AE-8 (Low): smaller audio items.**
ClipGuard `stackalloc`; silent output-ring overflow; per-read
`_consumed.Set()`; elastic max can exceed the 80 ms trim ceiling; `AudioClock`
is write-only dead code; click-risk diagnostics compare a percentage to 80;
low-latency fallback is logged twice.

**AE-9:** No regression currently exercises elastic growth, decay or endpoint
escalation after stop/start. Add these before closing the audio audit.

### VST3 and MIDI

**VST-1 (Critical): unbounded crash/restart loop.**
`IsolatedVst3Processor.ConnectAsync` resets `_restartAttempts` on every ready
handshake (`:322`), while `ScheduleRestart` gives up only after three
consecutive connect failures (`:1105-1110`). A plugin that loads then crashes
restarts forever. Count attempts in a sliding window, never reset on readiness,
and require explicit user action after the cap.

**VST-2 (Critical): timeout inversion.**
State capture/load waits 30 s (`:763`, `:791`), but the watchdog kills any
control call over 10 s (`:1167-1170`), and a single 1.5 s info poll can fail
connect. Use a per-call deadline that the watchdog respects; do not fail a
long readiness poll on one short poll.

**VST-3 (Critical): unguarded `Changed` event can terminate the app.**
`IsolatedVst3Processor.RaiseChanged` (`:1019-1024`) invokes subscribers from
watchdog, child-exit, audio-worker and loader threads without a guard.
`Vst3Processor` has the same pattern. Wrap every invocation in try/catch/log and
marshal lifecycle events to one dispatcher.

**VST-4 (Critical): orphaned host process after main-process death.**
The child has no Job Object/parent-liveness watch; it can keep the plugin DLL,
editor, MMF and events alive indefinitely. Use a kill-on-job-close Job Object
and/or parent PID monitoring.

**VST-5 (High): shared audio has no sequence id.**
A timed-out block leaves a stale `_outputReady` signal; the next block reads
the old frame and every subsequent block is offset. Add a request id, drain on
timeout, and ignore stale responses.

**VST-6 (High): MIDI output drops note-offs and sends inside a lock.**
The 256-slot queue uses `TryAdd` for both notes and offs; dense feedback can
drop an off and leave notes stuck. `WriteLoop` sends under `_sync`, so a hung
driver blocks open/close/dispose. Reserve capacity for offs and send outside
the lock with an owned handle.

**VST-7 (High): live MIDI has no timestamp offset.**
`RouteMidiToVst3` always enqueues offset 0 (`WebShellController.Midi.cs:454,
474`), quantizing all input to block boundaries. Compute the sample offset from
`TimestampMs` and the block start.

**VST-8 (High): MIDI recording mixes clocks and ignores seeking.**
Positions come from `now - _midiRecordStartTick` (driver/wall clock) while the
anchor comes from the audio playhead; long takes drift and seeks shift notes.
Anchor on the audio playhead and use a block index; make the active flag
volatile.

**VST-9 (High): disposal can leak or block the UI.**
`Vst3Processor.Dispose` waits on a global native gate for up to 30 s and
returns without disposing on timeout; `GuardedVst3Processor.Dispose` can do the
same. Dispose off-thread and hand the wrapper to a finalizer-safe reaper.

**VST-10 (Medium): latency reporting is unstable.**
Proxies return 0 while not ready, add a synthetic block, and only refresh
plugin latency at load/editor polling. A latency change can rebuild the graph
or shift PDC at runtime. Latch last-known latency, separate pipeline delay, and
subscribe to plugin latency changes where available.

**VST-11 (Medium): guarded mode cannot contain a hang.**
The watchdog only sets `_faulted`; the native call can remain stuck. It emits
silence on first miss and dry on later misses. Document as best-effort, always
pass dry, and offer node reload.

**VST-12 (Medium): MIDI queue sorting and aging.**
Realtime/UI rings are concatenated and insertion-sorted per block (O(n²) up to
128), can reorder a panic, and age events out after 250 ms even while paused.
Use a merge of sorted rings and age from audio time.

**VST-13 (Medium): bake uses the live plugin and rescans events per block.**
`TimelineMidi.cs:1083-1085` captures state from the live host, then starts a
second full host; the render loop scans all notes/controllers/bends every block
(`:1207-1263`). Snapshot before bake, reject while faulted, and index events
once with a moving cursor.

**VST-14 (Medium): VST3 path trust is symlink-blind.**
`Vst3ProcessorFactory.IsTrustedIdentifier` rejects UNC text but does not resolve
reparse points/junctions. Resolve final paths and re-check roots.

**VST-15 (Medium): external MIDI clock unconditionally overrides tempo.**
`OnMidiClockReceived` calls `TimelineSetTempo` with no enable/arm flag, and only
the primary input is wired for clock. Gate clock sync behind a setting and
support both inputs with de-duplication.

**VST-16/17 (Medium): shutdown can reopen a device; NRPN/CC validation gaps.**
`MidiInputManager.Dispose` can race a queued `OpenCore`; NRPN state is global
per address and CC6 can be swallowed across channels; 14-bit CC pairs are
treated as independent 7-bit values. Add generation checks and pair handling.

### UI/UX and frontend

**UI-1 (Fixed in `88eb4c3`): double-encoded strings.**
`RuseNode.tsx` and `NodeSourceControls.tsx` contained literal `PortuguÃªs`,
`EspaÃ±ol`, `FranÃ§ais`, `æ—¥æœ¬èªž`, `í•œêµ­ì–´`, `ç®€ä½“ä¸­æ–‡`, `â€”` and
`Â·`. Users saw garbled language names and separators. Re-encoded as UTF-8.

**UI-2 (Fixed in `88eb4c3`): Space hijacked focused buttons.**
The global Space handler only excluded checkboxes/switches, so Space on a
focused toolbar/node button opened the timeline instead of activating the
button. It now ignores interactive targets except `.timeline-transport`.

**UI-3 (High): color contrast.** Lighthouse reports 4.12:1 for
`.library-subtitle` (10 px, `#8fa0b5` on `#2e3d53`) against a 4.5:1 minimum.
Raise the token or font size.

**UI-4 (High): touch targets below 24 px.** Range inputs are 7.2 px high;
the parallel-toggle checkbox is 5.8 px; library drag handles are 20×29 with
22 px spacing. Add vertical padding/hit areas; verify at 100–150% scale.

**UI-5 (High): accessible-name mismatch.** The routing switch has visible text
but `aria-label="Routing"`; the React Flow reset-zoom button has visible text
but `aria-label="Reset zoom"`. Include visible text in the name or use
`aria-labelledby`.

**UI-6 (High): startup overlay can trap the app.** It has no timeout/cancel/log
link when `startup-complete` never arrives. Add a fallback after ~10 s and an
error state.

**UI-7 (Medium): keyboard equivalence.**
Media listbox has no arrow navigation/roving tabindex; its context menu has no
Escape/arrow handling or focus return; canvas has no keyboard connect/nudge
path. Add listbox/menu patterns and a "Connect to…" picker.

**UI-8 (Fixed in `88eb4c3`): diagnostics comparator omitted ASIO fields.**
`sameDiagnostics` now compares `asioBufferFrames`/`asioBufferMs`.

**UI-9 (Fixed in `88eb4c3`): 89 icons had been given explicit 24 px after the
LucideProvider migration even though they originally used 14 px.** They were
restored to the provider default; original 24 px icons stay explicit.

**UI-10 (Medium): eager Settings bundle.** `SettingsDialog` is imported
eagerly and pulls Dialogs, model catalogs and audio settings into the initial
408 KB chunk. Lazy-load Settings and model catalogs.

**UI-11 (Medium): typography/selection/responsive.** Many 6–9 px labels are
unreadable at normal scaling; `body { user-select:none }` prevents copying
diagnostics/errors; sidebar+mixer+timeline can leave the graph ~160 px wide.
Add a minimum readable size, allow text selection for diagnostics, and a
collapse/stack layout.

**UI-12 (Medium): error boundary discards details.** `AppErrorBoundary`
shows a fixed screen without the exception or a copy/log action. Surface the
error to the host log/support report.

**UI-13 (High): component test coverage.** Only 3 of 132 source files have
component tests; App, GraphCanvas, RuseNode, NodeSourceControls, Sidebar,
Dialogs, MixerPanel and TimelinePanel have none. Add React Testing Library,
user-event and axe with a fake `window.chrome.webview` harness.

### Architecture, security and quality gates

**Q-1 (High): no C# PR CI.** `pr.yml` only triggers for `src/Ruse.App/WebUi/**`.
C#/engine/TTS/scripts/docs changes get no build, test, analyzer or audit.
Add an always-on .NET job (restore, build `-warnaserror`, tests, vulnerability
scan) and path-independent triggers.

**Q-2 (High): release workflow does not publish a release or check the tag.**
`release.yml` packages/upload artifacts and optionally signs, but never creates
a GitHub Release; `package-ruse.ps1` takes the version from
`Directory.Build.props`, not the `v*` tag. Assert tag == version and create the
release with checksums/SBOM.

**Q-3 (High): chat encryption is observable.**
The client and host send PBKDF2 proofs in clear (`ChatService.cs:350-378`) and
derive AES keys from those public values. A passive LAN observer can derive the
keys; `Encrypt` runs before `_writeGate` and the GCM counter is unsynchronized,
so a concurrent send can reuse a nonce. Use an ephemeral X25519/PAKE handshake
or stop claiming confidentiality; move encryption inside the gate and use an
interlocked counter. (Previously deferred as LAN-only, but it is not
confidentiality against a LAN observer.)

**Q-4 (High): updater trusts an unsigned binary.**
The updater verifies a SHA-256 from the same release and then executes
`Ruse.exe`; no Authenticode signer check. A compromised GitHub account or
release can execute code. Verify the signer/hash before apply; sign the
manifest; pin the publisher.

**Q-5 (High): no .NET analyzer/unit-test baseline.**
`Directory.Build.props` has version metadata only; no analyzers,
warnings-as-errors, coverage gate or test project. Normal builds are 0
warnings; `latest-all` produces 1,535 warnings. Add xUnit tests for pure
logic/security helpers and enable a curated analyzer set with a baseline.

**S-1 (Medium): `storage.json` accepts UNC paths.**
`AppSettings.NormalizeStoredPath` checks only fully-qualified paths. A crafted
or synced `storage.json` can move settings, session, logs and `control.json`
(including the bearer token) to a network share. Reject UNC/device paths and
reparse points; keep control state local.

**S-2 (Medium): single-instance mutex is session-local.**
Unprefixed `Local\` names while both sessions share `%APPDATA%\Ruse`; RDP or
multi-session use can race writes and control tokens. Use `Global\` or
per-session data directories and a settings lock.

**S-3 (Medium): auto-loaded sessions trust recorder/network destinations.**
`TryLoadSession` passes `trustRecorderPaths: true`, enabling arbitrary recorder
paths and network outputs unlike imported presets. Validate against known
folders and require confirmation for network destinations.

**S-4 (Medium): support upload accepts HTTP and ships a shared token.**
`SupportReportConfig` embeds a token; `Support.cs:610-615` accepts `http://`;
the raw note is sent while the ZIP copy is sanitized. Require HTTPS, rotate or
per-install credentials, rate-limit, and disclose/sanitize the note.

**S-5 (Medium): `async void` handlers can terminate the app.**
20+ handlers can throw to the dispatcher handler, which shuts down without
saving the session or closing recordings. Wrap in `SafeFireAndForget`, catch per
operation, and save state before fatal shutdown.

**S-6 (Medium): packaging copies CRT/native binaries from fallback paths.**
`package-ruse.ps1` may copy from `System32` or a hard-coded VS path and checks
only presence for `ownvst3.dll`/`demucs_mt.exe`. Fail instead of using OS
binaries; verify hashes/signatures for every bundled native file.

**S-7 (Low): model hashes are checked at download, not load.** A replaced model
file feeds an unverified ONNX/native parser. Keep a signed manifest and rehash
on load/startup.

**S-8 (Low): logging/redaction.** `AppLog.Write` holds a global lock while
opening/appending; subscriber exceptions are outside the try. Support redaction
is regex-based and can miss non-standard paths.

**S-9 (Low): docs drift.** README says VST3 always runs isolated but the setting
can disable it; privacy docs say the control token is under `%APPDATA%` though
storage is configurable; control API docs omit the unauthenticated 60/min
bucket; code-signing docs imply release publication. Add doc checks.

**S-10 (Low): repo hygiene.** No `global.json`, lock files, Dependabot/
Renovate, `SECURITY.md` or `CONTRIBUTING.md`; actions are pinned by tag, not
SHA; `demucs_mt.exe` is tracked directly with no package-time checksum.

## Fixed during this review

Committed as `88eb4c3`:

- Re-encoded double-encoded UI strings in `RuseNode.tsx` and
  `NodeSourceControls.tsx`.
- Restored 89 icons to the LucideProvider default (14 px) where the previous
  migration had incorrectly made them 24 px.
- Guarded the global Space shortcut against focused interactive controls while
  keeping `.timeline-transport` behavior.
- Added ASIO buffer fields to the diagnostics change detector.
- Reset elastic-queue state in `OutputNode.Start` so growth works after a route
  restart.

Validation after those fixes: typecheck, 111/111 frontend tests, web build,
Debug/Release builds (0 warnings/errors), 20/20 regression.

## Phase 0 status — implemented 2026-12-08

- Compressor make-up sign corrected, with a new DSP regression.
- VST3 host restarts are windowed (3 in 15 min), control deadlines are
  per-call (state 30 s, info 10 s), `Changed` handlers are guarded, and hosts
  are placed in a kill-on-close Job Object.
- Source subscription resets now replace the ring instead of clearing indices
  under a live reader; native passthrough gets a 10 ms extra prefill; elastic
  state resets on output restart and has a regression.
- C# PR CI builds with analyzers and warnings-as-errors and audits NuGet
  vulnerabilities.
- Release tags are checked against `RuseVersion`, and the workflow creates a
  GitHub release with the signed or unsigned assets.
- Chat remains trusted-LAN only; the UI no longer claims confidentiality and
  the proof-derived key limitation is documented. Authenticode verification
  remains deferred until signed releases and a pinned publisher exist.

Validation: Debug/Release 0 warnings/errors, 111/111 frontend tests, web build,
20/20 regression, and isolated OB-Xd VST3 load/state round-trip.

## Phase 1 status — implemented 2026-12-08

- Effect parameter writes from the UI, control API, MIDI learn and timeline
  automation are queued while the renderer is live and applied by the render
  thread at the next block boundary (`AudioParameter.Request`,
  `RealtimeParameters`). This keeps NAudio/native/EQ setters off the audio
  thread without changing callers that edit an idle graph.
- Non-finite recursive state is flushed to zero (`DenormalMath`) and a failing
  effect is bypassed and reset for 64 blocks, then retried, instead of
  disabling the whole modifier chain. The block is restored to its state before
  the failing effect.
- A runtime `LatencySamples` change requests a background graph rebuild so PDC
  is recomputed instead of staying stale. The current snapshot keeps playing
  until the replacement is ready.
- Oversized blocks are split instead of allocated or truncated in
  `ParallelChainProcessor`, `StretchPitchProcessor` and the parallel send path.
- Direct-mode teardown stops the WASAPI callback before clearing its buffers;
  ASIO pre-sizes direct scratch before the callback and rejects a driver rate
  other than 48 kHz at start and after a reset.
- Source-clock refresh is dirty-driven, reuses its dictionaries/lists and a
  single reachability set, and only reruns when routing or clock readiness
  changes.
- Sidechain release now applies a block-rate coefficient instead of once per
  block with a per-sample value.
- MIDI output uses separate urgent/normal queues (note-offs cannot be dropped
  behind note-ons), sends outside the output lock, and waits on both queues at
  once. VST3 shared audio carries request sequence ids; VST3 unload runs off the
  UI thread.
- MIDI recording re-anchors its wall-clock mapping when the playhead jumps, so
  a seek or loop does not shift later notes.
- New regressions: deferred parameter application, non-finite flush, parallel
  chunking, and subscription reset replacing the ring.

Remaining for Phase 1: live MIDI is still quantized to the earliest graph
block (a true sub-block scheduler needs a shared playback-time anchor);
dedicated elastic growth/decay, endpoint-escalation, ASIO scratch and native
underrun regressions are not yet added. Hardware soak and a third-party VST3
matrix remain unavailable.

Validation: 66/66 DSP checks, 111/111 frontend tests, web build, 20/20
regression, and Debug/Release builds with analyzers at 0 warnings/errors.

## Phase 2 status — implemented 2026-12-08

- `.library-subtitle` now uses the higher-contrast `--text-2` token at 11 px,
  and the smallest node/mixer labels were raised to 9–9.5 px.
- Range inputs, parallel toggles, chain/mixer drag handles and the timeline
  resize handle now have at least a 24 px hit area.
- The routing switch accessible name includes its visible ON/OFF state, and the
  reset-zoom button includes the visible percentage.
- The startup overlay shows a fallback after 10 s with Open log, Reload
  interface and Continue actions instead of trapping the app.
- `AppErrorBoundary` keeps the exception and component stack, shows them in a
  selectable `<pre>`, offers Copy details, Open log and Reload, and posts a
  `log-ui-error` message that the native host writes to the log.
- `SettingsDialog` was split into its own `SettingsDialog` chunk (about 79 kB)
  and is lazy-loaded; model catalogs, audio settings and the settings tabs no
  longer sit in the initial bundle.
- Diagnostics and error surfaces allow text selection; the workspace narrows
  the sidebar/mixer and overlays the mixer below 860 px so the graph keeps a
  usable width.
- The media listbox has roving tabindex, arrow/Home/End navigation, keyboard
  context-menu opening, Escape focus return and menu arrow navigation. The
  canvas supports arrow-key nudging (Shift for 1 px) and `C` opens a keyboard
  “Connect to...” picker.
- Added a jsdom bridge harness, React Testing Library/user-event/axe and new
  component tests for the toolbar switch, error boundary, media listbox,
  Settings chunk and toolbar accessibility.

Validation: 117/117 frontend tests, typecheck, production web build, 20/20
regression, and Debug/Release builds with analyzers at 0 warnings/errors.

Remaining for Phase 2: run Lighthouse/axe across every dialog and at
80/100/150% scale, and broaden component coverage to GraphCanvas, RuseNode,
MixerPanel and TimelinePanel. The current test suite covers the new harness and
the highest-risk paths but is not yet the full UI-13 matrix.

## Implementation plan

### Phase 0 — release blockers (3–5 days)

1. Fix compressor make-up sign + unity regression (DSP-1).
2. Harden VST3 host lifecycle: bounded restart window, unified timeout policy,
   guarded events, Job Object/parent watch (VST-1..VST-4).
3. Fix audio ring-clear race and add native/source underrun mitigation
   (AE-1, AE-2); add elastic stop/start tests (AE-9).
4. Add C# PR CI with build + analyzers + vulnerability scan (Q-1).
5. Assert release tag == version and create/upload the release (Q-2).
6. Track chat crypto and updater signature as explicit release decisions; do
   not advertise confidentiality/signing until fixed (Q-3/Q-4).

Acceptance: clean 60-minute Realtek/FlexASIO soak at 5 ms; no underruns; VST3
crash/restart test bounded; CI blocks a broken C# PR.

### Phase 1 — audio/DSP stability (1–2 weeks)

1. Move parameter updates to a real-time command/snapshot path (DSP-2).
2. Sanitize non-finite DSP state and per-effect fault containment (DSP-3/4).
3. Immutable latency or crossfaded recompile on latency changes (DSP-5).
4. Pre-size/block-size invariants; fix ParallelChain/Stretch (DSP-6).
5. Fix direct teardown order, ASIO preallocation/rate validation, source-clock
   allocation (AE-5..AE-7).
6. Fix MIDI output offs/lock, timestamp offsets, recording timebase, VST
   dispose and shared-audio sequence ids (VST-5..VST-9).
7. Add audio self-tests for elastic growth/decay, endpoint escalation, ring
   clear, ASIO scratch and native underruns.

### Phase 2 — UX/accessibility (1 week)

1. Fix contrast, target sizes and accessible-name mismatches (UI-3..UI-5).
2. Add startup fallback/cancel/log and surface error-boundary details.
3. Keyboard listbox/menu/canvas paths and focus return (UI-7).
4. Lazy-load Settings/model catalogs; reduce initial bundle (UI-10).
5. Typography/text-selection/responsive layout pass (UI-11).
6. Add RTL/axe/interaction tests and a fake WebView bridge harness (UI-13).

Acceptance: Lighthouse accessibility ≥ 0.97, no serious contrast/target/name
violations, keyboard-only graph/timeline smoke pass at 80/100/150% scale.

### Phase 3 — quality/security hardening (1–2 weeks)

1. Enable a curated analyzer set, `TreatWarningsAsErrors`, and a warning
   baseline; fix CA2000/CA2213/CA5390 high-value findings.
2. Add xUnit tests for `TrustedPath`, `SafeZip`, redaction, update verification,
   settings/preset validation and chat handshake; add coverage reporting.
3. Add `global.json`, locked restore, dependency update automation and
   `SECURITY.md`/`CONTRIBUTING.md`; pin actions by SHA.
4. Reject UNC/reparse storage paths, harden single-instance/session trust,
   require HTTPS for support uploads, add model rehash-on-load (S-1..S-4/S-7).
5. Package every native binary with hash/signature checks; fail instead of
   copying from `System32` (S-6).

### Phase 4 — structural/performance (2–3 weeks)

1. Profile the graph benchmark allocation anomaly (2–8 MB/s) with
   dotnet-trace/ETW; add an allocation regression gate.
2. Split `TimelineService.cs` (3,225 lines) and remaining large frontend files
   (`App.tsx` 1,949, `TimelinePanel.tsx` 1,938, `MidiEditorDialog.tsx` 1,365).
3. Index timeline MIDI events once (removes the per-block O(blocks × events)
   bake/scan); stream pitched clips; revisit undo memory.
4. Cache convolution IR kernels across routes; overlap-save the noise FIR.
5. Make per-second clock refresh event-driven and allocation-free.
6. Re-run the effect CPU budgets and add a large-graph UI trace.

### Phase 5 — product backlog

Carry the existing `docs/BACKLOG.md` items (MIDI editor features, multi-device
MIDI, stem GPU, TTS consolidation, chat WAN/voice encryption, provenance
manifest) after the release blockers and stability work.

## Risks and unknowns

- The graph benchmark reports 2–8 MB/s GC allocation in graph mode while the
  mixer path reports near-zero. This may be benchmark-harness allocation or a
  real render-path leak; it needs profiling before the next release.
- No physical USB ASIO device, third-party VST3 matrix or long-duration live
  soak was available. Phase 0 acceptance must include real hardware.
- Some UI findings are visual; the Lighthouse run uses the demo graph, so a
  manual pass with the user's theme/scale and a large session is still needed.
- VST3 findings are based on code inspection; reproduce with a known
  state-heavy plugin before changing timeout/restart policy.

## Suggested order

Start with DSP-1, VST-1..4, AE-1/2 and CI. Those are small, high-impact changes
that unblock a trustworthy release. Then DSP-2/3/4 and the MIDI timebase, then
accessibility and quality gates, then the structural/performance work.
