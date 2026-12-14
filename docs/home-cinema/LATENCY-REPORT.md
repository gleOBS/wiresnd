# Latency report

**No latency has been measured yet.** The work so far ran in a Linux sandbox with no audio devices. This file gives the
method and an estimate from the code; the numbers have to be replaced by measurements on the owner's PC
(HARDWARE-TESTS.md, items 6 and 9).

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
2. Press "Measure delays": a sweep plays on the first channel of each device; the result sets each device delay and is
   applied only if every device was heard (confidence ≥ 6).
3. Check by ear with a clap test or a lip-sync video.
4. Write the numbers per device and per preset into HARDWARE-TESTS.md and this file.
