# Test results

| Date | Commit | Where | Total | Passed | Failed | Notes |
|---|---|---|---|---|---|---|
| 2026-12-14 | 0155ef2 (main, baseline) | Linux container, .NET 10.0.116 | 502 | 500 | 2 | see KNOWN-ISSUES |
| 2026-12-14 | 1f8f068 (save point) | Linux container, .NET 10.0.116 | 608 | 607 | 1 | SilenceFill timing test, pre-existing |
| 2026-12-14 | 205f7b6 | Linux container, .NET 10.0.116 | 619 | 618 | 1 | SilenceFill timing test, pre-existing; 118 Home Cinema tests |
| 2026-12-14 | b56ef36 + docs | Linux container, .NET 10.0.116 | 645 | 645 | 0 | 143 Home Cinema tests; the SilenceFill timing test passed this time |

No hardware test has been run yet: see HARDWARE-TESTS.md. Windows-only classes (WASAPI render, multichannel loopback,
format probe, microphone capture, the two windows) are compiled on Linux but never executed.
