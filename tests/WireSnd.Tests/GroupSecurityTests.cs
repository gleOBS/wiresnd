using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using WireSnd.Core.Net;
using WireSnd.Core.Protocol;
using WireSnd.Core.Session;
using Xunit;

namespace WireSnd.Tests
{
    // Keep the packet timing assertion independent of concurrent DSP, network and stress tests.
    [CollectionDefinition(PacketTimingDefinition.Name, DisableParallelization = true)]
    public sealed class PacketTimingDefinition
    {
        public const string Name = "PacketTimingCollection";
    }

    /// <summary>Group key: the primitives and the packet formats (no network).</summary>
    [Collection(PacketTimingDefinition.Name)]
    public class GroupSecurityTests
    {
        static byte[] Bytes(int n, int seed)
        {
            var r = new Random(seed);
            var b = new byte[n];
            r.NextBytes(b);
            return b;
        }

        [Fact]
        public void HmacMatchesTheFramework()
        {
            foreach (int keyLen in new[] { 0, 1, 20, 32, 64, 65, 100 })
            {
                var key = Bytes(keyLen, keyLen);
                var mine = new HmacSha256(key);
                using (var ref256 = new HMACSHA256(key))
                    foreach (int n in new[] { 0, 1, 55, 56, 57, 63, 64, 65, 119, 120, 1000, 1400 })
                    {
                        var data = Bytes(n, n + 7);
                        var expected = ref256.ComputeHash(data);
                        var got = new byte[32];
                        mine.Compute(data, default, got);
                        Assert.Equal(expected, got);

                        // two segments are the same as their concatenation
                        int cut = n / 3;
                        mine.Compute(new ReadOnlySpan<byte>(data, 0, cut), new ReadOnlySpan<byte>(data, cut, n - cut), got);
                        Assert.Equal(expected, got);
                    }
            }
        }

        [Fact]
        public void KeyDerivationIsPbkdf2Sha256()
        {
            var salt = Encoding.UTF8.GetBytes("salt");
            var pw = Encoding.UTF8.GetBytes("pass phrase");
            var expected = Rfc2898DeriveBytes.Pbkdf2(pw, salt, 1000, HashAlgorithmName.SHA256, 32);
            Assert.Equal(expected, GroupKeys.Pbkdf2(pw, salt, 1000));

            var a = GroupKeys.Derive("one");
            Assert.Same(a, GroupKeys.Derive("one"));    // derived once
            var b = GroupKeys.Derive("two");
            Assert.NotEqual(a.CtrlMac, b.CtrlMac);
            Assert.NotEqual(a.CtrlMac, a.MediaMac);     // separate keys for separate jobs
            Assert.Equal(16, a.Enc.Length);
            Assert.Null(GroupSecurity.Create("   "));
            Assert.Equal("one", GroupSecurity.Create(" one ").Phrase);
        }

        static byte[] Subscribe(int extra = 0)
        {
            var b = new byte[SubscribePacket.MaxSize + ControlAuth.TrailerSize + extra];
            int len = new SubscribePacket { HasRoom = true, Name = "Кухня", RoomId = 5, VolumePermille = 700 }.Write(b);
            return b.AsSpan(0, len).ToArray();
        }

        static byte[] Buf(byte[] plain)
        {
            var b = new byte[plain.Length + ControlAuth.TrailerSize];
            Array.Copy(plain, b, plain.Length);
            return b;
        }

        [Fact]
        public void ControlPacketsAreSealedAndChecked()
        {
            var a = GroupSecurity.Create("k1");
            var recv = GroupSecurity.Create("k1");
            var plain = Subscribe();
            var buf = Buf(plain);
            int len = a.Control.Seal(buf, plain.Length);
            Assert.Equal(plain.Length + ControlAuth.TrailerSize, len);
            Assert.True(ControlAuth.HasTrailer(buf, len));
            Assert.False(ControlAuth.HasTrailer(plain, plain.Length));

            var copy = (byte[])buf.Clone();
            int l2 = len;
            Assert.Equal(AuthResult.Ok, recv.Control.Open(copy, ref l2));
            Assert.Equal(plain.Length, l2);
            Assert.Equal(plain, copy.Take(l2).ToArray());

            // the same packet again is a replay
            copy = (byte[])buf.Clone(); l2 = len;
            Assert.Equal(AuthResult.Replay, recv.Control.Open(copy, ref l2));

            // a flipped bit anywhere (body, stamp, tag) is refused
            for (int i = 0; i < len - 4; i += 5)
            {
                var t = a.Control; var fresh = Buf(plain);
                int fl = t.Seal(fresh, plain.Length);
                fresh[i] ^= 0x10;
                int fl2 = fl;
                Assert.Equal(AuthResult.BadTag, recv.Control.Open(fresh, ref fl2));
            }

            // another key, and no trailer at all
            var other = GroupSecurity.Create("k2");
            var fb = Buf(plain);
            int fbl = a.Control.Seal(fb, plain.Length);
            Assert.Equal(AuthResult.BadTag, other.Control.Open(fb, ref fbl));
            int pl = plain.Length;
            Assert.Equal(AuthResult.NoTrailer, recv.Control.Open((byte[])plain.Clone(), ref pl));
        }

        [Fact]
        public void ReorderedPacketsAreTakenOnceAndOldOnesRefused()
        {
            long now = 1_700_000_000_000L;
            var snd = GroupSecurity.Create("k");
            var rcv = GroupSecurity.Create("k");
            snd.Control.NowMs = () => now;
            rcv.Control.NowMs = () => now;
            var plain = Subscribe();
            var packets = new List<byte[]>();
            for (int i = 0; i < 10; i++)
            {
                var b = Buf(plain);
                int l = snd.Control.Seal(b, plain.Length);
                packets.Add(b.AsSpan(0, l).ToArray());
            }
            // arrival in any order: each accepted once
            foreach (var p in packets.AsEnumerable().Reverse())
            {
                var c = (byte[])p.Clone(); int l = c.Length;
                Assert.Equal(AuthResult.Ok, rcv.Control.Open(c, ref l));
            }
            foreach (var p in packets)
            {
                var c = (byte[])p.Clone(); int l = c.Length;
                Assert.Equal(AuthResult.Replay, rcv.Control.Open(c, ref l));
            }
            // still a replay after more than the window (the memory of the receiver lives 1x..2x the skew), but too old by then
            now += ControlAuth.MaxSkewMs + 1000;
            var old = (byte[])packets[0].Clone(); int ol = old.Length;
            Assert.Equal(AuthResult.Stale, rcv.Control.Open(old, ref ol));

            // a sender whose clock is off by 10 minutes is refused as stale; stamps keep growing
            var skew = GroupSecurity.Create("k");
            skew.Control.NowMs = () => now - 600_000;
            var sb = Buf(plain); int sl = skew.Control.Seal(sb, plain.Length);
            Assert.Equal(AuthResult.Stale, rcv.Control.Open(sb, ref sl));
            var s1 = Buf(plain); var s2 = Buf(plain);
            snd.Control.Seal(s1, plain.Length); snd.Control.Seal(s2, plain.Length);
            Assert.NotEqual(s1.Skip(plain.Length).Take(8), s2.Skip(plain.Length).Take(8));
        }

        static byte[] MediaPacket(int payload, PacketType type = PacketType.Media, uint stream = 77, uint seq = 1234)
        {
            var b = new byte[PacketHeader.Size + payload + 64];
            new PacketHeader { Type = type, StreamId = stream, Seq = seq, SampleIndex = seq * 480ul, FrameSamples = 480 }.Write(b);
            for (int i = 0; i < payload; i++) b[PacketHeader.Size + i] = (byte)(i * 31 + 7);
            return b;
        }

        [Fact]
        public void MediaIsEncryptedTaggedAndBoundToItsHeader()
        {
            var snd = GroupSecurity.Create("media key");
            var rcv = GroupSecurity.Create("media key");
            int plainLen = PacketHeader.Size + 900;
            var plain = MediaPacket(900);
            var buf = (byte[])plain.Clone();
            int len = snd.Media.Seal(buf, plainLen);
            Assert.Equal(plainLen + MediaCrypto.TagSize, len);
            Assert.Equal(plain.Take(PacketHeader.Size), buf.Take(PacketHeader.Size));          // the header stays readable
            Assert.NotEqual(plain.Skip(PacketHeader.Size).Take(900), buf.Skip(PacketHeader.Size).Take(900));   // the payload does not

            var rx = (byte[])buf.Clone(); int rl = len;
            Assert.True(rcv.Media.Open(rx, ref rl));
            Assert.Equal(plainLen, rl);
            Assert.Equal(plain.Take(plainLen), rx.Take(plainLen));

            // wrong key; a changed header (also the cleartext part is authenticated); a changed payload; a cut packet
            var wrong = GroupSecurity.Create("another");
            rx = (byte[])buf.Clone(); rl = len;
            Assert.False(wrong.Media.Open(rx, ref rl));
            foreach (int at in new[] { 4, 9, 20, 28, 31, 40, 500, len - 1 })
            {
                rx = (byte[])buf.Clone(); rl = len;
                rx[at] ^= 1;
                Assert.False(rcv.Media.Open(rx, ref rl));
            }
            rx = (byte[])buf.Clone(); rl = len - 1;
            Assert.False(rcv.Media.Open(rx, ref rl));

            // the keystream differs per packet type and per sequence number: the same plaintext never gives the same bytes
            var rtx = MediaPacket(900, PacketType.Rtx);
            var nxt = MediaPacket(900, PacketType.Media, 77, 1235);
            var other = MediaPacket(900, PacketType.Media, 78, 1234);
            int l1 = snd.Media.Seal(rtx, plainLen), l2 = snd.Media.Seal(nxt, plainLen), l3 = snd.Media.Seal(other, plainLen);
            var ct = buf.Skip(PacketHeader.Size).Take(900).ToArray();
            Assert.NotEqual(ct, rtx.Skip(PacketHeader.Size).Take(900).ToArray());
            Assert.NotEqual(ct, nxt.Skip(PacketHeader.Size).Take(900).ToArray());
            Assert.NotEqual(ct, other.Skip(PacketHeader.Size).Take(900).ToArray());
            Assert.True(l1 == len && l2 == len && l3 == len);

            // every length, around the block size too
            foreach (int n in new[] { 0, 1, 15, 16, 17, 31, 32, 33, 1400 })
            {
                var p = MediaPacket(n);
                var c = (byte[])p.Clone();
                int cl = snd.Media.Seal(c, PacketHeader.Size + n), pl = cl;
                Assert.True(rcv.Media.Open(c, ref pl));
                Assert.Equal(p.Take(PacketHeader.Size + n), c.Take(pl));
            }

            // calibration streams: tag only, payload in the clear
            var probe = MediaPacket(300);
            int tl = snd.Media.TagOnly(probe, PacketHeader.Size + 300), tl2 = tl;
            Assert.Equal(MediaPacket(300).Take(PacketHeader.Size + 300), probe.Take(PacketHeader.Size + 300));
            Assert.True(rcv.Media.OpenTagOnly(probe, ref tl2));
            probe[100] ^= 1; tl2 = tl;
            Assert.False(rcv.Media.OpenTagOnly(probe, ref tl2));
        }

        [Fact]
        public void SealingAMediaPacketCostsLittleAndAllocatesNothingMuch()
        {
            var snd = GroupSecurity.Create("perf");
            var rcv = GroupSecurity.Create("perf");
            var src = MediaPacket(1300);
            var buf = new byte[src.Length];
            int plainLen = PacketHeader.Size + 1300;
            for (int i = 0; i < 200; i++)   // warm up (JIT, buffers)
            {
                Array.Copy(src, buf, plainLen);
                int l = snd.Media.Seal(buf, plainLen);
                rcv.Media.Open(buf, ref l);
            }

            const int N = 5000;
            long before = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < N; i++)
            {
                Array.Copy(src, buf, plainLen);
                int l = snd.Media.Seal(buf, plainLen);
                Assert.True(rcv.Media.Open(buf, ref l));
            }
            sw.Stop();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            // 100 packets a second: encrypt + tag on the source and check + decrypt on a sink must stay far below 1 % of a core
            double usPerPacket = sw.Elapsed.TotalMilliseconds * 1000 / N;
            // shared CI runners are several times slower and noisy: there only a gross regression fails
            double limitUs = Environment.GetEnvironmentVariable("CI") == "true" ? 2000 : 200;
            Assert.True(usPerPacket < limitUs, $"{usPerPacket:F1} µs per sealed+opened packet");
            Assert.True(allocated / N <= 16, $"{allocated / N} bytes allocated per packet");   // none of our own; the framework's AES may keep a few
        }

        [Fact]
        public void NewFieldsAreOptionalTailsOldReadersIgnore()
        {
            // Subscribe: the level byte follows the room id and trim; without it the packet is the old one
            var buf = new byte[SubscribePacket.MaxSize];
            var p = new SubscribePacket { HasRoom = true, Name = "A", RoomId = 9, TrimMs = -250, VolumePermille = 400 };
            int oldLen = p.Write(buf);
            p.HasLevel = true; p.LevelRaw = 70;
            int newLen = p.Write(buf);
            Assert.Equal(oldLen + 1, newLen);
            Assert.True(SubscribePacket.TryRead(buf.AsSpan(0, newLen), out var r));
            Assert.True(r.HasLevel);
            Assert.Equal(70, r.LevelRaw);
            Assert.Equal(-250, r.TrimMs);
            Assert.True(SubscribePacket.TryRead(buf.AsSpan(0, oldLen), out r));   // what an older source sees
            Assert.False(r.HasLevel);
            Assert.Equal(9u, r.RoomId);

            // GroupCommand
            var gb = new byte[GroupCommandPacket.Size];
            var gc = new GroupCommandPacket { StreamId = 3, Number = 8, HasDelay = true, DelayAuto = false, DelayMs = 345, HasTest = true, TestOn = true };
            Assert.Equal(GroupCommandPacket.Size, gc.Write(gb));
            Assert.True(GroupCommandPacket.TryRead(gb, out var g2));
            Assert.Equal(gc, g2);
            Assert.False(GroupCommandPacket.TryRead(gb.AsSpan(0, GroupCommandPacket.Size - 1), out _));

            // FindSource
            var fb = new byte[FindSourcePacket.Size];
            FindSourcePacket.Write(fb, 5, 6);
            Assert.True(FindSourcePacket.TryRead(fb));
            Assert.False(FindSourcePacket.TryRead(gb));

            // RoomList: levels as a tail, flagged in the pad byte; a list without it reads with level 0
            var rooms = new List<RoomEntry>
            {
                new RoomEntry { RoomId = 1, Name = "a", VolumePermille = 10, LevelRaw = 33, TrimMs = -300 },
                new RoomEntry { RoomId = 2, Name = "bb", VolumePermille = 20, LevelRaw = 90, TrimMs = 300 },
            };
            var part = RoomListPacket.Build(4, 1, rooms)[0];
            Assert.True(RoomListPacket.TryRead(part, out var rl));
            Assert.Equal(33, rl.Entries[0].LevelRaw);
            Assert.Equal(90, rl.Entries[1].LevelRaw);
            Assert.Equal(-300, rl.Entries[0].TrimMs);
            Assert.Equal(300, rl.Entries[1].TrimMs);
            var legacy = (byte[])part.Clone();
            legacy[PacketHeader.Size + 3] = 0;
            Assert.True(RoomListPacket.TryRead(legacy.AsSpan(0, legacy.Length - 2), out rl));   // as an older source wrote it
            Assert.Equal(0, rl.Entries[0].LevelRaw);
            Assert.False(RoomListPacket.TryRead(part.AsSpan(0, part.Length - 1), out _));      // announced but cut

            // Beacon: new flags; a sealed beacon always carries ApplyAt so that an old reader never takes the trailer for it
            var bb = new byte[BeaconPacket.MaxSize + ControlAuth.TrailerSize];
            var bc = new BeaconPacket { StreamId = 1, DelayMs = 100, Flags = BeaconPacket.FlagSyncTest | BeaconPacket.FlagReply, Name = "x", ForceApplyAt = true };
            int bl = bc.Write(bb);
            var sec = GroupSecurity.Create("b");
            int sl = sec.Control.Seal(bb, bl);
            Assert.True(BeaconPacket.TryRead(bb, sl, out var old));   // an old/keyless reader, trailer included
            Assert.Equal(0, old.ApplyAtNs);
            Assert.Equal("x", old.Name);
            Assert.Equal(BeaconPacket.FlagSyncTest | BeaconPacket.FlagReply, old.Flags);
        }

        [Fact]
        public void SubnetTargetsCoverNarrowSubnetsAndTheNeighbourhoodOfWideOnes()
        {
            var own = IPAddress.Parse("192.168.1.50");
            var gw = new[] { IPAddress.Parse("192.168.1.1") };
            var t = UdpSockets.SubnetTargets(own, IPAddress.Parse("255.255.255.0"), gw);
            Assert.Equal(IPAddress.Parse("192.168.1.1"), t[0]);                      // the gateway first
            Assert.Equal(253, t.Count);                                              // 254 hosts without us; the gateway is one of them
            Assert.DoesNotContain(own, t);
            Assert.Equal(253, t.Distinct().Count());

            var narrow = UdpSockets.SubnetTargets(IPAddress.Parse("10.0.0.5"), IPAddress.Parse("255.255.255.192"), null);
            Assert.Equal(61, narrow.Count);                                          // /26: 62 hosts without us

            var wide = UdpSockets.SubnetTargets(IPAddress.Parse("10.1.7.100"), IPAddress.Parse("255.255.0.0"), new[] { IPAddress.Parse("10.1.0.1") });
            Assert.Equal(IPAddress.Parse("10.1.0.1"), wide[0]);
            Assert.Equal(254 + 1, wide.Count);                                       // 254 around us, the gateway outside that range
            Assert.All(wide.Skip(1), a => Assert.InRange(a.GetAddressBytes()[3] + 256 * a.GetAddressBytes()[2], 7 * 256 + 100 - 127, 7 * 256 + 100 + 127));

            Assert.Empty(UdpSockets.SubnetTargets(own, IPAddress.Parse("255.255.255.255"), null));
        }

        [Fact]
        public void RateLimiterHoldsTheRate()
        {
            var rl = new RateLimiter(100, 10);
            long t = 0;
            int taken = 0;
            for (int step = 0; step < 10_000; step++)   // 10 s in 1 ms steps, asking all the time
            {
                t += 1_000_000;
                while (rl.TryTake(t)) taken++;
            }
            Assert.InRange(taken, 990, 1010 + 10);       // 100 a second for 10 s, plus one burst
            // nothing accumulates beyond the burst while idle
            t += 60_000_000_000L;
            int burst = 0;
            while (rl.TryTake(t)) burst++;
            Assert.Equal(10, burst);
        }
    }
}
