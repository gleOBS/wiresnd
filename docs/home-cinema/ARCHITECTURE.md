# Home Cinema architecture

Local multichannel path, separate from the Multiroom network path (protocol v2 is not touched).

```
WasapiLoopbackCapture (stereo 48 kHz)
      │ Data event
      ▼
DeviceClockBridge (source, ASRC to the master clock)
      │ read in the master device callback
      ▼
HomeCinemaEngine.Process
   source mapping (native / downmix / Upmixer: 6 algorithms, MID/SIDE)
   → RouteProcessor (compiled RouteGraph: Send / Redirect / Suppress, filters, crossovers, bass management)
   → per-device alignment delay (OutputDevice.LatencyMs)
   → Night compressor → PeakLimiter per device → volume/mute ramp
      │
      ├─► device 0 (master clock): WasapiMultichannelRender, written directly
      └─► device n: DeviceClockBridge (ASRC) → WasapiMultichannelRender
```

- `HomeCinemaRuntime` (Core) owns the wiring and takes the capture and outputs as interfaces, so it is tested with mocks.
- `HomeCinemaForm` (App) makes the Windows objects and stores the profile in `%AppData%\WireSnd\homecinema.json`.
- Everything in the render callbacks is allocation-free; routing changes are swapped with a 10 ms crossfade.
- A preset change rebuilds the engine (the runtime restarts); routing changes do not.
- See DECISIONS.md for the reasons behind these choices.
