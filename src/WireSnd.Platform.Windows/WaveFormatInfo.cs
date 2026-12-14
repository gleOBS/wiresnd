using System;
using WireSnd.Core.Localization;
using System.Runtime.InteropServices;

namespace WireSnd.Platform.Windows
{
    /// <summary>The fields of WAVEFORMATEX / WAVEFORMATEXTENSIBLE we need.</summary>
    sealed class WaveFormatInfo
    {
        const ushort TagPcm = 1, TagFloat = 3, TagExtensible = 0xFFFE;
        static readonly Guid SubtypePcm = new Guid("00000001-0000-0010-8000-00aa00389b71");
        static readonly Guid SubtypeFloat = new Guid("00000003-0000-0010-8000-00aa00389b71");

        public int Channels, SampleRate, BlockAlign, Bits;
        /// <summary>dwChannelMask of WAVEFORMATEXTENSIBLE, 0 when the format is not extensible.</summary>
        public uint ChannelMask;
        public bool IsFloat, IsPcm;

        public static WaveFormatInfo Read(IntPtr p)
        {
            var f = new WaveFormatInfo
            {
                Channels = (ushort)Marshal.ReadInt16(p, 2),
                SampleRate = Marshal.ReadInt32(p, 4),
                BlockAlign = (ushort)Marshal.ReadInt16(p, 12),
                Bits = (ushort)Marshal.ReadInt16(p, 14),
            };
            ushort tag = (ushort)Marshal.ReadInt16(p, 0);
            if (tag == TagExtensible && (ushort)Marshal.ReadInt16(p, 16) >= 22)
            {
                var g = new byte[16];
                Marshal.Copy(p + 24, g, 0, 16);
                var sub = new Guid(g);
                f.ChannelMask = unchecked((uint)Marshal.ReadInt32(p, 20));
                f.IsFloat = sub == SubtypeFloat;
                f.IsPcm = sub == SubtypePcm;
            }
            else
            {
                f.IsFloat = tag == TagFloat;
                f.IsPcm = tag == TagPcm;
            }
            return f;
        }

        /// <summary>WAVEFORMATEXTENSIBLE, 32-bit float; free with Marshal.FreeHGlobal.</summary>
        public static IntPtr AllocFloat(int sampleRate, int channels)
        {
            IntPtr p = Marshal.AllocHGlobal(40);
            int block = channels * 4;
            Marshal.WriteInt16(p, 0, unchecked((short)TagExtensible));
            Marshal.WriteInt16(p, 2, (short)channels);
            Marshal.WriteInt32(p, 4, sampleRate);
            Marshal.WriteInt32(p, 8, sampleRate * block);
            Marshal.WriteInt16(p, 12, (short)block);
            Marshal.WriteInt16(p, 14, 32);
            Marshal.WriteInt16(p, 16, 22);
            Marshal.WriteInt16(p, 18, 32);
            Marshal.WriteInt32(p, 20, channels == 2 ? 3 : 0);   // SPEAKER_FRONT_LEFT | SPEAKER_FRONT_RIGHT
            Marshal.Copy(SubtypeFloat.ToByteArray(), 0, p + 24, 16);
            return p;
        }

        public override string ToString() => L.T("wave.fmt", SampleRate, Channels, Bits, IsFloat ? " float" : "");
    }
}
