# Progress

Branch: `feature/home-cinema` (from `main` 0155ef2). Pushed after every block so that Codex or Claude Code can continue.

## Stage 0 — audit (done)
- Baseline: whole solution builds on Linux with .NET 10.0.116 (apt package `dotnet-sdk-10.0`); tests 500/502 (see KNOWN-ISSUES).
- Existing audio path is 48 kHz stereo float everywhere (`IAudioCapture`, `IRenderSource`, `WasapiRender`).
  Home Cinema adds a separate multichannel path; the network path (protocol v2) is not touched.
