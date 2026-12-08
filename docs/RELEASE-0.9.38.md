# Ruse 0.9.38

Ruse 0.9.38 fixes intermittent clicks in low-latency mode when the capture
buffer was set below the capture packet size.

## Low-latency capture fix

- The manual capture target now has a floor of one capture packet plus one
  graph block, with 50% packet headroom. A 5 ms target on a 10 ms WASAPI
  packet is raised to 15 ms instead of letting the ring run dry between
  packets.
- System loopback passes the buffer it actually requested (10 or 20 ms) to the
  capture policy instead of always assuming 10 ms.
- ASIO manual capture uses the same packet-aware floor.
- The log records when a target is raised, for example:
  `Capture buffer for '...' raised from 5 ms to 15 ms to cover one 10 ms packet.`
- Added a `capture buffer floor` regression.

This trades roughly one packet of extra latency for continuous audio. A 5 ms
jitter buffer cannot cover a 10 ms packet without periodic fade-outs.

## Validation

- `--web-test` passes, including the new capture-buffer floor check.
- Debug and Release builds with analyzers: 0 warnings, 0 errors.
