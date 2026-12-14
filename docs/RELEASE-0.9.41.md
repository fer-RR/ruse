# Ruse 0.9.41

Ruse 0.9.41 is an audio-engine release: it lowers monitoring latency, stabilises
capture clocks, hardens isolated VST3 hosting, adds multichannel sources and
native multichannel passthrough, configurable graph rates, and a lighter UI.

## Latency and monitoring

- The automatic audio profile now runs the graph at the ASIO device period
  (128 frames / 2.67 ms on the Focusrite) instead of a fixed 5 ms block, and
  sizes the render ring to one producer block plus two device periods. Worst
  output latency at 48 kHz / 128 frames dropped from ~23 ms to **17.9 ms**.
- The elastic ring still grows on short reads and decays back when stable, and
  a measured render-headroom term keeps heavy chains from starving.
- Diagnostics now report the **live** capture-ring backlog instead of the
  configured cap, and the round-trip figure only counts routed sources, so the
  numbers match what is actually heard.

## Capture clock and click fixes

- Process-loopback app capture keeps a 30 ms jitter floor; QPC-only gaps no
  longer trigger a fade, which removes the periodic clicks on real app audio.
- Capture timestamps drive drift correction with a 4 s window, duplicate
  detection, a QPC-only path for process loopback and a stopwatch fallback.
- Drift-resampler activation and deactivation crossfade and seed their history,
  so engaging the correction on a real device no longer steps the waveform.
- **Capture-ring servo:** each live capture now steers its resampler to hold
  the jitter ring at its target (20 ms for application/system loopback, the
  configured buffer for devices). It both drains and fills the ring smoothly,
  stays within ±250 ppm (under half a cent), and replaces the unbounded
  5–24 ms wander with a steady level.
- A full GC runs once before the audio thread starts, removing the ~11 ms
  gen1 pause that used to land on a live route about ten seconds after launch.

## VST3 and MIDI

- The isolated VST3 host worker is event-driven and runs in MMCSS "Pro Audio".
- The host handoff is six blocks deep with a bounded wait when the renderer
  runs ahead, so a late host block no longer punches silence into the synth.
  On the Focusrite this dropped host misses from ~34 per second to zero.
- Instrument handoff latency is no longer charged to other routes, so a loaded
  synth does not push the video route back.
- Output-clock measurement ignores the device-open gap and its startup windows,
  and is clamped to ±200 ppm so a bad first reading cannot bend sources.

## Multichannel and graph rate

- Configurable graph sample rate: 44.1 / 48 / 96 kHz. Automatic follows the
  primary output; a timeline with clips locks the graph to the project rate;
  changing the rate rebuilds the graph from an in-memory preset, recreates VST3
  instances and passes the rate to the isolated host.
- Multichannel sources, phase 0: channel-mask parsing, layout-aware
  5.1/7.1/height downmix, optional LFE low-pass, stereo-pair/mono/surround
  modes, WAV mask preservation and preset persistence.
- Native multichannel WASAPI passthrough for matching 3–8 channel layouts:
  bit-perfect, effects rejected, mono and multichannel covered by a test sink.
- ASIO input opens up to eight inputs; output-only graphs open zero inputs.

## Routing, recording and output

- TPDF dither for 16-bit output, live and off by default; float and 24-bit
  paths are untouched.
- Direct master output, per-output pump periods, and clock-following recorders
  let a recorder run beside a direct/ASIO output without overfilling the ring.
- Exclusive WASAPI direct optimizer candidate with a clock-rate guard, so
  short-running endpoints are rejected instead of winning on latency.
- Session durability: the graph autosaves every 15 seconds when changed, saves
  before hiding to the tray, and saves explicitly before tray Exit.

## Diagnostics and UI

- Diagnostics stay lightweight: computed only while the panel is enabled,
  steady-state allocations removed (reused sets, cached labels, no per-tick
  LINQ), GPU sampled at 1 Hz.
- New deferred log lines help debug sound problems: graph render pauses with
  managed-pause time and GC counts, ASIO callback gaps, renderer wake waits,
  and isolated VST3 block misses.
- The **Estimated drift** readout shows the source clock estimate instead of a
  noisy short-window rate.
- File-player nodes hide advanced controls behind a disclosure (64 elements
  instead of 294); large dropdowns mount options only when opened; the
  spectrum view stops redrawing once settled; the minimap gate and diagnostics
  FPS meter no longer poll in the background; icons share one SVG sprite.

## Validation

- Web UI: typecheck and production build clean; **Vitest 147/147**.
- Debug and Release builds: **0 warnings, 0 errors**; analyzer build with
  `TreatWarningsAsErrors`: **0 warnings, 0 errors**.
- `--web-test`: **PASS** (web parity, graph rate, native passthrough, timestamp
  capture tracker, diagnostics contracts).
- Full regression: **20/20 PASS** — self-test, low-latency, 74 effects, 92 DSP
  checks, sidechain, clip guard, ring, transparency, recorder formats, chain,
  fan-out, converter, modifier, preset, filter, alignment, ASIO surface and
  bench.
- Live Focusrite USB ASIO 128-frame session: 0 underruns / 0 skipped frames,
  0 VST3 host misses, capture-ring servo holding ~20 ms (app) and ~15 ms (mic).
- Package: `Ruse-0.9.41-win-x64.zip` built with the pinned .NET 10.0.13
  runtime, license audit 86 packages / 0 problems, SHA-256
  `6398bb573acf2c0ac0fb7a30e462aa0b98235692bb1ecc6192b9ac2aa1186be2`
  (local build; CI produces its own).
