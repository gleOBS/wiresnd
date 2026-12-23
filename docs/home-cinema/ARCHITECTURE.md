# Home Cinema architecture

Local multichannel path, separate from the Multiroom network path (protocol v2 is not touched).

```
WasapiLoopbackCapture (stereo) or WasapiMultichannelLoopbackCapture (5.1/7.1)
      │ RateConverter if the source is not at 48 kHz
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
      ├─► device 0 (master clock): [RateConverter if not 48 kHz] → WasapiMultichannelRender, written directly
      └─► device n: DeviceClockBridge (ASRC) → [RateConverter] → WasapiMultichannelRender
```

- `HomeCinemaRuntime` (Core) owns the wiring and takes the capture and outputs as interfaces, so it is tested with mocks.
- `HomeCinemaForm` (App) makes the Windows objects and stores the profile in `%AppData%\WireSnd\homecinema.json`; `homecinema-delays.json` next to it holds the
  delays from before the last measurement.
- Everything in the render callbacks is allocation-free; routing changes are swapped with a 10 ms crossfade.
- Channel test and latency calibration (`IRenderOverride`) replace the engine output while they run.
- The Frequency Router editor (`RouterForm`) rebuilds the graph with `RouteEditing.Rebuild`, validates it, and the
  running engine takes it with the crossfade; undo/redo keep applied versions (`RouteHistory`).
- A preset change rebuilds the engine (the runtime restarts); routing changes do not.
- See DECISIONS.md for the reasons behind these choices.
