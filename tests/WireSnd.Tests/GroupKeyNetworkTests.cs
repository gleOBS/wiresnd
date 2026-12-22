using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using WireSnd.Core.Audio;
using WireSnd.Core.Clock;
using WireSnd.Core.Net;
using WireSnd.Core.Protocol;
using WireSnd.Core.Session;
using Xunit;

namespace WireSnd.Tests
{
    /// <summary>Helpers shared by the new network tests.</summary>
    static class Kit
    {
        public sealed class PushCapture : IAudioCapture
        {
            public int Disposed;
            public string DeviceId => "fake";
            public event CaptureCallback Data;
            public event Action<Exception> Failed { add { } remove { } }
            public bool FailOnStart { get; set; }
            public void Start()
            {
                if (FailOnStart) throw new InvalidOperationException("capture failed to start");
            }
            public void Push(float[] s, int frames, long hostNs) => Data?.Invoke(s, frames, hostNs, CaptureFlags.None);
            public bool HasListeners => Data != null;
            public void Dispose() { Interlocked.Increment(ref Disposed); }
        }

        public static NetConfig Ports(bool noGroup = true)
        {
            int b = TestPorts.Base3();
            return new NetConfig { MediaPort = b, ClockPort = b + 1, DiscoveryPort = b + 2, MulticastGroup = noGroup ? null : new NetConfig().MulticastGroup };
        }

        public static bool WaitFor(Func<bool> cond, int ms)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { if (cond()) return true; Thread.Sleep(5); }
            return cond();
        }

        public static int Count(List<string> log, string part) { lock (log) return log.Count(m => m.Contains(part)); }

        public static List<string> Capture(Action<Action<string>> subscribe)
        {
            var list = new List<string>();
            subscribe(m => { lock (list) list.Add(m); });
            return list;
        }

        /// <summary>A 16-bit exact pseudo-random signal: every sample is known, none repeats in a long run.</summary>
        public static float Sig(long n, int ch)
        {
            uint h = (uint)(n * 2654435761u + (uint)ch * 40503u + 12345u);
            h ^= h >> 15; h *= 2246822519u; h ^= h >> 13;
            return (short)(((int)(h & 0xFFFF) - 32768) / 2) / 32768f;   // 16-bit exact
        }

        /// <summary>Pushes 10 ms blocks in real time starting at sample <paramref name="firstSample"/> of the signal.</summary>
        public static void Play(PushCapture cap, int blocks, long firstSample = 0, Func<long, int, float> sig = null)
        {
            sig = sig ?? Sig;
            var clock = StopwatchClock.Instance;
            var block = new float[480 * 2];
            long t0 = clock.NowNs;
            for (int k = 0; k < blocks; k++)
            {
                long host = t0 + k * 10_000_000L;
                while (clock.NowNs < host + 10_000_000L) Thread.Sleep(1);
                for (int i = 0; i < 480; i++)
                {
                    long n = firstSample + (long)k * 480 + i;
                    block[2 * i] = sig(n, 0);
                    block[2 * i + 1] = sig(n, 1);
                }
                cap.Push(block, 480, host);
            }
        }

        /// <summary>Where sample 0 of <see cref="Sig"/> (the one pushed first) sits on the scale of a buffer, or -1.</summary>
        public static long FindStart(IPlayoutSource buf)
        {
            // Discovery can take longer than two seconds. Search the same two seconds
            // around the just-sent signal, without reading ahead into unwritten frames.
            if (!buf.TryGetAnchor(out long latest, out _)) return -1;
            long end = (latest + 1) * PcmFrameBuffer.FrameSamples;
            return FindStart(buf, 0, Math.Max(0, end - 96000), end - 3);
        }

        public static long FindStart(IPlayoutSource buf, long firstSample, long from, long to)
        {
            var probe = new float[8];
            for (long idx = from; idx < to; idx++)
            {
                buf.CopyOut(idx, probe, 0, 4);
                bool ok = true;
                for (int i = 0; i < 4 && ok; i++) ok = probe[2 * i] == Sig(firstSample + i, 0) && probe[2 * i + 1] == Sig(firstSample + i, 1);
                if (ok) return idx;
            }
            return -1;
        }

        public static void AssertSignal(IPlayoutSource buf, long start, long firstSample, int samples)
        {
            var got = new float[samples * 2];
            Assert.Equal(0, buf.CopyOut(start, got, 0, samples));
            for (int i = 0; i < samples; i++)
            {
                Assert.Equal(Sig(firstSample + i, 0), got[2 * i]);
                Assert.Equal(Sig(firstSample + i, 1), got[2 * i + 1]);
            }
        }
    }

    /// <summary>The group key on the real UDP path: what works with it, and what is refused without it.</summary>
    [Collection("network")]
    public class GroupKeyNetworkTests
    {
        const string Key = "синяя капуста 42";

        public GroupKeyNetworkTests() { foreach (var k in new[] { Key, "не тот ключ" }) WireSnd.Core.Protocol.GroupKeys.Derive(k); }

        [Fact]
        public void WithTheRightKeyPcmArrivesBitExactThroughEncryption()
        {
            var net = Kit.Ports();
            var cap = new Kit.PushCapture();
            using (var src = new SourceNode(cap, new SourceOptions { Name = "k", Codec = StreamCodec.Pcm, GroupKey = Key }, net))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            using (var local = SinkNode.Local(null))
            {
                sink.GroupKey = Key;
                src.AttachLocal(local);
                src.Start();
                sink.Start();
                Assert.True(Kit.WaitFor(() => src.SinkCount == 1, 3000), "sink did not subscribe");
                Assert.True(Kit.WaitFor(() => sink.Clock.Valid, 3000), "clock did not sync through the key");
                Assert.Equal(GroupKeyStatus.Ok, sink.GroupKeyState);

                Kit.Play(cap, 60);
                Assert.True(Kit.WaitFor(() => sink.Buffer.LatestFrame >= 55, 2000), "no packets arrived");
                Thread.Sleep(200);

                long start = Kit.FindStart(sink.Buffer);
                Assert.True(start >= 0, "signal not found in the sink buffer");
                Kit.AssertSignal(sink.Buffer, start, 0, 24000);

                // the sink on the source PC takes the audio without the network and without any key
                long lstart = Kit.FindStart(local.LocalBuffer);
                Assert.Equal(start, lstart);
                Kit.AssertSignal(local.LocalBuffer, lstart, 0, 24000);
                Assert.Equal(0, src.AuthRejected);
            }
        }

        [Fact]
        public void KeyedOpusSurvivesBurstLossThroughRedAndNack()
        {
            var net = Kit.Ports();
            var cap = new Kit.PushCapture();
            using (var src = new SourceNode(cap, new SourceOptions { Name = "k", GroupKey = Key }, net))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                sink.GroupKey = Key;
                long dropped = 0;
                sink.TestDrop = h =>
                {
                    if (h.Type == PacketType.Rtx || h.Seq < 20) return false;
                    uint phase = h.Seq % 25;
                    uint burst = (h.Seq / 25) % 3 == 0 ? 1u : (h.Seq / 25) % 3 == 1 ? 2u : 5u;
                    if (phase >= burst) return false;
                    dropped++;
                    return true;
                };
                src.Start();
                sink.Start();
                Assert.True(Kit.WaitFor(() => src.SinkCount == 1 && sink.Clock.Valid, 4000));

                Kit.Play(cap, 200, 0, (n, ch) => (float)(0.5 * Math.Sin(2 * Math.PI * (ch == 0 ? 440 : 660) * n / 48000.0)));
                Thread.Sleep(300);

                long first = sink.Buffer.FirstFrame, latest = sink.Buffer.LatestFrame;
                Assert.True(latest - first > 150, $"only {latest - first} frames arrived");
                Assert.True(dropped > 10);
                for (long f = first; f <= latest - 10; f++) Assert.True(sink.Buffer.Has(f), $"frame {f} was not recovered");
                Assert.True(sink.RedRecovered > 0, "RED did not repair anything through the key");
                Assert.True(sink.RtxRecovered > 0, "NACK did not repair anything through the key");
                Assert.Equal(0, sink.Buffer.ConcealedFrames);
            }
        }

        [Fact]
        public void WithoutTheKeyOrWithAnotherTheSinkIsNotSubscribedAndHearsNothing()
        {
            var net = Kit.Ports();
            var cap = new Kit.PushCapture();
            using (var src = new SourceNode(cap, new SourceOptions { Name = "k", Codec = StreamCodec.Pcm, GroupKey = Key }, net))
            using (var plain = SinkNode.Network(null, IPAddress.Loopback, net))
            using (var wrong = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                var srcLog = Kit.Capture(a => src.Log += a);
                wrong.GroupKey = "не тот ключ";
                src.Start();
                plain.Start();
                wrong.Start();
                Kit.Play(cap, 120);
                Thread.Sleep(300);

                Assert.Equal(0, src.SinkCount);
                Assert.Equal(0, plain.Packets);
                Assert.Equal(0, wrong.Packets);
                Assert.True(plain.Buffer.LatestFrame < 0 && wrong.Buffer.LatestFrame < 0);
                Assert.True(src.AuthRejected > 0);
                // one line per address a minute, not one per packet
                Assert.Equal(1, Kit.Count(srcLog, "отклонён 127.0.0.1: "));
                Assert.Equal(0, Kit.Count(srcLog, "подключился"));
            }
        }

        [Fact]
        public void ASourceWithoutKeyAndASinkWithOneDoNotConnect()
        {
            var net = Kit.Ports();
            var cap = new Kit.PushCapture();
            using (var src = new SourceNode(cap, new SourceOptions { Name = "open", Codec = StreamCodec.Pcm }, net))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                var srcLog = Kit.Capture(a => src.Log += a);
                sink.GroupKey = Key;
                src.Start();
                sink.Start();
                Kit.Play(cap, 100);
                Thread.Sleep(300);
                Assert.Equal(0, src.SinkCount);   // the keyed Subscribe is not for a source that has no key
                Assert.Equal(0, sink.Packets);
                Assert.False(sink.Clock.Valid);
                Assert.True(Kit.Count(srcLog, "отклонён") >= 1);
            }
        }

        static byte[] Seal(GroupSecurity s, byte[] plain)
        {
            var b = new byte[plain.Length + ControlAuth.TrailerSize];
            Array.Copy(plain, b, plain.Length);
            int l = s.Control.Seal(b, plain.Length);
            return b.AsSpan(0, l).ToArray();
        }

        static byte[] Plain(PacketType type, uint stream = 0)
        {
            var b = new byte[PacketHeader.Size];
            new PacketHeader { Type = type, StreamId = stream }.Write(b);
            return b;
        }

        [Fact]
        public void CommandsCalibrationAndClockAreNotServedWithoutTheKey()
        {
            var net = Kit.Ports();
            using (var src = new SourceNode(new Kit.PushCapture(), new SourceOptions { Name = "k", GroupKey = Key }, net))
            using (var a = SinkNode.Network(null, IPAddress.Loopback, net))
            using (var raw = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                var srcLog = Kit.Capture(x => src.Log += x);
                a.GroupKey = Key; a.RoomId = 11; a.Name = "A";
                src.Start();
                a.Start();
                Assert.True(Kit.WaitFor(() => src.SinkCount == 1 && src.FindSink(11) != null, 3000));
                var target = new IPEndPoint(IPAddress.Loopback, net.MediaPort);

                // the same address as the real sink, but no key: a room command, a calibration start, a group command, an unsubscribe
                var rc = new byte[RoomCommandPacket.Size];
                new RoomCommandPacket { StreamId = src.StreamId, Number = 1, RoomId = 11, VolumePermille = 100, Muted = true }.Write(rc);
                raw.SendTo(rc, target);
                var gcb = new byte[GroupCommandPacket.Size];
                new GroupCommandPacket { StreamId = src.StreamId, Number = 1, HasTest = true, TestOn = true, HasDelay = true, DelayMs = 777 }.Write(gcb);
                raw.SendTo(gcb, target);
                var ps = new byte[ProbeStartPacket.Size];
                new ProbeStartPacket { SessionId = 4242, DurationMs = 300, Rate = 50, PacketSize = 200 }.Write(ps);
                raw.SendTo(ps, target);
                raw.SendTo(Plain(PacketType.Unsubscribe), target);
                raw.SendTo(Plain(PacketType.FindSource), target);
                Thread.Sleep(400);
                Assert.Equal(1000, a.VolumePermille);
                Assert.False(a.Muted);
                Assert.False(src.SyncTest);
                Assert.NotEqual(777, src.DelayMs);
                Assert.Equal(0, Kit.Count(srcLog, "тестовый поток"));
                Assert.Equal(1, src.SinkCount);

                // the clock service answers nobody without the tag
                var req = new byte[ClockPacket.Size];
                new ClockPacket { Type = PacketType.ClockRequest, ClientId = 1, Seq = 1, T1 = 5 }.Write(req);
                raw.ReceiveTimeout = 400;
                raw.SendTo(req, new IPEndPoint(IPAddress.Loopback, net.ClockPort));
                var reply = new byte[200];
                EndPoint ep = new IPEndPoint(IPAddress.Any, 0);
                Assert.ThrowsAny<SocketException>(() => raw.ReceiveFrom(reply, ref ep));

                // with the key the same packets are served: calibration and the clock of the real sink
                Assert.True(Kit.WaitFor(() => a.Clock.Valid, 3000), "the keyed clock exchange does not work");
                var report = a.Calibrate(800);
                Assert.True(report.Received > 40, $"received {report.Received}");
                Assert.True(Kit.Count(srcLog, "тестовый поток") >= 1);
            }
        }

        [Fact]
        public void ACapturedControlPacketCannotBeReplayed()
        {
            var net = Kit.Ports();
            using (var src = new SourceNode(new Kit.PushCapture(), new SourceOptions { Name = "k", GroupKey = Key }, net))
            using (var raw = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                src.Start();
                var target = new IPEndPoint(IPAddress.Loopback, net.MediaPort);
                var sender = GroupSecurity.Create(Key);

                var sub = new byte[SubscribePacket.MaxSize];
                int len = new SubscribePacket { HasRoom = true, Name = "raw", RoomId = 77 }.Write(sub);
                var subscribe = Seal(sender, sub.AsSpan(0, len).ToArray());   // what an eavesdropper records
                raw.SendTo(subscribe, target);
                Assert.True(Kit.WaitFor(() => src.SinkCount == 1, 2000), "a sealed Subscribe was not taken");

                raw.SendTo(Seal(sender, Plain(PacketType.Unsubscribe)), target);
                Assert.True(Kit.WaitFor(() => src.SinkCount == 0, 2000));

                raw.SendTo(subscribe, target);            // the recorded packet again
                Thread.Sleep(400);
                Assert.Equal(0, src.SinkCount);

                raw.SendTo(Seal(sender, sub.AsSpan(0, len).ToArray()), target);   // a fresh one from the key's holder is fine
                Assert.True(Kit.WaitFor(() => src.SinkCount == 1, 2000));

                // a packet stamped ten minutes ago (a replay from long before, or a PC with a wrong clock) is stale
                var old = GroupSecurity.Create(Key);
                old.Control.NowMs = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 600_000;
                raw.SendTo(Seal(old, Plain(PacketType.Unsubscribe)), target);
                Thread.Sleep(300);
                Assert.Equal(1, src.SinkCount);
            }
        }

        [Fact]
        public void KeyedRoomCommandsAndGroupCommandsWork()
        {
            var net = Kit.Ports();
            using (var src = new SourceNode(new Kit.PushCapture(), new SourceOptions { Name = "k", GroupKey = Key }, net))
            using (var a = SinkNode.Network(null, IPAddress.Loopback, net))
            using (var b = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                a.GroupKey = Key; a.RoomId = 1; a.Name = "A";
                b.GroupKey = Key; b.RoomId = 2; b.Name = "B";
                src.Start(); a.Start(); b.Start();
                Assert.True(Kit.WaitFor(() => src.SinkCount == 2 && a.GetRooms().Count == 2 && b.GetRooms().Count == 2, 4000), "room list did not arrive through the key");

                Assert.True(a.SetRoom(2, 300, true, -40));
                Assert.True(Kit.WaitFor(() => b.VolumePermille == 300 && b.Muted && b.TrimMs == -40, 3000));
                Assert.True(a.SetGroupDelay(false, 333));
                Assert.True(Kit.WaitFor(() => src.DelayMs == 333 && !src.DelayAuto && b.GroupDelayMs == 333 && !b.GroupDelayAuto, 3000));
                Assert.True(b.SetSyncTest(true));
                Assert.True(Kit.WaitFor(() => src.SyncTest && a.SyncTest, 3000));
            }
        }

        [Fact]
        public void ChangingTheKeyAtRunTimeDropsTheOldSubscribers()
        {
            var net = Kit.Ports();
            using (var src = new SourceNode(new Kit.PushCapture(), new SourceOptions { Name = "k" }, net))
            using (var a = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                src.Start(); a.Start();
                Assert.True(Kit.WaitFor(() => src.SinkCount == 1, 3000));
                src.GroupKey = Key;
                Assert.Equal(Key, src.GroupKey);
                Assert.Equal(0, src.SinkCount);
                Thread.Sleep(1500);
                Assert.Equal(0, src.SinkCount);          // the sink has no key: it cannot come back
                a.GroupKey = Key;
                Assert.True(Kit.WaitFor(() => src.SinkCount == 1, 3000));
                src.GroupKey = "";
                Assert.Equal("", src.GroupKey);
            }
        }
    }
}
