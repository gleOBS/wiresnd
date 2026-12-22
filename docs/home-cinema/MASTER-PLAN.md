# WireSnd Home Cinema — master plan

Source of the requirements: the owner's master prompt (Russian, kept outside the repository). This file is the working
plan; it may deviate from the prompt where that is better for the product (the owner allowed this).

## Scope of the first pass (cloud agent, Linux, no audio hardware)

What can be verified here is the pure DSP core in `WireSnd.Core` (netstandard2.0) with unit tests on .NET 10.
Windows code (WASAPI, WinForms) compiles on Linux (`dotnet build WireSnd.slnx` succeeds), but nothing that touches a
device can be run here. Everything device-related is marked **not verified on a device**.

| Stage (§24) | Content | Plan for this pass |
|---|---|---|
| 0 Audit | baseline, architecture, risks | done in this pass |
| 1 Vertical prototype | multichannel generator, several local outputs, channel router, channel test | engine + mock outputs in Core; Windows multichannel render compiled, not run |
| 2 Low latency / native | event WASAPI, formats, masks, ASRC, 7.1 + downmix | channel layouts, masks, downmix in Core; WASAPI part later |
| 3 Frequency DSP | filters, gain staging, matrix, Frequency Router, crossovers, PEQ, bass management | **main focus** |
| 4 Stereo & presets | Direct, All Speaker, Matrix LL, Adaptive Cinema, Music, Voice/YouTube, Night | **main focus** |
| 5 UI | Home Cinema window, router UI | minimal, after the core |
| 6 Virtual input | own endpoint / driver | not in this pass (needs Windows + signing) |
| 7 Calibration | measurements, delays | data model only |
| 8 Acceptance | real games/films, long runs | owner on real hardware |

## Order of work

1. Channel layouts and WAVEFORMATEXTENSIBLE masks, downmix matrices.
2. Filter engine: biquads (RBJ), Butterworth / Linkwitz–Riley / Bessel, complex response, validation.
3. Multi-band crossover with all-pass compensation (flat sum), used by Redirect.
4. Routing graph: sources -> buses -> outputs, links with filters, gain, polarity, delay, mute, solo; cycle check;
   compiled real-time engine without allocations.
5. Bass management + LFE, gain staging, ramps, peak limiter.
6. Stereo upmix algorithms with documented parameters.
7. Presets and profiles, versioned JSON export/import.
8. Home Cinema engine (multi-output, timeline) against an output abstraction; Windows multichannel WASAPI adapter.
9. Minimal UI.
