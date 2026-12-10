# Ruse 0.9.40

Ruse 0.9.40 adds karaoke scoring, queues stem separation, removes route-change
pops, and makes the packaged .NET runtime reproducible.

## Karaoke scoring

- Separate a song first, then press **Sing** on the karaoke player (or the
  microphone button on the lyrics panel).
- Ruse builds a reference melody from the **Vocals** stem and caches it in
  `Documents\Ruse\Scores`; no chart download or online melody analysis.
- The score is 60% pitch, 25% rhythm and 15% expression.
- Scoring is octave-independent: the correct pitch class counts in any octave,
  so deeper and higher voices are not penalised. The pitch lane folds the live
  note into the reference octave while the note name keeps the true octave.
- Choose the microphone, difficulty and latency in the score panel. Drag the
  panel by its header to move it; double-click the header to reset its position.
  Focus the header and use the arrow keys for keyboard movement.
- The score runs while the karaoke plays and finalises automatically at the end
  or when **Stop** is pressed. The local best score is kept beside the cache.
- Opening **Lyrics** is optional; it supplies the current line for the panel.

## Microphone detection

- Audio input catalog entries carry their Windows device ID, so the score panel
  can list and start real microphones.
- Opening **Sing** refreshes the device list in the background, picking up a
  microphone plugged in after startup without blocking the UI.
- Physical microphones are preferred over virtual/loopback capture devices.

## Stem separation

- Asking for stems on several file players queues the jobs in request order;
  one separation runs at a time.
- A queued job shows **Queued for stem separation** and can be cancelled
  individually. Cancelling the active job lets the remaining queue continue.
- Changing a queued player's file removes its queued job; deleting a player
  drops its queued job or cancels its active job.
- New stem players are always added stopped, even when **Autoplay file players**
  is on. The original player is muted when its stems are connected; use the
  frame's Play button to start the group aligned.
- Downloading or deleting a model waits until the stem queue is empty.

## Routing and audio

- **Autoplay file players** is respected when routing starts, including
  automatic routing on launch. With it off, file players stay stopped until
  Play is pressed; group Play still starts only the selected players.
- Device-fault recovery still resumes the file players that were already
  playing.
- The first block after an audio graph rebuild fades from the last sample the
  previous graph produced. Connecting or disconnecting a route no longer steps
  the waveform and pops.
- Fixed a startup crash when routing starts on launch.
- Frames have Play/Stop group transport buttons, and Alt/Ctrl-click breaks a
  cable without opening the node menu.
- The lyrics panel is lazy-loaded and movable; lyrics are resolved from local
  files and stem metadata before LRCLIB, with optional word-level highlighting
  when real word timing exists.

## Packaging

- The release workflow installs the exact runtime version declared by
  `RuseDotNetRuntimeVersion` in `Directory.Build.props` and passes that root to
  the package script.
- The package script now fails if the exact shared frameworks or hostfxr are
  missing instead of silently choosing the newest installed .NET 10 runtime.
- Packaged builds share one private .NET runtime between the app and the TTS
  host; this release uses **10.0.13**.

## Validation

- Web tests: **130/130 passed**
- Debug and Release builds: **0 warnings, 0 errors**
- `--web-test`: **PASS**, including stem queue, stopped-stem, route-autoplay and
  graph-boundary fade regressions.
- `--selftest`: sample-accurate software path with no added latency.
