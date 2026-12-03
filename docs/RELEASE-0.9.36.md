# Ruse 0.9.36

Ruse 0.9.36 is the first stable release since 0.9.22. It includes the complete
0.9.23–0.9.35 local series plus the application-capture recovery and session
restore framing fixes below.

## Application capture recovery

- New audio-session watcher subscribes to `AudioSessionManager.OnSessionCreated`
  on every active render endpoint. When an application opens a new audio
  session, Ruse retargets a matching source immediately instead of waiting for
  the periodic catalog scan.
- Application sources now watch their process with `Process.Exited`. After the
  old process exits, Ruse starts a scoped 200 ms process-name watch for 30
  seconds, attaches to the replacement, and starts a fresh process-loopback
  stream.
- The watch is bounded and stops on replacement, retarget, or timeout. A closed
  app does not cause an indefinite background process scan.
- Existing app sources reconnect automatically when their process restarts.
  The **Keep app sources connected** setting now controls auto-add and catalog
  refresh frequency rather than whether reconnection is allowed.
- Saved app sources with a missing process name resolve it from a live PID when
  the session loads.

This fixes the common VLC case where opening a short file starts a new process
and the sound had already finished before the old 750 ms–1.75 s catalog scan
reattached it.

## Session restore framing

- A restored session now runs the existing **Fit graph** action after the graph
  has arrived and the canvas has settled. The fit is retried once after layout
  measurement, so an empty startup snapshot or an early render no longer leaves
  the restored nodes off-screen.

## Validation

- Debug build: 0 warnings, 0 errors.
- Regression: 19/19.
- Web UI: 100/100 tests (18 files); TypeScript and locale checks clean.
- Real-session check: launching the build restored the graph framed on screen.
- VLC check: closing one process and opening another reattached the source to
  the replacement PID and opened a new process-loopback capture immediately.

## Remaining limits

- A very short file can still lose its first few milliseconds because the
  session event arrives when the app opens audio. A capture pre-roll buffer is
  recorded in the backlog.
- The scoped process watch covers 30 seconds after an exit. VLC's single-instance
  options remain the most reliable way to avoid a process handoff entirely.
- Voice network audio is still unencrypted UDP and should stay behind a VPN or
  tunnel on untrusted networks.
