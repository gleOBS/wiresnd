# Frequency Router guide

Window: tray → **Home Cinema…** → **Frequency Router…**. Every example below is also a unit test
(`tests/WireSnd.Tests/HomeCinema/RouterGuideTests.cs`), so the numbers are what the router really computes.
Nothing here has been listened to on the owner's speakers yet.

## Words
- **Input**: a source channel: FL FR FC LFE SL SR BL BR, plus MID/SIDE (stereo sum and difference).
- **Output**: one physical channel: `rl:0…rl:3` = Realtek → Logitech Z-540 (FL FR RL RR, order still to confirm with
  the channel test), `tv:0`, `tv:1` = Samsung TV over HDMI (L R).
- **Bus**: a mix point. `BASS` is made by bass management.
- **Send** copies the source (through the link's filters) to a target. The source's other paths are untouched.
- **Redirect** takes the band *From Hz … To Hz* out of the source with a complementary crossover (the pieces add back
  flat) and sends it to the target. All other links of that source carry what is left.
- **Suppress** removes the band; it goes nowhere.
- Empty Hz = no limit on that side. Gain in dB, delay in ms, Invert = polarity.

## Default routing (Owner setup)
| From | Action | To | Gain |
|---|---|---|---|
| FL / FR | Send | rl:0 / rl:1 | 0 |
| SL / SR | Send | rl:2 / rl:3 | 0 |
| BL / BR | Send | rl:2 / rl:3 | −3 |
| FC | Send | tv:0 and tv:1 | −3 each (equal power) |

Bass management (rows not shown in the table, set by the bass row under it): LFE through a 120 Hz low-pass to the
Z-540 fronts at −6 dB each. The Z-540 has **no separate LFE input**: its subwoofer is fed from the fronts inside the
Logitech box, so "LFE" means "extra bass in the fronts".

## Filters column
One cell, filters separated by `;`, decimals with a dot. A leading `!` keeps the filter but bypasses it.

| Text | Filter |
|---|---|
| `peq 1000 -3 1.4` | peak/dip: Hz, dB, Q (Q defaults to 1) |
| `ls 100 3` / `hs 8000 -2` | low / high shelf: Hz, dB, optional Q |
| `hp 80 lr4` / `lp 120 bw2` | high / low pass; family+order: `lr2…lr8`, `bw1…bw8`, `be2…be4`, or `q0.7` for one biquad. Default `lr4` |
| `bp 200 2000` / `bs 200 2000` | band pass / band stop between two frequencies |
| `notch 1000 4` | narrow cut, Q 4 by default |
| `ap 1000` | all-pass (phase only) |

## Examples for TV + Logitech
1. **Keep the TV free of bass.** Type `FC` in *Small channels* (bass row) and press *Check and apply*. The centre below
   the crossover (80 Hz by default) goes to the Z-540 fronts instead of the TV. At 40 Hz the TV gets less than −20 dB,
   the voice band is unchanged.
2. **Mix a little centre into the fronts** (voice that seems to come from the screen but has more body):
   add `FC → Send → rl:0`, gain `-9`, filters `hp 200 lr4`, and the same for `rl:1`. The fronts get the centre 9 dB
   lower and nothing below 200 Hz.
3. **Cut a band from one channel:** `SL → Suppress`, From Hz empty, To Hz `100`. The left rear loses everything below
   100 Hz (30 Hz: below −20 dB), the rest is untouched.
4. **EQ on the TV:** in both `FC → tv:…` rows type `peq 3000 -3 1.4; hs 8000 -2`. Cuts harshness of the TV speakers.
5. **Move the centre's low-mids to the Logitech:** `FC → Redirect → rl:0`, From Hz empty, To Hz `250`, gain `-3`.
   Below 250 Hz the centre leaves the TV and comes from the left front; above it nothing changes.

## Without overload
- Prefer cuts to boosts. Every +6 dB of EQ needs 6 dB of headroom somewhere.
- Several Sends of one source add up: two −3 dB copies of the same signal on one output are +3 dB, not −3 dB.
- The limiter at the end of every device stops clipping, but if it works all the time the sound is squashed: lower the
  gains instead. *Check and apply* lists warnings about outputs that can go over 0 dB.
- **Undo / Redo** step through applied versions; **Discard edits** reloads the table from what is applied.
- **Frequency response…** draws the magnitude from one input to one output (what the table would give if it is valid,
  otherwise what is applied).
