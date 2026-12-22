using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace WireSnd.Core.Protocol
{
    /// <summary>One room in a <see cref="RoomListPacket"/>.</summary>
    public struct RoomEntry
    {
        public const byte FlagMuted = 1;
        public const byte FlagLocal = 2;        // the sink on the source PC
        public const byte FlagControllable = 4; // accepts volume and mute (false: a sink of a version without room control)
        public const byte FlagCanTrim = 8;      // accepts the room trim (false: an older sink; the trim is then 0)

        public uint RoomId { get; set; }
        public ushort VolumePermille { get; set; }   // 0..1000
        public int TrimMs { get; set; }              // -300..300
        public ushort LossPermille { get; set; }
        public byte Flags { get; set; }
        public string Name { get; set; }             // up to 32 characters
        /// <summary>Peak output level, dB + 90 (0 = silence or unknown); sent as a tail after the entries.</summary>
        public byte LevelRaw { get; set; }

        public bool Muted => (Flags & FlagMuted) != 0;
        public bool IsLocal => (Flags & FlagLocal) != 0;
        public bool CanControl => (Flags & FlagControllable) != 0;
        public bool CanTrim => (Flags & FlagCanTrim) != 0;
    }

    /// <summary>
    /// The rooms of the group, source → every subscriber. One list may need several packets (up to 32 rooms):
    /// header (type RoomList, streamId, seq = list version) + part u8 | parts u8 | count u8 | flags u8 (bit 0: a level byte per room follows the entries), then count entries
    /// roomId u32 | volumePermille u16 | trimMs i16 | lossPermille u16 | flags u8 | nameLen u8 | name UTF-8.
    /// The version grows with every change of the list; a receiver has the list once it holds all parts of one version.
    /// </summary>
    public struct RoomListPacket
    {
        public const int MaxRooms = 32;
        public const int MaxPacket = 1200;
        public const int BodyHeader = 4;
        public const int EntryFixed = 12;

        public uint StreamId { get; set; }
        public uint Version { get; set; }
        public int Part { get; set; }
        public int Parts { get; set; }
        public RoomEntry[] Entries { get; set; }

        static byte[] NameBytes(string name)
        {
            var b = Encoding.UTF8.GetBytes(name ?? "");
            int n = Math.Min(b.Length, SubscribePacket.MaxNameBytes);
            while (n > 0 && n < b.Length && (b[n] & 0xC0) == 0x80) n--;
            if (n == b.Length) return b;
            var cut = new byte[n];
            Array.Copy(b, cut, n);
            return cut;
        }

        /// <summary>The packets of one list: as many as the rooms need to stay under <see cref="MaxPacket"/> bytes each.</summary>
        public static List<byte[]> Build(uint streamId, uint version, IReadOnlyList<RoomEntry> rooms)
        {
            int total = Math.Min(rooms.Count, MaxRooms);
            var names = new byte[total][];
            var groups = new List<int>();   // first room of each packet
            int size = 0;
            for (int i = 0; i < total; i++)
            {
                names[i] = NameBytes(rooms[i].Name);
                int e = EntryFixed + names[i].Length + 1;   // +1: the room's byte in the level tail
                if (i == 0 || PacketHeader.Size + BodyHeader + size + e > MaxPacket)
                {
                    groups.Add(i);
                    size = 0;
                }
                size += e;
            }
            if (groups.Count == 0) groups.Add(0);   // an empty list is still worth saying

            var result = new List<byte[]>();
            for (int g = 0; g < groups.Count; g++)
            {
                int from = groups[g], to = g + 1 < groups.Count ? groups[g + 1] : total;
                int len = PacketHeader.Size + BodyHeader;
                for (int i = from; i < to; i++) len += EntryFixed + names[i].Length;
                len += to - from;   // the level bytes
                var d = new byte[len];
                new PacketHeader { Type = PacketType.RoomList, StreamId = streamId, Seq = version }.Write(d);
                d[PacketHeader.Size] = (byte)g;
                d[PacketHeader.Size + 1] = (byte)groups.Count;
                d[PacketHeader.Size + 2] = (byte)(to - from);
                d[PacketHeader.Size + 3] = 1;   // the pad byte: bit 0 = a level byte per room follows the entries
                int pos = PacketHeader.Size + BodyHeader;
                for (int i = from; i < to; i++)
                {
                    var r = rooms[i];
                    BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(d, pos, 4), r.RoomId);
                    BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(d, pos + 4, 2), Math.Min(r.VolumePermille, (ushort)1000));
                    BinaryPrimitives.WriteInt16LittleEndian(new Span<byte>(d, pos + 6, 2), (short)SubscribePacket.ClampTrim(r.TrimMs));
                    BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(d, pos + 8, 2), r.LossPermille);
                    d[pos + 10] = r.Flags;
                    d[pos + 11] = (byte)names[i].Length;
                    Array.Copy(names[i], 0, d, pos + EntryFixed, names[i].Length);
                    pos += EntryFixed + names[i].Length;
                }
                for (int i = from; i < to; i++) d[pos++] = rooms[i].LevelRaw;
                result.Add(d);
            }
            return result;
        }

        public static bool TryRead(ReadOnlySpan<byte> s, out RoomListPacket p)
        {
            p = default;
            if (s.Length < PacketHeader.Size + BodyHeader || !PacketHeader.TryRead(s, out var h) || h.Type != PacketType.RoomList) return false;
            p.StreamId = h.StreamId;
            p.Version = h.Seq;
            p.Part = s[PacketHeader.Size];
            p.Parts = s[PacketHeader.Size + 1];
            int count = s[PacketHeader.Size + 2];
            if (p.Parts < 1 || p.Part >= p.Parts || count > MaxRooms) return false;

            var list = new RoomEntry[count];
            int pos = PacketHeader.Size + BodyHeader;
            for (int i = 0; i < count; i++)
            {
                if (s.Length < pos + EntryFixed) return false;
                int n = s[pos + 11];
                if (s.Length < pos + EntryFixed + n) return false;
                list[i] = new RoomEntry
                {
                    RoomId = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(pos)),
                    VolumePermille = Math.Min(BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(pos + 4)), (ushort)1000),
                    TrimMs = SubscribePacket.ClampTrim(BinaryPrimitives.ReadInt16LittleEndian(s.Slice(pos + 6))),
                    LossPermille = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(pos + 8)),
                    Flags = s[pos + 10],
                    Name = n > 0 ? Encoding.UTF8.GetString(s.Slice(pos + EntryFixed, n).ToArray()) : "",
                };
                pos += EntryFixed + n;
            }
            if ((s[PacketHeader.Size + 3] & 1) != 0)
            {
                if (s.Length < pos + count) return false;   // announced and cut
                for (int i = 0; i < count; i++) list[i].LevelRaw = s[pos + i];
            }
            p.Entries = list;
            return true;
        }
    }

    /// <summary>
    /// A sink asks the source to set the room of any sink of the group (including its own):
    /// header (type RoomCommand, streamId = the source's, seq = command number of the sender) +
    /// roomId u32 | volumePermille u16 | flags u8 | pad u8 | trimMs i16 | pad u16.
    /// flags: bit 0 = muted, bit 1 = the trim field is valid. The source accepts it only from a subscribed sink and
    /// ignores a number that is not newer than the last one it took from that sender for that room.
    /// </summary>
    public struct RoomCommandPacket
    {
        public const int Size = PacketHeader.Size + 12;
        public const byte FlagMuted = 1;
        public const byte FlagHasTrim = 2;

        public uint StreamId { get; set; }
        public uint Number { get; set; }
        public uint RoomId { get; set; }
        public ushort VolumePermille { get; set; }
        public bool Muted { get; set; }
        public bool HasTrim { get; set; }
        public int TrimMs { get; set; }

        public int Write(Span<byte> d)
        {
            new PacketHeader { Type = PacketType.RoomCommand, StreamId = StreamId, Seq = Number }.Write(d);
            BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(PacketHeader.Size), RoomId);
            BinaryPrimitives.WriteUInt16LittleEndian(d.Slice(PacketHeader.Size + 4), Math.Min(VolumePermille, (ushort)1000));
            d[PacketHeader.Size + 6] = (byte)((Muted ? FlagMuted : 0) | (HasTrim ? FlagHasTrim : 0));
            d[PacketHeader.Size + 7] = 0;
            BinaryPrimitives.WriteInt16LittleEndian(d.Slice(PacketHeader.Size + 8), (short)SubscribePacket.ClampTrim(TrimMs));
            BinaryPrimitives.WriteUInt16LittleEndian(d.Slice(PacketHeader.Size + 10), 0);
            return Size;
        }

        public static bool TryRead(ReadOnlySpan<byte> s, out RoomCommandPacket p)
        {
            p = default;
            if (s.Length < Size || !PacketHeader.TryRead(s, out var h) || h.Type != PacketType.RoomCommand) return false;
            p.StreamId = h.StreamId;
            p.Number = h.Seq;
            p.RoomId = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(PacketHeader.Size));
            p.VolumePermille = Math.Min(BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(PacketHeader.Size + 4)), (ushort)1000);
            byte f = s[PacketHeader.Size + 6];
            p.Muted = (f & FlagMuted) != 0;
            p.HasTrim = (f & FlagHasTrim) != 0;
            p.TrimMs = p.HasTrim ? SubscribePacket.ClampTrim(BinaryPrimitives.ReadInt16LittleEndian(s.Slice(PacketHeader.Size + 8))) : 0;
            return p.RoomId != 0;
        }
    }
}
