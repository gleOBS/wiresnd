using System;
using System.Buffers.Binary;

namespace WireSnd.Core.Protocol
{
    public enum PacketType : byte
    {
        Media = 1,
        Parity = 2,
        Nack = 3,
        Rtx = 4,
        Silence = 5,

        ClockRequest = 16,
        ClockReply = 17,

        ProbeStart = 32,
        ProbeStop = 33,
        ProbeKeepAlive = 34,

        Beacon = 48,        // source → broadcast and every subscriber: stream info (BeaconPacket)
        Subscribe = 49,     // sink → source, repeated as keep-alive, carries the sink's link report
        Unsubscribe = 50,
        SinkControl = 51,   // source → one sink: set its volume, mute and trim (SinkControlPacket), repeated until a Subscribe confirms
        RoomList = 52,      // source → every subscriber: all rooms with their state (RoomListPacket, possibly in several parts)
        RoomCommand = 53,   // sink → source: change the room of any sink of the group (RoomCommandPacket)
        FindSource = 54,    // sink → address: "who is the source?" (FindSourcePacket); answered with an addressed Beacon
        GroupCommand = 55,  // sink → source: shared delay mode and sync-test clicks (GroupCommandPacket)
    }

    [Flags]
    public enum MediaFlags : byte
    {
        None = 0,
        CodecPcm = 1,      // clear = Opus
        Silence = 2,
        HasRed = 4,
        Restart = 8,       // the encoder state was reset before this frame; the decoder must do the same
    }

    /// <summary>
    /// 32-byte little-endian header shared by media-path packets:
    /// magic u16 | ver u8 | type u8 | streamId u32 | seq u32 | sampleIndex u64 | srcTimeNs i64 |
    /// flags u8 | frameSamples u16 | redCount u8
    /// </summary>
    public struct PacketHeader
    {
        public const int Size = 32;
        public const ushort Magic = 0x5357;   // bytes "WS"
        public const byte CurrentVersion = 2;

        public PacketType Type { get; set; }
        public uint StreamId { get; set; }
        public uint Seq { get; set; }
        public ulong SampleIndex { get; set; }
        public long SrcTimeNs { get; set; }
        public MediaFlags Flags { get; set; }
        public ushort FrameSamples { get; set; }
        public byte RedCount { get; set; }

        public void Write(Span<byte> d)
        {
            if (d.Length < Size) throw new ArgumentException("buffer too small", nameof(d));
            BinaryPrimitives.WriteUInt16LittleEndian(d, Magic);
            d[2] = CurrentVersion;
            d[3] = (byte)Type;
            BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(4), StreamId);
            BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(8), Seq);
            BinaryPrimitives.WriteUInt64LittleEndian(d.Slice(12), SampleIndex);
            BinaryPrimitives.WriteInt64LittleEndian(d.Slice(20), SrcTimeNs);
            d[28] = (byte)Flags;
            BinaryPrimitives.WriteUInt16LittleEndian(d.Slice(29), FrameSamples);
            d[31] = RedCount;
        }

        public static bool TryRead(ReadOnlySpan<byte> s, out PacketHeader h)
        {
            h = default;
            if (s.Length < Size || BinaryPrimitives.ReadUInt16LittleEndian(s) != Magic || s[2] != CurrentVersion)
                return false;
            h.Type = (PacketType)s[3];
            h.StreamId = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(4));
            h.Seq = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(8));
            h.SampleIndex = BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(12));
            h.SrcTimeNs = BinaryPrimitives.ReadInt64LittleEndian(s.Slice(20));
            h.Flags = (MediaFlags)s[28];
            h.FrameSamples = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(29));
            h.RedCount = s[31];
            return true;
        }
    }
}
