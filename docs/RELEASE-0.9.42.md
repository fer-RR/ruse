# Ruse 0.9.42

Ruse 0.9.42 is a startup-path release: the audio engine no longer waits for the
web UI, device enumeration or background watchdogs before it can start routing.

## Startup path

- Routing now starts as soon as the saved session is restored, before catalog
  refresh, device notifications, the app-session watcher, MIDI setup and the
  first UI publish. A slow WebView2 or busy dispatcher can no longer hold back
  the audio engine.
- Removed the `ApplicationIdle` dispatch gates around launch routing; the
  engine start is requested directly and the startup yield is `Background`
  priority.
- Added lightweight `[startup]` trace lines to `ruse.log` covering controller
  construction, WebView2 creation, UI ready wait, session restore, routing
  request, catalog refresh, MIDI initialisation, UI publish and control server
  readiness. They make a slow launch easy to locate without any extra
  diagnostics overhead while audio is running.

## Validation

- Release and Debug builds: **0 warnings, 0 errors**; typecheck, locale check
  and production build clean.
- `--web-test`: **PASS**.
- Warm launch on the test machine: ~1.52 s from launch to graph rate and
  ~1.95 s to ASIO running (previously ~1.7 s to graph rate). The slow
  2026-12-16 launch (12.2 s) was traced to logon contention plus the old
  `ApplicationIdle` gate; cold-logon confirmation is listed in the backlog.
