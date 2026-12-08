# Ruse 0.9.37

Ruse 0.9.37 focuses on audio stability, the karaoke stem and the accessibility
pass started in the full application review.

## Stem separation

- The karaoke stem is now built from the original mix minus the vocal stem
  instead of blindly summing the non-vocal stems. This keeps the instruments in
  their original phase, avoids hollow or quiet results with the experimental
  6-source model, detects a reversed vocal polarity, and leaves headroom instead
  of clipping.
- Stem reads are filled block-by-block, so a short file read cannot shift one
  stem against the others.
- Existing `Karaoke.wav` files are unchanged; re-run separation with karaoke
  enabled to generate the corrected file.

## Audio stability

- Effect parameter writes from the UI, control API, MIDI learn and timeline
  automation are queued and applied by the render thread at block boundaries.
- NaN/Infinity in recursive DSP state is flushed, and a failing effect is
  bypassed, restored and retried without disabling the whole chain.
- Runtime latency changes request a background graph rebuild so delay
  compensation is recalculated.
- Direct-mode teardown stops the endpoint callback before clearing buffers;
  ASIO pre-sizes direct scratch and rejects non-48 kHz rates.
- Source-clock refresh is dirty-driven and follows filtered output drift.
- MIDI output uses separate urgent/normal queues, sends outside the output
  lock, and shared VST3 audio carries sequence ids. VST3 unload runs off the UI
  thread, and MIDI recording re-anchors when the playhead jumps.

## Accessibility and UI recovery

- Higher-contrast library subtitles, a 9 px label floor, and 24 px targets for
  ranges, toggles and drag handles.
- Routing and reset-zoom accessible names include their visible text.
- The startup overlay has a 10-second fallback with log, reload and continue.
- The error boundary shows selectable exception details, copies them, opens the
  log and reports the failure to the native log.
- Settings is a lazy chunk, reducing the initial UI bundle.
- Media listbox/menu keyboard navigation, canvas arrow-key nudging and a
  keyboard **Connect to...** picker.
- Responsive mixer overlay below 860 px, and selectable diagnostics text.

## Validation

- 117 frontend tests, typecheck and production web build.
- 66 DSP checks and 20/20 full regression.
- Debug and Release builds with analyzers: 0 warnings, 0 errors.

## Known follow-ups

- Live MIDI remains quantized to the earliest graph block.
- Dedicated elastic/ASIO underrun regressions and hardware soak are still
  pending.
- Lighthouse/axe coverage should be extended to every dialog at 80/100/150%.
