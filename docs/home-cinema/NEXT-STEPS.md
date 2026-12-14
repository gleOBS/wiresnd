# Next steps (handoff for Codex / Claude Code)

Read PROGRESS.md first; do not redo the audit. Rules: work on `feature/home-cinema`, never touch `main`, no merge,
no release, no driver installation. Keep the existing 502 tests green (2 timing tests are flaky on Linux, see KNOWN-ISSUES).

## Build and test
```
# Linux: sudo apt-get install -y dotnet-sdk-10.0   (Windows: .NET 10 SDK)
dotnet build WireSnd.slnx -c Release
dotnet test tests/WireSnd.Tests -c Release --filter "FullyQualifiedName~HomeCinema"   # Home Cinema only
dotnet test tests/WireSnd.Tests -c Release                                           # everything
```

## Exact next tasks, in order
1. **Host wiring (Windows, App)**: new `src/WireSnd.App.WinForms/HomeCinemaHost.cs` that
   - captures the source (existing `WasapiLoopbackCapture` gives 48 kHz stereo; for native 5.1/7.1 a multichannel loopback
     capture is still needed — add `WasapiMultichannelLoopbackCapture` reporting the real mask),
   - opens one `WasapiMultichannelRender` per device of the profile (Realtek = master clock, TV via `DeviceClockBridge`),
   - drives `HomeCinemaEngine.Process` from the master device's render callback,
   - keeps Multiroom and Home Cinema mutually exclusive (a mode switch), restores the system state on exit.
2. **Minimal UI**: a "Home Cinema" window: device list with `WasapiFormatProbe` report, channel test (`ChannelTest`),
   preset picker (`FactoryPresets`), volume/mute, Frequency Router list of links (add/edit Send/Redirect/Suppress with
   Hz/dB fields), save/load profile JSON (`ProfileJson`), warnings from `HomeCinemaEngine.Warnings`. Localise via
   `src/WireSnd.Core/Localization/Strings.*.txt`.
3. **Graph UI extras**: log-frequency response plot from `RouteGraph.Response`, undo/redo, A/B, copy EQ between speakers.
4. **Native capture policy**: honest format display (`ChannelLayout.MaskReported`), downmix 7.1 → available speakers.
5. **Calibration (stage 7)**: per-device latency measurement (impulse + microphone) feeding `OutputDevice.LatencyMs`.
6. **Virtual input (stage 6)**: research only; no driver installation without the owner.

## Owner's hardware checklist (cannot be done in the cloud)
- Run `WasapiFormatProbe.Probe` on Realtek and on the TV endpoint; record results in HARDWARE-TESTS.md.
- Channel test: confirm Realtek channel order FL FR RL RR (profile marks it unverified).
- Check dropouts at the IAudioClient3 minimum period; if any, set a period floor (e.g. 5–10 ms).
- Compare reported vs measured TV latency; set `LatencyMs` per device.
