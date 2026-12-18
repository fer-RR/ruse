# Ruse 0.9.43

Ruse 0.9.43 is an audio-quality, latency and stability release. It makes the
graph-rate work from 0.9.41/0.9.42 correct across the DSP chain, cuts isolated
VST3 handoff latency, fixes speech sessions stopping after Clear, recovers from
WebView2 crashes instead of showing a blank window, and keeps framed nodes out
of Tidy up.

## Audio quality and graph-rate correctness

- `SpeechTap` now uses an exact 48 kHz path and a windowed-sinc bridge at 44.1
  and 96 kHz, so speech features stay rate-correct.
- Loudness and Hearing Profile share rate-aware BS.1770 K-weighting. Pitch
  trackers, live analysis workers, the compressor lookahead, noise-profile
  filter/calibration, Doppler, note detection and score workers follow the
  active graph rate.
- RNNoise and DeepFilterNet are bridged to/from 48 kHz at non-48 kHz graph
  rates; the bridge latency is included in `LatencySamples` and dry-path
  alignment.
- Streamed timeline PCM cache keys and limits include the graph rate/version,
  and timeline rendering follows the active rate.
- Output drift resampling uses a 24-tap windowed-sinc resampler with linear
  phase-table interpolation instead of 4-point cubic interpolation.
- Output clock estimation uses `WasapiPlayer.GetPosition` (IAudioClock) with
  QPC timestamped regression through `DeviceClockEstimator`; ASIO and synthetic
  paths keep the frame-clock fallback.
- Capture servo logic moved into `CaptureServoController`; application/system
  targets now match the prefill/capture policy, with convergence and
  no-overshoot tests.
- Render-gap logging ignores intentional idle waits, so diagnostics only record
  real render stalls.
- The DSP test suite was expanded from 92 to **123 checks**,
  including cross-rate loudness, speech, pitch, analysis workers, compressor,
  noise-suppression bridges, cache keys, isolated handoff, capture servo and
  device clock estimation.

## Isolated VST3 latency

- The fixed six-block handoff is replaced by a **12 ms time-based target**
  (`HandoffTargetMs`, configurable 2–50 ms, clamped to 2–12 blocks):
  - 5 ms block: **3 blocks / 15 ms** (was 30 ms)
  - 2.67 ms ASIO block (128 frames): **5 blocks / 13.3 ms** (was 16 ms)
  - 96 kHz / 240 frames: **5 blocks / 12.5 ms**
- Block-size changes (for example ASIO realignment) re-prime the handoff at
  the new geometry. Handoff latency continues to be reported in
  `LatencySamples` for graph PDC; offline rendering reports plugin latency
  only.
- Fixed a render-thread stall in the bounded wait: `SpinWait.SpinOnce()` could
  fall back to `Sleep(1)`, which is ~15.6 ms on the default Windows timer
  resolution. The wait now yields without sleeping. Paced benchmarks show
  ~4.1 µs per isolated `Process` call (p50 3.7 µs) and 0 missed blocks at both
  240 and 128 frame blocks.
- Added paced `--vst3-bench-test` options (`--handoff-ms`, `--block-frames`)
  and `--vst3-hosting-test`. On Focusrite Red 2 EQ ×4, per-plugin isolation
  used 4 hosts / 599 ms startup / 95 MB private (23 MB per instance), while an
  in-process grouped proxy used 347 ms startup and 5 MB of plugin memory
  (~68 MB isolation overhead for four plugins). Per-plugin isolation remains
  the default to preserve independent crash containment.

## Stability fixes

- **ASIO catalog:** an empty driver list is now a valid cached result. With no
  ASIO drivers installed, the empty cache was treated as stale, causing a
  catalog probe and device refresh every ~312 ms.
- **WebView2:** process failures are logged with kind/reason/exit code;
  renderer crashes reload automatically (up to two attempts per minute), and
  navigation failures are handled. If recovery fails, a native WPF panel offers
  **Reload interface**, **Open log** and **Close Ruse** instead of leaving a
  blank window.
- **Transcription/translation speech:**
  - Clear now discards queued and in-flight pre-clear results while new speech
    keeps transcribing/translating. Previously the transcriber captured the
    clear generation once and silently stopped after Clear.
  - Per-chunk exceptions no longer kill the consumer for the rest of the
    session; runtime errors clear when the next chunk succeeds.
  - Silero VAD failures fall back to the energy VAD, speech activity handlers
    are isolated from the VAD loop, and clearing a tap resets Vosk partials and
    barge-in state.
- **Graph Tidy up:** nodes inside frames are left exactly where they are; if
  the tidy layout would overlap a frame, the remaining nodes are placed below
  the frames instead of being pulled into a group.
- **Stem settings:** sample-rate copy now refers to the active graph rate, with
  all nine UI locales updated.

## Documentation and housekeeping

- Refreshed README data-folder lists and stale audit/plan status notes.
- Rewrote the local state/backlog notes; added the LRCLIB lyrics lookup
  disclosure to the privacy policy.

## Validation

- Debug and Release builds: **0 warnings, 0 errors**; typecheck, locale check
  and production build clean.
- Web UI: **Vitest 151/151 passed**.
- `--web-test`: **PASS**.
- Full regression: **20/20 PASS** (`effects` 74/74, `dsp` 123 checks, ASIO
  surface/playback, chat, recording, timeline, MIDI, stems and support).
- Isolated VST3 Red 2 EQ: load/state restore/playback PASS, reported handoff
  latency 720 frames at 240-frame blocks (was 1440).
