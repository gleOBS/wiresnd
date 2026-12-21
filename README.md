# WireSnd

**Synchronized multi-room audio for Windows over a local network.**

![Platform: Windows](https://img.shields.io/badge/platform-Windows-0078D6?logo=windows&logoColor=white)
![.NET Framework 4.8](https://img.shields.io/badge/.NET%20Framework-4.8-512BD4?logo=dotnet&logoColor=white)
![License: MIT](https://img.shields.io/badge/license-MIT-green)
![Tests: 1062](https://img.shields.io/badge/tests-1062-brightgreen)
[![CI](https://github.com/gleOBS/wiresnd/actions/workflows/ci.yml/badge.svg)](https://github.com/gleOBS/wiresnd/actions/workflows/ci.yml)

[Русская версия](README.ru.md)

![WireSnd main window, Rooms page](docs/ui/readme-rooms.png)

## Purpose

WireSnd takes the sound of one Windows PC and plays it on other PCs in the same network at the same moment, so several
rooms sound as one system. It is built for setups where the computers cannot be connected with an audio cable and the
only link is Ethernet or Wi-Fi, including Wi-Fi bridges (WDS). Phones can also use any of these PCs as a speaker.

## Features

**Multi-room playback**
- Captures the system sound of the source PC (WASAPI loopback) and plays it on any number of receiver PCs.
- One shared delay applied in every room at the same instant; a per-room offset of -300 to +300 ms for speaker latency.
- Receivers find the source automatically (broadcast beacon, last known address, subnet scan, multicast group).
- Sync-test clicks: a click every second in all rooms to check alignment by ear.

**Several outputs on one PC**
- Each Windows audio device can be a separate room with its own name, volume, mute and offset (up to 8 per PC),
  for example a TV over HDMI and speakers on the 3.5 mm jack at the same time.
- An output that disappears (a display with HDMI audio switching off) is restored automatically without breaking the link.

**Phones as sources**
- AirPlay 1 receiver (iPhone, iPad, Mac), DLNA/UPnP MediaRenderer (Android players, Windows "Cast to device"),
  Bluetooth A2DP receiver (Windows 10 2004+).
- Off by default; per-device allow/block rules. A disabled service opens no ports and announces nothing.

**Home Cinema (preview)**
- One PC plays 2.0 to 7.1 through several Windows outputs at once, for example a sound card and an HDMI TV.
- Setup wizard, channel test, delay measurement with a microphone, saved profiles.

**Security**
- With a group key, WireSnd authenticates control traffic and encrypts audio. Only PCs with that key can join or control the group.
- If Windows cannot read the saved key, Multiroom stays off. Re-enter the key and enable the desired roles again. To use an open group instead, press Enter in the empty key field and confirm the reset.

**Usability**
- Single exe, no installer. First-run wizard, tray panel with room volumes, autostart.
- Interface in English, Russian, Ukrainian, Spanish and German (follows the Windows language, switchable in settings).
- Room control (volume, mute, offset) from any PC in the group.
- Status in plain words ("in sync", "adjusting", "poor connection"); detailed statistics in the log file.

![Receive page: several outputs on one PC](docs/ui/readme-outputs.png)

![Players page: phone receivers and access rules](docs/ui/readme-players.png)

## How it works

```mermaid
flowchart LR
  subgraph SRC["Source PC"]
    A["WASAPI loopback capture"] --> B["Sample timeline<br/>(QPC timestamps)"]
    B --> C["Opus encoder<br/>10 ms frames"]
    C --> D["UDP packets<br/>(RED copies)"]
  end
  subgraph SNK["Receiver PC (every room)"]
    E["Jitter buffer<br/>+ NACK repair"] --> F["Opus decoder / PLC"]
    G["Clock estimator<br/>(offset and drift)"] --> H
    F --> H["Playout scheduler<br/>PI rate control +/- 0.5 %<br/>sinc interpolation"]
    H --> I["WASAPI render"]
  end
  D -->|"audio, UDP 47000"| E
  E -.->|"NACK"| D
  G <-->|"clock sync, UDP 47001"| B
```

Every captured block carries a timestamp from the source clock. Each receiver estimates the offset and drift between
its clock and the source clock and plays each sample at `source time + group delay + room offset`. A PI controller
changes the playback rate by a fraction of a percent to stay on that schedule, so sound cards with different crystals
never drift apart.

**Technical details**
- Clock sync: NTP-like four-timestamp exchange; the fastest exchange of each 2 s window, MAD outlier rejection,
  weighted least squares for offset and drift.
- Playout: 24-tap Kaiser-windowed sinc interpolation, rate correction within +/-0.5 % (no pitch change),
  hard resync with a 5 ms crossfade only above 30 ms error.
- Loss handling: redundant frames (RED), NACK retransmission, Opus packet loss concealment; lock-free jitter buffer.
- Group key: PBKDF2-HMAC-SHA256 (600,000 iterations), HMAC-SHA256 tags with a replay window, AES-128-CTR for audio.
- AirPlay 1 (RTSP, mDNS, RTP, ALAC decoder) and DLNA (HTTP, SSDP, SOAP, GENA) implemented in managed C#.
- WASAPI through direct COM interop, including per-process loopback capture.

Protocol and algorithms in detail: [docs/architecture.md](docs/architecture.md).

## Tested

| Setup | Result |
|---|---|
| Two Windows 10 PCs over a TP-Link WDS wireless bridge, 1.5 hours of music | Rooms in sync by ear |
| Network, 8 short calibrations during that run | Ping 1-2 ms, jitter 3-9 ms, packet loss 0 % |
| Group delay | 80-120 ms |
| Automatic source discovery, room control from the second PC, group key | Work |
| Several outputs on one PC, recovery of an output that disappeared | Work |
| iPhone, AirPlay | Plays |
| Android 11 phone, BubbleUPnP, DLNA | Plays |

Not yet confirmed on real devices: Bluetooth (simulated only), Windows "Cast to device", blocking a phone during
playback, discovery when broadcast is blocked, Windows 7, 150 % display scaling. The offset between rooms was judged by
ear, not measured.

**Limitations**
- AirPlay 1 only (no AirPlay 2), IPv4 only. Spotify Connect and Chromecast are not supported.
- Capture mode "all audio except WireSnd" lets the source PC play without a second output device, but the source PC
  then plays the sound twice (direct and delayed); for a fully synchronized source PC use two output devices.
- Phone access rules identify devices by MAC or IP address.

## Quick start

1. Download `WireSnd.exe` and `WireSnd.exe.config` from [Releases](../../releases) and put them in a folder on every PC.
2. On the PC whose sound should be shared, run WireSnd and choose **"Shares the sound with other rooms"** in the wizard.
3. On every other PC choose **"Plays sound from another PC"**.
4. Allow WireSnd in the Windows Firewall prompt.

Requirements: Windows 10 or 11, .NET Framework 4.8, all PCs in one IPv4 subnet with client isolation off.
Ports: UDP 47000-47002; for phones also UDP 5353, TCP 5000-5999, UDP 6000-6999 (AirPlay), UDP 1900, TCP 8200-8299 (DLNA).
Firewall rules are limited to the local subnet.

![First-run wizard](docs/ui/readme-wizard.png)

![Tray panel](docs/ui/tray-panel.png)

## Home Cinema (preview)

Select **Home Cinema** at the top of the main window. WireSnd asks before stopping an active Multiroom session.
Open **Set up speakers** to route one PC's sound to multiple local Windows outputs.

- Choose a separate, silent playback endpoint for loopback capture. WireSnd does not install a virtual device.
- Check the suggested channel layout or assign individual speakers. For example, use four Realtek channels and an
  HDMI TV as the centre. Test the channels in turn and optionally measure device delays with a microphone.
- Use one layout across multiple outputs, from 2.0 to 7.1. The room map shows digital peaks and lets you select,
  test and adjust each physical speaker. Measure delays per device or per speaker and save named profiles.
- Choose Surround, Stereo on all speakers or Night. Advanced settings include the other presets, Frequency Router,
  bass management and the response plot. The input and output meters help locate quiet or missing sound.

The screenshots above and the [hardware results](docs/home-cinema/HARDWARE-TESTS.md) predate the unified window.
See the [setup guide](docs/home-cinema/SETUP-RU.md) and [Windows checklist](docs/ui/UI-CHECKLIST-RU.md) in Russian.

## Build and test

Requires the .NET 10 SDK on Windows.

```
dotnet build -c Release
dotnet test tests\WireSnd.Tests -c Release
```

Output: `src\WireSnd.App.WinForms\bin\Release\net48\WireSnd.exe`.

| Project | Contents |
|---|---|
| `src/WireSnd.Core` | Protocol, security, clock sync, codec, jitter buffer, playout, access rules (netstandard2.0) |
| `src/WireSnd.Platform.Windows` | WASAPI capture and render, Bluetooth, Media Foundation decoders |
| `src/WireSnd.Inputs.AirPlay` | AirPlay 1 receiver |
| `src/WireSnd.Inputs.Dlna` | DLNA/UPnP MediaRenderer |
| `src/WireSnd.App.WinForms` | Application (single exe) |
| `src/WireSnd.Probe` | Console network probe |
| `tests/WireSnd.Tests` | xUnit tests |

## Third-party

[Concentus](https://github.com/lostromb/concentus) (Opus), [Costura.Fody](https://github.com/Fody/Costura) (single exe).
The AirPlay receiver follows the RAOP protocol as implemented by [shairport-sync](https://github.com/mikebrady/shairport-sync)
and uses the publicly known AirPort Express key, as other open-source AirPlay receivers do. The ALAC decoder is a port
of the open Apple Lossless reference decoder.

## License

MIT, see [LICENSE](LICENSE).
