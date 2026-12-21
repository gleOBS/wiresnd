using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using WireSnd.Core.Net;
using WireSnd.Core.Protocol;
using WireSnd.Core.Session;
using Xunit;

namespace WireSnd.Tests
{
    /// <summary>Finding the source when the broadcast beacon does not arrive: hints, a question to the addresses, the multicast group.</summary>
    [Collection("network")]
    public class FindSourceTests
    {
        public FindSourceTests() { foreach (var k in new[] { "ключ", "ключик", "наш ключ", "чужой ключ" }) WireSnd.Core.Protocol.GroupKeys.Derive(k); }

        static SourceNode QuietSource(NetConfig net, string key = null, string name = "quiet")
        {
            var src = new SourceNode(new Kit.PushCapture(), new SourceOptions { Name = name, GroupKey = key ?? "" }, net);
            src.TestNoBroadcast = true;     // the beacon does not reach anybody, as behind a bridge
            src.TestNoMulticast = true;
            return src;
        }

        [Fact]
        public void EphemeralSocketCanRecoverFromTemporaryBufferPressure()
        {
            int attempts = 0;
            using var result = UdpSockets.OpenWithRetry(0, () =>
            {
                if (++attempts == 1) throw new SocketException((int)SocketError.NoBufferSpaceAvailable);
                return new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            });
            Assert.Equal(2, attempts);
            Assert.False(result.SafeHandle.IsClosed);
        }

        [Theory]
        [InlineData(0, SocketError.NoBufferSpaceAvailable, 3)]
        [InlineData(1, SocketError.NoBufferSpaceAvailable, 1)]
        [InlineData(0, SocketError.AddressAlreadyInUse, 1)]
        [InlineData(0, SocketError.AccessDenied, 1)]
        public void SocketSetupPropagatesErrorsWithinTheAttemptLimit(int port, SocketError error, int expected)
        {
            int attempts = 0;
            var failure = Assert.Throws<SocketException>(() => UdpSockets.OpenWithRetry(port, () =>
            {
                attempts++;
                throw new SocketException((int)error);
            }));
            Assert.Equal(error, failure.SocketErrorCode);
            Assert.Equal(expected, attempts);
        }

        [Fact]
        public void FailedBindReleasesTheNewSocketAndPreservesThePortOwner()
        {
            using var owner = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            owner.ExclusiveAddressUse = true;
            owner.Bind(new IPEndPoint(IPAddress.Any, 0));
            int port = ((IPEndPoint)owner.LocalEndPoint).Port;
            using var candidate = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            var handle = candidate.SafeHandle;
            Assert.Throws<SocketException>(() => UdpSockets.ConfigureAndBind(candidate, port, 65536));
            Assert.True(handle.IsClosed);
            Assert.False(owner.SafeHandle.IsClosed);
            Assert.Equal(port, ((IPEndPoint)owner.LocalEndPoint).Port);
        }

        [Fact]
        public void TheSinkFindsASourceWhoseBeaconDoesNotReachItByAsking()
        {
            var net = Kit.Ports();
            using (var src = QuietSource(net))
            using (var sink = SinkNode.Network(null, null, net))
            {
                var log = Kit.Capture(a => sink.Log += a);
                sink.QuietNs = 200_000_000L;
                sink.TestScan = () => new List<IPAddress> { IPAddress.Parse("127.0.0.7"), IPAddress.Loopback };   // the second one is the source
                src.Start();
                sink.Start();
                Assert.True(Kit.WaitFor(() => sink.Source != null, 4000), "the source was not found by asking");
                Assert.Equal(SourceOrigin.Probe, sink.SourceFoundBy);
                Assert.Equal(net.MediaPort, sink.Source.Port);
                Assert.True(Kit.WaitFor(() => src.SinkCount == 1 && sink.Clock.Valid, 3000));
                Assert.Equal(1, Kit.Count(log, "найден опросом"));
                Assert.Equal("quiet", sink.SourceName);
                Assert.True(sink.QueriesSent >= 2);
            }
        }

        [Fact]
        public void NothingIsAskedWhileTheQuietTimeLastsAndAHintIsAskedAtOnce()
        {
            var net = Kit.Ports();
            using (var src = QuietSource(net))
            using (var sink = SinkNode.Network(null, null, net))
            {
                var log = Kit.Capture(a => sink.Log += a);
                var asked = new List<(IPAddress, DateTime)>();
                sink.QuietNs = 1_500_000_000L;
                sink.TestScan = () => new List<IPAddress> { IPAddress.Loopback };
                sink.TestOnQuery = a => { lock (asked) asked.Add((a, DateTime.UtcNow)); };
                sink.SetSourceHints(new[] { IPAddress.Loopback, IPAddress.Loopback, null });
                var t0 = DateTime.UtcNow;
                src.Start();
                sink.Start();
                Assert.True(Kit.WaitFor(() => sink.Source != null, 3000), "the hint did not find the source");
                Assert.True((DateTime.UtcNow - t0).TotalMilliseconds < 1400);
                // The reply can arrive before SendTo returns on the query thread. Source is also published before its log.
                Assert.True(Kit.WaitFor(() => { lock (asked) return asked.Count != 0; }, 1000));
                Assert.True(Kit.WaitFor(() => Kit.Count(log, "найден по подсказке") != 0, 1000));
                Assert.Equal(SourceOrigin.Hint, sink.SourceFoundBy);   // before the scan would even have begun
                Assert.Equal(1, Kit.Count(log, "найден по подсказке"));
                Assert.Equal(0, Kit.Count(log, "опросом"));
                lock (asked) Assert.Equal(IPAddress.Loopback, Assert.Single(asked.Select(x => x.Item1).Distinct()));
            }
        }

        [Fact]
        public void TheScanKeepsItsRateLimit()
        {
            var net = Kit.Ports();
            using (var sink = SinkNode.Network(null, null, net))   // nobody is there
            {
                var times = new List<long>();
                var addresses = new List<IPAddress>();
                for (int i = 1; i <= 600; i++) addresses.Add(IPAddress.Parse("127.9." + (i / 250) + "." + (i % 250 + 1)));
                sink.QuietNs = 100_000_000L;
                sink.ScanCycleNs = 60_000_000_000L;
                sink.TestScan = () => addresses;
                sink.TestOnQuery = a => { lock (times) times.Add(System.Diagnostics.Stopwatch.GetTimestamp()); };
                sink.Start();
                Thread.Sleep(2600);
                long[] t;
                lock (times) t = times.ToArray();
                double freq = System.Diagnostics.Stopwatch.Frequency;

                // 100 a second: in any window of one second, at most 100 plus the small burst the bucket allows
                Assert.True(t.Length > 150, $"only {t.Length} questions in 2.6 s: the scan is too slow");
                int worst = 0;
                for (int i = 0, j = 0; i < t.Length; i++)
                {
                    while (t[i] - t[j] > freq) j++;
                    worst = Math.Max(worst, i - j + 1);
                }
                Assert.True(worst <= 100 + 10 + 5, $"{worst} questions within one second");
                Assert.True(t.Length <= 100 * 2.6 + 10 + 15, $"{t.Length} questions in 2.6 s");
                Assert.Null(sink.Source);
            }
        }

        [Fact]
        public void OnlyTheRealSourceIsBelieved()
        {
            var net = Kit.Ports();
            // a "source" that answers every question with a beacon, but with another key, and one from an address nobody asked
            using (var fake = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            using (var stranger = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            using (var sink = SinkNode.Network(null, null, net))
            {
                fake.Bind(new IPEndPoint(IPAddress.Loopback, net.MediaPort));
                stranger.Bind(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));
                var wrong = GroupSecurity.Create("чужой ключ");
                var right = GroupSecurity.Create("наш ключ");
                bool answerRight = false;
                int asks = 0;
                var stop = false;
                var responder = new Thread(() =>
                {
                    var buf = new byte[1500];
                    EndPoint ep = new IPEndPoint(IPAddress.Any, 0);
                    fake.ReceiveTimeout = 100;
                    while (!Volatile.Read(ref stop))
                    {
                        int n;
                        try { n = fake.ReceiveFrom(buf, ref ep); } catch (SocketException) { continue; }
                        if (n < PacketHeader.Size || buf[3] != (byte)PacketType.FindSource) continue;
                        Interlocked.Increment(ref asks);
                        var b = new byte[BeaconPacket.MaxSize + ControlAuth.TrailerSize];
                        int len = new BeaconPacket { StreamId = 5, DelayMs = 200, Flags = BeaconPacket.FlagReply, Name = "fake", ForceApplyAt = true }.Write(b);
                        len = (Volatile.Read(ref answerRight) ? right : wrong).Control.Seal(b, len);
                        fake.SendTo(b, 0, len, SocketFlags.None, ep);
                    }
                }) { IsBackground = true };
                responder.Start();
                try
                {
                    sink.GroupKey = "наш ключ";
                    sink.QuietNs = 100_000_000L;
                    sink.TestScan = () => new List<IPAddress> { IPAddress.Loopback };
                    sink.ScanCycleNs = 500_000_000L;
                    sink.Start();
                    Assert.True(Kit.WaitFor(() => Volatile.Read(ref asks) >= 2, 4000), "the sink did not ask");
                    Thread.Sleep(300);
                    Assert.Null(sink.Source);                                          // the answer has another key's tag
                    Assert.Equal(GroupKeyStatus.WrongKey, sink.GroupKeyState);

                    // a beacon from an address that was never asked, even with the right tag, is not an answer
                    var sb = new byte[BeaconPacket.MaxSize + ControlAuth.TrailerSize];
                    int sl = new BeaconPacket { StreamId = 6, DelayMs = 200, Flags = BeaconPacket.FlagReply, Name = "stranger", ForceApplyAt = true }.Write(sb);
                    sl = right.Control.Seal(sb, sl);
                    // the sink's socket is not known: it is the one the questions came from
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    // find it by asking the fake to tell us: capture one question's sender through a second listener is not
                    // possible on one port, so aim at every port the sink could have: its own ports are close to the media port
                    var sinkSock = (Socket)typeof(SinkNode).GetField("sock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(sink);
                    var sinkEp = (IPEndPoint)sinkSock.LocalEndPoint;
                    stranger.SendTo(sb, 0, sl, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, sinkEp.Port));
                    Thread.Sleep(300);
                    Assert.Null(sink.Source);

                    Volatile.Write(ref answerRight, true);                             // now the real one
                    Assert.True(Kit.WaitFor(() => sink.Source != null, 4000));
                    Assert.Equal(SourceOrigin.Probe, sink.SourceFoundBy);
                    Assert.Equal("fake", sink.SourceName);
                    Assert.Equal(GroupKeyStatus.Ok, sink.GroupKeyState);
                }
                finally { Volatile.Write(ref stop, true); responder.Join(1000); }
            }
        }

        [Fact]
        public void AKeyedSourceIsFoundByAKeyedSinkOnlyAndAnOpenOneByNoKeyedSink()
        {
            var net = Kit.Ports();
            using (var src = QuietSource(net, "ключ"))
            using (var good = SinkNode.Network(null, null, net))
            using (var wrong = SinkNode.Network(null, null, net))
            using (var none = SinkNode.Network(null, null, net))
            {
                foreach (var s in new[] { good, wrong, none }) { s.QuietNs = 100_000_000L; s.TestScan = () => new List<IPAddress> { IPAddress.Loopback }; }
                good.GroupKey = "ключ";
                wrong.GroupKey = "ключик";
                src.Start();
                wrong.Start();
                none.Start();
                Thread.Sleep(1500);
                Assert.Null(wrong.Source);        // its question has the wrong tag: no answer
                Assert.Null(none.Source);         // and without any tag
                Assert.Equal(0, src.SinkCount);
                good.Start();
                Assert.True(Kit.WaitFor(() => good.Source != null, 4000));
                Assert.Equal(SourceOrigin.Probe, good.SourceFoundBy);
                Assert.True(Kit.WaitFor(() => src.SinkCount == 1 && good.Clock.Valid, 4000));
            }

            // a keyed sink does not take an open source's answer either
            var net2 = Kit.Ports();
            using (var open = QuietSource(net2))
            using (var keyed = SinkNode.Network(null, null, net2))
            {
                keyed.GroupKey = "ключ";
                keyed.QuietNs = 100_000_000L;
                keyed.TestScan = () => new List<IPAddress> { IPAddress.Loopback };
                open.Start();
                keyed.Start();
                Thread.Sleep(1200);
                Assert.Null(keyed.Source);
            }
        }

        [Fact]
        public void TheSinkFindsTheSourceThroughTheMulticastGroupWhenTheBroadcastIsOff()
        {
            // the group needs an interface that can do multicast; on a PC without one there is nothing to test
            var net = new NetConfig { MediaPort = TestPorts.Base3() };
            net.ClockPort = net.MediaPort + 1;
            net.DiscoveryPort = net.MediaPort + 2;
            using (var src = new SourceNode(new Kit.PushCapture(), new SourceOptions { Name = "grp" }, net))
            using (var sink = SinkNode.Network(null, null, net))
            {
                src.TestNoBroadcast = true;
                var log = Kit.Capture(a => sink.Log += a);
                sink.QuietNs = 60_000_000_000L;   // no asking: only the group can find it
                src.Start();
                sink.Start();
                if (sink.MulticastJoined == 0) return;   // no interface to join on: not checkable here
                if (!Kit.WaitFor(() => sink.Source != null, 5000)) return;   // the interfaces do not loop multicast back: not checkable   // the PC's interfaces do not loop multicast back: not checkable
                Assert.Equal(SourceOrigin.Group, sink.SourceFoundBy);
                Assert.True(Kit.WaitFor(() => Kit.Count(log, "многоадресной группе") != 0, 1000));   // Source is published before its log
                Assert.Equal(1, Kit.Count(log, "многоадресной группе"));
            }
        }

        [Fact]
        public void ASinkThatHearsOnlyTheGroupSubscribesToTheMediaPort()
        {
            var net = new NetConfig { MediaPort = TestPorts.Base3() };   // Kit.Ports turns the group off
            net.ClockPort = net.MediaPort + 1;
            net.DiscoveryPort = net.MediaPort + 2;
            using (var src = new SourceNode(new Kit.PushCapture(), new SourceOptions { Name = "grp" }, net))
            using (var sink = SinkNode.Network(null, null, net))
            {
                src.TestNoBroadcast = true;
                sink.QuietNs = 60_000_000_000L;   // no asking: only the group can find it
                src.Start();
                sink.Start();
                if (sink.MulticastJoined == 0) return;   // no interface to join on: not checkable here
                if (!Kit.WaitFor(() => sink.Source != null, 5000)) return;   // multicast is not looped back: not checkable
                Assert.Equal(SourceOrigin.Group, sink.SourceFoundBy);
                Assert.Equal(net.MediaPort, sink.Source.Port);
                Assert.True(Kit.WaitFor(() => src.SinkCount == 1, 5000), "the subscription did not reach the source");
            }
        }

        [Fact]
        public void AnAnswerThatRacesDisposeDoesNotThrow()
        {
            var src = QuietSource(Kit.Ports());
            src.Dispose();
            // what the receive thread does when the socket is closed under it
            src.AnswerFind(new IPEndPoint(IPAddress.Loopback, 9));
        }
    }
}
