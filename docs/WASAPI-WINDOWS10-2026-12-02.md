# WASAPI options on Windows 10 — 2026-12-02

This is a historical audit (0.9.35, 2026-12-02) of the Core Audio paths Ruse
uses on Windows 10, including which API features require a particular Windows
10 build. The graph sample rate is now configurable (44.1/48/96 kHz) as of
0.9.41; shared low-latency still requires the endpoint mix rate to match the
graph rate.

## Output path

`OutputNode.OpenWasapiOutput` uses NAudio's `WasapiPlayer` in these modes:

| Option | Current behavior | Windows requirement |
| --- | --- | --- |
| Shared mode | Event-driven stream, MMCSS `Pro Audio` thread priority | Vista+ |
| Shared low-latency | Requests `IAudioClient3` shared low latency; silently falls back to standard shared mode if the device or format does not allow it | Windows 10 1607+ |
| Raw output | Optional `IAudioClient2` raw stream; bypasses Windows APO/enhancement processing and falls back to normal output if the device rejects it | Windows 8.1+ |
| Exclusive mode | Event-driven stream; uses the device minimum period | Vista+ |
| Low-latency profile | Direct graph callback inside the WASAPI callback instead of the pump buffer | No extra API |
| Buffer sizing | Shared engine minimum period, manual periods, or exclusive safety margin | `IAudioClient3` only for the shared engine period query |

Shared low-latency only engages when the source can be adapted to the device
mix format **without changing the sample rate**. At audit time the engine ran
at a fixed 48 kHz, so a Windows endpoint configured for 44.1 kHz fell back to
standard shared mode. The graph can now follow the primary output rate
(44.1/48/96 kHz), but a manual graph rate that differs from the endpoint still
falls back to standard shared mode. The output logs the NAudio reason and
`LowLatencyActive` reports what was actually granted.

## Capture path

- Microphone/line capture: shared, event-driven, MMCSS `Pro Audio`, with
  `IAudioClient3` low-latency requested when the capture format matches the
  device mix format. Older Windows 10 builds fall back silently.
- System loopback: shared, event-driven, 10 ms buffer with a 20 ms fallback.
  `IAudioClient3` low-latency is not requested because Windows does not permit
  the loopback flag on that path.
- Per-process loopback: requires Windows 10 build 20348+ (Windows 11 or
  Windows Server 2022 in practice). The catalog reports it unavailable below
  that build and recommends system audio or a virtual cable.

## Fixes from the audit

- Exclusive mode now asks for the device minimum period
  (`AudioClient.MinimumDevicePeriod`) instead of the shared-mode engine period.
  The previous value could request a period the exclusive endpoint rejected,
  causing an avoidable fallback to shared mode.
- Shared latency probing now checks `AudioClient.SupportsAudioClient3` before
  calling `GetSharedModeEnginePeriod`. Windows 10 versions before 1607 therefore
  use the device default period without a failed COM call.
- When the low-latency shared toggle is off or unavailable, the standard shared
  path now targets the device default period instead of the engine minimum.
- Raw output is now exposed as an advanced setting. Ruse requests raw mode from
  WASAPI and automatically reopens normal output if the device or driver
  rejects it.
- On Windows 10, routing start now warns when a shared output endpoint is not
  at 48 kHz while low-latency WASAPI is enabled, with the fix path through
  Windows Sound settings.

## Options not exposed

These NAudio/Core Audio options are available but intentionally not surfaced
yet:

- **Stream category** (`Media`, `Movie`, `Communications`, etc.): influences
  ducking and routing policy. The default is left unchanged. (`Pro Audio` is
  the MMCSS task name Ruse already uses, not a WASAPI stream category.)
- **Default-device stream routing** (Windows 10 1607+): follows the Windows
  default output automatically. Ruse binds to an explicit endpoint because the
  patchbay exposes named devices.
- **Polling sync**: event-driven sync is used everywhere; polling can help with
  a small number of broken drivers but is not a good default.

## Practical Windows 10 guidance

1. For shared low-latency output, set the Windows playback device default format
   to 48 kHz (Sound settings → device properties → Advanced).
2. If the low-latency toggle does not change the reported endpoint latency, the
   device/format rejected `IAudioClient3`; standard shared mode is in use.
3. Exclusive mode is the fallback for low latency when shared low latency is
   unavailable, but it takes the device from other applications and needs the
   device to accept 48 kHz.
4. Per-app capture needs build 20348+; system loopback works on earlier
   Windows 10 builds.
