using System;
using System.Buffers.Binary;

namespace WireSnd.Core.Protocol
{
    /// <summary>
    /// Builds a media packet without allocations: header, primary frame [len u16][data],
    /// then RED copies [backOffset u8][len u16][data]. In a RED copy bit 15 of len carries the frame's
    /// Restart flag and len 0 means a silent frame.
    /// </summary>
    public ref struct MediaPacketWriter
    {
        readonly Span<byte> buf;
        PacketHeader header;
        int pos;
        bool hasPrimary;

        public MediaPacketWriter(Span<byte> buffer, PacketHeader h)
        {
            buf = buffer;
            header = h;
            header.RedCount = 0;
            header.Flags &= ~MediaFlags.HasRed;
            pos = PacketHeader.Size;
            hasPrimary = false;
        }

        public void Primary(ReadOnlySpan<byte> frame)
        {
            if (hasPrimary) throw new InvalidOperationException("primary frame already written");
            Put(frame);
            hasPrimary = true;
        }

        public int Length => pos;

        public void Red(byte backOffset, ReadOnlySpan<byte> frame, bool restart = false)
        {
            if (!hasPrimary) throw new InvalidOperationException("write the primary frame first");
            if (backOffset == 0) throw new ArgumentOutOfRangeException(nameof(backOffset));
            buf[pos++] = backOffset;
            int lenAt = pos;
            Put(frame);
            if (restart) buf[lenAt + 1] |= 0x80;
            header.RedCount++;
            header.Flags |= MediaFlags.HasRed;
        }

        void Put(ReadOnlySpan<byte> frame)
        {
            if (frame.Length > MediaPacket.MaxFrameBytes) throw new ArgumentException("frame too large");
            BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(pos), (ushort)frame.Length);
            frame.CopyTo(buf.Slice(pos + 2));
            pos += 2 + frame.Length;
        }

        /// <returns>total packet length</returns>
        public int Finish()
        {
            if (!hasPrimary) throw new InvalidOperationException("no primary frame");
            header.Write(buf);
            return pos;
        }
    }

    public static class MediaPacket
    {
        public const int MaxFrameBytes = 0x7FFF;

        /// <summary>Validates the whole packet layout and returns the primary frame plus the raw RED section.</summary>
        public static bool TryParse(ReadOnlySpan<byte> pkt, out PacketHeader h, out ReadOnlySpan<byte> primary, out ReadOnlySpan<byte> red)
        {
            primary = default;
            red = default;
            if (!PacketHeader.TryRead(pkt, out h)) return false;
            if (h.Type != PacketType.Media && h.Type != PacketType.Rtx && h.Type != PacketType.Silence) return false;

            int pos = PacketHeader.Size;
            if (!TakeFrame(pkt, ref pos, out int start, out int len)) return false;
            primary = pkt.Slice(start, len);
            red = pkt.Slice(pos);

            // walk the RED copies once so later lookups cannot run off the end
            for (int i = 0; i < h.RedCount; i++)
            {
                if (pos >= pkt.Length) return false;
                pos++;
                if (!TakeFrame(pkt, ref pos, out _, out _)) return false;
            }
            return true;
        }

        /// <summary>Returns the i-th RED copy from a section already validated by <see cref="TryParse"/>.</summary>
        public static bool TryGetRed(ReadOnlySpan<byte> red, int index, out byte backOffset, out ReadOnlySpan<byte> frame)
            => TryGetRed(red, index, out backOffset, out frame, out _);

        public static bool TryGetRed(ReadOnlySpan<byte> red, int index, out byte backOffset, out ReadOnlySpan<byte> frame, out bool restart)
        {
            backOffset = 0;
            frame = default;
            restart = false;
            int pos = 0;
            for (int i = 0; ; i++)
            {
                if (pos >= red.Length) return false;
                byte back = red[pos++];
                int lenAt = pos;
                if (!TakeFrame(red, ref pos, out int start, out int len)) return false;
                if (i == index)
                {
                    backOffset = back;
                    frame = red.Slice(start, len);
                    restart = (red[lenAt + 1] & 0x80) != 0;
                    return true;
                }
            }
        }

        static bool TakeFrame(ReadOnlySpan<byte> s, ref int pos, out int start, out int len)
        {
            start = len = 0;
            if (s.Length - pos < 2) return false;
            len = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(pos)) & MaxFrameBytes;
            if (s.Length - pos - 2 < len) return false;
            start = pos + 2;
            pos = start + len;
            return true;
        }
    }
}
