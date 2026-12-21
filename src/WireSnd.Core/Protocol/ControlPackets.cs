using System;
using System.Buffers.Binary;
using System.Text;

namespace WireSnd.Core.Protocol
{
    /// <summary>
    /// Generic NACK in the WebRTC style: header.Seq is the first missing packet,
    /// bit i of the mask means packet Seq + 1 + i is missing too.
    /// </summary>
    public static class NackPacket
    {
        public const int Size = PacketHeader.Size + 4;

        public static int Write(Span<byte> d, uint streamId, uint firstSeq, uint mask)
        {
            new PacketHeader { Type = PacketType.Nack, StreamId = streamId, Seq = firstSeq }.Write(d);
            BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(PacketHeader.Size), mask);
            return Size;
        }

        public static bool TryRead(ReadOnlySpan<byte> s, out uint streamId, out uint firstSeq, out uint mask)
        {
            streamId = firstSeq = mask = 0;
            if (s.Length < Size || !PacketHeader.TryRead(s, out var h) || h.Type != PacketType.Nack) return false;
            streamId = h.StreamId;
            firstSeq = h.Seq;
            mask = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(PacketHeader.Size));
            return true;
        }
    }

    /// <summary>
    /// Clock exchange, 36 bytes: magic u16 | ver u8 | type u8 | clientId u32 | seq u32 | t1 i64 | t2 i64 | t3 i64.
    /// t1/t4 are on the requester's clock, t2/t3 on the responder's.
    /// </summary>
    public struct ClockPacket
    {
        public const int Size = 36;

        public PacketType Type { get; set; }
        public uint ClientId { get; set; }
        public uint Seq { get; set; }
        public long T1 { get; set; }
        public long T2 { get; set; }
        public long T3 { get; set; }

        public void Write(Span<byte> d)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(d, PacketHeader.Magic);
            d[2] = PacketHeader.CurrentVersion;
            d[3] = (byte)Type;
            BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(4), ClientId);
            BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(8), Seq);
            BinaryPrimitives.WriteInt64LittleEndian(d.Slice(12), T1);
            BinaryPrimitives.WriteInt64LittleEndian(d.Slice(20), T2);
            BinaryPrimitives.WriteInt64LittleEndian(d.Slice(28), T3);
        }

        public static bool TryRead(ReadOnlySpan<byte> s, out ClockPacket p)
        {
            p = default;
            if (s.Length != Size || BinaryPrimitives.ReadUInt16LittleEndian(s) != PacketHeader.Magic || s[2] != PacketHeader.CurrentVersion)
                return false;
            p.Type = (PacketType)s[3];
            if (p.Type != PacketType.ClockRequest && p.Type != PacketType.ClockReply) return false;
            p.ClientId = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(4));
            p.Seq = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(8));
            p.T1 = BinaryPrimitives.ReadInt64LittleEndian(s.Slice(12));
            p.T2 = BinaryPrimitives.ReadInt64LittleEndian(s.Slice(20));
            p.T3 = BinaryPrimitives.ReadInt64LittleEndian(s.Slice(28));
            return true;
        }
    }

    /// <summary>
    /// Stream info from the source: header (streamId) + delayMs u16 | flags u8 | nameLen u8 | name UTF-8
    ///                                                 [ + applyAtNs i64 ].
    /// Broadcast for discovery and sent to every subscriber, so all sinks play with the same delay.
    /// The part in brackets was added later: "the delay takes effect at this moment of the source's clock", so
    /// that every room switches together. It is absent (<see cref="ApplyAtNs"/> = 0) from an older source, and an
    /// older sink ignores it (it reads the name by its length), applying the delay at once.
    /// </summary>
    public struct BeaconPacket
    {
        public const int MaxName = 200;
        public const int MaxSize = PacketHeader.Size + 4 + MaxName + 8;
        public const byte FlagDelayAuto = 1;
        public const byte FlagSyncTest = 2;   // the sync-test clicks are on
        public const byte FlagReply = 4;      // an addressed answer to a FindSource, not the periodic beacon

        public uint StreamId { get; set; }
        public ushort DelayMs { get; set; }
        public byte Flags { get; set; }
        public string Name { get; set; }
        /// <summary>Source clock, ns: when <see cref="DelayMs"/> takes effect. 0 = not stated (at once).</summary>
        public long ApplyAtNs { get; set; }
        /// <summary>Write the ApplyAt field even when it is 0 (a sealed beacon: older readers must not take the trailer for it).</summary>
        public bool ForceApplyAt { get; set; }

        /// <returns>packet length</returns>
        public int Write(byte[] d)
        {
            new PacketHeader { Type = PacketType.Beacon, StreamId = StreamId }.Write(d);
            BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(d, PacketHeader.Size, 2), DelayMs);
            d[PacketHeader.Size + 2] = Flags;
            var name = Encoding.UTF8.GetBytes(Name ?? "");
            int n = Math.Min(name.Length, MaxName);
            d[PacketHeader.Size + 3] = (byte)n;
            Array.Copy(name, 0, d, PacketHeader.Size + 4, n);
            int len = PacketHeader.Size + 4 + n;
            if (ApplyAtNs == 0 && !ForceApplyAt) return len;
            BinaryPrimitives.WriteInt64LittleEndian(new Span<byte>(d, len, 8), ApplyAtNs);
            return len + 8;
        }

        public static bool TryRead(byte[] s, int len, out BeaconPacket p)
        {
            p = default;
            if (len < PacketHeader.Size + 4 || !PacketHeader.TryRead(new ReadOnlySpan<byte>(s, 0, len), out var h) || h.Type != PacketType.Beacon)
                return false;
            p.StreamId = h.StreamId;
            p.DelayMs = BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(s, PacketHeader.Size, 2));
            p.Flags = s[PacketHeader.Size + 2];
            int declared = s[PacketHeader.Size + 3];
            int n = Math.Min(declared, len - PacketHeader.Size - 4);
            p.Name = Encoding.UTF8.GetString(s, PacketHeader.Size + 4, n);
            int tail = PacketHeader.Size + 4 + declared;
            if (declared == n && len >= tail + 8)
                p.ApplyAtNs = BinaryPrimitives.ReadInt64LittleEndian(new ReadOnlySpan<byte>(s, tail, 8));
            return true;
        }
    }

    /// <summary>
    /// Keep-alive from a sink with its view of the link and its room state:
    /// header + lossPermille u16 | maxBurst u8 | pad u8 | wantDelayMs u16
    ///        [ + volumePermille u16 | roomFlags u8 | nameLen u8 | revision u32 | name UTF-8
    ///            [ + roomId u32 | trimMs i16 ] ]
    /// The source uses the first part to pick the RED depth and, in auto mode, the shared delay. The part in
    /// brackets was added later: a packet that ends after wantDelayMs (an older sink) is still valid and reads
    /// with <see cref="HasRoom"/> = false; an older source ignores the tail. The innermost part (stable room id
    /// and trim) follows the name and is written only when <see cref="RoomId"/> is not 0; a packet without it
    /// reads with RoomId = 0 and no trim. The revision covers volume, mute and trim. It also acknowledges
    /// <see cref="SinkControlPacket"/>: the source stops repeating a command once revision has reached it.
    /// </summary>
    public struct SubscribePacket
    {
        /// <summary>The short (legacy) form, and the least a packet must hold.</summary>
        public const int Size = PacketHeader.Size + 6;
        public const int RoomFixedSize = 8;
        public const int MaxNameChars = 32;
        public const int MaxNameBytes = MaxNameChars * 3;   // 32 UTF-16 units never encode to more
        public const int RoomTailSize = 6;
        public const int MaxSize = Size + RoomFixedSize + MaxNameBytes + RoomTailSize + 1;
        public const byte RoomFlagMuted = 1;
        public const int MaxTrimMs = 300;

        public ushort LossPermille { get; set; }      // primary packets lost over the last seconds
        public byte MaxBurst { get; set; }            // longest run of lost primaries
        public ushort WantDelayMs { get; set; }       // 0 = no opinion yet

        /// <summary>The room part is present. Set it to write the long form; false after reading a legacy packet.</summary>
        public bool HasRoom { get; set; }
        public ushort VolumePermille { get; set; }    // 0..1000
        public bool Muted { get; set; }
        public uint Revision { get; set; }            // of the (volume, mute, trim) state, see SinkNode
        public string Name { get; set; }
        public uint RoomId { get; set; }              // stable id of the room; 0 = a sink without one (older version)
        public int TrimMs { get; set; }               // -300..300; meaningful only when RoomId != 0
        /// <summary>A peak level byte follows the room id and trim (dB + 90, 0 = silence); an optional tail.</summary>
        public bool HasLevel { get; set; }
        public byte LevelRaw { get; set; }

        /// <param name="d">at least <see cref="MaxSize"/> bytes (or <see cref="Size"/> without the room part)</param>
        /// <returns>packet length</returns>
        public int Write(Span<byte> d)
        {
            new PacketHeader { Type = PacketType.Subscribe }.Write(d);
            BinaryPrimitives.WriteUInt16LittleEndian(d.Slice(PacketHeader.Size), LossPermille);
            d[PacketHeader.Size + 2] = MaxBurst;
            d[PacketHeader.Size + 3] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(d.Slice(PacketHeader.Size + 4), WantDelayMs);
            if (!HasRoom) return Size;

            var name = Encoding.UTF8.GetBytes(Name ?? "");
            int n = Math.Min(name.Length, MaxNameBytes);
            while (n > 0 && n < name.Length && (name[n] & 0xC0) == 0x80) n--;   // do not cut a character in half
            BinaryPrimitives.WriteUInt16LittleEndian(d.Slice(Size), Math.Min(VolumePermille, (ushort)1000));
            d[Size + 2] = Muted ? RoomFlagMuted : (byte)0;
            d[Size + 3] = (byte)n;
            BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(Size + 4), Revision);
            new ReadOnlySpan<byte>(name, 0, n).CopyTo(d.Slice(Size + RoomFixedSize));
            int len = Size + RoomFixedSize + n;
            if (RoomId == 0) return len;
            BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(len), RoomId);
            BinaryPrimitives.WriteInt16LittleEndian(d.Slice(len + 4), (short)ClampTrim(TrimMs));
            if (!HasLevel) return len + RoomTailSize;
            d[len + RoomTailSize] = LevelRaw;
            return len + RoomTailSize + 1;
        }

        public static bool TryRead(ReadOnlySpan<byte> s, out SubscribePacket p)
        {
            p = default;
            if (s.Length < Size || !PacketHeader.TryRead(s, out var h) || h.Type != PacketType.Subscribe) return false;
            p.LossPermille = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(PacketHeader.Size));
            p.MaxBurst = s[PacketHeader.Size + 2];
            p.WantDelayMs = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(PacketHeader.Size + 4));
            if (s.Length < Size + RoomFixedSize) return true;   // legacy sink: no room state

            p.HasRoom = true;
            p.VolumePermille = Math.Min(BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(Size)), (ushort)1000);
            p.Muted = (s[Size + 2] & RoomFlagMuted) != 0;
            p.Revision = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(Size + 4));
            int declared = s[Size + 3];
            int n = Math.Min(declared, s.Length - Size - RoomFixedSize);
            p.Name = n > 0 ? Encoding.UTF8.GetString(s.Slice(Size + RoomFixedSize, n).ToArray()) : "";
            int tail = Size + RoomFixedSize + declared;
            if (declared == n && s.Length >= tail + RoomTailSize)
            {
                p.RoomId = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(tail));
                p.TrimMs = ClampTrim(BinaryPrimitives.ReadInt16LittleEndian(s.Slice(tail + 4)));
                if (s.Length >= tail + RoomTailSize + 1) { p.HasLevel = true; p.LevelRaw = s[tail + RoomTailSize]; }
            }
            return true;
        }

        public static int ClampTrim(int ms) => Math.Max(-MaxTrimMs, Math.Min(MaxTrimMs, ms));
    }

    /// <summary>
    /// Room command from the source to one sink:
    /// header (type SinkControl, streamId, seq = revision) + volumePermille u16 | flags u8 | pad u8 [ + trimMs i16 ].
    /// flags: bit 0 = muted, bit 1 = the trim field is present (the packet is then 38 bytes). Without it (a command
    /// for an older sink, or a plain volume command) the trim is left as it is; an older sink reads the first 36
    /// bytes and ignores the rest. The sink applies the command only if the revision is newer than the one its
    /// state has, and answers with a Subscribe carrying its state and revision.
    /// </summary>
    public struct SinkControlPacket
    {
        public const int Size = PacketHeader.Size + 4;
        public const int MaxSize = Size + 2;
        public const byte FlagMuted = 1;
        public const byte FlagHasTrim = 2;

        public uint StreamId { get; set; }
        public uint Revision { get; set; }
        public ushort VolumePermille { get; set; }    // 0..1000
        public bool Muted { get; set; }
        public bool HasTrim { get; set; }
        public int TrimMs { get; set; }               // -300..300, when HasTrim

        /// <returns>packet length: <see cref="Size"/>, or <see cref="MaxSize"/> with the trim</returns>
        public int Write(Span<byte> d)
        {
            new PacketHeader { Type = PacketType.SinkControl, StreamId = StreamId, Seq = Revision }.Write(d);
            BinaryPrimitives.WriteUInt16LittleEndian(d.Slice(PacketHeader.Size), Math.Min(VolumePermille, (ushort)1000));
            d[PacketHeader.Size + 2] = (byte)((Muted ? FlagMuted : 0) | (HasTrim ? FlagHasTrim : 0));
            d[PacketHeader.Size + 3] = 0;
            if (!HasTrim) return Size;
            BinaryPrimitives.WriteInt16LittleEndian(d.Slice(Size), (short)SubscribePacket.ClampTrim(TrimMs));
            return MaxSize;
        }

        public static bool TryRead(ReadOnlySpan<byte> s, out SinkControlPacket p)
        {
            p = default;
            if (s.Length < Size || !PacketHeader.TryRead(s, out var h) || h.Type != PacketType.SinkControl) return false;
            p.StreamId = h.StreamId;
            p.Revision = h.Seq;
            p.VolumePermille = Math.Min(BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(PacketHeader.Size)), (ushort)1000);
            p.Muted = (s[PacketHeader.Size + 2] & FlagMuted) != 0;
            if ((s[PacketHeader.Size + 2] & FlagHasTrim) != 0 && s.Length >= MaxSize)
            {
                p.HasTrim = true;
                p.TrimMs = SubscribePacket.ClampTrim(BinaryPrimitives.ReadInt16LittleEndian(s.Slice(Size)));
            }
            return true;
        }
    }

    /// <summary>Probe stream request: header (type ProbeStart, streamId = session) + durationMs u32 | rate u16 | size u16.</summary>
    public struct ProbeStartPacket
    {
        public const int Size = PacketHeader.Size + 8;

        public uint SessionId { get; set; }
        public uint DurationMs { get; set; }
        public ushort Rate { get; set; }
        public ushort PacketSize { get; set; }

        public void Write(Span<byte> d)
        {
            new PacketHeader { Type = PacketType.ProbeStart, StreamId = SessionId }.Write(d);
            BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(32), DurationMs);
            BinaryPrimitives.WriteUInt16LittleEndian(d.Slice(36), Rate);
            BinaryPrimitives.WriteUInt16LittleEndian(d.Slice(38), PacketSize);
        }

        public static bool TryRead(ReadOnlySpan<byte> s, out ProbeStartPacket p)
        {
            p = default;
            if (s.Length < Size || !PacketHeader.TryRead(s, out var h) || h.Type != PacketType.ProbeStart) return false;
            p.SessionId = h.StreamId;
            p.DurationMs = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(32));
            p.Rate = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(36));
            p.PacketSize = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(38));
            return true;
        }
    }
}
