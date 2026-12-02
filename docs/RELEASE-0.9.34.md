# Ruse 0.9.34

Ruse 0.9.34 makes the audio settings easier to scan and removes another set
of avoidable UI re-renders. It also includes a written audio-engine review
with the next performance candidates.

## Audio settings

The Audio tab now starts with **Automatic audio settings (Recommended)**.
Automatic uses a 5 ms processing block, a 10 ms render queue and balanced
output buffering.

The section is ordered as:

1. **Automatic** — the recommended starting point.
2. **Latency overview** — what the current profile actually costs.
3. **Direct low-latency mode** — the experimental alternative.
4. **Test and apply** — measures stable profiles on the default output.
5. **Device mode** — shared low-latency, exclusive output, native passthrough.
6. **Capture and stability** — capture buffer and dropout crossfade.
7. **Manual timing** — processing block, output buffer and render queue,
   with a note when Automatic is holding them fixed.

Automatic is now the first control in the engine section rather than an
option buried after the manual timings.

## UI memoization

- The node-only controls no longer re-render on every telemetry tick:
  volume, network input/output, text note, DeepFilterNet, TTS, VST3,
  translator, synth and noise-profile controls.
- `NetworkChat` ignores callback identity and only re-renders when its node,
  port or peer address changes.
- This complements the 0.9.33 canvas isolation and node/edge/frame/timeline
  memoization.

## Audio engine review

The full report is in `docs/AUDIO-ENGINE-REVIEW-2026-12-02.md`. Highest-value
findings:

- Cache `MixerGroupBus` group gain/mute/solo per compiled source/output instead
  of doing string-keyed `ConcurrentDictionary` lookups on every audio block.
- Share `FormatConverter` coefficient tables between resamplers; each 44.1/96
  kHz converter currently builds its own ~258 KiB table.
- Write resampler output into spans instead of per-sample `List.Add`, and
  consider a SIMD 63-tap kernel.
- Merge the repeated finite/clip/RMS scans in `OutputState.Render`.
- Skip timeline track clearing while the transport is stopped and silent.
- Extend the audio optimizer beyond the default-output tone test.
- Evaluate the 96→48 kHz alias figure (−67.8 dBFS) in a listening pass.

No DSP algorithm or audio behavior was changed in this release.

## Validation

- Debug build: 0 warnings, 0 errors.
- Regression: 19/19.
- Web UI: 94/94 (17 files) and TypeScript with no errors.
- Locale parity: 1,414 entries per locale.
- Dev-browser check: the Automatic switch is first, the new sections render,
  and the existing drag/settings behavior is unchanged.
