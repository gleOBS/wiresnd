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

Also done: per-device delay field (`OutputDevice.LatencyMs`, the runtime adds the bridge delay of non-master devices
itself), "Device formats" button (WasapiFormatProbe report, copied to the clipboard), Multiroom ↔ Home Cinema guard both ways.

Also done: native multichannel source. `WasapiMultichannelLoopbackCapture` keeps 5.1/7.1 (layout from the mask, or
guessed and marked so); the window uses it when the source endpoint has more than 2 channels at 48 kHz, and the old
stereo capture otherwise. Not verified on a device.

Also done: Frequency Router editor (`RouterForm`, button in the Home Cinema window): a table of hand-made links
(From, Action, To, band Hz, gain, invert, delay, mute); `RouteEditing.Rebuild` re-applies bass management and validates
before anything changes; a running engine takes the new graph with its crossfade.

Also done: latency calibration. `LatencyCalibration` (Core, tested with a simulated room) plays a log sweep on the
first channel of each device in turn while a microphone records (`WasapiLoopbackCapture(id, loopback: false)`,
`WasapiDevices.CaptureDevices()`), finds each sweep by FFT correlation and sets every `OutputDevice.LatencyMs`
(the bridge delay is taken out because the runtime adds it). Window: microphone picker + "Measure delays".
Nothing is applied unless every device was heard. Not verified on a device.

1. **Router extras**: per-link filters (PEQ/shelves) in the table, log-frequency response plot from
   `RouteGraph.Response`, undo/redo history, A/B, bass-management settings (small speakers, crossover) in the window.
2. **Different device sample rates**: the runtime reports an error when a device is not at 48 kHz; a per-device
   resampler would remove that limit.
3. **Virtual input (stage 6)**: research only; no driver installation without the owner.

## Owner's hardware checklist (cannot be done in the cloud)
- Run `WasapiFormatProbe.Probe` on Realtek and on the TV endpoint; record results in HARDWARE-TESTS.md.
- Channel test: confirm Realtek channel order FL FR RL RR (profile marks it unverified).
- Check dropouts at the IAudioClient3 minimum period; if any, set a period floor (e.g. 5–10 ms).
- Run "Measure delays" with a microphone at the listening place; compare with a clap test by ear.
- Measure per-channel delays too if the Z-540 rear and front differ (the calibration uses the first channel of each device).
