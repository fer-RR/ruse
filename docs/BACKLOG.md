# Backlog

Keep this short. Open items only; completed work is in Git history and
`docs/RELEASE-*.md`. Detailed background is in the dated audit/plan docs.

## Release and startup validation

- [ ] Validate the startup path after a real cold logon: confirm the graph rate
  is reached in ~2 s and no logon burst holds up routing.
- [ ] Subjective listen pass for direct output when the user is available.
- [ ] Repeat the process-loopback timestamp soak on slower machines.

## Audio engine and devices

- [ ] Configurable graph rate, phase 2: per-output arbitrary-rate SRC,
  mixed-rate device graphs, timeline rate conversion between rates, and live
  44.1 kHz hardware validation. ASIO output/input still opens only at 48 kHz
  and rejects a graph running at another rate; non-48 kHz ASIO remains open.
- [ ] Extend `AudioConfigOptimizer` with an optional capture + routed-graph
  phase; it currently tests only a tone on the default output.
- [ ] Audio diagnostics follow-ups: per-output underrun breakdown, show the
  actual WASAPI mode and fallback reason per output, longer optimizer
  confirmation with a routed graph, and a separate native-passthrough prefill
  target.
- [ ] Validate the new device-clock estimator (`WasapiPlayer.GetPosition` /
  IAudioClock + regression) and windowed-sinc output drift resampler on real
  multi-device fan-out and clock-drift soaks, including shared-mode resampled
  endpoints.
- [ ] Validate graph-rate correctness on real 44.1 and 96 kHz hardware across
  speech tap, loudness/hearing profile, pitch/auto-tune, RNNoise/DeepFilterNet
  bridge, noise-profile filter and long timeline cache reuse.
- [ ] Multichannel native recording and ASIO multichannel native passthrough.
- [ ] Spatialization experiment: test process loopback vs endpoint loopback with
  Windows Sonic/Dolby on a known 5.1 game. Current research says process loopback
  captures the pre-spatialized bed; do not change stereo capture candidates
  until proven.
- [ ] Validate TPDF dither on a real 16-bit hardware endpoint (the current test
  workspace uses a float/ASIO path); re-test the real Realtek exclusive/native
  route after the underrun-response fix.
- [ ] Dedicated elastic growth/decay, endpoint-escalation, ASIO scratch and
  native-underrun regressions.
- [ ] Crossfade compiled snapshots when an effect's latency changes (pitch shift
  43/85 ms, harmonizer, RNNoise/DeepFilterNet, compressor lookahead).
- [ ] Smooth third-party room-reverb Size and harmonizer mode transitions.
- [ ] Fade the output out on route stop as well as in on start.
- [ ] Decide whether to expose a WASAPI stream category (`Media`, `Movie`,
  `Communications`, etc.); raw output is already available as an advanced
  option. See `docs/WASAPI-WINDOWS10-2026-12-02.md`.
- [ ] `OutputNode.Stop` joins its pump for up to 5 s on the caller thread. Keep
  this until a safe cross-thread teardown/ownership handoff is designed; failed
  stops already retry on the thread pool.
- [ ] Research parallel branch rendering for heavy VST graphs.
- [ ] Move graph compile/swap off the UI thread.

## Audio cache and DSP

- [ ] Replace `OutputContribution`/`NodeInput` heap objects with struct arrays
  or parallel arrays to remove pointer chasing from mix/process loops.
- [ ] Move live gain/mute/solo/group controls into a small hot snapshot and
  consider cache-line padding if a profile shows false sharing.
- [ ] Size `FormatConverter` history to the expected capture block instead of
  always starting at 16,384 frames.
- [ ] Measure L1/L2/L3 misses with PerfView/ETW or VTune before and after each
  layout change.
- [ ] Granular sync is rate/division based, not phase-locked to the transport
  position; a transport-position channel would be needed for bar-aligned grains.
- [ ] Implement an export-only signed provenance manifest (WAV metadata and
  sidecar JSON/signature; optional C2PA).

## Capture, timeline and MIDI

- [ ] Decide whether to keep a saved application source whose process is not
  running when the session loads. Today it is skipped; keeping it faulted would
  need an explicit idle visual state.
- [ ] Add a short capture pre-roll ring so an app that starts playing before its
  session event is processed cannot lose its first few milliseconds. Replaying
  pre-roll in a live monitor path needs a latency decision first.
- [ ] Consider an elevated-only `Win32_ProcessStartTrace` path for instant
  process-start notification; the API requires administrator rights, so it
  cannot be the default for a normal-user app.
- [ ] Decide whether adding a timeline track or changing the loop region should
  be undoable. Both currently clear redo but do not push an undo step.
- [ ] Coalesce track-fader undo snapshots during a long drag; the UI sends at
  50 ms, which can still create many history entries.
- [ ] Live MIDI is still quantized to the earliest graph block; a true sub-block
  scheduler needs a shared playback-time anchor.
- [ ] Raise or batch the 512-event MIDI scheduler scratch for pathological dense
  clips.
- [ ] Bake MIDI walks every note and controller for every block; index the
  sorted event list instead for long, dense clips.
- [ ] Decide whether to raise the 10-minute per-clip cap. Recordings, imports
  and consolidations longer than that are rejected today.
- [ ] Stream pitched/granular clips directly; they rehydrate to the in-memory
  path when pitch is applied.
- [ ] Add an explicit size limit or clear-cache action for
  `%TEMP%\Ruse\audio-cache` if very long sessions fill the temp drive.
- [ ] Consider disk-backed undo snapshots. Metadata could be spilled to
  `%TEMP%\Ruse` and audio rehydrated from `SourcePath`, but undo latency and
  cleanup must be designed first; RAM-aware step trimming is the current
  safeguard.

## MIDI editor and transport

- [ ] Add general multi-device input for more than one keyboard or controller
  port at a time.
- [ ] Add motorized fader, LCD/scribble-strip and meter feedback.
- [ ] Add multi-clip/ghost-note editing and a note-properties panel for exact
  channel/length values.
- [ ] Add scale highlighting, chord tools, humanize, split/join/legato and
  mid-note mute.
- [ ] Add automated component tests for MIDI pointer interactions.

## UI, accessibility and performance

- [ ] Measure pan/zoom CPU and frame time on a real software-rendered WebView2
  profile. The low-effects pass was verified with the demo graph in Chromium and
  a forced `data-perf="low"`.
- [ ] Consider delta telemetry frames or a lower telemetry rate for large
  graphs; the backend still serializes all meters at 10 Hz while active.
- [ ] `Toolbar`/`StatusBar` and settings dialog tabs still receive inline
  callbacks; memoizing them would help status/telemetry-driven App renders.
- [ ] Profile cable physics on a large graph; cap or auto-disable it past a
  cable budget if needed.
- [ ] Split the remaining `App.tsx` shell and `TimelinePanel.tsx`. Both are
  mostly orchestration over already-extracted components and hooks.
- [ ] Run Lighthouse/axe across every dialog and at 80/100/150% scale.
- [ ] Broaden component coverage to `GraphCanvas`, `RuseNode`, `MixerPanel` and
  `TimelinePanel`.
- [ ] Spectrogram phase 3c: reassigned or constant-Q analysis, a higher-rate
  (20-30 Hz) visible-only channel and eager full-snapshot sync. Offscreen
  spectrogram drawing already pauses.

## Speech, lyrics, stems and TTS

- [ ] Lyrics refinement: choose between multiple LRCLIB matches and optional
  Whisper alignment for plain lyrics.
- [ ] Streaming ASR/commit controller: start with Vosk `SetWords(true)` plus a
  `StreamingTranscriptCommitter` (longest-common-prefix stabilization), keeping
  Whisper as the final authority.
- [ ] Word-level dubbing scheduler: needs word timestamps first; add word cues
  and then a clause-level scheduler before per-word time fitting.
- [ ] Evaluate ZipVoice once its checkpoint licence is clarified.
- [ ] Add MOSS-TTS-Nano or Qwen3-TTS VoiceDesign as an optional heavier host.
- [ ] Remove KokoroSharp/PiperSharp after Pocket/Kokoro/VITS latency parity;
  move Piper voices to sherpa-onnx VITS.
- [ ] Strip the demucs host to WAV/raw PCM and remove the unused libnyquist
  codecs.
- [ ] Consider GPU/ONNX inference or a fixed upstream driver for stems; CPU
  separation is several minutes for a full track.
- [ ] Component-test the stem panel. Backend self-tests cover worker capping,
  output naming, model definitions, safe folder names, auto-connect settings,
  frame containment and undo/redo.
- [ ] Add zoom/rotate controls for phone audiogram photos and PDF/TIFF import.
- [ ] Add optional Windows OCR/grid auto-calibration for audiogram photos.
- [ ] Consider a permissively licensed ONNX symbol detector only after a
  consented training-data strategy exists.

## Network chat

- [ ] Keep the chat accept loop responsive when a peer stalls during the 5 s
  handshake, so one connection cannot hold up the next.
- [ ] Encrypt the voice UDP path with its own per-link key; it is still
  plaintext and must stay behind a VPN/tunnel on the internet.
- [ ] Replace the proof-derived key exchange with a PAKE or ephemeral X25519
  handshake if chat is ever exposed beyond a trusted LAN.
- [ ] Add per-address backoff after repeated failed passcodes if chat is ever
  exposed beyond a trusted LAN.
- [ ] Add WAN mode: NAT traversal/relay for chat and voice instead of relying on
  manual port forwarding and a public IP.

## VST3 and quality follow-ups

- [ ] Consider automatic synth detection (behavioral MIDI/audio probe) or a
  class metadata fallback for VST3 instruments; keep the explicit override as
  the escape hatch.
- [ ] Add xUnit coverage for `TrustedPath`, `SafeZip`, redaction, update
  verification, settings/preset validation and the chat handshake.
- [ ] Add `global.json`, locked restore, dependency update automation and
  `SECURITY.md`/`CONTRIBUTING.md`.
- [ ] Profile the graph benchmark allocation anomaly (2-8 MB/s) with
  dotnet-trace/ETW and add an allocation regression gate.
- [ ] Cache convolution IR kernels across routes and overlap-save the noise FIR.
- [ ] Make per-second clock refresh event-driven and allocation-free.
- [ ] Re-run effect CPU budgets and add a large-graph UI trace.
