# Hardware tests

Run on the owner's PC (Windows 10 22H2) on 2026-12-14…16 and on 2026-12-22 (0.3.0 to 0.3.3) with Claude Code.

On 2026-12-22 the owner tried the whole Home Cinema on 0.3.3 and reported that all functions work as they should. This is
a general report: rows marked "not run" have no separate record, so their numbers and durations are still open.

## Setup to test
- Realtek, 4 channels → Logitech Z-540 (order FL FR RL RR, confirmed by the channel test).
- Samsung TV over NVIDIA HDMI, 2 channels, used as the centre.
- Source: loopback of a third render device (for example a virtual cable or an unused output), never one of the outputs.

## Checklist
| # | Test | How | Result |
|---|---|---|---|
| 1 | Format probe | "Device formats" button; record channels, rate, mask, period (no device IDs) | **passed** 2026-12-14, see below |
| 2 | Start/stop | Tray → Home Cinema… → pick source and outputs → Start, at low volume | **passed** 2026-12-14: started and stopped many times, presets switched while playing |
| 3 | Channel order | Channel test: each burst must come from the named speaker | **passed** 2026-12-14: FL FR RL RR on the Z-540, L R on the TV, each from its own speaker; again 2026-12-22 (owner) |
| 4 | Dropouts | 30 min of music; watch the log and listen | not run |
| 5 | TV drift | 1 h film; centre must stay in sync (DeviceClockBridge ratio within ±0.5 %) | not run |
| 6 | TV latency | "Measure delays" with a microphone at the listening place; check by ear (clap test) | **measured**, clap test open: measured with a C170 webcam microphone, TV 75.1 ms (12-14) and 69.6 ms (12-16), Realtek 0; 73.7 ms in 0.3.0 (12-22). Per-speaker delays of the Z-540 jumped by up to 20 ms between runs (12-22), after the fix they were 0.1 / 0 / 1.7 / 1.6 ms, TV 73.6 ms; clap test not done |
| 7 | Night / limiter | loud film scene with Night preset; no clipping | not run |
| 8 | Multiroom untouched | Multiroom source/speakers still work when Home Cinema is stopped | not run |
| 9 | Router live | Frequency Router: add `FC → Send → rl:0 −9 dB`, Apply while playing; no click, centre also from the left front; Undo removes it | not run |
| 10 | Other sample rates | Set Realtek or the source to 44.1 kHz in Windows; status line shows the conversion; no pitch change or crackle | not run |
| 11 | Native 5.1 source | Source device set to 5.1 in Windows; Windows speaker test of that device: each speaker in its place, centre on the TV | **partly** 2026-12-22: with War Thunder running WireSnd saw a real 5.1 source and all six channels had signal; the Windows speaker test was not run |
| 13 | Lost device | Change an output's format in Windows or switch the TV off while playing | **passed** 2026-12-16: 0x88890004, "waiting for the device", started again by itself after 2 s |
| 14 | Stereo on all speakers | Preset "Stereo on all speakers", music | **passed** 2026-12-16: fronts, rears and TV all play, left and right in place (owner) |
| 15 | Stereo inside a 5.1 source | Source device set to 5.1, music from a browser, preset 5.1 | fix in 964f119; 2026-12-22: the window reports stereo inside 5.1 and all speakers play |
| 16 | Shared subwoofer | Mute the fronts, play music on the rears | **passed** 2026-12-22 (owner): the Z-540 subwoofer plays from the rear pair too |
| 17 | Page scrolling | Wheel over fields and over the page while playing | **passed** 2026-12-22 on 0.3.2: fields keep their values, the page stays where it was left |
| 18 | Auto on real sound | Music, a talk video and a game, one after another; read the line under the Stop button | **passed** 2026-12-23 (owner): on 0.3.4 music from a player was taken for music and all speakers played, a YouTube talk for speech, War Thunder stayed a real 5.1 source. The voice sounded hollow, because the TV, fronts and rears played it together; on 0.3.5 the owner calls it clean |
| 19 | Measurement of 0.3.6 | C170 webcam microphone above the chair, every speaker separately, −36 dB | **passed** 2026-12-23 (owner): the Z-540 within 1 ms of the saved delays, the TV 67.3 ms instead of 75; the window asked first. Applied and measured again after the restart: 67.4 ms, no question. Confidence of the Z-540 about 25 to 37. Why the TV became 8 ms faster since the morning is unknown |
| 20 | Alignment through WireSnd | 5.1 test program played into the source device in Surround, recorded with a phone where the head is | **passed** 2026-12-23: fronts and TV within 0.4 ms with the delays that 0.3.6 had measured; the rears came 1.3 and 1.6 ms early, perhaps because the webcam stood elsewhere. With the rears delayed by that much, the second recording has all speakers within 0.15 ms. The first seconds after silence wandered by about 1 ms while the source clock settled, so the second program starts with 12 s of silence |
| 12 | Response plot | Frequency response… for FC → tv:0 with FC in Small channels: falls off below 80 Hz | not run |

## Device formats (2026-12-14, Windows 10 22H2)
| Device | Mix format | Mask | Device period | IAudioClient3 shared period | Exclusive mode |
|---|---|---|---|---|---|
| Realtek → Logitech Z-540 | 4 ch, 48000 Hz, 32-bit float | 0x33 (FL FR BL BR) | default 10 ms, min 3 ms | 480 frames (10 ms) only | refused (0x8889000E): disabled in Windows |
| Samsung TV over NVIDIA HDMI | 2 ch, 48000 Hz, 32-bit float | 0x3 (FL FR) | default 10 ms, min 3 ms | 480 frames (10 ms) only | refused (0x8889000E): disabled in Windows |

Other channel counts are not accepted as is in shared mode (Windows offers the mix format instead). Both drivers give
no period below 10 ms, so IAudioClient3 brings no latency gain on this PC.

## Response at the listening place (2026-12-23)
Quiet sine sweeps, 20 Hz to 20 kHz, one speaker at a time, played past WireSnd; recorded as WAV with a phone at five points
about 25 cm apart, plus one recording with the phone turned upright. The phone is not calibrated: a 10 dB step was recorded
right within 0.5 dB (50 Hz to 18 kHz), but its own response is unknown, so differences between speakers are more reliable
than absolute levels, and nothing below 60 Hz or above 9 kHz was corrected.

- The Z-540 has a peak at 100–125 Hz at every point, the same through all four channels: the subwoofer and the room.
- The rears are 5–8 dB louder than the fronts at 250–500 Hz. Above 1 kHz the result depends on how the phone is turned.
- The TV is 4–5 dB louder than the Z-540 in the middle band and more at 6–8 kHz, with the phone turned either way.

The owner's profile has cuts only, as output filters: −10 dB at 117 Hz and −3 dB at 166 Hz on the Z-540, −7 dB at 340 Hz on
the rears, small cuts near 400 Hz on the fronts, four cuts of 5–6 dB on the TV. The owner likes the result; it was not
measured again with the filters on. These values fit one room and are not a default.

## Restore
Stop Home Cinema; set the Windows default device back to Realtek; to reset the profile delete
`%AppData%\WireSnd\homecinema.json`; to go back to the old WireSnd copy the backup exe and config over the new ones.
