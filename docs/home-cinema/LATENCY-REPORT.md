# Latency report

**Measured on the owner's PC (2026-12-14…16 and 2026-12-22):**
| What | Value | How |
|---|---|---|
| Samsung TV over NVIDIA HDMI, relative to the Realtek | 75.1 ms, 69.6 ms, then 73.4–73.7 ms in 0.3.x, 67.4 ms on 2026-12-23 (twice) | "Measure delays", Logitech C170 webcam microphone |
| Realtek → Z-540 | 0 ms (reference) | same |
| Z-540 speakers among themselves | 0.1 / 0 / 1.7 / 1.6 ms (FL FR RL RR) | "Measure each speaker separately", 0.3.0 with the first-arrival fix |
| Added delay shown by the window, 5.1 source, with the TV | about 135 ms | status line: master period + 30 ms bridge + alignment to the TV |
| Both outputs' shared-mode period | 10 ms (480 frames), no smaller period offered | format probe |

Not measured: the Realtek path alone (Phantom Center), a clap/lip-sync check by ear, end-to-end delay from the app to the
speakers. The rest of this file is the method and the estimate from the code.

## Chain (default settings)
| Stage | Where | Estimate |
|---|---|---|
| Source capture | WASAPI loopback, shared mode | about one period, ~10 ms |
| Source bridge | `DeviceClockBridge` to the master clock | target fill 30 ms (`bufferMs`) |
| DSP | `HomeCinemaEngine` | under 1 ms of added delay (filters are IIR; upmix has no long windows by default) |
| Master render (Realtek) | `WasapiMultichannelRender`, IAudioClient3 minimum period if offered, else 10 ms buffer | ~3–20 ms |
| Other device (TV) | another 30 ms bridge + its own WASAPI buffer | +30 ms, aligned automatically |
| TV picture/sound processing | inside the Samsung TV | **unknown**, usually less in Game mode |

Estimate for the Realtek path alone: about 45–60 ms. Every device is aligned to the slowest one, so with the TV
the whole system waits for the TV's own processing as well.

## Phantom Center versus TV centre
- **TV centre** (default): the centre comes later from the TV unless the Logitech is delayed to match. "Measure delays"
  sets the per-device delay from a microphone; the field "Device delay, ms" sets it by hand.
- **Phantom Center** (centre into FL/FR, no TV): no HDMI path, so the latency is the Realtek path only. To do it, delete
  the two `FC → tv` rows and add `FC → Send → rl:0` and `rl:1` at −3 dB.

## Against the 50 ms target
- Realtek only (Phantom Center, Gaming or Competitive preset): likely near 50 ms; may meet it if the bridge target is
  lowered (`bufferMs` is a constructor argument, not yet in the window).
- With the TV: likely **over 50 ms**, because the TV's own delay adds to the chain. Test with TV Game mode on.

## Method on the PC
1. Start Home Cinema with the owner's profile, microphone at the listening place.
2. Press "Measure delays": three sweeps play on one channel of each device (or on every speaker); the result sets the
   delays only if most sweeps were heard (confidence ≥ 6) and agree within 1 ms. A result far from the saved one is asked about.
3. Check by ear with a clap test or a lip-sync video.
4. Write the numbers per device and per preset into HARDWARE-TESTS.md and this file.
