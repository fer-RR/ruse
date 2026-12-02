# Ruse 0.9.28

Ruse 0.9.28 focuses on clean, low-latency monitoring and exposes the buffer
tuning that was previously internal. It includes the 0.9.27 effects pass.

## Monitoring and latency

- Live captures prime a jitter buffer before the first read and hold it near
  that target with crossfaded trims. Auto uses two capture packets: about
  20 ms for a device with 10 ms packets (such as the USB microphone measured
  here), and 10 ms for an endpoint that grants a low-latency period.
- WASAPI `DataDiscontinuity` starts a crossfade instead of joining the gap.
- Native passthrough reads the same faded subscription. Starvation tails fade
  out and back in, and stale backlog trims crossfade instead of jumping.
- Engine-ring, endpoint-ring and drift-resampler underruns fade out and back
  in. Route starts fade in. Exclusive outputs keep at least two endpoint
  periods plus a configurable safety margin.
- Clock-drift correction waits for two stable 10 s windows, seeds from the
  first, re-seeds on an outlier, and no longer borrows a stale global output
  ppm, so native correction no longer engages at route start with values such
  as 990 ppm.
- The GC runs in sustained low-latency mode while routing.

## Audio settings

- **Capture buffer**: Automatic (two capture packets) or Manual 5-60 ms.
- **Exclusive safety margin**: 0-10 ms added above two device periods.
- **Dropout crossfade**: 2-20 ms for every starve, trim and resume fade.
- The latency overview shows the capture buffer, processing block, render
  queue, output buffer, endpoint latency and an estimated internal total.
- Direct low-latency mode keeps the engine render queue configurable and
  reports only the separate output pump as bypassed, matching the engine.

## Effects and DSP (0.9.27 pass)

- Six new effects: **Harmonizer**, **Dynamic EQ**, **Spring reverb**,
  **Leslie / rotary**, **Tape saturation** and **Granular delay**. Catalog is
  74 built-in effects.
- DSP fixes: stereo-linked compressor, real oversampling for Moog/Exciter/
  Tape, fractional Haas delay, plate denormal flushing, Catmull-Rom drift
  interpolation, crossfaded variable delay, underrun fades and smoothed
  graph pan, width, gain and solo changes.
- Tape saturation normalizes its wow read index; a non-finite Wow/flutter
  value can no longer fault the chain. Pitch shift recreates its phase
  vocoder when Quality or Oversampling changes instead of throwing on the
  next block. DSP regressions cover both.
- Graph mutation, snapshot compilation and the snapshot swap are serialized;
  parallel-send wrappers are built per snapshot.
- Effect names, parameter labels and choices are localized.

## Network address

- Network nodes and support reports now advertise the physical, default-route
  LAN address instead of a virtual Hyper-V/WSL/VPN adapter. On the test
  machine this changes the reported address from `172.22.112.1` (Hyper-V
  Default Switch) to `192.168.0.153` (Ethernet).
- The support report lists every usable address with its adapter name, so a
  virtual adapter is visible instead of silently selected.

## Validation

- Debug build: 0 warnings, 0 errors.
- Regression: 19/19.
- Web UI: 92/92 (Vitest).
- DSP: 61 checks; effects: 74/74 (slowest about 0.6 ms per 5 ms block).
- Native-path probe on the local system (capture endpoint to Realtek,
  exclusive 3 ms, muted output, 40 s): 0 short reads, 0 underruns, 0 skipped
  frames, 8 ms effective cushion.
- Graph-path probe (30 s): capture buffer held 10-20 ms with no short reads,
  underruns or skips after the initial block.

The 0.9.22 release remains the previous public download; 0.9.28 is the
cumulative local release for 0.9.23 through 0.9.27 plus these fixes.
