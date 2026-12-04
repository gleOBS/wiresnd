using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using WireSnd.Core.Audio;
using WireSnd.Core.Net;
using WireSnd.Core.Protocol;
using WireSnd.Core.Session;
using Xunit;

namespace WireSnd.Tests
{
    /// <summary>Rooms, part 1: the packets and the gain stage of the playout engine (no network).</summary>
    public class RoomTests
    {
        const int F = PcmFrameBuffer.FrameSamples;
        const double NsPerSample = 1e9 / 48000;
        const long T0 = 2_000_000_000_000L;

        // ---- packets ----

        [Fact]
        public void SubscribeWithRoomRoundTrip()
        {
            var buf = new byte[SubscribePacket.MaxSize];
            var p = new SubscribePacket
            {
                LossPermille = 37, MaxBurst = 4, WantDelayMs = 180,
                HasRoom = true, VolumePermille = 615, Muted = true, Revision = 0xFFFFFFF0, Name = "Кухня / Küche",
            };
            int len = p.Write(buf);
            Assert.InRange(len, SubscribePacket.Size + SubscribePacket.RoomFixedSize + 1, SubscribePacket.MaxSize);
            Assert.True(SubscribePacket.TryRead(buf.AsSpan(0, len), out var r));
            Assert.Equal(p, r);
        }

        [Fact]
        public void LegacySubscribeStillParses()
        {
            // exactly what a sink of the previous version sends: header + 6 bytes
            var buf = new byte[SubscribePacket.Size];
            new PacketHeader { Type = PacketType.Subscribe }.Write(buf);
            buf[PacketHeader.Size] = 25;          // loss, low byte
            buf[PacketHeader.Size + 2] = 3;       // burst
            buf[PacketHeader.Size + 4] = 140;     // wanted delay, low byte
            Assert.Equal(38, buf.Length);

            Assert.True(SubscribePacket.TryRead(buf, out var r));
            Assert.Equal(25, r.LossPermille);
            Assert.Equal(3, r.MaxBurst);
            Assert.Equal(140, r.WantDelayMs);
            Assert.False(r.HasRoom);

            // and the short form is still what Write produces without the room part
            var again = new byte[SubscribePacket.MaxSize];
            Assert.Equal(SubscribePacket.Size, new SubscribePacket { LossPermille = 25, MaxBurst = 3, WantDelayMs = 140 }.Write(again));
            Assert.Equal(buf, again.AsSpan(0, SubscribePacket.Size).ToArray());

            // a source of the previous version reads only the first 38 bytes of the long form: they did not move
            int len = new SubscribePacket { LossPermille = 25, MaxBurst = 3, WantDelayMs = 140, HasRoom = true, VolumePermille = 500, Name = "x" }.Write(again);
            Assert.True(len > SubscribePacket.Size);
            Assert.Equal(buf, again.AsSpan(0, SubscribePacket.Size).ToArray());

            // a room part cut short (not even its fixed fields) reads as the legacy form, not as garbage
            Assert.True(SubscribePacket.TryRead(again.AsSpan(0, SubscribePacket.Size + 5), out r));
            Assert.False(r.HasRoom);
            Assert.False(SubscribePacket.TryRead(again.AsSpan(0, SubscribePacket.Size - 1), out _));
        }

        [Fact]
        public void SubscribeClampsWhatItCarries()
        {
            var buf = new byte[SubscribePacket.MaxSize];
            string longName = new string('Ж', 100);   // 200 bytes of UTF-8
            int len = new SubscribePacket { HasRoom = true, VolumePermille = 5000, Name = longName }.Write(buf);
            Assert.True(len <= SubscribePacket.MaxSize);
            Assert.True(SubscribePacket.TryRead(buf.AsSpan(0, len), out var r));
            Assert.Equal(1000, r.VolumePermille);
            Assert.Equal(new string('Ж', SubscribePacket.MaxNameBytes / 2), r.Name);   // cut between characters

            // a name length that points past the end of the packet does not read outside it
            Assert.True(SubscribePacket.TryRead(buf.AsSpan(0, len - 10), out r));
            Assert.Equal(new string('Ж', SubscribePacket.MaxNameBytes / 2 - 5), r.Name);
        }

        [Fact]
        public void SinkControlRoundTrip()
        {
            var buf = new byte[SinkControlPacket.Size];
            var p = new SinkControlPacket { StreamId = 0xCAFEBABE, Revision = 77, VolumePermille = 420, Muted = true };
            p.Write(buf);
            Assert.True(SinkControlPacket.TryRead(buf, out var r));
            Assert.Equal(p, r);
            Assert.True(PacketHeader.TryRead(buf, out var h));
            Assert.Equal(PacketType.SinkControl, h.Type);

            Assert.False(SinkControlPacket.TryRead(buf.AsSpan(0, SinkControlPacket.Size - 1), out _));
            buf[3] = (byte)PacketType.Subscribe;
            Assert.False(SinkControlPacket.TryRead(buf, out _));
            // not a media packet either: a sink of the previous version drops it
            buf[3] = (byte)PacketType.SinkControl;
            Assert.False(MediaPacket.TryParse(buf, out _, out _, out _));
        }

        // ---- gain ----

        static PcmFrameBuffer Filled(int frames, Func<long, int, float> signal)
        {
            var b = new PcmFrameBuffer();
            var f = new float[F * 2];
            for (long n = 0; n < frames; n++)
            {
                for (int i = 0; i < F; i++) { f[2 * i] = signal(n * F + i, 0); f[2 * i + 1] = signal(n * F + i, 1); }
                b.WriteFloat(n, T0 + (long)(n * F * NsPerSample), f, false);
            }
            return b;
        }

        static float Sine1k(long n, int ch) => (float)(0.5 * Math.Sin(2 * Math.PI * 1000 * n / 48000.0));

        /// <summary>Callback k of 10 ms; the stream is played with a 200 ms delay starting at sample 9600.</summary>
        static void Render(PlayoutEngine p, float[] out48, int k)
            => p.Render(out48, 480, T0 + (long)((9600 + k * 480L) * NsPerSample) + 200_000_000L);

        [Fact]
        public void ScaleIsASquareLaw()
        {
            Assert.Equal(1f, PlayoutEngine.GainOf(1000));
            Assert.Equal(1f, PlayoutEngine.GainOf(1500));
            Assert.Equal(0.25f, PlayoutEngine.GainOf(500));
            Assert.Equal(0.01f, PlayoutEngine.GainOf(100), 6);
            Assert.Equal(0f, PlayoutEngine.GainOf(0));
            Assert.Equal(0f, PlayoutEngine.GainOf(-5));
        }

        [Fact]
        public void FullVolumeIsBitExact()
        {
            var p = new PlayoutEngine(Filled(400, AudioPathTests.Ramp), IdentityClock.Instance) { DelayMs = 200 };
            Assert.Equal(1000, p.VolumePermille);
            Assert.False(p.Muted);
            var out48 = new float[480 * 2];
            for (int k = 0; k < 20; k++)
            {
                Render(p, out48, k);
                for (int i = 0; i < 480; i++)
                {
                    Assert.Equal(AudioPathTests.Ramp(9600 + k * 480 + i, 0), out48[2 * i]);
                    Assert.Equal(AudioPathTests.Ramp(9600 + k * 480 + i, 1), out48[2 * i + 1]);
                }
            }

            // down and back up: once the glide is over the output is the input again, bit for bit
            p.VolumePermille = 400;
            for (int k = 20; k < 30; k++) Render(p, out48, k);
            Assert.Equal(AudioPathTests.Ramp(9600 + 29 * 480, 0) * 0.16f, out48[0], 6);
            p.VolumePermille = 1000;
            for (int k = 30; k < 34; k++) Render(p, out48, k);
            for (int k = 34; k < 40; k++)
            {
                Render(p, out48, k);
                for (int i = 0; i < 480; i++) Assert.Equal(AudioPathTests.Ramp(9600 + k * 480 + i, 0), out48[2 * i]);
            }
        }

        [Theory]
        [InlineData(0, false)]
        [InlineData(1000, true)]
        [InlineData(350, true)]
        public void ZeroVolumeOrMuteIsSilence(int permille, bool mute)
        {
            var p = new PlayoutEngine(Filled(400, AudioPathTests.Ramp), IdentityClock.Instance) { DelayMs = 200 };
            var out48 = new float[480 * 2];
            Render(p, out48, 0);
            Assert.Contains(out48, v => v != 0);

            p.VolumePermille = permille;
            p.Muted = mute;
            Render(p, out48, 1);
            Assert.Contains(out48, v => v != 0);             // gliding down, not cut off
            Render(p, out48, 2);
            Render(p, out48, 3);                             // 25 ms later the glide is over
            for (int k = 4; k < 10; k++)
            {
                Render(p, out48, k);
                Assert.All(out48, v => Assert.Equal(0f, v));
            }

            p.Muted = false;
            p.VolumePermille = 1000;
            for (int k = 10; k < 14; k++) Render(p, out48, k);
            Assert.Equal(AudioPathTests.Ramp(9600 + 13 * 480, 0), out48[0]);
        }

        [Fact]
        public void MutedSinkStartsSilent()
        {
            // the stream starts while the sink is muted: not even the first samples may get through
            var p = new PlayoutEngine(Filled(400, AudioPathTests.Ramp), IdentityClock.Instance) { DelayMs = 200, Muted = true };
            var out48 = new float[480 * 2];
            Render(p, out48, 0);
            Assert.True(p.Playing);
            Assert.All(out48, v => Assert.Equal(0f, v));
        }

        [Fact]
        public void VolumeChangesWithoutAStep()
        {
            var p = new PlayoutEngine(Filled(900, Sine1k), IdentityClock.Instance) { DelayMs = 200 };
            var out48 = new float[480 * 2];
            float last = 0, maxStep = 0, peak = 0;
            bool have = false;
            // every 100 ms another setting, including the hardest ones: mute and back at full level
            var script = new (int permille, bool mute)[] { (1000, false), (300, false), (1000, false), (1000, true), (1000, false), (0, false), (700, false), (700, true) };
            for (int k = 0; k < script.Length * 10; k++)
            {
                p.VolumePermille = script[k / 10].permille;
                p.Muted = script[k / 10].mute;
                Render(p, out48, k);
                for (int i = 0; i < 480; i++)
                {
                    Assert.Equal(out48[2 * i], out48[2 * i + 1]);
                    if (have) maxStep = Math.Max(maxStep, Math.Abs(out48[2 * i] - last));
                    last = out48[2 * i];
                    have = true;
                }
                if (k == 19) for (int i = 0; i < 480; i++) peak = Math.Max(peak, Math.Abs(out48[2 * i]));
            }
            Assert.Equal(0, p.Resyncs);
            // a 1 kHz sine at 0.5 moves 0.0654 per sample at most and the glide adds 0.5 / 1200; a hard cut would give up to 0.5
            Assert.True(maxStep < 0.067, $"largest step {maxStep}");
            Assert.InRange(peak, 0.5 * 0.09 - 0.001, 0.5 * 0.09 + 0.001);   // 300 ‰ → gain 0.09
        }
    }

    /// <summary>Rooms, part 2: name, volume and mute between real nodes over UDP on localhost.</summary>
    [Collection("network")]
    public class RoomNetworkTests
    {
        sealed class FakeCapture : IAudioCapture
        {
            public string DeviceId => "fake";
            public event CaptureCallback Data { add { } remove { } }
            public event Action<Exception> Failed { add { } remove { } }
            public void Start() { }
            public void Dispose() { }
        }

        static NetConfig FreePorts()
        {
            int b = TestPorts.Base3();
            return new NetConfig { MediaPort = b, ClockPort = b + 1, DiscoveryPort = b + 2 };
        }

        static bool WaitFor(Func<bool> cond, int ms)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { if (cond()) return true; Thread.Sleep(5); }
            return cond();
        }

        static SinkInfo Remote(SourceNode src) => src.GetSinks().FirstOrDefault(s => !s.IsLocal);

        [Fact]
        public void SinkDefaultsAndNameLimits()
        {
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, FreePorts()))
            {
                Assert.Equal(Environment.MachineName.Trim(), sink.Name);
                Assert.Equal(1000, sink.VolumePermille);
                Assert.False(sink.Muted);

                sink.Name = "  " + new string('я', 50) + "  ";
                Assert.Equal(new string('я', 32), sink.Name);
                sink.Name = null;
                Assert.Equal("", sink.Name);

                sink.VolumePermille = 5000;
                Assert.Equal(1000, sink.VolumePermille);
                Assert.Equal(0u, sink.VolumeRevision);          // nothing changed
                sink.VolumePermille = -3;
                Assert.Equal(0, sink.VolumePermille);
                Assert.Equal(0, sink.Playout.VolumePermille);
                sink.Muted = true;
                Assert.True(sink.Playout.Muted);
                Assert.Equal(2u, sink.VolumeRevision);
            }
        }

        [Fact]
        public void SourceSeesNameVolumeAndMuteOfTheSink()
        {
            var net = FreePorts();
            using (var src = new SourceNode(new FakeCapture(), new SourceOptions { Name = "test" }, net))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                sink.Name = "Спальня";
                sink.SetVolume(640, true);
                int events = 0;
                sink.VolumeChanged += (v, m) => events++;
                src.Start();
                sink.Start();

                Assert.True(WaitFor(() => Remote(src) != null, 3000), "sink did not subscribe");
                var info = Remote(src);
                Assert.Equal("Спальня", info.Name);
                Assert.Equal(640, info.VolumePermille);
                Assert.True(info.Muted);
                Assert.False(info.IsLocal);
                Assert.True(info.CanControl);
                Assert.False(info.Pending);
                Assert.Equal(IPAddress.Loopback, info.EndPoint.Address);
                Assert.Equal(info.EndPoint.ToString(), info.Id);
                Assert.Single(src.GetSinks());

                // changes made on the sink reach the source at once, not with the next keep-alive
                var sw = Stopwatch.StartNew();
                sink.Muted = false;
                sink.VolumePermille = 815;
                sink.Name = "Кабинет";
                Assert.True(WaitFor(() => { var i = Remote(src); return i.VolumePermille == 815 && !i.Muted && i.Name == "Кабинет"; }, 3000));
                Assert.True(sw.ElapsedMilliseconds < 700, $"took {sw.ElapsedMilliseconds} ms");
                Assert.Equal(0, events);   // the sink's own changes are not "remote"
            }
        }

        [Fact]
        public void SourceSetsVolumeOfTheSink()
        {
            var net = FreePorts();
            using (var src = new SourceNode(new FakeCapture(), new SourceOptions { Name = "test" }, net))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                int events = 0, lastVolume = -1;
                bool lastMuted = false;
                sink.VolumeChanged += (v, m) => { lastVolume = v; lastMuted = m; Interlocked.Increment(ref events); };
                src.Start();
                sink.Start();
                Assert.True(WaitFor(() => Remote(src) != null, 3000), "sink did not subscribe");
                string id = Remote(src).Id;

                Assert.True(src.SetSinkVolume(id, 250, true));
                // the source shows what it asked for right away, flagged as not confirmed yet
                var now = Remote(src);
                Assert.Equal(250, now.VolumePermille);
                Assert.True(now.Muted);

                Assert.True(WaitFor(() => sink.VolumePermille == 250 && sink.Muted, 2000), "the command did not arrive");
                Assert.True(WaitFor(() => !Remote(src).Pending, 2000), "the command was not confirmed");
                Assert.Equal(250, sink.Playout.VolumePermille);
                Assert.True(sink.Playout.Muted);
                Assert.Equal(250, Remote(src).VolumePermille);
                Assert.True(Remote(src).Muted);
                Assert.True(WaitFor(() => Volatile.Read(ref events) == 1, 1000));
                Assert.Equal(250, lastVolume);
                Assert.True(lastMuted);

                // out of range is clamped; an unknown sink is refused
                Assert.True(src.SetSinkVolume(id, 4000, false));
                Assert.True(WaitFor(() => sink.VolumePermille == 1000 && !sink.Muted && !Remote(src).Pending, 2000));
                Assert.False(src.SetSinkVolume("10.9.9.9:1", 500, false));
                Assert.False(src.SetSinkVolume(SourceNode.LocalSinkId, 500, false));
                Assert.False(src.SetSinkVolume(null, 500, false));

                // nothing is repeated once confirmed: the sink sees no more changes
                Thread.Sleep(600);
                Assert.Equal(2, Volatile.Read(ref events));
            }
        }

        [Fact]
        public void LostCommandIsRepeatedUntilConfirmed()
        {
            var net = FreePorts();
            using (var src = new SourceNode(new FakeCapture(), new SourceOptions { Name = "test" }, net))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                int seen = 0, events = 0;
                sink.TestDrop = h =>
                {
                    if (h.Type != PacketType.SinkControl) return false;
                    return Interlocked.Increment(ref seen) <= 2;   // the first command and its first repeat are lost
                };
                sink.VolumeChanged += (v, m) => Interlocked.Increment(ref events);
                src.Start();
                sink.Start();
                Assert.True(WaitFor(() => Remote(src) != null, 3000), "sink did not subscribe");
                string id = Remote(src).Id;

                Assert.True(src.SetSinkVolume(id, 333, false));
                Assert.True(WaitFor(() => Volatile.Read(ref seen) >= 1, 1000));
                Assert.Equal(1000, sink.VolumePermille);          // lost
                Assert.True(Remote(src).Pending);
                Assert.Equal(333, Remote(src).VolumePermille);    // …but the source keeps showing what was asked

                Assert.True(WaitFor(() => sink.VolumePermille == 333, 3000), "the command was not repeated");
                Assert.True(WaitFor(() => !Remote(src).Pending, 2000), "the repeat was not confirmed");
                Assert.Equal(3, Volatile.Read(ref seen));
                Assert.Equal(333, Remote(src).VolumePermille);

                // confirmed: no more repeats
                Thread.Sleep(700);
                Assert.Equal(3, Volatile.Read(ref seen));
                Assert.Equal(1, Volatile.Read(ref events));
            }
        }

        [Fact]
        public void UnconfirmedCommandIsGivenUp()
        {
            var net = FreePorts();
            using (var src = new SourceNode(new FakeCapture(), new SourceOptions { Name = "test" }, net))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                int seen = 0;
                sink.TestDrop = h => { if (h.Type != PacketType.SinkControl) return false; Interlocked.Increment(ref seen); return true; };
                src.Start();
                sink.Start();
                Assert.True(WaitFor(() => Remote(src) != null, 3000), "sink did not subscribe");

                Assert.True(src.SetSinkVolume(Remote(src).Id, 100, false));
                Assert.True(WaitFor(() => !Remote(src).Pending, 8000), "the source never gave up");
                Assert.Equal(1000, Remote(src).VolumePermille);   // back to what the sink really has
                int sent = Volatile.Read(ref seen);
                Assert.InRange(sent, 10, 30);                     // every 200 ms for 5 s
                Thread.Sleep(500);
                Assert.Equal(sent, Volatile.Read(ref seen));
            }
        }

        /// <summary>
        /// The user of the sink moves its slider while a command of the source is under way. The local change
        /// is the later one: it must stay, the late command must not pull the value back, and the source must
        /// end up showing the sink's value.
        /// </summary>
        [Fact]
        public void LocalChangeDuringACommandWinsAndNothingFlipsBack()
        {
            var net = FreePorts();
            using (var src = new SourceNode(new FakeCapture(), new SourceOptions { Name = "test" }, net))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                bool hold = true;
                int held = 0, events = 0;
                sink.TestDrop = h =>
                {
                    if (h.Type != PacketType.SinkControl || !Volatile.Read(ref hold)) return false;
                    Interlocked.Increment(ref held);
                    return true;
                };
                sink.VolumeChanged += (v, m) => Interlocked.Increment(ref events);
                src.Start();
                sink.Start();
                Assert.True(WaitFor(() => Remote(src) != null, 3000), "sink did not subscribe");
                string id = Remote(src).Id;

                Assert.True(src.SetSinkVolume(id, 200, false));               // on its way…
                Assert.True(WaitFor(() => Volatile.Read(ref held) >= 1, 1000));
                sink.VolumePermille = 800;                                    // …when the user of the sink moves the slider
                Volatile.Write(ref hold, false);                              // the command's repeats now get through

                Assert.True(WaitFor(() => !Remote(src).Pending, 3000), "the source kept insisting");
                Assert.Equal(800, sink.VolumePermille);
                Assert.Equal(800, Remote(src).VolumePermille);
                Thread.Sleep(700);                                            // several repeat periods and a keep-alive
                Assert.Equal(800, sink.VolumePermille);
                Assert.Equal(800, Remote(src).VolumePermille);
                Assert.Equal(0, Volatile.Read(ref events));

                // and the other order: the source speaks after the sink's change → the source wins
                Assert.True(src.SetSinkVolume(id, 450, false));
                Assert.True(WaitFor(() => sink.VolumePermille == 450 && !Remote(src).Pending, 3000));
                Assert.Equal(1, Volatile.Read(ref events));
            }
        }

        [Fact]
        public void DraggingOnTheSourceEndsAtTheLastValue()
        {
            var net = FreePorts();
            using (var src = new SourceNode(new FakeCapture(), new SourceOptions { Name = "test" }, net))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                // a lossy link on top: every other command is lost
                int n = 0;
                sink.TestDrop = h => h.Type == PacketType.SinkControl && Interlocked.Increment(ref n) % 2 == 0;
                int last = -1, backwards = 0;
                sink.VolumeChanged += (v, m) => { if (v > last && last >= 0) backwards++; last = v; };
                src.Start();
                sink.Start();
                Assert.True(WaitFor(() => Remote(src) != null, 3000), "sink did not subscribe");
                string id = Remote(src).Id;

                for (int v = 990; v >= 500; v -= 10)
                {
                    Assert.True(src.SetSinkVolume(id, v, false));
                    Assert.Equal(v, Remote(src).VolumePermille);   // the slider on the source never jumps back
                    Thread.Sleep(5);
                }
                Assert.True(WaitFor(() => sink.VolumePermille == 500 && !Remote(src).Pending, 3000));
                Assert.Equal(500, Remote(src).VolumePermille);
                Assert.Equal(0, backwards);                        // the sink only ever went down: no stale command applied
            }
        }

        [Fact]
        public void CommandFromAStrangerIsIgnored()
        {
            var net = FreePorts();
            using (var src = new SourceNode(new FakeCapture(), new SourceOptions { Name = "test" }, net))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            using (var stranger = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                src.Start();
                sink.Start();
                Assert.True(WaitFor(() => Remote(src) != null, 3000), "sink did not subscribe");
                var info = Remote(src);

                var pkt = new byte[SinkControlPacket.Size];
                new SinkControlPacket { StreamId = src.StreamId, Revision = 1000, VolumePermille = 0, Muted = true }.Write(pkt);
                stranger.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                for (int i = 0; i < 3; i++) stranger.SendTo(pkt, info.EndPoint);
                Thread.Sleep(300);
                Assert.Equal(1000, sink.VolumePermille);
                Assert.False(sink.Muted);

                // the real source still gets through afterwards
                Assert.True(src.SetSinkVolume(info.Id, 600, false));
                Assert.True(WaitFor(() => sink.VolumePermille == 600, 2000));
            }
        }

        [Fact]
        public void LocalSinkIsListedAndControlledDirectly()
        {
            var net = FreePorts();
            using (var src = new SourceNode(new FakeCapture(), new SourceOptions { Name = "test" }, net))
            using (var localSink = SinkNode.Local(null))
            using (var remote = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                Assert.Empty(src.GetSinks());
                localSink.Name = "Гостиная";
                remote.Name = "Кухня";
                int events = 0, lastVolume = -1;
                localSink.VolumeChanged += (v, m) => { events++; lastVolume = v; };
                src.AttachLocal(localSink);
                src.Start();
                localSink.Start();
                remote.Start();
                Assert.True(WaitFor(() => src.GetSinks().Count == 2, 3000), "sink did not subscribe");

                var list = src.GetSinks();
                Assert.True(list[0].IsLocal);
                Assert.Equal(SourceNode.LocalSinkId, list[0].Id);
                Assert.Equal("Гостиная", list[0].Name);
                Assert.Null(list[0].EndPoint);
                Assert.Equal(1000, list[0].VolumePermille);
                Assert.Equal("Кухня", list[1].Name);

                Assert.True(src.SetSinkVolume(SourceNode.LocalSinkId, 300, true));
                Assert.Equal(300, localSink.VolumePermille);     // at once: no network in between
                Assert.True(localSink.Muted);
                Assert.Equal(300, localSink.Playout.VolumePermille);
                Assert.Equal(1, events);
                Assert.Equal(300, lastVolume);
                Assert.Equal(300, src.GetSinks()[0].VolumePermille);
                Assert.True(src.GetSinks()[0].Muted);
                Assert.Equal(1000, remote.VolumePermille);       // the other room is not touched

                src.SetSinkVolume(SourceNode.LocalSinkId, 300, true);
                Assert.Equal(1, events);                         // no change, no event

                localSink.VolumePermille = 900;                  // the sink's own slider
                Assert.Equal(900, src.GetSinks()[0].VolumePermille);
                Assert.Equal(1, events);
            }
        }
    }
}
