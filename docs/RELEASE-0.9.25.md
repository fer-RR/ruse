# Ruse 0.9.25

Ruse 0.9.25 brings instruments and MIDI clips to the timeline, rewrites the
audio settings page around explicit optional and effective values, adds
spectrogram quality and history controls plus a physical Doppler effect, and
lands a large performance, reliability and accessibility pass.

## Timeline instruments and MIDI

- Drop a VST3 instrument on the timeline as a generator track. Clips on the
  track gate the instrument and route it into the graph.
- `Record take` records the instrument's processed output, compensates the
  latency the plugin reports, adds a `<name> take` audio track and bypasses the
  live instrument.
- `Record MIDI` captures what you play on the selected controller into a MIDI
  clip on the instrument track.
- The piano roll draws, moves and resizes notes, snaps and quantizes them,
  multi-selects, duplicates and deletes, edits velocity and auditions notes,
  with undo/redo and an unsaved-changes guard.
- MIDI clips persist, split, trim, duplicate, copy and paste, and follow the
  timeline loop. Playback is scheduled per block from a cached event list with
  loop-aware chunking and a panic at each loop wrap.
- Recording captures every CC and 14-bit pitch bend with value thinning. Edit
  Pitch bend, Mod (CC1), Volume (CC7), Expression (CC11) and Sustain (CC64) in
  a controller lane. Hardware pitch bend reaches VST3 instruments correctly and
  panic resets it.
- Turn on `Before record` to start audio takes, MIDI takes and the timeline mix
  recorder after the metronome count-in. It follows the meter and can be
  cancelled from Stop, Pause or Clear.
- `Bake MIDI to audio` renders a MIDI clip offline through an isolated VST3
  host with plugin latency compensation.
- Preset reload remaps instrument generator tracks and automation targets to
  the recreated modifier nodes.

## Speech and dubbing

- A new `Speech latency` setting adds a `Dubbing (faster)` profile. It shortens
  the VAD hangover and maximum segment and gives speech models a tighter thread
  budget so ASR, translation and TTS do not compete for every core.
- The isolated Supertonic host now stays loaded between clauses and speak
  commands. Selecting the model warms it in the background.
- Qwen translation uses the previous source and translation as context.
- `ruse.log` records ASR, translation and TTS timing, including first-clause
  latency.

## Effects

- Added **Plate reverb**, a diffused and modulated feedback-delay-network tank
  with predelay, size, decay, damping, diffusion, modulation, width and mix.
- Added **Doppler**, a physical pass-by built on a Catmull-Rom fractional delay
  line, distance gain and equal-power pan. Elevation sets the pass-by height,
  Air absorption removes more high frequencies with distance, and Free 3D mode
  uses Position/Velocity from a listener at the origin.
- The **Compressor** now has soft knee, peak/RMS detection, a sidechain
  high-pass, optional lookahead and per-sample smoothing for threshold, ratio,
  knee, makeup, mix, sidechain HPF and detector changes. Old presets still load.
- Added **RNNoise**, a neural voice-noise suppressor with a dry/wet mix and
  10 ms frame latency.
- Added **Pitch shift (Stretch)** using Signalsmith Stretch, with pitch, formant
  and mix controls. Timeline clip stretching now uses Signalsmith Stretch
  directly, with the phase-vocoder resample path as a fallback.
- Added optional **DeepFilterNet3** full-band speech cleanup. The runtime and
  model are downloaded separately, pinned by SHA-256.
- The built-in catalog is now 68 effects.

## Settings and audio

- Audio settings are split into focused components. Labels and help text now
  distinguish optional settings from the values actually in effect, and all
  settings toggles stay right-aligned.
- The audio page shows a latency overview with configured values while routing
  is stopped and measured values while it runs.
- `Prefer native passthrough` is applied per cable, explained in the UI, and
  turned off automatically when a route is no longer native-safe. Analysis nodes
  are rejected from native chains.
- The `Isolate VST3 plugins` setting is editable again; `settings.json` honours
  `IsolateVst3`, and new VST3 nodes use the selected mode.
- `Test and apply` explains that it measures the default Windows output and
  applies the most stable profile.
- Timeline bounce output lists only outputs on the current canvas and flags a
  saved output that is unavailable.
- A translation glossary edit is saved when the dialog closes, the translation
  summary follows the selected provider, and the glossary is disabled for OPUS.

## Spectrogram and visualizers

- Spectrogram quality modes **Standard**, **High** and **Ultra** use 4096,
  8192 and 16384-point windows with 256, 512 and 1024 bands.
- Configurable column history: 128, 256, 512 or 1024 columns. The 512 and 1024
  band views are taller.
- Analysis uses the MIT **FftFlat** real FFT, Blackman-Harris windows for the
  higher modes, and a floor down to -140 dB.
- Telemetry sends base64 byte deltas instead of JSON integer arrays, and the UI
  renders through WebGL2 with a Canvas2D fallback and linear vertical
  filtering.
- Window seconds, band count and capacity in telemetry now report real values.

## Performance and reliability

- The output pump waits for the endpoint to consume audio instead of polling
  around the cushion target. A mic-to-speaker route dropped from about 24% of a
  core on the pump thread to about 2%.
- The network sender now queues packets on its own thread with an adaptive
  8/16-packet queue, so the audio thread no longer blocks on `Send`.
- Source drift estimation starts on the first delivered packet, which removes
  a false clock error at capture start, and the drift resampler is prepared
  ahead of time.
- The timeline playhead moved to an external store, the timeline panel is
  memoized, and the canvas is viewport-sized with culling, a DPR cap and
  requestAnimationFrame viewport tracking.
- The mixer no longer carries a profiler readout, and mixer memoization is
  stable.
- Self-test and latency self-test code is split into focused partial files, the
  stylesheet is split into ordered section files, and telemetry moved to its
  own controller partial.
- A root error boundary keeps the shell recoverable, and incoming WebView
  payloads are validated before they reach reducers.
- VST3 MIDI queue and routing-stop failures now log warnings instead of being
  silently swallowed, and VST3 invalid state reports the reason.

## Accessibility and interface

- Chain and MIDI dialogs are labelled modals that restore focus when closed.
- Mixer inputs expose labels and pressed states; parameters expose
  `aria-valuetext`; graphic EQ and hearing profile bands have per-band sliders;
  MIDI controller and pitch points support keyboard editing.
- The timeline intro suppresses global shortcuts, and transcript and
  translation text use a polite live region.
- Sidebar ordering, search, labels and mojibake were fixed, along with
  translation and transcription placeholders, welcome locale loading,
  diagnostics graphs, route-check advice and the timeline dock fit.
- Media, support, Vosk and common UI text were translated across all eight
  locales, with a documented language-neutral allowlist in the locale checker.

## Fixes

- Network chat rejects a second owner and no longer clears another node's
  history; the setup UI is gated by ownership.
- Route check handles network outputs and disabled links.
- Timeline clip gain and length state, the bounce output list, spectrogram
  clearing and stale textures, and duplicate sidebar sections were fixed.
- The noise profile shows Clear when only a profile name is present.
- The hearing profile wording, reset and clear behaviour were corrected.

## Packaging and project

- Removed the test-only Silero VAD speech sample from the published package; the
  self-test now uses a synthetic frame.
- Added `PRIVACY.md`, `docs/CODE-SIGNING.md`, product/version metadata for all
  projects, and a GitHub Actions release workflow prepared for SignPath
  Foundation signing.
- Free code signing provided by SignPath.io, certificate by SignPath Foundation.

## Validation

- 0-warning build.
- Regression: 19/19.
- Web UI: 87/87.
- Effects: 68/68.
- Locale parity: 1,298 entries per locale.

Manual device-level checks still pending: Plate reverb, compressor, RNNoise,
Stretch and DeepFilterNet listening tests, and the timeline pointer pass at a
workable window size.
