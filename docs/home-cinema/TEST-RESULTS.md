# Test results

| Date | Commit | Where | Total | Passed | Failed | Notes |
|---|---|---|---|---|---|---|
| 2026-12-14 | 0155ef2 (main, baseline) | Linux container, .NET 10.0.116 | 502 | 500 | 2 | see KNOWN-ISSUES |
| 2026-12-14 | 1f8f068 (save point) | Linux container, .NET 10.0.116 | 608 | 607 | 1 | SilenceFill timing test, pre-existing |
| 2026-12-14 | 205f7b6 | Linux container, .NET 10.0.116 | 619 | 618 | 1 | SilenceFill timing test, pre-existing; 118 Home Cinema tests |
| 2026-12-14 | b56ef36 + docs | Linux container, .NET 10.0.116 | 645 | 645 | 0 | 143 Home Cinema tests; the SilenceFill timing test passed this time |

Hardware results: HARDWARE-TESTS.md. On the PC the WASAPI render, multichannel loopback, format probe, microphone
capture and both windows ran.
| 2026-12-14 | 01a30dc | Windows 10 22H2, owner's PC, .NET 10 SDK | 645 | 645 | 0 | first run on Windows |
| 2026-12-14 | 964f119 | Windows 10 22H2, owner's PC | 646 | 646 | 0 | |
| 2026-12-14 | 428b590 | Windows 10 22H2, owner's PC | 651 | 651 | 0 | three presets, stereo on all speakers |
| 2026-12-22 | 0.3.1 build (both fix branches) | Windows 10 22H2, owner's PC | 1109 | 1109 | 0 | run in three parallel parts |
| 2026-12-23 | 0.3.5 (feature/auto-music-everywhere) | Windows 10 22H2, owner's PC | 1113 | 1113 | 0 | run in four parts, two at a time |
| 2026-12-23 | 0.3.7 (feature/reliable-delays) | Windows 10 22H2, owner's PC | 1141 | 1141 | 0 | run in four parts; 0.3.6 measured with a real microphone, see HARDWARE-TESTS |
| 2026-12-23 | 0.4.0 (feature/two-modes) | Windows 10 22H2, owner's PC | 1144 | 1144 | 0 | run in four parts |
