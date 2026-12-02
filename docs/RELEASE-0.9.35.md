# Ruse 0.9.35

Ruse 0.9.35 implements the first five audio-engine cache/CPU findings, smooths
high-polling drags with animation-frame coalescing, and removes the remaining
per-drag scan in the route hint.

## Audio engine

- **Mixer group cache:** compiled sources and outputs cache group gain, mute
  and solo once per group version instead of hashing a string key in every
  audio block. Group edits and membership changes refresh the cache
  immediately.
- **Shared resampler coefficients:** `FormatConverter` now shares its 63-tap
  coefficient table by cutoff. Each resampling stream keeps only its own
  history.
- **Span resampler writes:** converted output is written into a
  `CollectionsMarshal` span instead of per-sample `List.Add`.
- **Single-pass output metering:** the final finite/clip scan now also
  accumulates RMS; dB comes from the mean square, with one square root per
  channel. Zero-gain contributions with no alignment delay skip the block copy.
- **Idle timeline shortcut:** stopped tracks publish a cached zero block and
  stop clearing/rescanning their block every tick until playback resumes.

## Canvas interactions

- Node position changes are coalesced to one animation frame. Selection,
  dimension and removal changes still apply immediately, and drag stop flushes
  the final position before auto-connect/move handling.
- `RouteHintOverlay` no longer scans every node on every drag frame. Detection
  depends on a stable source signature from the server graph; the hint bubble
  still follows live positions.
- `getCoalescedEvents` was evaluated for the cable preview. The dispatched
  pointer event already carries the newest coalesced position and the preview
  redraws once per frame, so sampling the coalesced list would add work without
  changing the line. The decision is documented in the backlog.

## Cache research

`docs/AUDIO-CACHE-REVIEW-2026-12-02.md` covers the next cache candidates:
struct-of-arrays for output contributions and node inputs, hot control
snapshots/false-sharing padding, resampler history sizing, and a PerfView/ETW
measurement plan.

## Validation

- Debug build: 0 warnings, 0 errors.
- Regression: 19/19, including the converter, mixer-group, timeline and
  transparency checks.
- Web UI: 94/94 (17 files) and TypeScript with no errors.
- Dev-browser drag: node still moves, no console errors.

## Timeline/MIDI audit follow-ups

- MIDI clock tempo updates bypass undo history; manual tempo edits still
  record one.
- MIDI device reconnects use a case-insensitive device-name match.
- Restored MIDI bindings clamp their channel and event number, with the NRPN
  14-bit address preserved.
- Track add and loop-region undo policy, fader history coalescing and the
  dense-MIDI scratch limit are recorded in the backlog rather than changed
  without a product decision.
