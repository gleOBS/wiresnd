using System;
using System.Collections.Generic;
using System.Linq;
using WireSnd.Core.Profiling;
using WireSnd.Core.Protocol;
using Xunit;

namespace WireSnd.Tests
{
    /// <summary>Reliability and group control, part 1: the packets and the calm delay policy (no network).</summary>
    public class GroupProtocolTests
    {
        // ---- beacon: "effective at" ----

        [Fact]
        public void BeaconWithEffectiveTimeRoundTrips()
        {
            var buf = new byte[BeaconPacket.MaxSize];
            var p = new BeaconPacket { StreamId = 9, DelayMs = 320, Flags = BeaconPacket.FlagDelayAuto, Name = "Гостиная", ApplyAtNs = 123_456_789_012L };
            int len = p.Write(buf);
            Assert.True(BeaconPacket.TryRead(buf, len, out var r));
            Assert.Equal(p, r);

            // without it the packet is exactly the old one, and reads with 0
            p.ApplyAtNs = 0;
            int shortLen = p.Write(buf);
            Assert.Equal(len - 8, shortLen);
            Assert.True(BeaconPacket.TryRead(buf, shortLen, out r));
            Assert.Equal(0, r.ApplyAtNs);
            Assert.Equal("Гостиная", r.Name);

            // the new packet cut after the name is the old packet: an older sink sees the same name and delay
            p.ApplyAtNs = 5;
            len = p.Write(buf);
            Assert.True(BeaconPacket.TryRead(buf, len - 8, out r));
            Assert.Equal(0, r.ApplyAtNs);
            Assert.Equal(320, r.DelayMs);
            Assert.Equal("Гостиная", r.Name);
            // a tail that is cut in the middle is no time
            Assert.True(BeaconPacket.TryRead(buf, len - 3, out r));
            Assert.Equal(0, r.ApplyAtNs);
        }

        // ---- subscribe: room id and trim ----

        [Fact]
        public void SubscribeWithRoomIdAndTrimRoundTrips()
        {
            var buf = new byte[SubscribePacket.MaxSize];
            var p = new SubscribePacket
            {
                LossPermille = 3, MaxBurst = 1, WantDelayMs = 120, HasRoom = true, VolumePermille = 700, Muted = true,
                Revision = 41, Name = "Кабинет", RoomId = 0xDEADBEEF, TrimMs = -37,
            };
            int len = p.Write(buf);
            Assert.True(SubscribePacket.TryRead(buf.AsSpan(0, len), out var r));
            Assert.Equal(p, r);

            // out-of-range trim is clamped on the way in and out
            p.TrimMs = 900;
            len = p.Write(buf);
            Assert.True(SubscribePacket.TryRead(buf.AsSpan(0, len), out r));
            Assert.Equal(300, r.TrimMs);   // the range is -300..300

            // the longest name still fits
            p.Name = new string('Ж', 100);
            len = p.Write(buf);
            Assert.True(len <= SubscribePacket.MaxSize);
            Assert.True(SubscribePacket.TryRead(buf.AsSpan(0, len), out r));
            Assert.Equal(0xDEADBEEF, r.RoomId);
        }

        [Fact]
        public void SubscribeWithoutRoomIdIsTheOldFormat()
        {
            var buf = new byte[SubscribePacket.MaxSize];
            var old = new SubscribePacket { HasRoom = true, VolumePermille = 500, Revision = 2, Name = "Old" };
            int oldLen = old.Write(buf);
            Assert.Equal(SubscribePacket.Size + SubscribePacket.RoomFixedSize + 3, oldLen);
            Assert.True(SubscribePacket.TryRead(buf.AsSpan(0, oldLen), out var r));
            Assert.Equal(0u, r.RoomId);
            Assert.Equal(0, r.TrimMs);
            Assert.Equal("Old", r.Name);

            // the new packet read by an older source: the room part is where it was, the tail is behind the name
            old.RoomId = 77;
            old.TrimMs = 10;
            int newLen = old.Write(buf);
            Assert.Equal(oldLen + SubscribePacket.RoomTailSize, newLen);
            Assert.True(SubscribePacket.TryRead(buf.AsSpan(0, oldLen), out r));   // what an older source takes from it
            Assert.Equal("Old", r.Name);
            Assert.Equal(0u, r.RoomId);
            Assert.True(SubscribePacket.TryRead(buf.AsSpan(0, newLen - 1), out r)); // a cut tail is none
            Assert.Equal(0u, r.RoomId);
            Assert.True(SubscribePacket.TryRead(buf.AsSpan(0, newLen), out r));
            Assert.Equal(77u, r.RoomId);
            Assert.Equal(10, r.TrimMs);
        }

        // ---- sink control: trim ----

        [Fact]
        public void SinkControlWithTrimRoundTripsAndStaysCompatible()
        {
            var buf = new byte[SinkControlPacket.MaxSize];
            var p = new SinkControlPacket { StreamId = 5, Revision = 9, VolumePermille = 640, Muted = true, HasTrim = true, TrimMs = -55 };
            int len = p.Write(buf);
            Assert.Equal(SinkControlPacket.MaxSize, len);
            Assert.True(SinkControlPacket.TryRead(buf.AsSpan(0, len), out var r));
            Assert.Equal(p, r);

            // an older sink reads the first 36 bytes: volume and mute are where they were
            Assert.True(SinkControlPacket.TryRead(buf.AsSpan(0, SinkControlPacket.Size), out r));
            Assert.Equal(640, r.VolumePermille);
            Assert.True(r.Muted);
            Assert.False(r.HasTrim);   // the trim is not touched when it is not there

            // no trim: exactly the old 36 bytes
            p.HasTrim = false;
            p.TrimMs = 0;
            Assert.Equal(SinkControlPacket.Size, p.Write(buf));
            Assert.True(SinkControlPacket.TryRead(buf.AsSpan(0, SinkControlPacket.Size), out r));
            Assert.False(r.HasTrim);
            Assert.Equal(p, r);
        }

        // ---- room list ----

        static RoomEntry Entry(uint id, string name, int vol = 1000, int trim = 0, byte flags = RoomEntry.FlagControllable | RoomEntry.FlagCanTrim)
            => new RoomEntry { RoomId = id, Name = name, VolumePermille = (ushort)vol, TrimMs = trim, LossPermille = 7, Flags = flags };

        [Fact]
        public void RoomListRoundTripsInOnePacket()
        {
            var rooms = new List<RoomEntry>
            {
                Entry(1, "Гостиная", 300, 25, RoomEntry.FlagLocal | RoomEntry.FlagControllable | RoomEntry.FlagCanTrim | RoomEntry.FlagMuted),
                Entry(0xFFFFFFF0, "Küche", 1000, -100),
                Entry(3, "", 0, 0, 0),
            };
            var packets = RoomListPacket.Build(0xABCDEF01, 17, rooms);
            Assert.Single(packets);
            Assert.True(PacketHeader.TryRead(packets[0], out var h));
            Assert.Equal(PacketType.RoomList, h.Type);
            Assert.False(MediaPacket.TryParse(packets[0], out _, out _, out _));   // an older sink drops it

            Assert.True(RoomListPacket.TryRead(packets[0], out var r));
            Assert.Equal(0xABCDEF01, r.StreamId);
            Assert.Equal(17u, r.Version);
            Assert.Equal(0, r.Part);
            Assert.Equal(1, r.Parts);
            Assert.Equal(3, r.Entries.Length);
            for (int i = 0; i < 3; i++) Assert.Equal(rooms[i], r.Entries[i]);
            Assert.True(r.Entries[0].Muted);
            Assert.True(r.Entries[0].IsLocal);
            Assert.True(r.Entries[1].CanControl);
            Assert.False(r.Entries[2].CanTrim);
        }

        [Fact]
        public void RoomListOf32RoomsComesInSeveralPartsEachInsideTheLimit()
        {
            var rooms = Enumerable.Range(1, 40).Select(i => Entry((uint)i, new string((char)('А' + i % 20), 32), i * 20 % 1000, i - 20)).ToList();
            var packets = RoomListPacket.Build(1, 2, rooms);
            Assert.True(packets.Count >= 3);
            var all = new List<RoomEntry>();
            for (int i = 0; i < packets.Count; i++)
            {
                Assert.True(packets[i].Length <= RoomListPacket.MaxPacket, $"part {i} is {packets[i].Length} bytes");
                Assert.True(RoomListPacket.TryRead(packets[i], out var r));
                Assert.Equal(i, r.Part);
                Assert.Equal(packets.Count, r.Parts);
                all.AddRange(r.Entries);
            }
            Assert.Equal(RoomListPacket.MaxRooms, all.Count);   // 40 asked, 32 carried
            for (int i = 0; i < all.Count; i++) Assert.Equal(rooms[i], all[i]);
        }

        [Fact]
        public void RoomListEmptyAndBrokenPackets()
        {
            var packets = RoomListPacket.Build(1, 1, new List<RoomEntry>());
            Assert.Single(packets);
            Assert.True(RoomListPacket.TryRead(packets[0], out var r));
            Assert.Empty(r.Entries);

            var good = RoomListPacket.Build(1, 1, new List<RoomEntry> { Entry(5, "x") })[0];
            Assert.False(RoomListPacket.TryRead(good.AsSpan(0, good.Length - 1), out _));   // the last entry is cut
            Assert.False(RoomListPacket.TryRead(good.AsSpan(0, PacketHeader.Size), out _));
            var bad = (byte[])good.Clone();
            bad[PacketHeader.Size] = 3;   // part 3 of 1
            Assert.False(RoomListPacket.TryRead(bad, out _));
            bad = (byte[])good.Clone();
            bad[PacketHeader.Size + 2] = 200;   // more rooms than the format allows
            Assert.False(RoomListPacket.TryRead(bad, out _));
            bad = (byte[])good.Clone();
            bad[3] = (byte)PacketType.Subscribe;
            Assert.False(RoomListPacket.TryRead(bad, out _));
        }

        // ---- room command ----

        [Fact]
        public void RoomCommandRoundTrips()
        {
            var buf = new byte[RoomCommandPacket.Size];
            var p = new RoomCommandPacket { StreamId = 77, Number = 4, RoomId = 0x12345678, VolumePermille = 450, Muted = true, HasTrim = true, TrimMs = 64 };
            Assert.Equal(RoomCommandPacket.Size, p.Write(buf));
            Assert.True(RoomCommandPacket.TryRead(buf, out var r));
            Assert.Equal(p, r);
            Assert.False(MediaPacket.TryParse(buf, out _, out _, out _));   // an older sink or source drops it

            Assert.False(RoomCommandPacket.TryRead(buf.AsSpan(0, RoomCommandPacket.Size - 1), out _));
            p.RoomId = 0;
            p.Write(buf);
            Assert.False(RoomCommandPacket.TryRead(buf, out _));            // 0 is no room
            p.RoomId = 1;
            p.HasTrim = false;
            p.TrimMs = 99;
            p.Write(buf);
            Assert.True(RoomCommandPacket.TryRead(buf, out r));
            Assert.False(r.HasTrim);
            Assert.Equal(0, r.TrimMs);
        }

        // ---- the calm delay policy ----

        const long S = 1_000_000_000L;

        [Fact]
        public void FirstRequestIsTakenAsItIs()
        {
            var c = new AutoDelayController(200);
            Assert.Equal(DelayChange.First, c.Evaluate(0, 110, out int d));
            Assert.Equal(110, d);
            Assert.Equal(110, c.CurrentMs);

            var same = new AutoDelayController(200);
            Assert.Equal(DelayChange.None, same.Evaluate(0, 200, out _));
            Assert.Equal(DelayChange.None, same.Evaluate(0, 0, out _));   // no data is no opinion
        }

        [Fact]
        public void SlowlyRisingRequestsDoNotMakeAStairCase()
        {
            // the log of the real run: 27 steps of 10 ms. Here 80, 90, 100, 110 — one change at most per 30 s.
            var c = new AutoDelayController(200);
            c.Evaluate(0, 200, out _);   // established at 200
            int changes = 0;
            long t = 0;
            foreach (int want in new[] { 80, 90, 100, 110 })
            {
                t += 10 * S;
                if (c.Evaluate(t, want, out _) != DelayChange.None) changes++;
            }
            Assert.Equal(0, changes);   // all well below the delay in force: nothing moves
            Assert.Equal(200, c.CurrentMs);

            // started low instead: 80 is taken, then 90, 100, 110 wait and lead to ONE rise with headroom
            var low = new AutoDelayController(60);
            Assert.Equal(DelayChange.First, low.Evaluate(0, 80, out int d));
            Assert.Equal(80, d);
            t = 0;
            foreach (int want in new[] { 90, 100, 110 })
            {
                t += 5 * S;
                Assert.Equal(DelayChange.None, low.Evaluate(t, want, out _));   // 10..30 ms short, and changed 5..15 s ago
            }
            Assert.Equal(DelayChange.Raise, low.Evaluate(31 * S, 110, out d));
            Assert.Equal(140, d);   // 110 up to 120, plus 20
            for (int i = 1; i <= 100; i++)
                Assert.Equal(DelayChange.None, low.Evaluate((31 + i) * S, 80 + i % 4 * 10, out _));   // 80..110 keeps being asked: calm
            Assert.Equal(140, low.CurrentMs);
        }

        [Fact]
        public void PlainShortageIsAnsweredAtOnceWithHeadroom()
        {
            var c = new AutoDelayController(100);
            c.Evaluate(0, 100, out _);
            Assert.Equal(DelayChange.Raise, c.Evaluate(1 * S, 190, out int d));   // 90 short: no waiting
            Assert.Equal(220, d);                                                  // 190 → 200, + 20
            Assert.Equal(DelayChange.Raise, c.Evaluate(2 * S, 300, out d));       // 80 short again, 1 s later
            Assert.Equal(320, d);
            Assert.Equal(DelayChange.Raise, c.Evaluate(3 * S, 5000, out d));
            Assert.Equal(DelayProbe.Max, d);                                       // capped at the limit
        }

        [Fact]
        public void LoweringNeedsFiveMinutesOfAClearlyLowerRequest()
        {
            var c = new AutoDelayController(300);
            c.Evaluate(0, 300, out _);
            // 200 asked every 10 s: 100 ms below, but not long enough
            long t = 0;
            for (; t < 299 * S; t += 10 * S) Assert.Equal(DelayChange.None, c.Evaluate(t, 200, out _));
            // a request that comes back up (only 30 ms lower) starts the wait over
            Assert.Equal(DelayChange.None, c.Evaluate(t, 270, out _));
            long restart = t;
            for (t = restart + 10 * S; t < restart + 299 * S; t += 10 * S) Assert.Equal(DelayChange.None, c.Evaluate(t, 150, out _));
            Assert.Equal(300, c.CurrentMs);

            // held for the full 5 minutes: down to the highest request of the stretch plus headroom
            Assert.Equal(DelayChange.None, c.Evaluate(restart + 299 * S, 180, out _));
            Assert.Equal(DelayChange.Lower, c.Evaluate(restart + 311 * S, 150, out int d));
            Assert.Equal(200, d);   // highest 180 → 180 (rounded to 20) + 20
            Assert.Equal(200, c.CurrentMs);

            // and from the new level it takes another five minutes
            Assert.Equal(DelayChange.None, c.Evaluate(restart + 312 * S, 100, out _));
            Assert.Equal(DelayChange.None, c.Evaluate(restart + 600 * S, 100, out _));
            Assert.Equal(DelayChange.Lower, c.Evaluate(restart + 613 * S, 100, out d));
            Assert.Equal(120, d);
        }

        [Fact]
        public void ResetStartsOverFromTheGivenDelay()
        {
            var c = new AutoDelayController(500);
            c.Evaluate(0, 500, out _);
            c.Reset(400);   // the user switched back to auto with 400 set by hand
            Assert.Equal(400, c.CurrentMs);
            Assert.Equal(DelayChange.First, c.Evaluate(S, 120, out int d));
            Assert.Equal(120, d);
        }
    }

    static class DelayProbe
    {
        public const int Max = DelayPolicy.MaxDelayMs;
    }
}
