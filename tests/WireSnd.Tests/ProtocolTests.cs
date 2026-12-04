using System;
using WireSnd.Core.Protocol;
using Xunit;

namespace WireSnd.Tests
{
    public class ProtocolTests
    {
        static PacketHeader Sample() => new PacketHeader
        {
            Type = PacketType.Media, StreamId = 0xDEADBEEF, Seq = 123456, SampleIndex = 0x0102030405060708UL,
            SrcTimeNs = -42, Flags = MediaFlags.Silence, FrameSamples = 960,
        };

        [Fact]
        public void HeaderRoundTrip()
        {
            var buf = new byte[PacketHeader.Size];
            var h = Sample();
            h.RedCount = 3;
            h.Write(buf);

            Assert.Equal((byte)'W', buf[0]);
            Assert.Equal((byte)'S', buf[1]);
            Assert.True(PacketHeader.TryRead(buf, out var r));
            Assert.Equal(h, r);
        }

        [Fact]
        public void HeaderRejectsGarbage()
        {
            var buf = new byte[PacketHeader.Size];
            Sample().Write(buf);
            Assert.False(PacketHeader.TryRead(buf.AsSpan(0, 31), out _));
            buf[2] = 99;
            Assert.False(PacketHeader.TryRead(buf, out _));
            buf[2] = PacketHeader.CurrentVersion;
            buf[0] = 0;
            Assert.False(PacketHeader.TryRead(buf, out _));
        }

        [Fact]
        public void MediaWithRedRoundTrip()
        {
            var buf = new byte[1500];
            byte[] f0 = { 1, 2, 3 }, f1 = { 4, 5 }, f2 = new byte[300];
            new Random(1).NextBytes(f2);

            var w = new MediaPacketWriter(buf, Sample());
            w.Primary(f0);
            w.Red(1, f1);
            w.Red(2, f2);
            int len = w.Finish();
            Assert.Equal(PacketHeader.Size + 2 + 3 + 3 + 2 + 3 + 300, len);

            Assert.True(MediaPacket.TryParse(buf.AsSpan(0, len), out var h, out var primary, out var red));
            Assert.Equal(2, h.RedCount);
            Assert.True(h.Flags.HasFlag(MediaFlags.HasRed));
            Assert.Equal(f0, primary.ToArray());

            Assert.True(MediaPacket.TryGetRed(red, 0, out var b0, out var r0));
            Assert.Equal(1, b0);
            Assert.Equal(f1, r0.ToArray());
            Assert.True(MediaPacket.TryGetRed(red, 1, out var b1, out var r1));
            Assert.Equal(2, b1);
            Assert.Equal(f2, r1.ToArray());
        }

        [Fact]
        public void TruncatedMediaIsRejected()
        {
            var buf = new byte[1500];
            var w = new MediaPacketWriter(buf, Sample());
            w.Primary(new byte[10]);
            w.Red(1, new byte[10]);
            int len = w.Finish();

            for (int cut = 1; cut <= 13; cut++)
                Assert.False(MediaPacket.TryParse(buf.AsSpan(0, len - cut), out _, out _, out _));
        }

        [Fact]
        public void NackRoundTrip()
        {
            var buf = new byte[NackPacket.Size];
            NackPacket.Write(buf, 7, 1000, 0b1011);
            Assert.True(NackPacket.TryRead(buf, out var id, out var first, out var mask));
            Assert.Equal(7u, id);
            Assert.Equal(1000u, first);
            Assert.Equal(0b1011u, mask);
        }

        [Fact]
        public void ClockPacketRoundTrip()
        {
            var buf = new byte[ClockPacket.Size];
            var p = new ClockPacket { Type = PacketType.ClockReply, ClientId = 5, Seq = 9, T1 = 1, T2 = long.MaxValue, T3 = long.MinValue };
            p.Write(buf);
            Assert.True(ClockPacket.TryRead(buf, out var r));
            Assert.Equal(p, r);
            Assert.False(ClockPacket.TryRead(buf.AsSpan(0, 35), out _));
        }

        [Fact]
        public void ProbeStartRoundTrip()
        {
            var buf = new byte[ProbeStartPacket.Size];
            var p = new ProbeStartPacket { SessionId = 3, DurationMs = 30000, Rate = 50, PacketSize = 1200 };
            p.Write(buf);
            Assert.True(ProbeStartPacket.TryRead(buf, out var r));
            Assert.Equal(p, r);
        }
    }
}
