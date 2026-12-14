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
Done since the last handoff: `HomeCinemaRuntime` (capture → engine → master device, other devices through
`DeviceClockBridge`), `HomeCinemaForm` (tray menu → "Home Cinema…": source, device per profile output, preset, start/stop,
volume, mute, channel test, profile load/save in `%AppData%\WireSnd\homecinema.json`), texts in 5 languages.

1. **Device latency in the window**: numeric "delay, ms" per device feeding `OutputDevice.LatencyMs` (engine aligns
   devices from it; needs a restart of the runtime, like a preset change).
2. **Format report**: show `WasapiFormatProbe.Probe` per device in the window (copy-to-clipboard for HARDWARE-TESTS.md).
3. **Native multichannel source**: `WasapiMultichannelLoopbackCapture` reporting the real mask, so 5.1/7.1 games/films
   are not reduced to stereo; the runtime currently assumes a stereo source (`ChannelLayout.Stereo`).
4. **Frequency Router editor**: list of links (add/edit Send/Redirect/Suppress with Hz/dB fields), then a log-frequency
   plot from `RouteGraph.Response`, undo/redo, A/B.
5. **Multiroom guard both ways**: the window refuses to start while Multiroom source/speakers are on; the main window
   does not yet refuse Multiroom while Home Cinema runs (`MainForm.Tray.cs`, `homeCinema.Running`).
6. **Different device sample rates**: the runtime reports an error when a device is not at 48 kHz; a per-device
   resampler would remove that limit.
7. **Calibration (stage 7)**: impulse + microphone measurement of per-device latency.
8. **Virtual input (stage 6)**: research only; no driver installation without the owner.

## Owner's hardware checklist (cannot be done in the cloud)
- Run `WasapiFormatProbe.Probe` on Realtek and on the TV endpoint; record results in HARDWARE-TESTS.md.
- Channel test: confirm Realtek channel order FL FR RL RR (profile marks it unverified).
- Check dropouts at the IAudioClient3 minimum period; if any, set a period floor (e.g. 5–10 ms).
- Compare reported vs measured TV latency; set `LatencyMs` per device.
