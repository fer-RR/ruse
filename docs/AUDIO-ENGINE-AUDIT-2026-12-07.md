# Audio engine audit — 2026-12-07

Historical audit. The fixes landed in 0.9.38-0.9.43; open follow-ups are in
`docs/BACKLOG.md`.

Scope: output pump, graph render queue, native passthrough, live-capture jitter
buffer, WASAPI exclusive/shared setup, underrun response, the audio optimizer
and the Audio settings UI. This pass was triggered by intermittent pops after a
few seconds of clean playback.

## Evidence

Local `settings.json` at audit time:

```json
"ExclusiveOutput": true,
"PreferNativePassthrough": true,
"AudioAutoMode": false,
"LowLatencyMode": false,
"AudioBlockSizeMs": 5,
"OutputBufferMode": "balanced",
"CaptureBufferMode": "auto",
"CaptureBufferMs": 5,
"CrossfadeMs": 2,
"EngineCushionMode": "auto",
"ElasticRing": false,
"ClipGuard": false
```

Log excerpt from a real route:

```
21:17:21  exclusive WASAPI stream opened at 3 ms
21:17:41  native passthrough 48000 Hz, 2ch -> 2ch, processors=0
21:18:01  native clock drift 27.2 ppm; enabling drift resampler
21:18:02  underrunning; adding 4 ms  (step 1/3)
21:18:04  underrunning; adding 8 ms  (step 2/3)
21:18:05  underrunning; adding 12 ms (step 3/3)
21:19:00  native clock drift 20.0 ppm
21:19:11  underrunning; adding 4 ms
21:19:13  underrunning; adding 8 ms
21:19:17  underrunning; adding 12 ms
```

The failure is periodic, starts after the 20 s drift estimate, and escalates in
4 ms steps. That pattern is not random scheduling: it is a feedback loop in the
underrun response.

## Findings

### 1. Engine/native underruns were fed into the output-buffer penalty — high

`OutputNode.RegisterUnderrun` was called for every short read from the engine
ring or a native subscription. It raised `_latencyPenaltyMs`, which increases
`RenderTargetBufferMs`, the **output pump's** queue target.

A higher output target makes the pump pull more chunks from the same engine or
native buffer on each wake. If the source is already starving, that drains it
faster and guarantees another underrun. The log shows the resulting 4 ms ratchet.

Fix: engine/source starvation now logs (rate-limited) and leaves the endpoint
target alone. The render queue grows through the elastic-queue path. Endpoint
starvation is detected separately from `OutputWaveBuffer.StarvedReads` and only
that path raises the output cushion.

### 2. The elastic render queue could never grow — high

`OutputTargetFrames` had:

```csharp
int floor = ...;
int max = floor;
target = Math.Clamp(target, floor, max);
```

`max == floor`, so the queue was pinned at its floor forever. The UI claimed it
would grow after underruns, and the optimizer marked several candidates as
elastic, but no growth was possible.

Fix: the queue can grow by up to three processing blocks above its floor. It
decays one block at a time after 10 s without underruns. Automatic mode now also
uses the elastic path, so a rare late block can raise the queue instead of
leaving the user with recurring pops.

### 3. Output ring capacity was smaller than the allowed target — medium

The endpoint ring was created with 40 ms capacity. Manual output buffering
allows a 40 ms target, and the pump writes 5–10 ms chunks. A target at the top
of the range could overfill the ring and `OutputWaveBuffer.Write` silently
dropped the excess, with no fade.

Fix: capacity increased to 80 ms, leaving room for the target plus one chunk.

### 4. Optimizer "balanced" profiles used a one-block queue — medium

`AudioConfigOptimizer` candidates named "balanced" carried `EngineCushionMs`
equal to one block (5 or 7.5 ms), not two. The 2.5 ms trial was also only 1 s
long, so a profile that passed could still pop under normal desktop load.

Fixes:
- 5 ms balanced now uses a 10 ms queue; 7.5 ms balanced uses 15 ms; 10 ms safe
  uses 20 ms.
- Each trial now settles for 500 ms and measures for 2 s; the UI text reports
  15–20 s.
- The optimizer still tests the default Windows output only. A clean result
  there is not a guarantee for another endpoint.

### 5. Direct low-latency UI reported the wrong queue and capture — medium

The latency summary showed "2 blocks (10 ms)" for direct 2.5 ms mode, but the
controller actually uses one block (2.5 ms). It also displayed the manual
capture value even though direct mode clamps it to 5 ms. The render-queue and
elastic controls remained editable although direct mode ignores them.

Fixed: the summary reports 2.5 ms and the clamped capture value; ignored
controls are disabled in direct mode; the direct-mode description now says it
bypasses the output pump buffer, not the graph render queue.

### 6. Native passthrough is the least resilient output path — setting trap

The active route used native passthrough. That path deliberately bypasses the
graph and therefore the elastic render queue. It has only the capture prefill
and the endpoint target. With a 2 ms dropout crossfade and exclusive 3 ms
output, it has almost no slack for a capture-thread delay.

Native passthrough is still useful for the lowest-latency, same-format route.
For stability, turn it off and let the graph path handle the route.

### 7. Two-millisecond crossfade is the minimum — setting trap

`CrossfadeMs = 2` makes every starvation fade and every jitter-buffer trim very
short. Short fades recover quickly but leave an audible edge, especially on low
frequencies. 5 ms is the default; 10 ms is a better stability setting.

### 8. Stale manual values behind Auto — setting trap

`CaptureBufferMs` is persisted as 5 while `CaptureBufferMode` is `auto`, so the
5 ms value is currently unused. Switching to Manual later silently selects the
click-prone minimum. The same applies to block and buffer values that Auto
overrides. The UI now disables ignored controls, but stale values remain in the
file.

### 9. `AggressiveOutputCushion` was dead state — removed

The persisted flag only affected `RenderTargetBufferMs` when the endpoint
latency was unknown or the period count was zero. Production always supplies
two periods and a real endpoint latency, and `ConfigureAudioEngine` overwrote
the saved value. It was removed from the settings model, DTO, support report,
optimizer, self-tests and locales. Use `OutputBufferMode = "low"` for one
endpoint period.

### 10. Exclusive fallback and low-latency fallback were invisible — medium

Exclusive access can fail and fall back to shared mode; shared low-latency can
fail and fall back to the standard engine. The log now records the shared
low-latency fallback reason. The UI still does not show the mode that is
actually active per output; diagnostics only aggregates a boolean.

## Recommended profiles

### Stable monitoring (first choice)

- Automatic OFF, block 5 ms.
- Render queue 20 ms manual, or Auto with elastic enabled.
- Output buffer Balanced (2 periods) or Safe (3 periods).
- Exclusive OFF, Windows low-latency shared ON (requires a 48 kHz endpoint).
- Native passthrough OFF.
- Capture buffer Auto (20 ms on a 10 ms packet device) or Manual 20–30 ms.
- Dropout crossfade 10 ms.
- ClipGuard ON.
- Expected round trip: roughly 40–55 ms.

### Low-latency exclusive

- Block 5 ms.
- Render queue 15 ms and elastic ON.
- Exclusive ON, safety margin 4–6 ms.
- Native passthrough OFF.
- Capture 20–30 ms, crossfade 10 ms.
- Expected round trip: roughly 20–30 ms.

### Direct 2.5 ms

Only after a clean LatencyMon run and a 10–15 minute soak. It has a 2.5 ms
render queue, no output pump buffer, and no tolerance for a 1–2 ms DPC spike.
Use it for a dedicated audio machine, not for a desktop with GPU/network DPC
activity.

## Diagnostics

- Keep `Show diagnostics` on and watch underruns per minute, render-queue level,
  endpoint starved reads, and clock ppm.
- If `outputTargetMs` keeps rising without endpoint starvation, the wrong knob
  is being turned; after this fix that should only happen for genuine endpoint
  starvation.
- If native clock drift appears and is followed by underruns, test with native
  passthrough off.
- Run LatencyMon for 10–15 minutes on the High Performance power plan. The prior
  local measurements found a 1.33 ms `nvlddmkm.sys` DPC and a network DPC
  warning; either can defeat a 3 ms exclusive buffer.

## Validation

- Build: Debug/Release 0 warnings, 0 errors.
- Frontend: typecheck, locale check, 111/111 tests, build.
- Full regression: 20/20 PASS.

## Remaining at time of audit

- Add per-output engine/endpoint/source underrun breakdown to diagnostics.
- Show the actual WASAPI mode and fallback reason per output in the UI.
- Add a longer optimizer confirmation pass and an optional routed-graph phase.
- Consider a native-passthrough prefill target separate from the graph capture
  target.
- Re-test the real Realtek exclusive/native route after the underrun-response
  fix.
