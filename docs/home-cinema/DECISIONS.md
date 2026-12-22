# Decisions

## D1. Pure DSP lives in WireSnd.Core/HomeCinema (netstandard2.0)
Testable on any OS, no Windows dependency. The Windows layer only moves float frames between devices and the engine.

## D2. 64-bit filter state, 32-bit audio buffers
Biquads use the transposed direct form II with `double` coefficients and state: low crossover frequencies at 48–192 kHz
put poles close to the unit circle, where float state loses precision and adds noise.

## D3. Redirect = complementary crossover, never subtraction
"Redirect band" is built as a Linkwitz–Riley crossover tree with all-pass compensation: the band and the rest sum to an
all-pass (flat magnitude, known phase). An IIR band is never subtracted from the original signal (§12.1).

## D4. Send does not touch the source path
A Send link only adds a filtered copy to its target.

## D5. Own minimal JSON writer/reader for profiles
The Core has no JSON library and the app ships as one exe (Costura); a small reader/writer for the profile schema avoids
a new dependency. Every file carries `"schema": "wiresnd.homecinema"` and a `"version"` number.

## D6. No independent LFE for the Logitech Z-540
The default hardware profile sums LFE / redirected bass into the satellite channels; the UI text says that the subwoofer
is shared and has no separate input.

## D7. Upmix without long windows by default
All first-version upmix algorithms are time-domain (Mid/Side, correlation tracking, short all-pass decorrelation) with
zero look-ahead. STFT methods are a later, optional addition with stated latency.

## Short comparison of analogous tools

| Tool | What we take | What we do differently |
|---|---|---|
| Equalizer APO | per-channel biquad chains, channel copy/mix | own graph with explicit Send / Redirect and flat-sum crossovers |
| VoiceMeeter | virtual input, buses | no dependency planned; virtual input is stage 6 |
| CamillaDSP | pipeline config, validation, mixers | same idea, JSON profile, C# engine |
| Dolby Pro Logic II (public descriptions) | passive/active matrix, steering | own correlation-based steering; not called Dolby |
| REW | measurement, filter import | later (stage 7) |

No code was copied from any of these.
