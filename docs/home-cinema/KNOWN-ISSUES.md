# Known issues

- Environment: the agent works in a Linux container. No Windows, no WASAPI, no Realtek / Logitech Z-540 / Samsung TV.
  Nothing device-related has been run. The whole solution (including net48 WinForms) does compile on Linux.
- Baseline on Linux (2026-12-14, branch point `0155ef2`): 502 tests, 500 pass, 2 fail before any change:
  `SilenceFillTests.StalledCaptureThreadLosesNoAudio` (timing) and
  `FindSourceTests.NothingIsAskedWhileTheQuietTimeLastsAndAHintIsAskedAtOnce` (network timing; passes on rerun).
  They are environment-dependent and not related to Home Cinema. CI on windows-latest is the reference.

## Home Cinema
- `RouterTests.ProcessingAllocatesNothing` failed once in a run against stale binaries (a build had failed); it passed
  on every run since. If it flakes, look at JIT tiering allocations on the first calls before blaming the engine.
- The engine runs at 48 kHz. A source or device at another rate goes through one `RateConverter` at the edge
  (32-tap windowed sinc, > 60 dB SNR in tests); its converter is made on the device's first callback (one allocation).
- The reported WASAPI latency of each device is not added to the alignment automatically; "Measure delays" (microphone)
  or the "Device delay, ms" field sets it.
- The calibration measures the first channel of each device only, and assumes the microphone and the outputs run in
  real time from the moment the sweeps start (it looks for each sweep within −0.2…+1.3 s of its scheduled place).
- Found on the PC 2026-12-14: changing the format of an output in Windows (or losing the device) stopped Home Cinema with
  0x88890004 and it stayed stopped. Now the window waits and starts again by itself every 2 s until it works or Stop is
  pressed. Confirmed on the PC on 2026-12-16 (restarted by itself 2 s after 0x88890004).
- Found on the PC 2026-12-14: the channel test ignored the volume slider. Now it follows it, never above −20 dBFS.
- Found on the PC 2026-12-14: with the source device set to 5.1 in Windows, stereo content (music, browser) played from
  FL/FR only; the TV and the rears were silent, because any 5.1 source was taken as real 5.1. Now FL/FR-only sound for
  1 s is upmixed like a stereo source, and the native channels come back (50 ms fade) when another channel has sound.
  To be confirmed on the PC.
- The Home Cinema window is reached only from the tray menu, and the Frequency Router and the response plot are
  separate windows (docs/codex/TASK.md, phase 2).
- The volume slider is not saved: it is −20 dB after every start of WireSnd.
- If only the Home Cinema window is visible (main window in the tray), an external close request (taskkill, installer)
  hides it instead of closing WireSnd.
