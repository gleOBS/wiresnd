using System;
using System.Collections.Generic;
using WireSnd.Core.Protocol;
using Xunit;

namespace WireSnd.Tests
{
    /// <summary>
    /// Exact wire bytes of every protocol v2 packet for fixed synthetic values, so that a change of the packet
    /// types cannot move a byte unnoticed. Round trips and compatibility forms are covered by ProtocolTests,
    /// GroupProtocolTests and RoomTests.
    /// </summary>
    public class PacketGoldenBytesTests
    {
        static string Hex(byte[] d, int len) => Convert.ToHexString(d, 0, len);

        static void Golden(string expected, byte[] d, int len) => Assert.Equal(expected, Hex(d, len));

        static PacketHeader Header() => new PacketHeader
        {
            Type = PacketType.Media, StreamId = uint.MaxValue, Seq = 0x01020304, SampleIndex = ulong.MaxValue - 1,
            SrcTimeNs = long.MinValue, Flags = (MediaFlags)0xFF, FrameSamples = ushort.MaxValue, RedCount = byte.MaxValue,
        };

        [Fact]
        public void HeaderBytes()
        {
            var buf = new byte[PacketHeader.Size];
            Header().Write(buf);
            Golden("57530201FFFFFFFF04030201FEFFFFFFFFFFFFFF0000000000000080FFFFFFFF", buf, buf.Length);

            Assert.True(PacketHeader.TryRead(buf, out var r));
            Assert.Equal(PacketType.Media, r.Type);
            Assert.Equal(uint.MaxValue, r.StreamId);
            Assert.Equal(0x01020304u, r.Seq);
            Assert.Equal(ulong.MaxValue - 1, r.SampleIndex);
            Assert.Equal(long.MinValue, r.SrcTimeNs);
            Assert.Equal((MediaFlags)0xFF, r.Flags);
            Assert.Equal(ushort.MaxValue, r.FrameSamples);
            Assert.Equal(byte.MaxValue, r.RedCount);
            Assert.False(PacketHeader.TryRead(buf.AsSpan(0, buf.Length - 1), out _));
            Assert.Throws<ArgumentException>(() => Header().Write(new byte[PacketHeader.Size - 1]));
        }

        [Fact]
        public void NackAndFindSourceBytes()
        {
            var buf = new byte[NackPacket.Size];
            Golden("5753020301000080FFFFFFFF00000000000000000000000000000000000000000F0000F0", buf, NackPacket.Write(buf, 0x80000001, uint.MaxValue, 0xF000000F));
            Assert.True(NackPacket.TryRead(buf, out var id, out var first, out var mask));
            Assert.Equal((0x80000001u, uint.MaxValue, 0xF000000Fu), (id, first, mask));
            Assert.False(NackPacket.TryRead(buf.AsSpan(0, buf.Length - 1), out _, out _, out _));

            var find = new byte[FindSourcePacket.Size];
            Golden("5753023644332211887766550000000000000000000000000000000000000000", find, FindSourcePacket.Write(find, 0x11223344, 0x55667788));
            Assert.True(FindSourcePacket.TryRead(find));
            Assert.False(FindSourcePacket.TryRead(find.AsSpan(0, find.Length - 1)));
        }

        [Fact]
        public void ClockBytes()
        {
            var buf = new byte[ClockPacket.Size];
            new ClockPacket { Type = PacketType.ClockRequest, ClientId = uint.MaxValue, Seq = 0x01020304, T1 = -1, T2 = long.MaxValue, T3 = long.MinValue }.Write(buf);
            Golden("57530210FFFFFFFF04030201FFFFFFFFFFFFFFFFFFFFFFFFFFFFFF7F0000000000000080", buf, buf.Length);

            Assert.True(ClockPacket.TryRead(buf, out var r));
            Assert.Equal(PacketType.ClockRequest, r.Type);
            Assert.Equal(uint.MaxValue, r.ClientId);
            Assert.Equal(0x01020304u, r.Seq);
            Assert.Equal(-1L, r.T1);
            Assert.Equal(long.MaxValue, r.T2);
            Assert.Equal(long.MinValue, r.T3);
            Assert.False(ClockPacket.TryRead(buf.AsSpan(0, buf.Length - 1), out _));
        }

        [Fact]
        public void BeaconBytes()
        {
            var buf = new byte[BeaconPacket.MaxSize];
            var p = new BeaconPacket { StreamId = 0xFEDCBA98, DelayMs = ushort.MaxValue, Flags = byte.MaxValue, Name = "Zoë", ApplyAtNs = -2 };
            int len = p.Write(buf);
            Golden("5753023098BADCFE000000000000000000000000000000000000000000000000FFFFFF045A6FC3ABFEFFFFFFFFFFFFFF", buf, len);
            Assert.True(BeaconPacket.TryRead(buf, len, out var r));
            Assert.Equal(0xFEDCBA98u, r.StreamId);
            Assert.Equal(ushort.MaxValue, r.DelayMs);
            Assert.Equal(byte.MaxValue, r.Flags);
            Assert.Equal("Zoë", r.Name);
            Assert.Equal(-2L, r.ApplyAtNs);
            Assert.False(r.ForceApplyAt);
            Assert.False(BeaconPacket.TryRead(buf, PacketHeader.Size + 3, out _));

            var forced = new BeaconPacket { StreamId = 1, ForceApplyAt = true };
            Golden("5753023001000000000000000000000000000000000000000000000000000000000000000000000000000000", buf, forced.Write(buf));
            var bare = new BeaconPacket { StreamId = 1 };
            Golden("575302300100000000000000000000000000000000000000000000000000000000000000", buf, bare.Write(buf));
        }

        [Fact]
        public void SubscribeBytes()
        {
            var buf = new byte[SubscribePacket.MaxSize];
            var p = new SubscribePacket { LossPermille = ushort.MaxValue, MaxBurst = byte.MaxValue, WantDelayMs = 0x1234 };
            int len = p.Write(buf);
            Golden("5753023100000000000000000000000000000000000000000000000000000000FFFFFF003412", buf, len);
            Assert.False(SubscribePacket.TryRead(buf.AsSpan(0, len - 1), out _));

            p.HasRoom = true;
            p.VolumePermille = ushort.MaxValue;   // written as 1000
            p.Muted = true;
            p.Revision = uint.MaxValue;
            p.Name = "Zoë";
            Golden("5753023100000000000000000000000000000000000000000000000000000000FFFFFF003412E8030104FFFFFFFF5A6FC3AB", buf, p.Write(buf));

            p.RoomId = uint.MaxValue;
            p.TrimMs = int.MinValue;              // written as -300
            Golden("5753023100000000000000000000000000000000000000000000000000000000FFFFFF003412E8030104FFFFFFFF5A6FC3ABFFFFFFFFD4FE", buf, p.Write(buf));

            p.HasLevel = true;
            p.LevelRaw = byte.MaxValue;
            len = p.Write(buf);
            Golden("5753023100000000000000000000000000000000000000000000000000000000FFFFFF003412E8030104FFFFFFFF5A6FC3ABFFFFFFFFD4FEFF", buf, len);

            Assert.True(SubscribePacket.TryRead(buf.AsSpan(0, len), out var r));
            Assert.Equal(ushort.MaxValue, r.LossPermille);
            Assert.Equal(byte.MaxValue, r.MaxBurst);
            Assert.Equal(0x1234, r.WantDelayMs);
            Assert.True(r.HasRoom);
            Assert.Equal(1000, r.VolumePermille);
            Assert.True(r.Muted);
            Assert.Equal(uint.MaxValue, r.Revision);
            Assert.Equal("Zoë", r.Name);
            Assert.Equal(uint.MaxValue, r.RoomId);
            Assert.Equal(-300, r.TrimMs);
            Assert.True(r.HasLevel);
            Assert.Equal(byte.MaxValue, r.LevelRaw);
        }

        [Fact]
        public void SinkControlBytes()
        {
            var buf = new byte[SinkControlPacket.MaxSize];
            var p = new SinkControlPacket { StreamId = 0x80000000, Revision = uint.MaxValue, VolumePermille = ushort.MaxValue, Muted = true };
            Golden("5753023300000080FFFFFFFF0000000000000000000000000000000000000000E8030100", buf, p.Write(buf));

            p.HasTrim = true;
            p.TrimMs = -123;
            int len = p.Write(buf);
            Golden("5753023300000080FFFFFFFF0000000000000000000000000000000000000000E803030085FF", buf, len);
            Assert.True(SinkControlPacket.TryRead(buf.AsSpan(0, len), out var r));
            Assert.Equal(0x80000000u, r.StreamId);
            Assert.Equal(uint.MaxValue, r.Revision);
            Assert.Equal(1000, r.VolumePermille);
            Assert.True(r.Muted);
            Assert.True(r.HasTrim);
            Assert.Equal(-123, r.TrimMs);
            Assert.False(SinkControlPacket.TryRead(buf.AsSpan(0, SinkControlPacket.Size - 1), out _));
        }

        [Fact]
        public void ProbeStartBytes()
        {
            var buf = new byte[ProbeStartPacket.Size];
            new ProbeStartPacket { SessionId = uint.MaxValue, DurationMs = 0x80000001, Rate = ushort.MaxValue, PacketSize = 0x0102 }.Write(buf);
            Golden("57530220FFFFFFFF00000000000000000000000000000000000000000000000001000080FFFF0201", buf, buf.Length);
            Assert.True(ProbeStartPacket.TryRead(buf, out var r));
            Assert.Equal(uint.MaxValue, r.SessionId);
            Assert.Equal(0x80000001u, r.DurationMs);
            Assert.Equal(ushort.MaxValue, r.Rate);
            Assert.Equal(0x0102, r.PacketSize);
            Assert.False(ProbeStartPacket.TryRead(buf.AsSpan(0, buf.Length - 1), out _));
        }

        [Fact]
        public void RoomListBytes()
        {
            var rooms = new List<RoomEntry>
            {
                new RoomEntry { RoomId = uint.MaxValue, VolumePermille = ushort.MaxValue, TrimMs = int.MinValue, LossPermille = ushort.MaxValue, Flags = byte.MaxValue, Name = "Zoë", LevelRaw = byte.MaxValue },
                new RoomEntry { RoomId = 2, VolumePermille = 1, TrimMs = 299, LossPermille = 3, Flags = 4, LevelRaw = 5 },
            };
            var packets = RoomListPacket.Build(0x01020304, uint.MaxValue, rooms);
            var d = Assert.Single(packets);
            Golden("5753023404030201FFFFFFFF000000000000000000000000000000000000000000010201FFFFFFFFE803D4FEFFFFFF045A6FC3AB0200000001002B0103000400FF05", d, d.Length);

            Assert.True(RoomListPacket.TryRead(d, out var r));
            Assert.Equal(0x01020304u, r.StreamId);
            Assert.Equal(uint.MaxValue, r.Version);
            Assert.Equal(0, r.Part);
            Assert.Equal(1, r.Parts);
            Assert.Equal(2, r.Entries.Length);
            var e = r.Entries[0];
            Assert.Equal(uint.MaxValue, e.RoomId);
            Assert.Equal(1000, e.VolumePermille);
            Assert.Equal(-300, e.TrimMs);
            Assert.Equal(ushort.MaxValue, e.LossPermille);
            Assert.Equal(byte.MaxValue, e.Flags);
            Assert.Equal("Zoë", e.Name);
            Assert.Equal(byte.MaxValue, e.LevelRaw);
            e = r.Entries[1];
            Assert.Equal(2u, e.RoomId);
            Assert.Equal(1, e.VolumePermille);
            Assert.Equal(299, e.TrimMs);
            Assert.Equal(3, e.LossPermille);
            Assert.Equal(4, e.Flags);
            Assert.Equal("", e.Name);
            Assert.Equal(5, e.LevelRaw);
            Assert.False(RoomListPacket.TryRead(d.AsSpan(0, d.Length - 1), out _));
        }

        [Fact]
        public void RoomCommandBytes()
        {
            var buf = new byte[RoomCommandPacket.Size];
            var p = new RoomCommandPacket { StreamId = uint.MaxValue, Number = 0x80000000, RoomId = 0xFEDCBA98, VolumePermille = ushort.MaxValue, Muted = true, HasTrim = true, TrimMs = -299 };
            Golden("57530235FFFFFFFF00000080000000000000000000000000000000000000000098BADCFEE8030300D5FE0000", buf, p.Write(buf));
            Assert.True(RoomCommandPacket.TryRead(buf, out var r));
            Assert.Equal(uint.MaxValue, r.StreamId);
            Assert.Equal(0x80000000u, r.Number);
            Assert.Equal(0xFEDCBA98u, r.RoomId);
            Assert.Equal(1000, r.VolumePermille);
            Assert.True(r.Muted);
            Assert.True(r.HasTrim);
            Assert.Equal(-299, r.TrimMs);
            Assert.False(RoomCommandPacket.TryRead(buf.AsSpan(0, buf.Length - 1), out _));
        }

        [Fact]
        public void GroupCommandBytes()
        {
            var buf = new byte[GroupCommandPacket.Size];
            var p = new GroupCommandPacket { StreamId = uint.MaxValue, Number = 0x80000000, HasDelay = true, DelayAuto = true, HasTest = true, TestOn = true, DelayMs = ushort.MaxValue };
            Golden("57530237FFFFFFFF0000008000000000000000000000000000000000000000000F00FFFF", buf, p.Write(buf));
            Assert.True(GroupCommandPacket.TryRead(buf, out var r));
            Assert.Equal(uint.MaxValue, r.StreamId);
            Assert.Equal(0x80000000u, r.Number);
            Assert.True(r.HasDelay);
            Assert.True(r.DelayAuto);
            Assert.True(r.HasTest);
            Assert.True(r.TestOn);
            Assert.Equal(ushort.MaxValue, r.DelayMs);
            Assert.False(GroupCommandPacket.TryRead(buf.AsSpan(0, buf.Length - 1), out _));

            Golden("575302370100000002000000000000000000000000000000000000000000000000000000", buf, new GroupCommandPacket { StreamId = 1, Number = 2 }.Write(buf));
        }
    }
}
