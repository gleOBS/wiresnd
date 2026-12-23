# Known issues

- The unified window, WASAPI paths, microphone and devices ran on the owner's PC on 2026-12-22 (one set: Realtek 4.0 and
  a stereo TV). Other layouts and the detailed [manual list](../ui/UI-CHECKLIST-RU.md) are still open.
- `AirPlayNetworkTests` look at the UDP ports of the whole machine. When the tests are split into several
  processes, keep all AirPlay tests in one: two failed otherwise on 2026-12-22 and passed three times out of three alone.
- Baseline on Linux (2026-12-14, branch point `0155ef2`): 502 tests, 500 pass, 2 fail before any change:
  `SilenceFillTests.StalledCaptureThreadLosesNoAudio` (timing) and
  `FindSourceTests.NothingIsAskedWhileTheQuietTimeLastsAndAHintIsAskedAtOnce` (network timing; passes on rerun).
  They are environment-dependent and not related to Home Cinema. CI on windows-latest is the reference.

## Home Cinema
- `RouterTests.ProcessingAllocatesNothing` failed once in a run against stale binaries (a build had failed); it passed
  on every run since. If it flakes, look at JIT tiering allocations on the first calls before blaming the engine.
- The engine runs at 48 kHz. A source or device at another rate goes through one `RateConverter` at the edge
  (32-tap windowed sinc, > 60 dB SNR in tests). The converter is prepared before the render client starts.
- The window has two modes since 0.4.0. Presets of earlier versions become one of them when a profile is opened; their code
  stays for the file format.
- Stereo in the earlier surround presets reached the TV as a middle taken out in bands, with a level that followed the sound,
  while "stereo on all speakers" sent the TV the same left and right as the fronts. The owner heard the second as clean and
  the first as hollow. On 2026-12-23 the TV was also about 2 ms off, because of the per-device measurement bug above. How much
  each of the two did was not separated.
- The reported WASAPI latency of each device is not added to the alignment automatically; "Measure delays" (microphone)
  or the "Device delay, ms" field sets it.
- Found on the PC 2026-12-22: the per-speaker measurement gave 9.8 ms for one Z-540 speaker, then 21.2 ms for another,
  because the loudest arrival was taken, which can be a reflection. Now the first arrival within 40 ms before it counts,
  and a spread over 20 ms inside one device is reported but not applied. On the PC the same day: Z-540 within 1.7 ms, TV 73.6 ms.
- Found on the PC 2026-12-23: the back of a chair hid the rears from the microphone and an 8 ms reflection was saved as their
  delay. A repeated sweep hears the same reflection, so 0.3.6 also compares with the saved delays: a speaker that moved by
  more than 3 ms against the others, or a first result spread over 5 ms inside one device, is shown before it is used. The
  earlier delays are kept in `homecinema-delays.json` and can be swapped back. Each speaker is swept three times.
- Until 0.3.6 measuring one channel per device ignored the saved channel delays, although they are played on top: the device
  came later than the others by the delay of the measured channel.
- Calibration defaults to one assigned channel per device. Per-speaker measurement is optional and replaces the
  measured channels' delay trims only when most sweeps of every speaker were heard and agree. A first measurement of one channel per device
  has nothing to compare with, so a hidden speaker is not noticed there. The 35–125 Hz LFE sweep may not be picked up by a
  microphone with a high-pass filter. The default search window is −0.2…+1.3 s per sweep.
- The room map measures digital output before the hardware controls. A shared hardware sub has no addressable LFE
  output. Its bass control shapes the low frequencies of the satellite feeds. The Z-540 subwoofer
  takes bass from the front and the rear pair, so a rear LFE share also raises its level.
- Opening outputs and polling endpoint levels run in the background. Device enumeration, explicit format inspection
  and stopping active devices still depend on driver response. Exercise disconnects with the Windows checklist.
- Found on the PC 2026-12-14: changing the format of an output in Windows (or losing the device) stopped Home Cinema with
  0x88890004 and it stayed stopped. Now the window waits and starts again by itself every 2 s until it works or Stop is
  pressed. Confirmed on the PC on 2026-12-16 (restarted by itself 2 s after 0x88890004).
- Found on the PC 2026-12-14: the channel test ignored the volume slider. The channel test now uses the lower of
  the selected level and −30 dBFS. Changing volume stops the test.
- Found on the PC 2026-12-14: with the source device set to 5.1 in Windows, stereo content (music, browser) played from
  FL/FR only; the TV and the rears were silent, because any 5.1 source was taken as real 5.1. Now FL/FR-only sound for
  1 s is upmixed like a stereo source, and the native channels come back (50 ms fade) when another channel has sound.
  Seen working on the PC on 2026-12-22.
- Found on the PC 2026-12-22: the wheel changed the field under the pointer, and a playing cinema pulled the page back to
  the focused control. Fixed with `PageWheel` and `ScrollPage`; `tests/ui-smoke/Wheel.cs` checks both in CI.
- With a TV in the layout everything waits for it: about 130 ms is added in total. In games try the TV's game mode, or a
  layout without the TV.
- Home Cinema, Frequency Router and the response plot share the main window. Check restored volume, mode, navigation
  and external close behaviour with the Windows checklist. There is still no virtual capture endpoint.
