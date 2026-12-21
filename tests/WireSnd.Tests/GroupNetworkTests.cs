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
    /// <summary>Reliability and group control, part 2: real nodes over UDP on localhost.</summary>
    [Collection("network")]
    public class GroupNetworkTests
    {
        sealed class FakeCapture : IAudioCapture
        {
            public string DeviceId => "fake";
            public event CaptureCallback Data { add { } remove { } }
            public event Action<Exception> Failed { add { } remove { } }
            public void Start() { }
            public void Dispose() { }
        }

        sealed class FakeOutput : IAudioOutput
        {
            public int Starts, Disposes;
            public IRenderSource Source;
            public bool ThrowOnStart;
            public string DeviceId => "fake-out";
            public event Action<Exception> Failed { add { } remove { } }
            public void Start(IRenderSource source)
            {
                if (ThrowOnStart) throw new InvalidOperationException("device busy");
                Starts++;
                Source = source;
            }
            public void Dispose() { Disposes++; }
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

        static RoomInfo Room(SinkNode sink, uint id) => sink.GetRooms().FirstOrDefault(r => r.RoomId == id);

        static SourceNode NewSource(NetConfig net, SourceOptions o = null) => new SourceNode(new FakeCapture(), o ?? new SourceOptions { Name = "test" }, net);

        static List<string> Capture(Action<Action<string>> subscribe)
        {
            var list = new List<string>();
            subscribe(m => { lock (list) list.Add(m); });
            return list;
        }

        static int Count(List<string> log, string part) { lock (log) return log.Count(m => m.Contains(part)); }

        // ---- A1: the output can be replaced without the source noticing ----

        [Fact]
        public void ReplacingTheOutputKeepsTheSubscription()
        {
            var net = FreePorts();
            var out1 = new FakeOutput();
            var out2 = new FakeOutput();
            using (var src = NewSource(net))
            using (var sink = SinkNode.Network(out1, IPAddress.Loopback, net))
            {
                var srcLog = Capture(a => src.Log += a);
                var sinkLog = Capture(a => sink.Log += a);
                sink.Name = "Кухня";
                sink.RoomId = 4242;
                sink.SetVolume(600, false);
                sink.TrimMs = 20;
                src.Start();
                sink.Start();
                Assert.True(WaitFor(() => Remote(src) != null, 3000), "sink did not subscribe");
                Assert.Equal(1, out1.Starts);
                Assert.True(ReferenceEquals(sink.Playout, out1.Source));
                var before = Remote(src);
                uint revision = sink.VolumeRevision;
                Assert.Equal(1, Count(srcLog, "Кухня (127.0.0.1)"));   // the log names the room, not "ip:port"
                Assert.Equal(1, Count(sinkLog, "адрес задан вручную"));
                Assert.Equal(SourceOrigin.Manual, sink.SourceFoundBy);

                sink.SetOutput(null);                  // the device failed
                Assert.Equal(1, out1.Disposes);
                Assert.False(sink.HasOutput);
                Thread.Sleep(1500);                    // longer than a keep-alive: the sink is still there
                Assert.Equal(1, src.SinkCount);
                sink.SetOutput(out2);                  // …and came back
                Assert.Equal(1, out2.Starts);
                Assert.True(ReferenceEquals(sink.Playout, out2.Source));
                Assert.True(sink.HasOutput);
                sink.SetOutput(out2);                  // the same again: nothing happens
                Assert.Equal(1, out2.Starts);
                Assert.Equal(0, out2.Disposes);
                Thread.Sleep(1200);

                var after = Remote(src);
                Assert.Equal(1, src.SinkCount);
                Assert.Equal(before.Id, after.Id);
                Assert.Equal(before.EndPoint, after.EndPoint);   // the same socket, the same port
                Assert.Equal(4242u, after.RoomId);
                Assert.Equal("Кухня", after.Name);
                Assert.Equal(600, after.VolumePermille);
                Assert.Equal(20, after.TrimMs);
                Assert.Equal(revision, sink.VolumeRevision);
                Assert.Equal(0, Count(srcLog, "отключился"));
                Assert.Equal(1, Count(srcLog, "подключился"));

                // a new output that cannot start leaves the sink without one, and says why
                var bad = new FakeOutput { ThrowOnStart = true };
                Assert.Throws<InvalidOperationException>(() => sink.SetOutput(bad));
                Assert.Equal(1, bad.Disposes);
                Assert.Equal(1, out2.Disposes);
                Assert.False(sink.HasOutput);
                Assert.Equal(1, src.SinkCount);
            }
        }

        [Fact]
        public void OutputGivenBeforeStartStartsWithTheSinkAndIsReleasedWithIt()
        {
            var net = FreePorts();
            var out1 = new FakeOutput();
            var out2 = new FakeOutput();
            var sink = SinkNode.Network(out1, IPAddress.Loopback, net);
            sink.SetOutput(out2);
            Assert.Equal(1, out1.Disposes);
            Assert.Equal(0, out2.Starts);          // not started yet
            sink.Start();
            Assert.Equal(1, out2.Starts);
            sink.Dispose();
            Assert.Equal(1, out2.Disposes);
            sink.SetOutput(new FakeOutput());      // after Dispose: ignored, no exception
            Assert.False(sink.HasOutput);

            using (var local = SinkNode.Local(null))
            {
                var o = new FakeOutput();
                local.Start();
                local.SetOutput(o);                // the sink on the source PC takes it too
                Assert.Equal(1, o.Starts);
                local.SetOutput(null);
                Assert.Equal(1, o.Disposes);
            }
        }

        // ---- A2: calibrations are rationed ----

        static byte[] ProbeStart(uint session)
        {
            var b = new byte[ProbeStartPacket.Size];
            new ProbeStartPacket { SessionId = session, DurationMs = 300, Rate = 50, PacketSize = 200 }.Write(b);
            return b;
        }

        [Fact]
        public void CalibrationsAreLimitedToTwoPerMinutePerAddress()
        {
            var net = FreePorts();
            using (var src = NewSource(net))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            using (var raw = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                var log = Capture(a => src.Log += a);
                src.Start();
                sink.Start();
                Assert.True(WaitFor(() => Remote(src) != null && sink.Clock.Valid, 3000), "sink did not subscribe");

                // the automatic calibration at connect and a manual one right after it both go through
                var r1 = sink.Calibrate(500);
                var r2 = sink.Calibrate(500);
                Assert.True(r1.Received > 20 && r2.Received > 20);
                Assert.Equal(0, Count(log, "лишний запрос"));

                // the third within the minute is not served, and the log says so once, however often it is asked
                var target = new IPEndPoint(IPAddress.Loopback, net.MediaPort);
                int started = Count(log, "тестовый поток");
                for (uint s = 1; s <= 5; s++) { raw.SendTo(ProbeStart(1000 + s), target); Thread.Sleep(20); }
                Thread.Sleep(300);
                Assert.Equal(started, Count(log, "тестовый поток"));
                Assert.Equal(1, Count(log, "лишний запрос"));
                string line;
                lock (log) line = log.First(m => m.Contains("лишний запрос"));
                Assert.Contains("127.0.0.1", line);

                // a sink that cannot calibrate any more is told nothing by exception: it just gets no stream
                Assert.Throws<InvalidOperationException>(() => sink.Calibrate(300));
                Assert.Equal(1, Count(log, "лишний запрос"));
            }
        }

        [Fact]
        public void ARepeatedStartOfAnAcceptedRequestCostsNothing()
        {
            var net = FreePorts();
            using (var src = NewSource(net))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            using (var raw = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                var log = Capture(a => src.Log += a);
                src.Start();
                sink.Start();
                Assert.True(WaitFor(() => Remote(src) != null, 3000), "sink did not subscribe");
                var target = new IPEndPoint(IPAddress.Loopback, net.MediaPort);
                // the receiver repeats its start packet every 300 ms until the stream comes: 6 copies of one request
                for (int i = 0; i < 6; i++) { raw.SendTo(ProbeStart(55), target); Thread.Sleep(10); }
                raw.SendTo(ProbeStart(56), target);   // the second request of the minute
                Thread.Sleep(300);
                Assert.Equal(2, Count(log, "тестовый поток"));
                Assert.Equal(0, Count(log, "лишний запрос"));
            }
        }

        // ---- A3: the shared delay moves calmly, and says why ----

        [Fact]
        public void AutoDelayDoesNotCreepAndLogsTheReason()
        {
            var net = FreePorts();
            using (var src = NewSource(net, new SourceOptions { Name = "test", DelayAuto = true, DelayMs = 100 }))
            {
                var log = Capture(a => src.Log += a);   // not started: nothing else touches the delay
                long t = 1000 * 1_000_000_000L;
                const long S = 1_000_000_000L;

                src.TestSetWanted(110, "Кухня");
                src.EvaluateDelay(t);
                Assert.Equal(110, src.DelayMs);
                Assert.Equal(1, Count(log, "Общая задержка: 110 мс (просит комната «Кухня»: 110 мс)"));

                src.TestSetWanted(220, "Кухня");
                src.EvaluateDelay(t += S);
                Assert.Equal(240, src.DelayMs);   // 220 is a multiple of 20: 220, plus 20 of headroom
                Assert.Equal(1, Count(log, "Общая задержка: 240 мс (просит комната «Кухня»: 220 мс)"));
            }
        }

        [Fact]
        public void AutoDelayStaysPutOnSlowRequestsAndLowersOnlyAfterTheHold()
        {
            var net = FreePorts();
            using (var src = NewSource(net, new SourceOptions { Name = "test", DelayAuto = true, DelayMs = 200 }))
            {
                var log = Capture(a => src.Log += a);
                const long S = 1_000_000_000L;
                long t = 5000 * S;

                src.TestSetWanted(200, "Зал");
                src.EvaluateDelay(t);                       // established at 200
                foreach (int want in new[] { 80, 90, 100, 110 })
                {
                    src.TestSetWanted(want, "Зал");
                    for (int i = 0; i < 60; i++) src.EvaluateDelay(t += S);   // a minute of each
                    Assert.Equal(200, src.DelayMs);
                }
                Assert.Equal(0, Count(log, "Общая задержка"));

                for (int i = 0; i < 61; i++) src.EvaluateDelay(t += 5 * S);   // 5 more minutes at 110
                Assert.Equal(140, src.DelayMs);
                Assert.Equal(1, Count(log, "Общая задержка: 140 мс"));
                lock (log) Assert.Contains("Зал", log.First(m => m.Contains("Общая задержка")));

                // manual mode: exactly the value on the source, and the log says so
                src.DelayAuto = false;
                src.ManualDelayMs = 333;
                Assert.Equal(333, src.DelayMs);
                Assert.Equal(1, Count(log, "Общая задержка: 333 мс (задана вручную)"));
            }
        }

        // ---- A4: every room switches at the same moment ----

        [Fact]
        public void DelayChangeTakesEffectEverywhereAtOneMoment()
        {
            var net = FreePorts();
            using (var src = NewSource(net, new SourceOptions { Name = "test", DelayAuto = false, DelayMs = 200 }))
            using (var local = SinkNode.Local(null))
            using (var remote = SinkNode.Network(null, IPAddress.Loopback, net))
            using (var raw = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                src.AttachLocal(local);
                src.Start();
                local.Start();
                remote.Start();
                raw.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                var sub = new byte[SubscribePacket.MaxSize];
                int subLen = new SubscribePacket { HasRoom = true, VolumePermille = 1000, Name = "raw", RoomId = 99 }.Write(sub);
                raw.SendTo(sub, 0, subLen, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, net.MediaPort));
                Assert.True(WaitFor(() => src.SinkCount == 2 && remote.Clock.Valid && remote.Playout.DelayMs == 200, 4000), "not ready");
                Assert.Equal(200, local.Playout.DelayMs);

                var seen = new List<(int delay, long at, long recvNs)>();
                var clock = StopwatchClock.Instance;
                var reader = new Thread(() =>
                {
                    var buf = new byte[1500];
                    raw.ReceiveTimeout = 100;
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 1500)
                    {
                        try
                        {
                            int n = raw.Receive(buf);
                            if (BeaconPacket.TryRead(buf, n, out var b)) lock (seen) seen.Add((b.DelayMs, b.ApplyAtNs, clock.NowNs));
                        }
                        catch (SocketException) { }
                    }
                });
                reader.Start();

                long tSet = 0, tLocal = 0, tRemote = 0;
                var poll = new Thread(() =>
                {
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 1400 && (tLocal == 0 || tRemote == 0))
                    {
                        long now = clock.NowNs;
                        long set = Volatile.Read(ref tSet);
                        if (set != 0 && tLocal == 0 && local.Playout.DelayMs == 360) tLocal = now;
                        if (set != 0 && tRemote == 0 && remote.Playout.DelayMs == 360) tRemote = now;
                        Thread.SpinWait(50);
                    }
                });
                poll.Start();
                Thread.Sleep(100);
                long setAt = clock.NowNs;
                Volatile.Write(ref tSet, setAt);
                src.ManualDelayMs = 360;
                Assert.Equal(360, src.DelayMs);          // the source's value is the new one at once
                Thread.Sleep(100);
                Assert.Equal(200, local.Playout.DelayMs);    // …the rooms still play with the old one
                Assert.Equal(200, remote.Playout.DelayMs);
                poll.Join();
                reader.Join();

                Assert.True(tLocal != 0 && tRemote != 0, "a room never switched");
                Assert.InRange((tLocal - setAt) / 1e6, 250, 420);    // ≈ 300 ms after the decision
                Assert.InRange((tRemote - setAt) / 1e6, 250, 420);
                Assert.True(Math.Abs(tLocal - tRemote) < 40_000_000L, $"rooms switched {(tRemote - tLocal) / 1e6:F1} ms apart");

                // the announcement carried the moment and was repeated at once and twice more
                List<(int delay, long at, long recvNs)> news;
                lock (seen) news = seen.Where(s => s.delay == 360).ToList();
                Assert.True(news.Count >= 3, $"only {news.Count} announcements");
                Assert.All(news, s => Assert.True(s.at > 0));
                Assert.Single(news.Select(s => s.at).Distinct());   // the same moment in each
                Assert.True(news[0].recvNs - setAt < 100_000_000L, "the first announcement was not immediate");
                Assert.InRange((news[0].at - setAt) / 1e6, 250, 350);
                Assert.True(news[2].recvNs - news[0].recvNs < 400_000_000L);
            }
        }

        [Fact]
        public void DelayWithoutAMomentOrOutOfSyncIsAppliedAtOnce()
        {
            var net = FreePorts();
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                // the clock is not synced (nobody answers): "effective at" cannot be honoured
                long far = StopwatchClock.Instance.NowNs + 1_000_000_000L;
                sink.ApplySourceDelay(300, true, far);
                Assert.Equal(300, sink.Playout.DelayMs);
                sink.ApplySourceDelay(310, true);          // an older source states no moment
                Assert.Equal(310, sink.Playout.DelayMs);
                Assert.True(sink.SourceDelayAuto);
                sink.ApplySourceDelay(20, true);           // out of range: ignored
                sink.ApplySourceDelay(5000, true);
                Assert.Equal(310, sink.Playout.DelayMs);
            }
        }

        [Fact]
        public void AnOlderAnnouncementCannotCancelAScheduledChange()
        {
            var net = FreePorts();
            using (var src = NewSource(net, new SourceOptions { Name = "test", DelayAuto = false, DelayMs = 200 }))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                src.Start();
                sink.Start();
                Assert.True(WaitFor(() => sink.Clock.Valid && sink.Playout.DelayMs == 200, 4000));
                src.ManualDelayMs = 250;
                Thread.Sleep(100);                                      // announced, not yet in force
                Assert.Equal(200, sink.Playout.DelayMs);
                sink.ApplySourceDelay(200, false, 1);                   // an announcement from before, arriving late
                Thread.Sleep(100);
                Assert.Equal(200, sink.Playout.DelayMs);
                Assert.True(WaitFor(() => sink.Playout.DelayMs == 250, 1500), "the delay never took effect");
                Assert.Equal(250, sink.SourceDelayMs);
                Thread.Sleep(1300);                                     // the periodic beacons repeat it: nothing changes
                Assert.Equal(250, sink.Playout.DelayMs);
            }
        }

        // ---- A5, A6 ----

        [Fact]
        public void SnapshotsDescribeTheRunningNodes()
        {
            var net = FreePorts();
            using (var src = NewSource(net, new SourceOptions { Name = "test", DelayAuto = false, DelayMs = 180 }))
            using (var sink = SinkNode.Network(new FakeOutput(), IPAddress.Loopback, net))
            {
                var empty = sink.Snapshot();
                Assert.False(empty.ClockValid);
                Assert.Equal(0, empty.SourceDelayMs);
                Assert.Equal(SourceOrigin.None, sink.SourceFoundBy);

                src.Start();
                sink.Start();
                Assert.True(WaitFor(() => sink.Clock.Valid && sink.SourceDelayMs == 180, 4000));
                var s = sink.Snapshot();
                Assert.True(s.ClockValid);
                Assert.Equal(180, s.SourceDelayMs);
                Assert.True(s.HasOutput);
                Assert.True(s.RttMs >= 0 && s.RttMs < 100);
                Assert.Equal(0, s.Resyncs);
                var src1 = src.Snapshot();
                Assert.Equal(1, src1.SinkCount);
                Assert.Equal(180, src1.DelayMs);
                Assert.True(src1.RedDepth >= 1);
                Assert.True(WaitFor(() => src.Snapshot().FramesSent > 0, 2000));   // the source fills silence by itself
                var src2 = src.Snapshot();
                Assert.True(src2.SilentFrames > 0 && src2.FramesSent >= src2.SilentFrames);
                Assert.True(src2.BytesSent > 0);
            }
        }

        // ---- B: rooms ----

        sealed class Trio : IDisposable
        {
            public readonly NetConfig Net = FreePorts();
            public readonly SourceNode Src;
            public readonly SinkNode A, B;
            public readonly List<string> SrcLog;

            public Trio(bool start = true)
            {
                Src = NewSource(Net);
                SrcLog = Capture(a => Src.Log += a);
                A = SinkNode.Network(null, IPAddress.Loopback, Net);
                B = SinkNode.Network(null, IPAddress.Loopback, Net);
                A.Name = "Гостиная"; A.RoomId = 111;
                B.Name = "Спальня"; B.RoomId = 222;
                if (start) Start();
            }

            public void Start()
            {
                Src.Start();
                A.Start();
                B.Start();
                Assert.True(WaitFor(() => Src.SinkCount == 2, 4000), "sinks did not subscribe");
                Assert.True(WaitFor(() => A.GetRooms().Count == 2 && B.GetRooms().Count == 2 && Room(A, 222) != null && Room(B, 111) != null, 4000),
                    "the room list did not arrive");
            }

            public void Dispose()
            {
                B.Dispose();
                A.Dispose();
                Src.Dispose();
            }
        }

        [Fact]
        public void RoomListReachesEverySink()
        {
            using (var t = new Trio())
            {
                var rooms = t.B.GetRooms();
                Assert.Equal(2, rooms.Count);
                var me = rooms.Single(r => r.IsSelf);
                Assert.Equal(222u, me.RoomId);
                Assert.Equal("Спальня", me.Name);
                var other = rooms.Single(r => !r.IsSelf);
                Assert.Equal(111u, other.RoomId);
                Assert.Equal("Гостиная", other.Name);
                Assert.Equal(1000, other.VolumePermille);
                Assert.True(other.CanControl && other.CanTrim);
                Assert.False(other.IsLocal);
                Assert.False(other.Pending);

                // a change anywhere shows up everywhere, and raises the event
                int events = 0;
                t.B.RoomsChanged += () => Interlocked.Increment(ref events);
                t.A.SetVolume(420, true);
                t.A.TrimMs = -15;
                Assert.True(WaitFor(() => { var r = Room(t.B, 111); return r.VolumePermille == 420 && r.Muted && r.TrimMs == -15; }, 3000));
                Assert.True(WaitFor(() => Volatile.Read(ref events) >= 1, 3000));   // raised from the receiving thread
                Assert.Equal(111u, t.A.GetRooms().Single(r => r.IsSelf).RoomId);

                // a third sink joins: both see it
                using (var c = SinkNode.Network(null, IPAddress.Loopback, t.Net))
                {
                    c.Name = "Балкон"; c.RoomId = 333;
                    c.Start();
                    Assert.True(WaitFor(() => Room(t.A, 333) != null && Room(t.B, 333) != null && c.GetRooms().Count == 3, 4000));
                }
                Assert.True(WaitFor(() => Room(t.A, 333) == null && t.A.GetRooms().Count == 2, 4000), "the room that left stayed in the list");
            }
        }

        [Fact]
        public void ACommandOfOneSinkSetsVolumeMuteAndTrimOfAnother()
        {
            using (var t = new Trio())
            {
                int events = 0, lastV = -1, lastT = -999;
                bool lastM = false;
                t.B.RoomChanged += (v, m, tr) => { lastV = v; lastM = m; lastT = tr; Interlocked.Increment(ref events); };
                int volEvents = 0;
                t.B.VolumeChanged += (v, m) => Interlocked.Increment(ref volEvents);

                // A loopback reply can beat the next GetRooms call. Allow delivery after the snapshot.
                bool holdCommand = true;
                t.Src.TestDrop = h => h.Type == PacketType.RoomCommand && Volatile.Read(ref holdCommand);
                Assert.True(t.A.SetRoom(222, 300, true, 40));
                var shown = Room(t.A, 222);
                Volatile.Write(ref holdCommand, false);
                Assert.True(shown.Pending);                       // the sender sees what it asked for at once
                Assert.Equal(300, shown.VolumePermille);
                Assert.True(shown.Muted);
                Assert.Equal(40, shown.TrimMs);

                Assert.True(WaitFor(() => t.B.VolumePermille == 300 && t.B.Muted && t.B.TrimMs == 40, 3000), "the command did not arrive");
                Assert.Equal(40, t.B.Playout.TrimMs);
                Assert.Equal(300, t.B.Playout.VolumePermille);
                Assert.True(WaitFor(() => !Room(t.A, 222).Pending, 3000), "the list never showed the result");
                Assert.Equal(300, Room(t.A, 222).VolumePermille);
                Assert.Equal(40, Room(t.A, 222).TrimMs);
                Assert.True(WaitFor(() => Volatile.Read(ref events) == 1 && Volatile.Read(ref volEvents) == 1, 1000));
                Assert.Equal((300, true, 40), (lastV, lastM, lastT));
                var info = t.Src.FindSink(222);
                Assert.Equal(40, info.TrimMs);
                Assert.Equal(300, info.VolumePermille);
                Assert.False(info.Pending);
                Assert.Equal(1000, t.A.VolumePermille);           // the sender itself is untouched
                Assert.Equal(0, t.A.TrimMs);

                // trim alone: raises RoomChanged but not VolumeChanged
                Assert.True(t.A.SetRoom(222, 300, true, -60));
                Assert.True(WaitFor(() => t.B.TrimMs == -60 && !Room(t.A, 222).Pending, 3000));
                Assert.Equal(2, Volatile.Read(ref events));
                Assert.Equal(1, Volatile.Read(ref volEvents));

                // the source's plain volume call leaves the trim alone
                Assert.True(t.Src.SetSinkVolume(t.Src.FindSink(222).Id, 800, false));
                Assert.True(WaitFor(() => t.B.VolumePermille == 800 && !t.Src.FindSink(222).Pending, 3000));
                Assert.Equal(-60, t.B.TrimMs);

                // and the source's SetSink does both, by id or by room id
                Assert.True(t.Src.SetSink(222, 650, true, 12));
                Assert.True(WaitFor(() => t.B.VolumePermille == 650 && t.B.TrimMs == 12 && t.B.Muted, 3000));
                Assert.True(t.Src.SetSink(t.Src.FindSink(222).Id, 640, true, 13));
                Assert.True(WaitFor(() => t.B.TrimMs == 13, 3000));

                // out-of-range values are clamped, unknown rooms refused, your own room is set at once
                Assert.True(t.A.SetRoom(222, 5000, false, 900));
                Assert.True(WaitFor(() => t.B.VolumePermille == 1000 && t.B.TrimMs == 300 && !t.B.Muted, 3000));
                Assert.False(t.A.SetRoom(999, 100, false, 0));
                Assert.False(t.A.SetRoom(0, 100, false, 0));
                Assert.False(t.Src.SetSink(999, 100, false, 0));
                Assert.True(t.A.SetRoom(111, 500, true, -30));
                Assert.Equal(500, t.A.VolumePermille);
                Assert.True(t.A.Muted);
                Assert.Equal(-30, t.A.TrimMs);
                Assert.True(WaitFor(() => { var r = Room(t.B, 111); return r.VolumePermille == 500 && r.TrimMs == -30; }, 3000));
            }
        }

        [Fact]
        public void TheCommandSurvivesLostPackets()
        {
            using (var t = new Trio())
            {
                int commands = 0, controls = 0;
                t.Src.TestDrop = h => h.Type == PacketType.RoomCommand && Interlocked.Increment(ref commands) <= 2;   // the first two copies are lost
                t.B.TestDrop = h => h.Type == PacketType.SinkControl && Interlocked.Increment(ref controls) <= 2;     // and the first two on the way down
                Assert.True(t.A.SetRoom(222, 275, false, 35));
                Assert.True(WaitFor(() => t.B.VolumePermille == 275 && t.B.TrimMs == 35, 5000), "the command was lost for good");
                Assert.True(WaitFor(() => !Room(t.A, 222).Pending, 3000));
                Assert.True(Volatile.Read(ref commands) >= 3);
                Assert.True(Volatile.Read(ref controls) >= 3);

                // nothing is repeated once the list shows the result
                Thread.Sleep(700);
                int c = Volatile.Read(ref commands);
                Thread.Sleep(500);
                Assert.Equal(c, Volatile.Read(ref commands));
                Assert.Equal(275, t.B.VolumePermille);
            }
        }

        [Fact]
        public void CommandsFromAStrangerAreIgnored()
        {
            using (var t = new Trio())
            using (var stranger = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                stranger.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                var pkt = new byte[RoomCommandPacket.Size];
                new RoomCommandPacket { StreamId = t.Src.StreamId, Number = 1, RoomId = 222, VolumePermille = 0, Muted = true, HasTrim = true, TrimMs = 99 }.Write(pkt);
                for (int i = 0; i < 3; i++) stranger.SendTo(pkt, new IPEndPoint(IPAddress.Loopback, t.Net.MediaPort));
                Thread.Sleep(400);
                Assert.Equal(1000, t.B.VolumePermille);
                Assert.False(t.B.Muted);
                Assert.Equal(0, t.B.TrimMs);

                // even from the address of a subscriber: it is the address AND port in the table that counts
                Assert.Equal(2, t.Src.SinkCount);
                // the real sinks still work
                Assert.True(t.A.SetRoom(222, 600, false, 5));
                Assert.True(WaitFor(() => t.B.VolumePermille == 600 && t.B.TrimMs == 5, 3000));
            }
        }

        [Fact]
        public void LastChangeWinsAndNothingFlipsBack()
        {
            using (var t = new Trio())
            {
                // A drags B's slider down over a lossy link; B only ever goes down, A's view never jumps back
                int n = 0, last = -1, backwards = 0;
                t.B.TestDrop = h => h.Type == PacketType.SinkControl && Interlocked.Increment(ref n) % 2 == 0;
                t.B.VolumeChanged += (v, m) => { if (v > last && last >= 0) backwards++; last = v; };
                for (int v = 990; v >= 500; v -= 10)
                {
                    Assert.True(t.A.SetRoom(222, v, false, v / 10 - 50));
                    Assert.Equal(v, Room(t.A, 222).VolumePermille);
                    Thread.Sleep(5);
                }
                Assert.True(WaitFor(() => t.B.VolumePermille == 500 && !Room(t.A, 222).Pending, 5000));
                Assert.Equal(0, backwards);
                Assert.Equal(0, t.B.TrimMs);   // 500 / 10 - 50
                Assert.Equal(500, Room(t.A, 222).VolumePermille);
                Assert.Equal(500, t.Src.FindSink(222).VolumePermille);
            }
        }

        [Fact]
        public void ALocalChangeDuringAnotherSinksCommandWins()
        {
            using (var t = new Trio())
            {
                bool hold = true;
                int held = 0, events = 0;
                t.B.TestDrop = h =>
                {
                    if (h.Type != PacketType.SinkControl || !Volatile.Read(ref hold)) return false;
                    Interlocked.Increment(ref held);
                    return true;
                };
                t.B.RoomChanged += (v, m, tr) => Interlocked.Increment(ref events);
                Assert.True(t.A.SetRoom(222, 200, false, 30));
                Assert.True(WaitFor(() => Volatile.Read(ref held) >= 1, 2000));
                t.B.TrimMs = -45;                          // the user of B moves the trim meanwhile
                Volatile.Write(ref hold, false);
                Assert.True(WaitFor(() => !Room(t.A, 222).Pending && !t.Src.FindSink(222).Pending, 8000));   // A gives up on its command after 5 s
                Thread.Sleep(700);
                Assert.Equal(-45, t.B.TrimMs);
                Assert.Equal(1000, t.B.VolumePermille);    // the whole older command lost, not half of it
                Assert.Equal(-45, Room(t.A, 222).TrimMs);
                Assert.Equal(0, Volatile.Read(ref events));

                Assert.True(t.A.SetRoom(222, 450, false, 10));   // after B's change: A wins
                // ApplyRemoteRoom publishes the state before invoking RoomChanged outside the lock.
                Assert.True(WaitFor(() => t.B.VolumePermille == 450 && t.B.TrimMs == 10
                    && !Room(t.A, 222).Pending && Volatile.Read(ref events) > 0, 5000));
                Assert.Equal(1, Volatile.Read(ref events));
            }
        }

        [Fact]
        public void TwoSinksCommandingTheSameRoomEndAtTheLaterOne()
        {
            using (var t = new Trio())
            using (var c = SinkNode.Network(null, IPAddress.Loopback, t.Net))
            {
                c.Name = "Балкон"; c.RoomId = 333; c.Start();
                Assert.True(WaitFor(() => Room(c, 222) != null && Room(t.A, 333) != null, 4000));
                Assert.True(t.A.SetRoom(222, 100, false, 10));
                Thread.Sleep(30);
                Assert.True(c.SetRoom(222, 900, false, -10));
                Assert.True(WaitFor(() => t.B.VolumePermille == 900 && t.B.TrimMs == -10, 3000));
                Thread.Sleep(800);
                Assert.Equal(900, t.B.VolumePermille);   // A's older command, repeated meanwhile, changes nothing
                Assert.Equal(-10, t.B.TrimMs);
                // A keeps showing its own command until it gives up (5 s), then the truth
                Assert.True(WaitFor(() => Room(t.A, 222).VolumePermille == 900 && Room(c, 222).VolumePermille == 900, 8000));
            }
        }

        [Fact]
        public void TheSinkOnTheSourcePcWorksWithoutTheNetwork()
        {
            var net = FreePorts();
            using (var src = NewSource(net))
            using (var local = SinkNode.Local(null))
            using (var remote = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                local.Name = "Гостиная"; local.RoomId = 1;
                remote.Name = "Кухня"; remote.RoomId = 2;
                src.AttachLocal(local);
                int listEvents = 0, roomEvents = 0, lastV = -1, lastT = 0;
                local.RoomsChanged += () => Interlocked.Increment(ref listEvents);
                local.RoomChanged += (v, m, t) => { lastV = v; lastT = t; Interlocked.Increment(ref roomEvents); };
                src.Start();
                local.Start();

                // alone, the local sink already sees itself and can set itself
                var rooms = local.GetRooms();
                Assert.Single(rooms);
                Assert.True(rooms[0].IsSelf && rooms[0].IsLocal);
                Assert.True(local.SetRoom(1, 700, false, 20));
                Assert.Equal(700, local.VolumePermille);
                Assert.Equal(20, local.Playout.TrimMs);

                remote.Start();
                Assert.True(WaitFor(() => local.GetRooms().Count == 2 && remote.GetRooms().Count == 2 && Room(remote, 1) != null, 4000));
                Assert.True(WaitFor(() => Volatile.Read(ref listEvents) >= 1, 3000));   // raised from the receiving thread, may trail the list
                var other = Room(local, 2);
                Assert.Equal("Кухня", other.Name);
                Assert.False(other.IsSelf);
                Assert.True(Room(remote, 1).IsLocal);
                Assert.Equal(700, Room(remote, 1).VolumePermille);

                // local → remote: straight into the source's reliable path
                // Prevent an immediate acknowledgement from racing the pending-state assertion.
                bool holdControl = true;
                remote.TestDrop = h => h.Type == PacketType.SinkControl && Volatile.Read(ref holdControl);
                Assert.True(local.SetRoom(2, 350, true, -25));
                var pending = Room(local, 2);
                Volatile.Write(ref holdControl, false);
                Assert.True(pending.Pending);
                Assert.Equal((350, true, -25), (pending.VolumePermille, pending.Muted, pending.TrimMs));
                Assert.True(WaitFor(() => remote.VolumePermille == 350 && remote.Muted && remote.TrimMs == -25, 3000));
                Assert.True(WaitFor(() => !Room(local, 2).Pending, 3000));

                // remote → local: through the source, applied directly
                Assert.True(remote.SetRoom(1, 150, true, 77));
                Assert.True(WaitFor(() => local.VolumePermille == 150 && local.Muted && local.TrimMs == 77, 3000));
                Assert.Equal(77, local.Playout.TrimMs);
                Assert.True(WaitFor(() => Volatile.Read(ref roomEvents) == 1, 1000));
                Assert.Equal((150, 77), (lastV, lastT));
                Assert.True(WaitFor(() => { var r = Room(remote, 1); return r.VolumePermille == 150 && r.TrimMs == 77 && !r.Pending; }, 3000));

                Assert.True(src.SetSink(1, 900, false, 0));
                Assert.Equal(900, local.VolumePermille);
                Assert.Equal(0, local.TrimMs);
            }
        }

        [Fact]
        public void TheRoomIdSurvivesARestartOfTheSink()
        {
            var net = FreePorts();
            using (var src = NewSource(net))
            using (var crashed = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                var log = Capture(a => src.Log += a);
                src.Start();

                // the first run of the sink: it subscribes once and then dies without a word
                var buf = new byte[SubscribePacket.MaxSize];
                int len = new SubscribePacket { HasRoom = true, VolumePermille = 400, Revision = 4, Name = "Кухня", RoomId = 777, TrimMs = 10 }.Write(buf);
                crashed.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                crashed.SendTo(buf, 0, len, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, net.MediaPort));
                Assert.True(WaitFor(() => Remote(src) != null, 3000));
                var infoBefore = Remote(src);
                Assert.Equal(777u, infoBefore.RoomId);
                Assert.Equal(10, infoBefore.TrimMs);
                Assert.Equal(infoBefore.EndPoint, crashed.LocalEndPoint);

                // the second run: a new socket (another port), the same room id, the old entry not timed out yet
                using (var second = SinkNode.Network(null, IPAddress.Loopback, net))
                {
                    second.Name = "Кухня"; second.RoomId = 777; second.SetVolume(250, true); second.TrimMs = -5;
                    second.Start();
                    Assert.True(WaitFor(() => Remote(src) != null && !Equals(Remote(src).EndPoint, infoBefore.EndPoint), 3000));
                    Assert.Single(src.GetSinks());                       // one room, not two
                    Assert.Equal(1, src.SinkCount);
                    var info = Remote(src);
                    Assert.Equal(777u, info.RoomId);
                    Assert.Equal(250, info.VolumePermille);
                    Assert.Equal(-5, info.TrimMs);
                    Assert.Equal(1, Count(log, "переподключился: Кухня (127.0.0.1)"));
                    Assert.Equal(0, Count(log, "отключился"));

                    // commands by the room id reach the new instance, and it is listed under the same id
                    Assert.True(src.SetSink(777, 600, false, 33));
                    Assert.True(WaitFor(() => second.VolumePermille == 600 && second.TrimMs == 33, 3000));
                    Assert.Equal(777u, second.GetRooms().Single(r => r.IsSelf).RoomId);
                    Assert.Single(second.GetRooms());
                }
            }
        }

        [Fact]
        public void AnOlderSinkStaysVisibleAndControllableByVolume()
        {
            var net = FreePorts();
            using (var src = NewSource(net))
            using (var old = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            using (var older = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                src.Start();
                sink.Name = "Новый"; sink.RoomId = 5;
                sink.Start();
                var media = new IPEndPoint(IPAddress.Loopback, net.MediaPort);
                old.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                older.Bind(new IPEndPoint(IPAddress.Loopback, 0));

                // the previous version: room part without a room id
                var buf = new byte[SubscribePacket.MaxSize];
                int len = new SubscribePacket { HasRoom = true, VolumePermille = 400, Revision = 3, Name = "Старый" }.Write(buf);
                old.SendTo(buf, 0, len, SocketFlags.None, media);
                // and the one before it: not even a room part
                int shortLen = new SubscribePacket().Write(buf);
                older.SendTo(buf, 0, shortLen, SocketFlags.None, media);

                Assert.True(WaitFor(() => src.SinkCount == 3, 3000));
                var oldInfo = src.GetSinks().Single(s => s.Name == "Старый");
                Assert.NotEqual(0u, oldInfo.RoomId);
                Assert.False(oldInfo.CanTrim);
                Assert.True(oldInfo.CanControl);
                Assert.Equal(400, oldInfo.VolumePermille);
                Assert.Equal(0, oldInfo.TrimMs);
                var oldest = src.GetSinks().Single(s => s.Name == "" && !s.IsLocal && s.EndPoint.Port == ((IPEndPoint)older.LocalEndPoint).Port);
                Assert.False(oldest.CanControl);

                // the other sink sees it in the list, flagged as something that takes no trim
                Assert.True(WaitFor(() => Room(sink, oldInfo.RoomId) != null && Room(sink, oldest.RoomId) != null, 4000));
                var seen = Room(sink, oldInfo.RoomId);
                Assert.Equal("Старый", seen.Name);
                Assert.Equal(400, seen.VolumePermille);
                Assert.True(seen.CanControl);
                Assert.False(seen.CanTrim);
                Assert.False(Room(sink, oldest.RoomId).CanControl);
                Assert.False(sink.SetRoom(oldest.RoomId, 100, false, 0));   // it cannot be commanded
                Assert.False(src.SetSink(oldest.RoomId, 100, false, 0));

                // a volume command to it is the old 36-byte packet; the trim is left out
                Assert.True(sink.SetRoom(oldInfo.RoomId, 100, true, 50));
                bool got = false;
                int gotLen = 0;
                SinkControlPacket ctl = default;
                var rx = new byte[1500];
                old.ReceiveTimeout = 100;
                var sw = Stopwatch.StartNew();
                while (!got && sw.ElapsedMilliseconds < 3000)
                {
                    try
                    {
                        int n = old.Receive(rx);
                        if (rx[3] == (byte)PacketType.SinkControl && SinkControlPacket.TryRead(rx.AsSpan(0, n), out ctl)) { got = true; gotLen = n; }
                    }
                    catch (SocketException) { }
                }
                Assert.True(got, "the old sink got no command");
                Assert.Equal(SinkControlPacket.Size, gotLen);
                Assert.Equal(100, ctl.VolumePermille);
                Assert.True(ctl.Muted);
                Assert.False(ctl.HasTrim);
            }
        }
    }
}
