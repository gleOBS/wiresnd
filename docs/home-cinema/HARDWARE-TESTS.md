# Hardware tests

Nothing here has been run on a real device yet: the work so far was done in a Linux cloud sandbox without audio
hardware. Every Windows class is compiled only. Fill this file in on the owner's PC.

## Setup to test
- Realtek, 4 channels → Logitech Z-540 (expected order FL FR RL RR, unverified).
- Samsung TV over NVIDIA HDMI, 2 channels, used as the centre.
- Source: loopback of a third render device (for example a virtual cable or an unused output), never one of the outputs.

## Checklist
| # | Test | How | Result |
|---|---|---|---|
| 1 | Format probe | `WasapiFormatProbe.Probe(id)` for Realtek and TV | not run |
| 2 | Start/stop | Tray → Home Cinema… → pick source and outputs → Start, at low volume | not run |
| 3 | Channel order | Channel test: each burst must come from the named speaker | not run |
| 4 | Dropouts | 30 min of music; watch the log and listen | not run |
| 5 | TV drift | 1 h film; centre must stay in sync (DeviceClockBridge ratio within ±0.5 %) | not run |
| 6 | TV latency | "Measure delays" with a microphone at the listening place; check by ear (clap test) | not run |
| 7 | Night / limiter | loud film scene with Night preset; no clipping | not run |
| 8 | Multiroom untouched | Multiroom source/speakers still work when Home Cinema is stopped | not run |
