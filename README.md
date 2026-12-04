# WireSnd

**Synchronized whole-home audio over your local network: one Windows PC plays in several rooms at once, even over Wi-Fi bridges, and your phone can use any of them as a speaker.**

![Platform: Windows](https://img.shields.io/badge/platform-Windows-0078D6?logo=windows&logoColor=white)
![.NET Framework 4.8](https://img.shields.io/badge/.NET%20Framework-4.8-512BD4?logo=dotnet&logoColor=white)
![License: MIT](https://img.shields.io/badge/license-MIT-green)
![Tests: 449](https://img.shields.io/badge/tests-449-brightgreen)
[![CI](https://github.com/gleOBS/wiresnd/actions/workflows/ci.yml/badge.svg)](https://github.com/gleOBS/wiresnd/actions/workflows/ci.yml)

[Русская версия](README.ru.md)

![WireSnd main window, Rooms page](docs/ui/readme-rooms.png)

*The UI is currently in Russian only. Every screenshot in this document has an English description next to it.*

## Why

I have an old PC with good speakers in one room and my main PC in another, and running a cable between them is not an
option. I wanted the main PC to play its sound in both rooms at the same time, with no audible echo between them, over
Wi-Fi, so I wrote WireSnd: the main PC
captures its audio, and the old PC plays it back in sync across a TP-Link WDS wireless bridge. Along the way it grew
receivers for phones (AirPlay 1, DLNA, Bluetooth), so the same speakers can also play music from a phone.

## Features

**Synchronized multi-room**
- Capture the system sound of one PC (WASAPI loopback) and play it on any number of PCs in the same network.
- One shared group delay, applied in every room at the same instant; adjustable per room by -300 to +300 ms.
- Automatic source discovery: beacon, last known address, unicast subnet scan, multicast group. Works where broadcast is blocked.
- Sync-test clicks: a click every second in all rooms, to align rooms by ear.

**Several outputs on one PC**
- Each Windows audio device is its own room with its own name, volume, mute and offset (up to 8 per PC), for example a TV over HDMI plus speakers on the 3.5 mm jack.
- A device that disappears (a monitor with HDMI audio turning off) is waited for and restored without dropping the link.
- Capture mode "all audio except WireSnd" (Windows 10 2004+) via process loopback capture.

**Phones as sources**
- AirPlay 1 receiver (iPhone, iPad, Mac), DLNA/UPnP MediaRenderer (Android, Samsung, Windows "Cast to device") and Bluetooth A2DP receiver.
- Everything is off by default; per-device allow/block rules, fail-closed.

**Security**
- Optional group key (a password): control packets are authenticated, media is encrypted.
- Receivers for phones expose nothing (no sockets, no network announcements) until a device is allowed to use them.

**Usability**
- Single exe, no installer. First-run wizard, tray icon with a mini panel, autostart.
- Plain-language states ("in sync", "adjusting", "connection poor") instead of raw numbers; numbers are in the log.
- Log written to disk once a second and readable while the program runs.

![Receive page: several outputs on one PC](docs/ui/readme-outputs.png)

## How it works

```mermaid
flowchart LR
  subgraph SRC["Source PC"]
    A["WASAPI loopback capture"] --> B["Sample timeline<br/>(QPC timestamps)"]
    B --> C["Opus encoder<br/>10 ms frames"]
    C --> D["UDP packets<br/>(RED copies)"]
  end
  subgraph SNK["Sink PC (every room)"]
    E["Jitter buffer<br/>+ NACK repair"] --> F["Opus decoder / PLC"]
    G["Clock estimator<br/>(NTP-like exchange, offset and drift,<br/>fastest exchanges, least squares)"] --> H
    F --> H["Playout scheduler<br/>PI rate control +/- 0.5 %<br/>sinc interpolation"]
    H --> I["WASAPI render"]
  end
  D -->|"audio, UDP 47000"| E
  E -.->|"NACK"| D
  G <-->|"clock sync, UDP 47001"| B
```

```mermaid
flowchart LR
  P["Phone"] --> R["Receiver<br/>AirPlay 1 / DLNA / Bluetooth"]
  R --> Q["Access rules<br/>(fail-closed)"]
  Q --> L["Player"]
  L --> W["Windows audio device"]
  W -.->|"captured by the source"| X["Multi-room stream"]
```

In short: every captured block carries a timestamp from the source's high-resolution clock. Each sink estimates the
offset and drift between its own clock and the source's, then plays each sample at exactly
`toLocal(sourceTime) + groupDelay + roomOffset`. A PI controller nudges the playback rate by a fraction of a percent
to stay on that schedule, so the two sound cards' crystals never drift apart. Details: [docs/architecture.md](docs/architecture.md).

## Engineering highlights

- **Clock synchronization without an NTP server.** An NTP-like four-timestamp exchange (about four per second) runs
  between source and sink. Wi-Fi delay is asymmetric and heavy-tailed, so only the fastest exchange in each 2 s
  bucket is used, slow buckets are rejected by a median/MAD test, and offset and drift (ppm) are fitted by weighted
  least squares with exponential forgetting (`Clock/ClockEstimator.cs`).
- **Scheduled playout to a fraction of a millisecond, without changing pitch.** A PI controller steers the read
  position onto the schedule by changing the playback rate by at most +/-0.5 %, using a 24-tap Kaiser-windowed sinc
  interpolator with a 256-phase table. Hard resync with a 5 ms crossfade happens only if the error exceeds 30 ms
  (`Session/PlayoutEngine.cs`, `Dsp/SincResampler.cs`).
- **Loss resilience for UDP over Wi-Fi.** Redundant encoding (RED, depth chosen from receiver reports), NACK
  retransmission when it can still arrive in time, and Opus packet loss concealment for the rest. The jitter buffer is a
  lock-free ring (1024 slots, about 10 s) written by the network thread and decoded in order by the audio thread
  (`Audio/FrameJitterBuffer.cs`).
- **Authenticated, encrypted protocol.** From the group password: PBKDF2-HMAC-SHA256 (600,000 iterations), separate
  keys for control MAC, media MAC and encryption. Control packets carry a UTC stamp and a truncated HMAC-SHA256 tag, with
  a replay window; media is AES-128-CTR plus an HMAC tag, with a counter block that never repeats within a stream
  (`Protocol/GroupSecurity.cs`).
- **AirPlay 1 receiver in managed C#, no native dependencies.** RTSP server, mDNS responder, RAOP authentication and key
  exchange, RTP with resend requests, and an ALAC decoder ported from Apple's open reference implementation.
- **DLNA MediaRenderer from scratch.** Own HTTP server, SSDP, SOAP actions, GENA eventing, and an SSRF guard on media
  downloads (loopback, link-local, multicast and the PC's own addresses are refused; private LAN ranges are allowed).
- **WASAPI through direct COM interop.** Needed to get per-block QPC timestamps for the capture, which the usual wrappers
  hide; includes process loopback capture ("everything except WireSnd").
- **One exe, no installer.** Targets .NET Framework 4.8, dependencies merged with Costura.Fody; runs without admin rights (the only UAC prompt is for firewall rules, and it can be declined with `--no-firewall`).
- **449 automated tests** (about 12k lines against about 25k lines of production code): end-to-end UDP paths with
  simulated loss and reordering, bit-exact PCM null tests, clock drift scenarios, concurrency races, protocol parsers
  against hand-built clients, and security cases such as replay, stale stamps, wrong keys and SSRF.

## Results

Measured by the author on real hardware; the sync judgement is by ear, not with an instrument.

| Setup | Result |
|---|---|
| Two Windows 10 PCs over a TP-Link WDS wireless bridge, 1.5 hours of music | Rooms in sync by ear |
| Network during that run | Ping 1-2 ms, jitter 3-9 ms, packet loss 0 % |
| Total (group) delay | 80-120 ms |
| Android 11 phone, BubbleUPnP controller, DLNA | Played on the first attempt |

## Quick start

1. Download `WireSnd.exe` from [Releases](../../releases) and copy it to both PCs (same subnet).
2. On the main PC, run it and choose **"Sends sound to other rooms"** in the wizard (or turn on "Broadcast this PC's sound" on the Broadcast page).
3. On the second PC, choose **"Plays sound from another PC"** (or turn on "Receive and play sound"). Leave the source IP empty, the receiver finds the source; if it does not, type the main PC's IP.
4. Accept the one-time firewall prompt on both PCs. After a 3 s network calibration the status bar shows "in sync".

Requirements: Windows 10 or 11 (Windows 7 SP1 should work for the core features but is unverified; the Bluetooth receiver and the "all audio except WireSnd" mode need Windows 10 2004+), .NET Framework 4.8, all devices on one IPv4
subnet with client isolation off. Ports: UDP 47000-47002 (audio, clock, discovery); for phones also UDP 5353 and
TCP 5000-5999 / UDP 6000-6999 (AirPlay), UDP 1900 and TCP 8200-8299 (DLNA). Firewall rules are created for the local subnet only.

![First-run wizard](docs/ui/readme-wizard.png)

## Status and limitations

**Verified on real hardware**
- Multi-room between two Windows 10 PCs over WDS, 1.5 hours (see Results).
- DLNA from an Android phone with BubbleUPnP.

**Implemented and covered by tests, not yet verified on real hardware**
- AirPlay 1 with Apple devices (none available to the author).
- Bluetooth receiver (no adapter tested).
- Windows "Cast to device": an error `0x80000008` was seen, a fix is written and tested but not confirmed live.
- Multiple outputs on one PC, group key, discovery without broadcast, hot capture-device swap, tray mini panel.
- Windows 7 and 150 % display scaling.

**Known limitations**
- In capture mode "all audio except WireSnd", the source PC itself plays one echo-like repetition (direct sound plus the
  delayed copy). For a silent-until-synced source PC, use two audio devices in normal mode.
- Device identity for the phone access rules is by MAC (via ARP) or IP, which can be spoofed on a LAN. In "allowed only" mode a spoofed address is simply refused; in "all except blocked" mode a block can be evaded.
- AirPlay 1 only (no AirPlay 2), IPv4 only. Spotify Connect and Chromecast are closed protocols and are not supported.
- Without a group key, the LAN is treated as trusted. With a key, only the WireSnd link is protected, not the phone receivers.

More detail: [docs/status.md](docs/status.md) (in Russian), [docs/test-run.md](docs/test-run.md) (test checklist),
[docs/process-loopback.md](docs/process-loopback.md) (measurements for the capture mode),
[docs/quality-audit-phase0.md](docs/quality-audit-phase0.md).

![Players page: phone receivers, access rules](docs/ui/readme-players.png)

## Project structure

| Project | Purpose |
|---|---|
| `src/WireSnd.Core` | Protocol, group security, clock sync, Opus codec, jitter buffer, playout engine, source/sink nodes, access rules (netstandard2.0, no OS dependencies) |
| `src/WireSnd.Platform.Windows` | WASAPI capture (normal and process loopback), render, device list, Bluetooth via WinRT, Media Foundation decoders |
| `src/WireSnd.Inputs.AirPlay` | AirPlay 1 receiver: mDNS, RTSP, RTP, ALAC |
| `src/WireSnd.Inputs.Dlna` | DLNA/UPnP MediaRenderer: SSDP, HTTP, SOAP, GENA |
| `src/WireSnd.App.WinForms` | The application: window, wizard, tray (single exe) |
| `src/WireSnd.Probe` | Console link probe: `server` / `client <IP> --duration 600` |
| `tests/WireSnd.Tests` | xUnit tests (net10.0) |

## Build and test

Requires the .NET 10 SDK on Windows. The .NET Framework 4.8 reference assemblies are restored from NuGet automatically.

```
dotnet build -c Release
dotnet test tests\WireSnd.Tests -c Release
```

The built application is `src\WireSnd.App.WinForms\bin\Release\net48\WireSnd.exe`.

## Security note: the AirPlay key

The AirPlay 1 receiver uses the publicly known AirPort Express RSA key, the same one shipped by open-source receivers
such as shairport-sync. It is not a secret and is required for interoperability with iOS and macOS senders.

## Acknowledgements

- [shairport-sync](https://github.com/mikebrady/shairport-sync): the reference for the RAOP protocol.
- [Concentus](https://github.com/lostromb/concentus): Opus in C#.
- Apple Lossless reference decoder (David Hammerton's open implementation): the ALAC decoder here is a managed port.
- [Costura.Fody](https://github.com/Fody/Costura): single-exe packaging.

Developed with the assistance of Claude Code (Anthropic).

## License

MIT, see [LICENSE](LICENSE).
