using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WireSnd.Core.Audio;
using WireSnd.Core.Clock;
using WireSnd.Core.Net;
using WireSnd.Core.Profiling;
using WireSnd.Core.Protocol;
using WireSnd.Core.Session;
using Xunit;

namespace WireSnd.Tests
{
    static class GroupTestInit
    {
        /// <summary>The program derives keys with 600 000 iterations (a second per phrase); the tests with 2 000, except the one that checks the real count.</summary>
        [ModuleInitializer]
        internal static void Init() => GroupKeys.IterationsInUse = 2000;
    }

    /// <summary>The second round of hardening: key derivation, replays, foreign hosts, rationing, shutdown races.</summary>
    [Collection("network")]
    public class GroupHardeningTests
    {
        const string Key = "защита связки 123";

        public GroupHardeningTests()
        {
            foreach (var k in new[] { Key, "другой ключ", "медленная фраза" }) GroupKeys.Derive(k);
        }

        // ---- 1: the key ----

        [Fact]
        public void DerivationUsesSixHundredThousandIterationsAndMatchesTheFramework()
        {
            Assert.Equal(600_000, GroupKeys.Iterations);
            var salt = Encoding.UTF8.GetBytes("WireSnd.GroupKey.v1");
            var pw = Encoding.UTF8.GetBytes("полная проверка итераций");
            var expected = Rfc2898DeriveBytes.Pbkdf2(pw, salt, GroupKeys.Iterations, HashAlgorithmName.SHA256, 32);
            Assert.Equal(expected, GroupKeys.Pbkdf2(pw, salt, GroupKeys.Iterations));
        }

        [Fact]
        public void WeakPassphrasesAreOnlyFlagged()
        {
            Assert.Equal(8, GroupSecurity.MinPassphraseLength);
            Assert.True(GroupSecurity.IsWeak("1234567"));
            Assert.True(GroupSecurity.IsWeak("  abc  "));
            Assert.True(GroupSecurity.IsWeak(null));
            Assert.False(GroupSecurity.IsWeak("12345678"));
            Assert.False(GroupSecurity.IsWeak("  длинная фраза "));
            Assert.NotNull(GroupSecurity.Create("abc"));   // a hint for the UI, not a ban
        }

        [Fact]
        public void WhileTheKeyIsDerivedTheNodeIsClosedNotOpen()
        {
            const string slow = "очень медленная фраза";
            GroupKeys.TestDelayMs[slow] = 900;
            try
            {
                var net = Kit.Ports();
                var t0 = DateTime.UtcNow;
                using (var src = new SourceNode(new Kit.PushCapture(), new SourceOptions { Name = "slow", GroupKey = slow }, net))
                using (var keyless = SinkNode.Network(null, IPAddress.Loopback, net))
                using (var keyed = SinkNode.Network(null, IPAddress.Loopback, net))
                {
                    Assert.True((DateTime.UtcNow - t0).TotalMilliseconds < 500, "setting the key must not wait for it");
                    Assert.False(src.GroupKeyReady);
                    Assert.Equal(slow, src.GroupKey);
                    keyed.GroupKey = slow;
                    Assert.False(keyed.GroupKeyReady);
                    Assert.Equal(GroupKeyStatus.Deriving, keyed.GroupKeyState);
                    src.Start(); keyless.Start(); keyed.Start();
                    Thread.Sleep(500);
                    Assert.Equal(0, src.SinkCount);               // neither the sink without a key nor the one whose key is not ready
                    Assert.True(Kit.WaitFor(() => src.GroupKeyReady && keyed.GroupKeyReady, 4000));
                    Assert.True(Kit.WaitFor(() => src.SinkCount == 1 && keyed.Clock.Valid, 4000), "the keyed sink did not connect once the keys were ready");
                    Assert.Equal(GroupKeyStatus.Ok, keyed.GroupKeyState);
                    Thread.Sleep(1200);
                    Assert.Equal(1, src.SinkCount);               // the sink without a key stayed out
                    Assert.Equal(0, keyless.Packets);
                }
            }
            finally { GroupKeys.TestDelayMs.TryRemove(slow, out _); }
        }

        // ---- 4: the replay memory covers the whole acceptance window ----

        [Fact]
        public void APacketFromAFastClockCannotBeReplayedWhileItStillCounts()
        {
            long now = 1_700_000_000_000L;
            var snd = GroupSecurity.Create(Key);
            var rcv = GroupSecurity.Create(Key);
            long rnow = now;
            snd.Control.NowMs = () => now + 119_000;     // a sender whose clock is 119 s ahead
            rcv.Control.NowMs = () => rnow;
            var plain = new byte[PacketHeader.Size];
            new PacketHeader { Type = PacketType.Unsubscribe }.Write(plain);
            var buf = new byte[plain.Length + ControlAuth.TrailerSize];
            Array.Copy(plain, buf, plain.Length);
            int len = snd.Control.Seal(buf, plain.Length);
            var sealedPacket = buf.AsSpan(0, len).ToArray();

            var c = (byte[])sealedPacket.Clone(); int l = len;
            Assert.Equal(AuthResult.Ok, rcv.Control.Open(c, ref l));
            // the packet can be accepted until its stamp + 120 s = receiver time now + 239 s: until then a copy is a replay, at every moment
            for (long step = 1; step <= 238_000; step += 997)
            {
                rnow = now + step;
                c = (byte[])sealedPacket.Clone(); l = len;
                Assert.Equal(AuthResult.Replay, rcv.Control.Open(c, ref l));
            }
            rnow = now + 239_500;
            c = (byte[])sealedPacket.Clone(); l = len;
            var last = rcv.Control.Open(c, ref l);
            Assert.True(last == AuthResult.Stale || last == AuthResult.Replay);   // never Ok
            rnow = now + 241_000;
            c = (byte[])sealedPacket.Clone(); l = len;
            Assert.Equal(AuthResult.Stale, rcv.Control.Open(c, ref l));

            // many seconds of traffic do not make the table grow without end: old seconds are reused
            var snd2 = GroupSecurity.Create(Key);
            long t = now + 300_000;
            snd2.Control.NowMs = () => t;
            rcv.Control.NowMs = () => t;
            for (int i = 0; i < 2000; i++)
            {
                t += 500;
                var b = new byte[plain.Length + ControlAuth.TrailerSize];
                Array.Copy(plain, b, plain.Length);
                int bl = snd2.Control.Seal(b, plain.Length);
                Assert.Equal(AuthResult.Ok, rcv.Control.Open(b, ref bl));
            }
        }

        [Fact]
        public void APacketThatMerelyEndsInTheMagicIsNotSealed()
        {
            var b = new byte[80];
            new PacketHeader { Type = PacketType.Subscribe }.Write(b);
            b[76] = 0x57; b[77] = 0x53; b[78] = 0x4B; b[79] = 0x31;
            Assert.False(ControlAuth.HasTrailer(b, 80));            // the stamp before it is not a date
            var sec = GroupSecurity.Create(Key);
            var ok = new byte[60 + ControlAuth.TrailerSize];
            new PacketHeader { Type = PacketType.Subscribe }.Write(ok);
            int len = sec.Control.Seal(ok, 40);
            Assert.True(ControlAuth.HasTrailer(ok, len));
        }

        // ---- 7: the calibration stream has a key of its own ----

        [Fact]
        public void ACalibrationTagIsNotAMediaTag()
        {
            var a = GroupSecurity.Create(Key);
            var buf = new byte[PacketHeader.Size + 300 + 16];
            new PacketHeader { Type = PacketType.Media, StreamId = 4, Seq = 1, FrameSamples = 480 }.Write(buf);
            int len = a.Media.TagOnly(buf, PacketHeader.Size + 300);
            int l2 = len;
            Assert.True(a.Media.OpenTagOnly(buf, ref l2));
            // the same bytes are not a valid sealed media packet (and the other way round)
            l2 = len;
            Assert.False(a.Media.Open((byte[])buf.Clone(), ref l2));
            var m = new byte[PacketHeader.Size + 300 + 16];
            new PacketHeader { Type = PacketType.Media, StreamId = 4, Seq = 1, FrameSamples = 480 }.Write(m);
            int ml = a.Media.Seal(m, PacketHeader.Size + 300);
            Assert.False(a.Media.OpenTagOnly(m, ref ml));
        }

        [Fact]
        public void TheNonceTakesTheFrameNumberBeyond32Bits()
        {
            var s = GroupSecurity.Create(Key);
            byte[] Make(ulong frame)
            {
                var b = new byte[PacketHeader.Size + 100 + 16];
                new PacketHeader { Type = PacketType.Media, StreamId = 9, Seq = 5, SampleIndex = frame * 480, FrameSamples = 480 }.Write(b);
                s.Media.Seal(b, PacketHeader.Size + 100);
                return b.Skip(PacketHeader.Size).Take(100).ToArray();
            }
            // the same Seq (the low 32 bits of the frame number) 2^32 frames apart: not the same keystream
            Assert.NotEqual(Make(5), Make(5 + (1UL << 32)));
            Assert.NotEqual(Make(5 + (1UL << 32)), Make(5 + (2UL << 32)));
        }

        // ---- 2: replayed media ----

        sealed class FakeSource : IDisposable
        {
            public readonly Socket Sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            public IPEndPoint Sink;
            public FakeSource(int port) { Sock.Bind(new IPEndPoint(IPAddress.Loopback, port)); Sock.ReceiveTimeout = 200; }

            /// <summary>Waits for the sink's Subscribe and remembers where it came from.</summary>
            public bool WaitSubscribe(int ms)
            {
                var buf = new byte[1500];
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < ms)
                {
                    EndPoint ep = new IPEndPoint(IPAddress.Any, 0);
                    int n;
                    try { n = Sock.ReceiveFrom(buf, ref ep); } catch (SocketException) { continue; }
                    if (n >= PacketHeader.Size && buf[3] == (byte)PacketType.Subscribe) { Sink = (IPEndPoint)ep; return true; }
                }
                return false;
            }

            public void Send(byte[] p) => Sock.SendTo(p, Sink);
            public void Dispose() => Sock.Dispose();
        }

        static byte[] Beacon(GroupSecurity sec, uint stream, byte flags = 0)
        {
            var b = new byte[BeaconPacket.MaxSize + ControlAuth.TrailerSize];
            int len = new BeaconPacket { StreamId = stream, DelayMs = 200, Flags = flags, Name = "fake", ForceApplyAt = sec != null }.Write(b);
            if (sec != null) len = sec.Control.Seal(b, len);
            return b.AsSpan(0, len).ToArray();
        }

        static byte[] MediaOf(uint stream, long frame, GroupSecurity sec)
        {
            var b = new byte[PacketHeader.Size + 2 + 1920 + 64];
            var f = new float[960];
            for (int i = 0; i < 480; i++) { f[2 * i] = Kit.Sig(frame * 480 + i, 0); f[2 * i + 1] = Kit.Sig(frame * 480 + i, 1); }
            var pcm = new byte[1920];
            Pcm16.Encode(f, 0, 960, pcm);
            var h = new PacketHeader { Type = PacketType.Media, StreamId = stream, Seq = (uint)frame, SampleIndex = (ulong)(frame * 480), SrcTimeNs = frame * 10_000_000L, Flags = MediaFlags.CodecPcm, FrameSamples = 480 };
            var w = new MediaPacketWriter(b, h);
            w.Primary(pcm);
            int len = w.Finish();
            if (sec != null) len = sec.Media.Seal(b, len);
            return b.AsSpan(0, len).ToArray();
        }

        [Fact]
        public void ReplayedOldMediaDoesNotRestartTheStreamOrChangeTheSound()
        {
            var net = Kit.Ports();
            var sec = GroupSecurity.Create(Key);
            using (var fake = new FakeSource(net.MediaPort))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                var log = Kit.Capture(a => sink.Log += a);
                sink.GroupKey = Key;
                sink.Start();
                Assert.True(fake.WaitSubscribe(3000), "no Subscribe from the sink");
                fake.Send(Beacon(sec, 777));
                Thread.Sleep(150);

                var recorded = new Dictionary<long, byte[]>();
                for (long f = 100; f < 110; f++) { recorded[f] = MediaOf(777, f, sec); fake.Send(recorded[f]); }
                Assert.True(Kit.WaitFor(() => sink.Packets >= 10, 2000));
                // a real jump forward (the source PC slept): taken once the next packet confirms it
                for (long f = 2000; f < 2004; f++) { fake.Send(MediaOf(777, f, sec)); Thread.Sleep(5); }
                Assert.True(Kit.WaitFor(() => sink.Buffer.Has(2003), 2000), "a jump forward was not followed");
                long packets = sink.Packets;
                Assert.Equal(1, Kit.Count(log, "Новый поток"));

                // an eavesdropper repeats two old packets (right tags, right stream) and a recent one
                fake.Send(recorded[100]); fake.Send(recorded[101]);
                fake.Send(recorded[100]); fake.Send(recorded[101]);
                fake.Send(MediaOf(777, 2003, sec));
                Thread.Sleep(300);

                Assert.Equal(packets, sink.Packets);                       // none of them reached the buffer or the statistics
                Assert.Equal(1, Kit.Count(log, "Новый поток"));
                Assert.True(sink.Buffer.Has(2002) && sink.Buffer.Has(2003));   // nothing was reset
                Assert.Equal(2003, sink.Buffer.LatestFrame);
                var got = new float[480 * 2];
                Assert.Equal(0, sink.Buffer.CopyOut(2002 * 480L, got, 0, 480));
                for (int i = 0; i < 480; i++)
                {
                    Assert.Equal(Kit.Sig(2002 * 480L + i, 0), got[2 * i]);
                    Assert.Equal(Kit.Sig(2002 * 480L + i, 1), got[2 * i + 1]);
                }
            }
        }

        // ---- 16: a stream that does not match the key setting ----

        [Fact]
        public void AManualSourceWhoseStreamDoesNotMatchTheKeySettingIsRefusedWithAState()
        {
            // a keyed sink, an open stream
            var net = Kit.Ports();
            using (var fake = new FakeSource(net.MediaPort))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                sink.GroupKey = Key;
                sink.Start();
                Assert.True(fake.WaitSubscribe(3000));
                for (long f = 10; f < 30; f++) fake.Send(MediaOf(5, f, null));
                Thread.Sleep(300);
                Assert.Equal(0, sink.Packets);
                Assert.Equal(GroupKeyStatus.SourceHasNoKey, sink.GroupKeyState);
            }

            // a sink without a key, a protected source: its beacon says so, its encrypted media is not played
            var net2 = Kit.Ports();
            var sec = GroupSecurity.Create(Key);
            using (var fake = new FakeSource(net2.MediaPort))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net2))
            {
                sink.Start();
                Assert.True(fake.WaitSubscribe(3000));
                fake.Send(Beacon(sec, 5));
                Thread.Sleep(150);
                Assert.Equal(GroupKeyStatus.KeyRequired, sink.GroupKeyState);
                for (long f = 10; f < 30; f++) fake.Send(MediaOf(5, f, sec));
                Thread.Sleep(300);
                Assert.Equal(0, sink.Packets);
                Assert.Equal(GroupKeyStatus.KeyRequired, sink.GroupKeyState);
            }
        }

        // ---- 3: a stranger cannot spoil the state ----

        [Fact]
        public void AStrangersBeaconsDoNotChangeTheStateOfAConnectedSink()
        {
            var net = Kit.Ports();
            using (var src = new SourceNode(new Kit.PushCapture(), new SourceOptions { Name = "real", GroupKey = Key }, net))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            using (var stranger = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                sink.GroupKey = Key;
                src.Start(); sink.Start();
                Assert.True(Kit.WaitFor(() => src.SinkCount == 1 && sink.Clock.Valid, 4000));
                Assert.Equal(GroupKeyStatus.Ok, sink.GroupKeyState);

                stranger.Bind(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));
                var to = new IPEndPoint(IPAddress.Loopback, net.DiscoveryPort);
                var other = GroupSecurity.Create("другой ключ");
                long before = sink.AuthRejected;
                for (int i = 0; i < 5; i++)
                {
                    stranger.SendTo(Beacon(null, 42), to);          // no key
                    stranger.SendTo(Beacon(other, 43), to);         // another key
                    Thread.Sleep(20);
                }
                Assert.True(Kit.WaitFor(() => sink.AuthRejected >= before + 10, 2000), "the stranger's packets did not arrive");
                Assert.Equal(GroupKeyStatus.Ok, sink.GroupKeyState);
                Assert.Equal(1, src.SinkCount);
                Assert.True(sink.Clock.Valid);
            }
        }

        // ---- 5: the answers to "who is the source?" are rationed ----

        [Fact]
        public void AnswersToQuestionsAreRationedAndShort()
        {
            var net = Kit.Ports();
            using (var src = new SourceNode(new Kit.PushCapture(), new SourceOptions { Name = new string('Ж', 90) }, net))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                src.TestNoBroadcast = true; src.TestNoMulticast = true;
                src.Start(); sink.Start();
                Assert.True(Kit.WaitFor(() => src.SinkCount == 1, 3000));   // 127.0.0.1 is a known subscriber
                var target = new IPEndPoint(IPAddress.Loopback, net.MediaPort);
                var q = new byte[FindSourcePacket.Size];
                FindSourcePacket.Write(q, 1, 1);

                int Answers(List<Socket> socks)
                {
                    int n = 0;
                    var buf = new byte[1500];
                    foreach (var s in socks)
                        while (s.Available > 0)
                        {
                            EndPoint ep = new IPEndPoint(IPAddress.Any, 0);
                            int len = s.ReceiveFrom(buf, ref ep);
                            Assert.True(len <= PacketHeader.Size + 4 + 32 + 8, $"the answer is {len} bytes");
                            n++;
                        }
                    return n;
                }

                // one address asking over and over: one answer
                var one = new List<Socket>();
                var s0 = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                s0.Bind(new IPEndPoint(IPAddress.Parse("127.0.0.3"), 0));
                one.Add(s0);
                for (int i = 0; i < 40; i++) s0.SendTo(q, target);
                Thread.Sleep(250);
                Assert.Equal(1, Answers(one));

                // sixty different strangers at once: not more than the ration lets through
                var strangers = new List<Socket>();
                for (int i = 10; i < 70; i++)
                {
                    var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    s.Bind(new IPEndPoint(IPAddress.Parse("127.0.0." + i), 0));
                    strangers.Add(s);
                }
                foreach (var s in strangers) s.SendTo(q, target);
                Thread.Sleep(400);
                int got = Answers(strangers);
                Assert.InRange(got, 5, 16);                                 // 20 a second with a burst of 10

                // …and the sink that is subscribed still gets its answer while the strangers' ration is used up
                var known = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                known.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                known.SendTo(q, target);
                Thread.Sleep(250);
                Assert.Equal(1, Answers(new List<Socket> { known }));
                foreach (var s in strangers) s.Dispose();
                s0.Dispose(); known.Dispose();
            }
        }

        // ---- 10: the probe server's limits ----

        static byte[] ProbeStartOf(uint session, int rate, int size, int durationMs)
        {
            var b = new byte[ProbeStartPacket.Size];
            new ProbeStartPacket { SessionId = session, DurationMs = (uint)durationMs, Rate = (ushort)rate, PacketSize = (ushort)size }.Write(b);
            return b;
        }

        [Fact]
        public void TheStandaloneProbeServerIsLimitedUnlessAskedNotToBeAndCanBeKeyed()
        {
            int Sessions(ProbeServer srv, Func<IPEndPoint, Action<byte[]>> unused, int port, byte[][] packets, GroupSecurity seal = null)
            {
                int started = 0;
                srv.Log += m => { if (m.Contains("тестовый поток")) Interlocked.Increment(ref started); };
                using (var raw = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    foreach (var p in packets)
                    {
                        var b = p;
                        if (seal != null)
                        {
                            var x = new byte[p.Length + ControlAuth.TrailerSize];
                            Array.Copy(p, x, p.Length);
                            b = x.AsSpan(0, seal.Control.Seal(x, p.Length)).ToArray();
                        }
                        raw.SendTo(b, new IPEndPoint(IPAddress.Loopback, port));
                    }
                    Thread.Sleep(400);
                }
                return Volatile.Read(ref started);
            }

            // limited (the default): two sessions at a time; a stream over 250 000 B/s or over 60 s is not started at all
            int port = TestPorts.Base3();
            using (var srv = new ProbeServer(port, null, false, null))
                Assert.Equal(2, Sessions(srv, null, port, new[] { ProbeStartOf(1, 50, 600, 1500), ProbeStartOf(2, 50, 600, 1500), ProbeStartOf(3, 50, 600, 1500) }));
            port = TestPorts.Base3();
            using (var srv = new ProbeServer(port, null, false, null))
                Assert.Equal(0, Sessions(srv, null, port, new[] { ProbeStartOf(1, 500, 1000, 1000), ProbeStartOf(2, 50, 600, 90_000) }));

            // --unlimited: as before
            port = TestPorts.Base3();
            using (var srv = new ProbeServer(port, null, true, null))
                Assert.Equal(3, Sessions(srv, null, port, new[] { ProbeStartOf(1, 500, 1000, 1000), ProbeStartOf(2, 50, 600, 90_000), ProbeStartOf(3, 50, 600, 1500) }));

            // with a key: only the key's holders are served
            port = TestPorts.Base3();
            using (var srv = new ProbeServer(port, null, false, Key))
                Assert.Equal(0, Sessions(srv, null, port, new[] { ProbeStartOf(1, 50, 600, 1000) }));
            port = TestPorts.Base3();
            using (var srv = new ProbeServer(port, null, false, Key))
                Assert.Equal(1, Sessions(srv, null, port, new[] { ProbeStartOf(1, 50, 600, 1000) }, GroupSecurity.Create(Key)));
        }

        // ---- 11: SetCapture against Dispose ----

        [Fact]
        public void ACaptureSetWhileTheSourceIsDisposedIsNeverLeftRunning()
        {
            for (int round = 0; round < 25; round++)
            {
                var src = new SourceNode(new Kit.PushCapture(), new SourceOptions { Name = "race" }, Kit.Ports());
                src.Start();
                var late = new Kit.PushCapture();
                var go = new ManualResetEventSlim();
                var a = new Thread(() => { go.Wait(); src.Dispose(); });
                var b = new Thread(() => { go.Wait(); src.SetCapture(late); });
                a.Start(); b.Start();
                go.Set();
                a.Join(); b.Join();
                Assert.Equal(1, late.Disposed);          // attached and then released by Dispose, or released at once
                Assert.False(late.HasListeners);
                src.SetCapture(new Kit.PushCapture());   // and after Dispose it is refused
            }
        }

        // ---- 12: stable ids of the local sinks ----

        [Fact]
        public void LocalIdsStayWithTheirSinks()
        {
            using (var src = new SourceNode(new Kit.PushCapture(), new SourceOptions { Name = "ids" }, Kit.Ports()))
            using (var a = SinkNode.Local(null))
            using (var b = SinkNode.Local(null))
            using (var c = SinkNode.Local(null))
            {
                a.RoomId = 0xA1; b.RoomId = 0xB2; c.RoomId = 0xC3;
                src.AttachLocal(a); src.AttachLocal(b); src.AttachLocal(c);
                Assert.Equal(new[] { "local", "local:000000b2", "local:000000c3" }, src.GetSinks().Select(s => s.Id).ToArray());

                Assert.True(src.DetachLocal(a));
                // "local" was the first one's and stays so: a late command for it finds nobody, least of all the next sink
                Assert.False(src.SetSinkVolume("local", 100, false));
                Assert.Equal(1000, b.VolumePermille);
                Assert.Equal(new[] { "local:000000b2", "local:000000c3" }, src.GetSinks().Select(s => s.Id).ToArray());
                Assert.True(src.SetSinkVolume("local:000000b2", 300, false));
                Assert.Equal(300, b.VolumePermille);

                // when it comes back it is "local" again
                src.AttachLocal(a);
                Assert.Equal("local", src.GetSinks().First(s => s.RoomId == 0xA1).Id);
                Assert.True(src.SetSinkVolume("local", 200, false));
                Assert.Equal(200, a.VolumePermille);

                // a changed room id: the command for the old id finds nobody
                b.RoomId = 0xBB;
                Assert.False(src.SetSinkVolume("local:000000b2", 50, false));
                Assert.Equal(300, b.VolumePermille);
                Assert.Equal(1000, c.VolumePermille);
                Assert.True(src.SetSinkVolume("local:000000bb", 50, false));
                Assert.Equal(50, b.VolumePermille);
                Assert.Equal("local", src.GetSinks().First(s => s.RoomId == 0xA1).Id);
            }
        }

        // ---- 13/14: trim and delay ----

        [Fact]
        public void TheClampIsLoggedOutsideTheRoomLockAndTheTrimNeverOutrunsTheDelay()
        {
            using (var local = SinkNode.Local(null))
            {
                local.ApplySourceDelay(400, false);
                local.TrimMs = -300;
                Assert.Equal(-300, local.Playout.TrimMs);
                bool reentered = false;
                Action<string> handler = line =>
                {
                    // the handler needs the room's lock on another thread: it would never get it if the line were written under it
                    var done = new ManualResetEventSlim();
                    new Thread(() => { _ = local.VolumePermille; done.Set(); }) { IsBackground = true }.Start();
                    reentered = done.Wait(1500);
                };
                local.Log += handler;
                local.ApplySourceDelay(100, false);                // lowering: the trim is limited, and the line comes out
                Assert.True(reentered, "the log line was written while the room's lock was held");
                Assert.Equal(-70, local.Playout.TrimMs);
                reentered = false;
                local.TrimMs = -50;                                // back inside the margin…
                local.TrimMs = -250;                               // …and beyond it again, by the user this time
                Assert.True(reentered);
                local.Log -= handler;
                local.ApplySourceDelay(400, false);
                Assert.Equal(-250, local.Playout.TrimMs);

                // while the delay goes down and up, a reader that looks at the delay first never sees it with a trim that only a longer one allows
                local.TrimMs = -300;
                var stop = false;
                int violations = 0;
                var reader = new Thread(() =>
                {
                    while (!Volatile.Read(ref stop))
                    {
                        int d = local.Playout.DelayMs;
                        int t = local.Playout.TrimMs;
                        int d2 = local.Playout.DelayMs;
                        if (d == d2 && t < -(d - 30)) Interlocked.Increment(ref violations);   // a delay that moved meanwhile proves nothing
                    }
                }) { IsBackground = true };
                reader.Start();
                for (int i = 0; i < 20000; i++) local.ApplySourceDelay(i % 2 == 0 ? 100 : 400, false);
                Volatile.Write(ref stop, true);
                reader.Join();
                Assert.Equal(0, violations);
            }
        }

        // ---- 15: the clicks' auto-off timer ----

        [Fact]
        public void SettingTheSameValueDoesNotRestartTheAutoOffTimer()
        {
            using (var src = new SourceNode(new Kit.PushCapture(), new SourceOptions { Name = "t" }, Kit.Ports()))
            {
                src.SyncTestMaxNs = 700_000_000L;
                src.Start();
                src.SyncTest = true;
                Thread.Sleep(400);
                src.SyncTest = true;                      // nothing changes, and the timer is not restarted
                Assert.True(Kit.WaitFor(() => !src.SyncTest, 1000), "the timer was restarted by a repeated set");
            }
        }

        // ---- 6: random identifiers ----

        [Fact]
        public void IdentifiersAreNeverZeroAndDiffer()
        {
            var ids = Enumerable.Range(0, 2000).Select(_ => SecureRandom.NextId()).ToArray();
            Assert.All(ids, i => Assert.NotEqual(0u, i));
            Assert.True(ids.Distinct().Count() > 1990);
        }
    }
}
