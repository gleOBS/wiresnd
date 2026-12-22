# Home Cinema technical report (branch `feature/home-cinema`)

State on 2026-12-14. Written in a Linux cloud sandbox with no Windows and no audio hardware: everything below that
touches a device is **compiled, not run**. No screenshots exist, because the window has never been opened; there is
no mock-up passed off as a screen (spec §28 item 8 waits for the owner's PC).

## What was built
| Area | Code | Status |
|---|---|---|
| DSP core: layouts, biquads, Butterworth/LR/Bessel, crossovers | `Core/HomeCinema/ChannelLayout.cs`, `Filters.cs`, `Crossover.cs` | tested |
| Frequency Router: graph, Send/Redirect/Suppress, compile, crossfade swap | `RouteGraph.cs`, `RouteEngine.cs`, `RouteEditing.cs`, `FilterText.cs` | tested, allocation-free audio path |
| Bass management (LFE policy, small channels, shared Z-540 subwoofer) | `BassManagement.cs` | tested |
| Upmix (6 modes), Night compressor, peak limiter | `Upmix.cs`, `Dynamics.cs` | tested |
| 11 presets, profiles, JSON import/export with checks | `Profiles.cs`, `Json.cs` | tested |
| Engine and runtime: source → engine → master device, ASRC bridges, rate converters | `HomeCinemaEngine.cs`, `HomeCinemaRuntime.cs`, `DeviceClockBridge.cs`, `RateConverter.cs` | tested with mock devices |
| Channel test, latency calibration (sweep + FFT correlation) | `TestSignals.cs`, `LatencyCalibration.cs` | tested with a simulated room |
| WASAPI multichannel render (IAudioClient3), multichannel loopback, mic capture, format probe | `Platform.Windows/*` | compiled only |
| Window "Home Cinema…", Frequency Router editor, response plot | `App.WinForms/HomeCinemaForm.cs`, `RouterForm.cs` | compiled only |
| Texts in en/ru/uk/es/de | `Core/Localization/Strings.*.txt` | key checks pass |

## Reused / changed in existing code
- Reused: `WasapiLoopbackCapture` (new constructor for microphones), `WasapiDevices` (capture list), `AppLog`,
  localization, tray menu, `WaveFormatInfo` (channel mask).
- Multiroom and protocol v2 are untouched. The two modes refuse to run at the same time, in both directions.
- No new NuGet packages or other dependencies; licences stay as in README (Concentus, Costura.Fody; MIT for WireSnd).

## Comparable tools and decisions
See DECISIONS.md (short comparison with Equalizer APO, VoiceMeeter, CamillaDSP, matrix decoders, REW). No code was
copied from any of them; Dolby/DTS algorithms are not used or named in the product.

## Build and tests
- `dotnet build WireSnd.slnx -c Release`: 0 warnings, 0 errors (Linux, .NET SDK 10).
- `dotnet test tests/WireSnd.Tests -c Release`: 645 tests, 645 passed in the last run; 143 of them are Home Cinema.
  Two old timing tests can fail on Linux (KNOWN-ISSUES.md); they failed before this branch too.

## Performance
Not measured on the target PC. Known from tests: the audio path allocates nothing after start (checked by tests);
filters run in 64-bit state. CPU load and dropouts must be measured on the PC (HARDWARE-TESTS.md item 4).

## Known limits
- Engine runs at 48 kHz; other rates go through one rate converter at the edge.
- Calibration measures the first channel of each device only.
- Reported WASAPI latency is not added to alignment by itself; the microphone measurement or the delay field is used.
- No WireSnd virtual device; see VIRTUAL-INPUT.md.
- UI is functional, not polished: no speaker-layout picture, no wizard, no expert matrix view yet.

## Readiness by area (rough)
| Area | Readiness |
|---|---|
| DSP and router logic | high, by tests |
| Windows audio path | unknown until the first run on the PC |
| Window and router editor | usable draft, never opened |
| Latency | method ready, no numbers |
| Independent virtual input | research only |

## Next tasks
See NEXT-STEPS.md. First: run HARDWARE-TESTS.md on the owner's PC (CLAUDE-CODE-HANDOFF.md has the prompt for that).
