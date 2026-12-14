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
- Every device, the source included, must run at 48 kHz; the runtime reports any other rate instead of resampling.
- The reported WASAPI latency of each device is not added to the alignment automatically; set "Device delay, ms" from a
  measurement (HARDWARE-TESTS.md, test 6).
