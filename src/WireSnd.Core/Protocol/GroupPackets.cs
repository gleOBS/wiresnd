using System;
using System.Buffers.Binary;

namespace WireSnd.Core.Protocol
{
    /// <summary>
    /// "Who is the source?": a bare header (type FindSource, streamId = random id of the asking sink, seq = counter),
    /// sent by a sink to addresses where a broadcast beacon may not reach. The source answers with an addressed
    /// beacon (<see cref="BeaconPacket.FlagReply"/>). With a group key the packet carries the control trailer.
    /// </summary>
    public static class FindSourcePacket
    {
        public const int Size = PacketHeader.Size;

        public static int Write(Span<byte> d, uint askerId, uint seq)
        {
            new PacketHeader { Type = PacketType.FindSource, StreamId = askerId, Seq = seq }.Write(d);
            return Size;
        }

        public static bool TryRead(ReadOnlySpan<byte> s) => s.Length >= Size && PacketHeader.TryRead(s, out var h) && h.Type == PacketType.FindSource;
    }

    /// <summary>
    /// A sink asks the source to change what is shared by the whole group:
    /// header (type GroupCommand, streamId = the source's, seq = command number of the sender) + flags u8 | pad u8 | delayMs u16.
    /// flags: bit 0 = the delay part is present, bit 1 = delay auto, bit 2 = the sync-test part is present, bit 3 = sync test on.
    /// Only a subscribed sink is listened to; a number that is not newer than the last taken from that sender is ignored.
    /// </summary>
    public struct GroupCommandPacket
    {
        public const int Size = PacketHeader.Size + 4;
        public const byte FlagHasDelay = 1, FlagAuto = 2, FlagHasTest = 4, FlagTestOn = 8;

        public uint StreamId { get; set; }
        public uint Number { get; set; }
        public bool HasDelay { get; set; }
        public bool DelayAuto { get; set; }
        public bool HasTest { get; set; }
        public bool TestOn { get; set; }
        public ushort DelayMs { get; set; }

        public int Write(Span<byte> d)
        {
            new PacketHeader { Type = PacketType.GroupCommand, StreamId = StreamId, Seq = Number }.Write(d);
            d[PacketHeader.Size] = (byte)((HasDelay ? FlagHasDelay : 0) | (DelayAuto ? FlagAuto : 0) | (HasTest ? FlagHasTest : 0) | (TestOn ? FlagTestOn : 0));
            d[PacketHeader.Size + 1] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(d.Slice(PacketHeader.Size + 2), DelayMs);
            return Size;
        }

        public static bool TryRead(ReadOnlySpan<byte> s, out GroupCommandPacket p)
        {
            p = default;
            if (s.Length < Size || !PacketHeader.TryRead(s, out var h) || h.Type != PacketType.GroupCommand) return false;
            p.StreamId = h.StreamId;
            p.Number = h.Seq;
            byte f = s[PacketHeader.Size];
            p.HasDelay = (f & FlagHasDelay) != 0;
            p.DelayAuto = (f & FlagAuto) != 0;
            p.HasTest = (f & FlagHasTest) != 0;
            p.TestOn = (f & FlagTestOn) != 0;
            p.DelayMs = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(PacketHeader.Size + 2));
            return true;
        }
    }
}
