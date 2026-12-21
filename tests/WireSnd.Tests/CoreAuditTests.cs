using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using WireSnd.Core.Audio;
using WireSnd.Core.Net;
using WireSnd.Core.Profiling;
using WireSnd.Core.Protocol;
using WireSnd.Core.Session;
using Xunit;

namespace WireSnd.Tests
{
    public class CoreAuditTests
    {
        [Fact]
        public void PacketsAreAcceptedAgainAfterTheSendersClockIsSetBack()
        {
            var sender = GroupSecurity.Create("audit clock phrase");
            var receiver = GroupSecurity.Create("audit clock phrase");
            long now = 1_800_000_000_000L, senderNow = now + 3_600_000;
            sender.Control.NowMs = () => senderNow;
            receiver.Control.NowMs = () => now;
            var buf = new byte[PacketHeader.Size + ControlAuth.TrailerSize];
            new PacketHeader { Type = PacketType.Unsubscribe }.Write(buf);
            sender.Control.Seal(buf, PacketHeader.Size);   // while the clock is an hour ahead

            senderNow = now;   // the user (or Windows time) puts it right
            int len = sender.Control.Seal(buf, PacketHeader.Size);

            Assert.Equal(AuthResult.Ok, receiver.Control.Open(buf, ref len));
        }

        [Fact]
        public void ProbeReceiverIgnoresSequenceNumbersNoStreamCouldHave()
        {
            using (var server = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                server.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                server.ReceiveTimeout = 5000;
                var prm = new ProbeParams { DurationMs = 1000, Rate = 50, PacketSize = 100 };
                using (var rx = new ProbeReceiver((IPEndPoint)server.LocalEndPoint, prm))
                {
                    rx.Start();
                    var request = new byte[1500];
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    int n = server.ReceiveFrom(request, ref from);
                    Assert.True(ProbeStartPacket.TryRead(new ReadOnlySpan<byte>(request, 0, n), out var req));
                    foreach (uint seq in new[] { uint.MaxValue - 1, 0u })
                    {
                        var media = new byte[200];
                        var w = new MediaPacketWriter(media, new PacketHeader { Type = PacketType.Media, StreamId = req.SessionId, Seq = seq });
                        w.Primary(new byte[10]);
                        server.SendTo(media, 0, w.Finish(), SocketFlags.None, from);
                    }
                    var stop = new byte[PacketHeader.Size];
                    new PacketHeader { Type = PacketType.ProbeStop, StreamId = req.SessionId, Seq = uint.MaxValue }.Write(stop);
                    server.SendTo(stop, from);
                    Assert.True(System.Threading.SpinWait.SpinUntil(() => rx.Finished, 5000));

                    var rec = rx.Snapshot();
                    Assert.Equal(1, rec.Count);
                    Assert.Equal(-1, rec.TotalSent);
                    Assert.Equal(1, NetworkAnalyzer.Analyze(rec, null, null, default).Expected);
                }
            }
        }

        sealed class SilentOutput : IAudioOutput
        {
            public Action Disposing;
            public string DeviceId => "fake";
            public event Action<Exception> Failed { add { } remove { } }
            public void Start(IRenderSource source) { }
            public void Dispose() => Disposing?.Invoke();
        }

        [Fact]
        public void NoSubscribeFollowsTheUnsubscribeWhileASinkIsClosing()
        {
            using (var source = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                source.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                source.ReceiveTimeout = 500;
                int ports = TestPorts.Base3();
                var net = new NetConfig
                {
                    MediaPort = ((IPEndPoint)source.LocalEndPoint).Port, ClockPort = ports + 1,
                    DiscoveryPort = ports + 2, MulticastGroup = null,
                };
                var output = new SilentOutput();
                var sink = SinkNode.Network(output, IPAddress.Loopback, net);
                // closing an audio device takes a while, and the keep-alive thread is still running
                output.Disposing = () => sink.VolumePermille = 300;
                sink.Start();
                sink.Dispose();

                var types = new List<PacketType>();
                var buf = new byte[1500];
                try
                {
                    while (true)
                    {
                        int n = source.Receive(buf);
                        if (PacketHeader.TryRead(new ReadOnlySpan<byte>(buf, 0, n), out var h)) types.Add(h.Type);
                    }
                }
                catch (SocketException) { }   // nothing more arrives
                Assert.Contains(PacketType.Subscribe, types);
                Assert.Equal(PacketType.Unsubscribe, types[types.Count - 1]);
            }
        }

        [Fact]
        public void CalibrationWithoutClockRepliesDoesNotCallTheNetworkGood()
        {
            var rec = new ProbeRecording
            {
                Seq = new uint[] { 0, 1 }, SrcTimeNs = new long[] { 0, 20_000_000 }, ArrivalNs = new long[] { 1_000_000, 21_000_000 },
                Count = 2, TotalSent = 2, Rate = 50, PacketSize = 600,
            };

            var report = NetworkAnalyzer.Analyze(rec, null, null, default);

            Assert.StartsWith(WireSnd.Core.Localization.L.T("net.v.noRtt", report.RecommendedDelayMs), report.Verdict, StringComparison.Ordinal);
            Assert.DoesNotContain("NaN", report.Verdict, StringComparison.Ordinal);
        }
    }
}
