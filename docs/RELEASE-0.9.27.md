# Ruse 0.9.27

Ruse 0.9.27 expands the effect catalog and hardens the new DSP. It also includes
the graph-mutation locking work that was staged after 0.9.26.

## New effects

- **Dynamic EQ**: three bands with threshold, ratio, attack, release, range and
  Cut/Boost direction. Detection runs per sample and can follow an optional
  sidechain key. Parameter edits are smoothed.
- **Harmonizer**: scale-aware two-voice harmony above a monophonic pitch, with
  Low latency, Balanced, HQ and Formant (Signalsmith Stretch) quality modes.
  It has a Formant control and can take its key reference from the input or a
  sidechain key. The dry path is latency-aligned with the voices, so the default
  dry-plus-harmony mix no longer sounds like a slapback echo.
- **Spring reverb**: dispersive spring-tank model with pre-delay, decay,
  damping, tank size, drip/dispersion, width, mix and level.
- **Leslie / rotary**: separate horn and drum rotors with independent rates,
  crossover, acceleration, Doppler, pan and amplitude movement.
- **Tape saturation**: bias-shaped saturation with tone loss, wow/flutter,
  head bump, compression, drive and output.
- **Granular delay**: overlapping windowed grains with pitch, spread, density,
  feedback, reverse grains, delay, tempo-synced divisions, mix and level.
- Catalog is now 74 built-in effects.

## DSP fixes

- Moog ladder now uses real 2x oversampling instead of running the ladder twice
  at the base rate; its filter coefficients are computed at 96 kHz.
- Exciter, Tape saturation and Moog report their oversampler latency and delay
  their dry path by the same amount, so partial mixes no longer comb and route
  alignment accounts for the effect.
- Compressor detects each channel separately after the sidechain high-pass and
  links them with a max detector, so out-of-phase stereo no longer slips
  through uncompressed.
- Haas widener uses fractional-delay interpolation instead of a rounded tap.
- Plate reverb flushes its tank, diffuser and predelay state on block
  boundaries to avoid denormal spikes during long decays.
- Sidechain ducker releases its remembered key level when the key link
  disappears.
- Tape saturation now blocks the bias/saturation DC offset (previously about
  -0.064 on a 0.5 sine), smooths Tone edits and uses an envelope compressor.
- Granular delay spawns grains sample-accurately, supports a larger grain pool,
  and uses a true dry/wet crossfade.
- Dynamic EQ uses an RMS envelope detector, which reduces low-band ripple.
- Output gain changes are ramped in the direct path; the output drift resampler
  uses cubic interpolation; the MIDI panic path is allocation-free.
- Harmonizer dry/voice/level changes are smoothed.
- Offline bounce clones use synchronous pitch analysis for AutoTune/Harmonizer
  (including nested chains), so rendered takes do not outrun the worker.
- Variable delay changes crossfade; mixer pan/width and upstream gain changes
  are ramped; source/engine underruns and output solo fade instead of cutting.
- Compressor lookahead edits crossfade the delay taps; Exciter/Tape route the
  dry path through a matching oversampler so partial mixes stay phase-aligned.

## Click and dropout fixes

- Live captures prime a 20 ms jitter buffer before the first read and hold it
  near that level, trimming with a 5 ms crossfade. WASAPI discontinuity flags
  also trigger a crossfade.
- Native passthrough uses the same faded subscription: short packets fade to
  silence and back instead of cutting to hard zeros, and stale backlog trims
  fade instead of jumping.
- Engine-ring, endpoint-ring and output drift-resampler underruns now fade out
  and back in. A route start fades in, and exclusive outputs keep at least two
  endpoint periods of buffer (a 5 ms manual setting on a 3 ms endpoint becomes
  8 ms).
- Clock-drift correction waits for a second stable 10 s window, re-seeds from
  an outlier window, and no longer borrows a stale global output ppm. Native
  drift correction therefore no longer engages at route start with values such
  as 990 ppm.
- Tape saturation normalizes its wow read index, so a bad or non-finite
  Wow/flutter value can no longer fault the chain. Pitch shift swaps in a
  freshly configured phase vocoder when Quality or Oversampling changes
  instead of throwing on the next block.
- The GC runs in sustained low-latency mode while routing.
- The capture jitter buffer, exclusive-output safety margin and dropout
  crossfade are now Settings > Audio controls. Capture Auto uses two capture
  packets (a 10 ms packet device gets about 20 ms); the safety margin is added
  to the two-period exclusive minimum; the crossfade applies to every
  starve/trim/resume fade.
- Settings > Audio shows the capture buffer and an estimated internal latency
  (capture + render queue + output buffer + endpoint period). The estimate
  excludes effect latency and device/hardware time.
- Direct low-latency mode now keeps the engine render queue configurable;
  only the separate output pump buffer is bypassed. The settings text and the
  latency overview reflect the actual stages instead of calling the whole
  queue bypassed.

## Graph and diagnostics

- Graph mutation, snapshot compile and the snapshot swap are serialized, and
  parallel-send wrappers are built per snapshot instead of mutated on the live
  modifier.
- Parallel send changes apply to the running snapshot without a recompile.
- Mixer input settings are written through the graph so the compiled snapshot
  and saved state cannot diverge.
- Added a graph mutation/compile race regression and a parallel-send live-update
  regression.
- Effect names, parameter labels and choice options are localized in the Web UI
  catalogs.

## Validation

- 0-warning build.
- Regression: 19/19.
- Effects: 74/74.
- DSP: 59 checks, including Harmonizer dry/formant alignment and sidechain key
  math, Dynamic EQ boost and sidechain detection, granular feedback/reverse,
  Tape DC offset and controls, and an oversampled-saturation alias comparison.
- Locale parity: 1,390 entries per locale.
