# Known issues

- Environment: the agent works in a Linux container. No Windows, no WASAPI, no Realtek / Logitech Z-540 / Samsung TV.
  Nothing device-related has been run. The whole solution (including net48 WinForms) does compile on Linux.
- Baseline on Linux (2026-12-14, branch point `0155ef2`): 502 tests, 500 pass, 2 fail before any change:
  `SilenceFillTests.StalledCaptureThreadLosesNoAudio` (timing) and
  `FindSourceTests.NothingIsAskedWhileTheQuietTimeLastsAndAHintIsAskedAtOnce` (network timing; passes on rerun).
  They are environment-dependent and not related to Home Cinema. CI on windows-latest is the reference.
