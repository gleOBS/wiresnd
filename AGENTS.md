# Rules for coding agents (Codex, Claude Code)

WireSnd: C# Windows app. Multiroom (one PC's sound played in sync on other PCs over LAN), phone receivers (AirPlay 1,
DLNA, Bluetooth) and Home Cinema (local multichannel output to several devices). The owner reads Russian; documents for
the owner (`*-RU.md`, reports to the owner) are in Russian, code, comments and commit messages in English.

## Build and test
- .NET 10 SDK. `dotnet build WireSnd.slnx -c Release`, `dotnet test tests/WireSnd.Tests -c Release`.
- On Linux the whole solution (including net48 WinForms) builds, but nothing Windows-only runs: no WASAPI, no window.
  Say so in every report; never claim a device or a window was checked unless it was run on Windows.
- Timing tests that are known to be flaky on slow runners: `SilenceFillTests.StalledCaptureThreadLosesNoAudio`,
  `FindSourceTests.NothingIsAskedWhileTheQuietTimeLastsAndAHintIsAskedAtOnce`. Anything else failing is a real failure.
- The app is one exe (net48 WinForms + Costura). No new native dependencies, no new UI frameworks, no installers.

## Invariants
- Phone inputs are fail-closed: a disabled service opens no socket and announces nothing; a blocked device never gets
  audio; rule changes tear sessions down. Do not weaken `InputGate`, `InputsRuntime`, `InputPlayer`.
- Do not change the Multiroom sync core (clock estimator, playout PI loop, jitter buffer, protocol v2) without a failing
  test or a measured problem. Multiroom and Home Cinema never run at the same time.
- Real-time audio callbacks allocate nothing and take no locks that a UI thread can hold for long.
- Every user-visible text goes through `L.T` with a key in all five `Strings.{en,ru,uk,es,de}.txt`
  (`LocalizationTests` checks it).

## Git
- Work on a new branch from the branch named in the task; small commits with clear messages; push the branch, open a
  pull request into that branch. Never push to `main`, never merge, never make a release, never rewrite history.
- No `Co-Authored-By` lines and no co-author wording in commits or files.
- Never commit user data: `%AppData%\WireSnd\*` (settings.ini, homecinema.json), logs, device IDs, IP or MAC addresses.

## Where things are
- Overview: `README.md`, `docs/architecture.md`. Home Cinema: `docs/home-cinema/` (PROGRESS, ARCHITECTURE,
  HARDWARE-TESTS with real results from the owner's PC, KNOWN-ISSUES, LATENCY-REPORT).
- `src/WireSnd.Core` (netstandard2.0, all logic, testable), `src/WireSnd.Platform.Windows` (WASAPI, Bluetooth, Media
  Foundation), `src/WireSnd.Inputs.AirPlay`, `src/WireSnd.Inputs.Dlna`, `src/WireSnd.App.WinForms` (UI),
  `tests/WireSnd.Tests` (xUnit).
