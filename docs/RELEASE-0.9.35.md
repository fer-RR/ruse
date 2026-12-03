# Ruse 0.9.35-rc.1

Ruse 0.9.35 implements the first five audio-engine cache/CPU findings, smooths
high-polling drags with animation-frame coalescing, removes the remaining
per-drag scan in the route hint, and applies the timeline/MIDI audit fixes.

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
- Node gain/mute/color deltas no longer rebuild every React Flow node. Only a
  structural graph revision remaps nodes, while deltas update the affected
  flow node directly.
- MIDI/automation parameter bursts are applied in one animation frame, and
  unchanged parameter objects keep their identity so only the row that changed
  re-renders. MIDI-mapped gain publishes its display state on the 10 Hz
  telemetry tick instead of once per controller message.
- Edge colors and native labels use a cached node lookup, so gain deltas do not
  rebuild every cable. Node glow, shadows and transitions are suspended while
  dragging, keeping the moving node on the compositor.
- Position changes that round to the node's current position are discarded.
  With Snap to grid enabled, sub-cell pointer movement no longer causes a React
  Flow update or paint.
- VST3 instruments now drive cable and node activation from their own rendered
  output. Modifier telemetry previously only followed upstream sources, so a
  generator instrument connected straight to an output stayed visually dark.

## Cache research

`docs/AUDIO-CACHE-REVIEW-2026-12-02.md` covers the next cache candidates:
struct-of-arrays for output contributions and node inputs, hot control
snapshots/false-sharing padding, resampler history sizing, and a PerfView/ETW
measurement plan.

## Long timelines

- Saved projects now load each unique source file once and share the result
  between clips that reference it. Duplicated sections, loops and reopened
  sessions no longer multiply load time or decoded memory by the clip count.
- The undo budget now counts only arrays that are kept alive solely by history.
  Audio that is still in the live project is already in RAM and no longer
  evicts every undo step once a multitrack project grows past the history cap.
- The timeline scroll range is no longer capped at 16,000 px, so long songs
  can still use the normal zoom levels for precise editing. The canvas remains
  viewport-sized and only draws visible clips.
- Current limits are the 10-minute per-clip cap and the 20,000-note
  per-clip MIDI cap. Audio files longer than 30 seconds now use the disk
  streaming cache described below instead of staying fully decoded in RAM.

## Timeline transport

- Playback now stops when the playhead reaches the last clip instead of
  running silently forever. Only the transport stops, so delay, reverb and
  other effect tails keep ringing. The end position is cached per track and
  checked on the existing 100 ms UI tick.
- Pressing Play after the end starts the timeline over from zero. Loop ranges,
  the metronome, and recording modes keep the transport running past the last
  clip.
- Space toggles the timeline transport from the canvas or the transport buttons.
  Other buttons, links and checkboxes keep their normal Space behavior.
- Audio settings now group manual controls under Processing, Output buffer and
  Render queue, and the exclusive safety margin sits next to Exclusive output.

## Hybrid disk streaming

- Source files longer than 30 seconds are decoded once into a 48 kHz stereo
  float PCM cache under `%TEMP%\Ruse\audio-cache`, keyed by source path, size
  and write time. The cache is reused on later loads and across sessions.
- Playback reads 4096-frame blocks through a background prefetch worker and a
  bounded in-memory block cache. The audio callback never touches disk; a live
  miss renders silence for that block, while the UI prefetches upcoming clips
  and loop points. Offline bounce and consolidation wait for blocks instead.
- The PCM cache is capped at 2 GB. Cache handles and blocks are released when
  no live or undo/redo clip still references a source, and project loading now
  stages the timeline decode before replacing the current graph, so a memory or
  disk failure leaves the current session intact. Play waits briefly for the
  first streamed block instead of starting with a silent block.
- Short clips stay fully in memory. Clips with pitch or clip-pitch automation
  keep the full decode, and normalize/reverse/stretch rehydrate a streamed clip
  before editing it.
- Cache creation checks free disk space and falls back to the in-memory path if
  the cache cannot be written. Caches are derived data and are cleaned from
  `%TEMP%\Ruse` after a day.
- Current limits are the 10-minute per-clip cap and the 20,000-note per-clip
  MIDI cap.

## Memory safeguards

- Timeline undo limits are recalculated from available RAM every ten seconds
  (1/8 of free memory, clamped to 64-512 MB, with 25 or 50 steps). Dropping
  steps is immediate, and generated audio files that only the dropped history
  referenced are pruned instead of leaking on disk.
- Loading a project estimates its decoded-audio size first and refuses a load
  that would need more than half of the currently available memory, with a
  clear message. Streamed clips are not counted as decoded RAM.
- Adding an audio clip checks the live decoded-audio budget; duplicating a clip
  that already shares its samples remains cheap.
- Offline bounce reuses the in-memory audio arrays from its snapshot and skips
  peak computation, so bouncing no longer decodes the whole song a second time.
- On startup, stale files under `%TEMP%\Ruse` older than one day are removed.

## WASAPI on Windows 10

- Exclusive output now uses the device minimum period rather than the
  shared-mode engine period, avoiding an unnecessary exclusive-to-shared
  fallback on devices whose periods differ.
- Shared latency probing checks `IAudioClient3` support before querying the
  engine period, so pre-1607 Windows 10 builds fall back to the device default
  period without a failed COM call. Standard shared output now targets that
  default period; only the low-latency path uses the engine minimum.
- Added an optional **Raw WASAPI output** setting. It requests an `IAudioClient2`
  raw stream to bypass Windows audio enhancements and automatically falls back
  to normal output when the device rejects it.
- On Windows 10, starting routing warns when a shared output endpoint is not
  48 kHz while low-latency WASAPI is enabled, with the Windows Sound settings
  path to change the default format.
- `docs/WASAPI-WINDOWS10-2026-12-02.md` records the API matrix, capture paths,
  low-latency sample-rate requirement, the build-20348 per-app capture limit,
  and the category/default-routing/polling options that are not exposed.

## Validation

- Debug build: 0 warnings, 0 errors.
- Regression: 19/19, including the converter, mixer-group, timeline,
  streamed playback/bounce and transparency checks.
- Web UI: 94/94 (17 files) and TypeScript with no errors.
- Dev-browser drag: node still moves, no console errors.

## Timeline/MIDI audit

- MIDI clock tempo updates bypass undo history and still update the timeline
  and processors at 4 Hz, but the full project snapshot/post is throttled to
  once a second.
- MIDI device reconnects use a case-insensitive device-name match, including
  when settings decide whether to reconfigure the input.
- Restored MIDI bindings clamp their channel and event number, with the NRPN
  14-bit address preserved.
- Timeline MIDI scheduling is gated on the same condition that panics a
  closing track gate, so a fader moved to zero cannot restart notes during the
  fade and leave them held.
- NRPN data entry is tracked per channel with a one-second timeout; a stale
  NRPN selection no longer swallows CC 6/38 as plain controller messages.
- MIDI clock and transport callbacks isolate per-plugin failures so one
  removed node cannot skip the remaining targets or the timeline transport.
- The MIDI editor keeps nudged controller/pitch points at `length - 1`, where
  the engine retains them, instead of at the clip end.
- Track add and loop-region undo policy, fader history coalescing, the
  dense-MIDI scratch limit and the MIDI bake event scan are recorded in the
  backlog rather than changed without a product decision.
