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
    }
}
