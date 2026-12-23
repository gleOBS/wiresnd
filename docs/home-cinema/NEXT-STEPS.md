# Next steps (handoff for Codex / Claude Code)

> Historical. The current state and open items are in [STAGE-4-RU.md](../audit/STAGE-4-RU.md).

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
Nothing is applied unless every device was heard. Since then: every speaker separately, three sweeps, a question before
a surprising result, and a way back to the earlier delays (0.3.6).

Also done: rate converters at the edges (devices and sources not at 48 kHz), router editor extras (filters column,
bass row, undo/redo, response plot), all §28 documents that can be written without the PC.

1. **Codex**: docs/codex/TASK.md (quality audit, then one window and any speaker set). Prompt: docs/codex/PROMPT.md.
   fix what fails, fill LATENCY-REPORT.md and screenshots.
2. **Latency knob**: put the bridge target (`bufferMs`, 30 ms) in the window if measurements show it matters.
3. **Calibration per channel** if the Z-540 front and rear differ.
4. **UI**: speaker layout picture, setup wizard, expert matrix view (spec §12–13), after the window is checked on the PC.
5. **Virtual input (stage 6)**: see VIRTUAL-INPUT.md; no driver installation without the owner.

## Owner's hardware checklist (cannot be done in the cloud)
- Run `WasapiFormatProbe.Probe` on Realtek and on the TV endpoint; record results in HARDWARE-TESTS.md.
- Channel test: confirm Realtek channel order FL FR RL RR (profile marks it unverified).
- Check dropouts at the IAudioClient3 minimum period; if any, set a period floor (e.g. 5–10 ms).
- Run "Measure delays" with a microphone at the listening place; compare with a clap test by ear.
- Measure per-channel delays too if the Z-540 rear and front differ (the calibration uses the first channel of each device).
