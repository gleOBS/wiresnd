# Progress

Branch: `feature/home-cinema` (from `main` 0155ef2). Pushed after every block so that Codex or Claude Code can continue.
Last update: 2026-12-19 (hardware session on the owner's PC, see below).

## Stage 0 — audit (done)
- Whole solution (including net48 WinForms) builds on Linux with .NET 10.0.116 (apt package `dotnet-sdk-10.0`).
- Baseline tests 500/502 on Linux; the 2 failures are timing/network tests that also fail before any change (KNOWN-ISSUES).
- The existing audio path is 48 kHz stereo float everywhere; Home Cinema is a separate local multichannel path.
  The network path (protocol v2, Multiroom, AirPlay/DLNA) is not touched.

## Done (all in `src/WireSnd.Core/HomeCinema`, tests in `tests/WireSnd.Tests/HomeCinema`, 106 tests)
| Block | Files | Notes |
|---|---|---|
| Channel layouts, masks, downmix | ChannelLayout.cs | WAVEFORMATEXTENSIBLE order, honest "guessed" flag, 7.1→5.1, normalised downmix |
| Filters | Filters.cs | RBJ biquads, Butterworth 1–8, Linkwitz–Riley 2/4/6/8, Bessel 2–4, PEQ/shelves/all-pass, validation, 64-bit state |
| Crossover | Crossover.cs | multi-band tree with all-pass compensation; LR sum flat < 0.01 dB (tested on complex sums) |
| Frequency Router / graph | RouteGraph.cs, RouteEngine.cs | inputs → buses → outputs; Send / Redirect / Suppress; per-link filters, gain, polarity, delay, mute, solo, bypass; cycle/overlap/limit checks; headroom warnings; Trace; complex Response model; compiled zero-allocation engine; RouteProcessor with click-free crossfade swap |
| Bass management + LFE | BassManagement.cs | Small channels, per-channel crossover, LFE LPF/gain, destinations, no double redirect, shared Z-540 subwoofer note |
| Dynamics | Dynamics.cs | GainRamp, zero-latency PeakLimiter (+ optional look-ahead), Night compressor |
| Upmix | Upmix.cs | Direct, All Speaker Stereo, Matrix Low Latency, Adaptive Cinema (3 bands), Music Ambience, Voice/YouTube (+ in-phase mono fill); 0 algorithmic latency; every parameter tested for effect |
| Presets, profiles, JSON | Profiles.cs, Json.cs | 10 factory presets (3 shown by default, "Universal" first), owner's hardware profile (Realtek 4 ch + TV HDMI 2 ch), versioned JSON, unsafe gains reset on import |
| Engine | HomeCinemaEngine.cs | source mapping (native / downmix / upmix, MID/SIDE), routing, per-device latency alignment, Night, limiter, volume/mute ramp |
| Device clock bridge | DeviceClockBridge.cs | per-device ASRC (PI-steered 24-tap sinc, ±0.5 %), tested at +200/−300 ppm for 70 s |
| Test signals | TestSignals.cs | sine, log sweep, white/pink noise, impulse, safe channel test (−20 dBFS bursts, one channel at a time) |
| Output contracts | OutputContracts.cs | IMultichannelOutput / IMultichannelRenderSource |

## App wiring (compiled; window and devices NOT verified on Windows)
| Block | Files | Notes |
|---|---|---|
| Runtime | Core/HomeCinema/HomeCinemaRuntime.cs | loopback capture → source bridge → engine in the master device callback → master; other devices via DeviceClockBridge; channel test override; wrong device rate reported; tested with mock devices |
| Multichannel source | Platform.Windows/WasapiMultichannelLoopbackCapture.cs, OutputContracts.cs | 5.1/7.1 loopback keeps every channel; `IMultichannelCapture`, `StereoCaptureAdapter` for the old stereo capture |
| Router editor | App.WinForms/RouterForm.cs, Core/HomeCinema/RouteEditing.cs | table of hand-made links; rebuild + bass management + validation before applying; live crossfade swap |
| Latency calibration | Core/HomeCinema/LatencyCalibration.cs; WasapiDevices.CaptureDevices, WasapiLoopbackCapture(id, loopback:false) | three sweeps per device or speaker, FFT correlation, relative delays with the bridge taken out, applied only if most sweeps were heard and agree; DelayChange.cs asks before a surprising result |
| Other sample rates | Core/HomeCinema/RateConverter.cs | one 32-tap windowed-sinc converter at each edge (source or device not at 48 kHz); > 60 dB SNR in tests |
| Router editor extras | Core/HomeCinema/FilterText.cs (+ RouteHistory), RouteEditing.ResponseCurve; RouterForm | filters column in a short text form, bass row (crossover, LFE gain, Small channels), undo/redo of applied versions, response plot window |
| Window | App.WinForms/HomeCinemaForm.cs | tray menu item, source/outputs/preset/volume/mute/start/stop, channel test with "now playing", per-device delay, device format report, profile in AppData + JSON load/save, refuses to start while Multiroom is on or when the source is also an output |

## Hardware session on the owner's PC (2026-12-14…16, Claude Code)
- Ran on Windows 10 22H2: Realtek 4 ch (mask 0x33) → Logitech Z-540, Samsung TV over NVIDIA HDMI 2 ch, source Steam
  Streaming Speakers. Results: HARDWARE-TESTS.md (format probe, start/stop, channel order, lost device, stereo on all
  speakers passed; TV delay measured 70–75 ms).
- Fixed: Home Cinema now starts again by itself after a lost device or a format change (confirmed live); a late failure
  of an old runtime no longer stops the new one; the channel test follows the volume (≤ −20 dBFS); stereo content in a
  5.1 source is upmixed (the TV and the rears were silent); three presets in the list — 5.1 (default), Stereo on all
  speakers (left/right on every pair, the TV included), Night — the others behind "Show all presets"; duplicates
  removed and old profiles moved over; engine notes go to the log.
- Found, not fixed: the window is reached only from the tray menu; the volume slider is not saved; with only the Home
  Cinema window visible an external close hides it instead of closing WireSnd (KNOWN-ISSUES).

## Done, first run on the PC (see HARDWARE-TESTS.md for what is still open)
- `src/WireSnd.Platform.Windows/WasapiMultichannelRender.cs`: shared event mode (IAudioClient3 minimum period with fallback), optional exclusive mode with fallback, float/PCM16 (TPDF)/24/32 output, MMCSS.
- `src/WireSnd.Platform.Windows/WasapiFormatProbe.cs`: report of endpoint mix format, mask, periods and supported 2/4/6/8-channel formats.

## Documents (spec §28)
ARCHITECTURE, DECISIONS (with the comparison of analogous tools), TECH-REPORT (status, readiness, licences),
LATENCY-REPORT (method and estimate, no measurements yet), FREQUENCY-ROUTER (guide; its examples are unit tests),
SETUP-RU (Samsung + Z-540, channel test, no separate LFE), USAGE-RU (War Thunder, YouTube, music, films),
HARDWARE-TESTS (12 checks for the owner), VIRTUAL-INPUT (stage 6 research, no driver), CLAUDE-CODE-HANDOFF
(prompt for the owner's local Claude Code session). No screenshots: the window has never been run.

## Test totals
- Windows (owner's PC), 2026-12-14, 428b590: 651 tests, all passed.
- Linux, 2026-12-14: 645 tests, all 645 passed in the last run (the old timing test `SilenceFillTests.StalledCaptureThreadLosesNoAudio` sometimes fails on Linux). Home Cinema tests: 143.
- Allocation tests take the smallest of a few runs (`Hc.AllocatedBytes`): tiered JIT once allocated on the test thread.
