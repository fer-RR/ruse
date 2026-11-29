# Ruse 0.9.26

Ruse 0.9.26 hardens audio routing, VST3, timeline playback, MIDI, diagnostics,
storage and the update path. It includes the timeline instruments/MIDI and
effects work from 0.9.25.

## Audio and VST3

- Fixed the in-process VST3 feedback loop and the isolated-host teardown race.
- Completed stereo frame alignment across source subscriptions, network input,
  the output engine ring and pitch analysis.
- Network input re-primes its jitter buffer after an underrun or target increase.
- VST3 UI/device MIDI producers are serialized; render-thread MIDI stays
  lock-free.
- VST3 MIDI event buffers are preallocated instead of allocated on the render
  thread.
- Process-loopback capture reuses its converter when only the sample
  interpretation changes.
- The output pump continues to wait for real endpoint consumption instead of
  polling.

## Timeline and MIDI

- Cross-track clip moves now refresh both playback snapshots.
- Offline bounce/freeze refreshes converted generator tracks.
- Range bounce stops timeline content at the selected end and only renders the
  effect tail.
- Loop wrap panics only the wrapped generator track.
- Seek and stop reset clip playback on the render thread.
- MIDI recording maps device timestamps to the transport clock instead of
  block-quantizing notes.
- Equal-offset MIDI events order note-off before note-on, then CC, then bend.
- Split and duplicate preserve the clip loop flag.
- Undo/redo release popped history arrays and metadata.
- Count-in honors the time-signature denominator.
- Left-edge resize cannot cross the source start.
- Timeline hit-testing includes horizontal scroll; the automation context menu
  replaces immediate deletion.
- The timeline master meter now uses the same 80 ms smooth transition as the
  other meters.

## Diagnostics and UI

- Fixed telemetry frames being rejected when optional spectrum, waveform or
  spectrogram arrays were `null`; this left the diagnostics node showing zeros.
- Source nodes now show separate `CAP` and `BUF` diagnostics beside `IN`.
- Hidden spectrum views stop their animation frame loop.
- Sidebar library rows use group semantics instead of a button role containing
  other buttons.
- Telemetry keeps stable snapshot and meter identities when values are
  unchanged.
- Control API rate limiting now has separate pre-auth and token-scoped buckets.
- Network chat uses a 12-character base32 pairing code.
- Chat uses per-instance DOM IDs and validates incoming state.
- Language loading retries once before falling back.

## Security, storage and updates

- Control WebSocket messages are capped at 64 KB.
- Storage roots reject UNC paths and junctions/reparse points.
- Sample imports require a trusted local path.
- Frozen-proxy manifests write atomically and corrupt manifests preserve orphan
  trash for recovery.
- Update downloads and ZIP extraction have byte and entry caps.
- The support-report file override is honored only in Debug builds.
- The control API token is fetched on demand instead of being included in every
  settings payload.

## Packaging and signing

- Added `PRIVACY.md` and `docs/CODE-SIGNING.md`.
- Added centralized product/version metadata and a SignPath-ready GitHub
  Actions release workflow.
- The published package no longer includes the test-only Silero VAD speech
  sample.
- Free code signing provided by SignPath.io, certificate by SignPath Foundation.
  The package remains unsigned until the first SignPath signing request is
  approved.

## Defaults and licensing

- Kokoro is the default TTS model (MIT wrapper / Apache-2.0 model). Supertonic
  (OpenRAIL) and Piper (GPL/per-voice) remain opt-in.
- Remaining NAudio dynamics/modulation effects were reviewed and kept.

## Validation

- 0-warning build.
- Regression: 19/19.
- Web UI: 92/92.
- Effects: 68/68.
- Locale parity: 1,301 entries per locale.
