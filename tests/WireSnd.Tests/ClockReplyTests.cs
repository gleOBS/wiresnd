using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using WireSnd.Core.Clock;
using WireSnd.Core.Net;
using WireSnd.Core.Protocol;
using Xunit;

namespace WireSnd.Tests
{
    [Collection("network")]
    public class ClockReplyTests
    {
        sealed class Clock : IMonotonicClock
        {
            public volatile int Time;
            public long NowNs => Time;
        }

        [Fact]
        public void ResetAndDuplicateRepliesCannotPublishExtraSamples()
        {
            var clock = new Clock();
            using var server = UdpSockets.Create(0);
            server.ReceiveTimeout = 5000;
            var endpoint = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)server.LocalEndPoint).Port);
            using var client = new ClockSyncClient(clock) { ForceFast = true };
            var buffer = new byte[ClockPacket.Size];
            EndPoint sender = new IPEndPoint(IPAddress.Any, 0);

            ClockPacket Request(int time)
            {
                clock.Time = time;
                for (int i = 0; i < 100; i++)
                {
                    int size = server.ReceiveFrom(buffer, ref sender);
                    Assert.True(ClockPacket.TryRead(buffer.AsSpan(0, size), out var packet));
                    if (packet.T1 == time) return packet;
                }
                throw new TimeoutException("No request at the new clock time");
            }

            void Reply(ClockPacket packet)
            {
                packet.Type = PacketType.ClockReply;
                packet.T2 = packet.T3 = packet.T1 + 1000;
                packet.Write(buffer);
                server.SendTo(buffer, sender);
            }

            client.SetServer(endpoint);
            var old = Request(0);
            client.SetServer(endpoint); // new stream on the same source
            client.StartLog();
            var current = Request(100);
            Reply(old);
            Reply(current);
            Reply(current);
            // A later request serves as a barrier without sleeping for the receiver.
            Reply(Request(200));
            Assert.True(SpinWait.SpinUntil(() => client.Latest.RefLocalNs == 200, 5000));
            Assert.Equal<long>([100, 200], client.StopLog().ConvertAll(s => s.T1));
        }
    }
}
