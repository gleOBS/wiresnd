# WireSnd architecture

Back to the [README](../README.md). This is a short tour of the protocol and the algorithms; the source of truth is the code (paths in brackets are under `src/WireSnd.Core`).

## 1. Data path

```
source PC:  WASAPI loopback -> SampleTimeline (QPC stamp per block) -> 10 ms frames -> Opus -> [AES-CTR + tag] -> UDP
sink PC:    UDP -> FrameJitterBuffer -> Opus decode / PLC -> PlayoutEngine (schedule + rate control) -> WASAPI render
```

Every sink (each output of each PC, including outputs on the source PC) is the same `SinkNode`; the source PC just
uses an identity clock. Audio is 48 kHz stereo. Opus runs in CELT low-delay mode, 10 ms frames, 96-256 kbit/s; digital
silence is not encoded (a flag is sent instead).

## 2. Packet format

All media-path packets start with a 32-byte little-endian header [`Protocol/PacketHeader.cs`]:

| Offset | Field | Notes |
|---|---|---|
| 0 | magic `u16` | `0x5357` ("WS") |
| 2 | version `u8` | currently 2 |
| 3 | type `u8` | Media, Parity, Nack, Rtx, Silence, clock request/reply, probe, beacon, subscribe, room and group commands, find-source |
| 4 | streamId `u32` | changes when the source restarts a stream |
| 8 | seq `u32` | packet number |
| 12 | sampleIndex `u64` | index of the first sample on the source's sample timeline |
| 20 | srcTimeNs `i64` | source clock time of that sample (QPC-based) |
| 28 | flags `u8` | PCM, silence, has-RED, encoder-restart |
| 29 | frameSamples `u16`, redCount `u8` | |

After the header: primary frame `[len u16][data]`, then `redCount` redundant copies of earlier frames
`[backOffset u8][len u16][data]` [`Protocol/MediaPacket.cs`]. The source chooses the RED depth from the loss reported by
the sinks. A sink that still misses a frame sends a NACK; the source answers with a retransmission (type Rtx) only
if it can arrive before the frame's play time. What remains is concealed by the Opus decoder (PLC), and after 80 ms of
concealment the sink plays silence instead of a drone.

Ports: UDP 47000 media, 47001 clock sync, 47002 beacons and the multicast discovery group `239.255.47.2`.

## 3. Clock synchronization

Sinks run an NTP-like exchange with the source about four times per second [`Clock/ClockEstimator.cs`]. One exchange
gives four timestamps T1..T4, from which offset = ((T2-T1)+(T3-T4))/2 and RTT = (T4-T1)-(T3-T2). Wi-Fi paths are
asymmetric and heavy-tailed, so:

1. only the fastest exchange of every 2 s bucket is kept (about the best 10-20 %);
2. buckets that are slow compared to the median are rejected (median/MAD test);
3. the model `remote(t) = t + offset + skew * (t - tRef)` is fitted by weighted least squares over a 45 s window with exponential forgetting (30 s time constant);
4. skew is only fitted once the window spans 10 s, and is limited to +/-1000 ppm.

The path asymmetry cannot be measured, only bounded (half the minimum RTT); on a LAN with a 1-2 ms ping this is well below the audible threshold.

## 4. Scheduled playout and rate control

A sample `s` must sound at `toLocal(srcTime(s)) + D + roomTrim`, where `D` is the group delay stored on the source and
`roomTrim` is the per-room offset [`Session/PlayoutEngine.cs`]. The engine measures the difference between the read
position and that schedule, low-pass filters it (0.3 s), and drives a PI controller (P term closes a small error in about 1 s;
the I term learns the constant drift between the two sound cards' crystals and is only integrated for errors below 2 ms).
The controller output changes the playback rate by at most +/-0.5 %. Fractional-position reads use a 24-tap
Kaiser-windowed sinc with a 256-phase table and linear interpolation between phases [`Dsp/SincResampler.cs`], so
correction is inaudible: no clicks and no pitch change a listener can notice. Only when the error exceeds 30 ms (delay
changed, stream restarted) does the position jump, with a 5 ms crossfade.

## 5. Group delay

`D = P99.9 of delay variation + 2 x RTT_p95 + 60 ms`, rounded up to 10 ms and not below 60 ms
[`Profiling/NetworkAnalyzer.cs`, `Profiling/DelayPolicy.cs`]. Each sink measures this during a short calibration and
reports it; the source keeps one value for the whole group. In "Auto" mode the delay grows immediately if a sink needs
40 ms or more extra, otherwise at most every 30 s, and shrinks only after a request 40 ms lower held for 5 minutes. A
new delay is applied in all rooms at the same instant.

## 6. Jitter buffer

`FrameJitterBuffer` [`Audio/FrameJitterBuffer.cs`] is a lock-free ring of 1024 encoded frames (about 10 s) indexed by
frame number. The network thread writes frames in any order (primary, RED copy, retransmission); a slot is invalidated,
filled, then published by a volatile write of its frame number. The audio thread decodes strictly in order while it
reads. A reset bumps an epoch so a stale reader position cannot mark a restarted stream as late.

## 7. Security (group key)

[`Protocol/GroupSecurity.cs`]. The optional group password is stretched with PBKDF2-HMAC-SHA256 (600,000 iterations, fixed salt) and
expanded into separate keys: control MAC, media MAC, calibration-probe MAC and the AES key.

- **Control packets** get a 20-byte trailer: UTC stamp (`i64`, strictly increasing), 8-byte truncated HMAC-SHA256 tag over the whole packet, magic `WSK1`. The receiver accepts a packet only if the stamp is within 120 s of its own UTC time and the tag has not been seen in that window (two-generation set, so reordering is harmless and a captured packet cannot be replayed). This is why PC clocks must agree to within 2 minutes when a key is used.
- **Media packets**: the payload after the header is encrypted with AES-128-CTR; the counter block is `streamId | seq | packet type | zeros | block counter`, so a keystream is never reused within a stream. An 8-byte HMAC-SHA256 tag covers header and ciphertext.
- A node without the key, or with a different key, cannot subscribe, cannot control rooms, and cannot read the audio. The key is stored with DPAPI (current user) in the settings file.

The key protects the WireSnd link between PCs only. The phone receivers are protected by the access rules below.

## 8. Phone inputs and fail-closed access

`WireSnd.Inputs.AirPlay`: mDNS responder (announces `_raop._tcp`), RTSP server (OPTIONS/ANNOUNCE/SETUP/RECORD/...), RAOP
challenge-response and RSA/AES key unwrapping, RTP audio with resend requests, ALAC decoder (managed port of the open
reference decoder). `WireSnd.Inputs.Dlna`: SSDP responder and alive notifications, own HTTP server, SOAP
AVTransport/RenderingControl/ConnectionManager, GENA event subscriptions, media download with an SSRF guard
(`NetGuard`) and Media Foundation decoders for MP3/AAC/FLAC/WMA, WAV and L16 handled in managed code.

Access is decided in one place, `InputGate` [`Inputs/InputGate.cs`]: mode "only allowed devices" (default) or "all except
blocked", plus per-device rules. It fails closed:

- `InputsRuntime` starts a receiver only if it may run at all; a service that must not run is never created, so there are no sockets and no announcements.
- A protocol receiver asks the gate before its first response and again whenever the rules change; removing permission during playback stops the session.
- `InputPlayer` queues a session, converts it to 48 kHz and checks access itself, independently of the receiver.

Identity is by MAC (via ARP) or by IP when no MAC is known; this is not spoofing-proof (see the README).

## 9. Testing approach

449 xUnit tests (`tests/WireSnd.Tests`): packet and codec round trips, a link simulator with loss/reordering/jitter
(`Simulation/LinkSimulator.cs`) driving real source and sink nodes over loopback UDP, clock estimator scenarios with drift
and asymmetry, bit-exact PCM null tests through the whole path, replay/stale/wrong-key cases, discovery fallbacks,
hand-built AirPlay and DLNA clients against the receivers, and concurrency races. Tests that need a multicast-capable network interface return early when none is available.
