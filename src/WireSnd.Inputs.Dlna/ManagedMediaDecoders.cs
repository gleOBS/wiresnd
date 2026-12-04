using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace WireSnd.Inputs.Dlna
{
    /// <summary>
    /// Managed streaming decoders: RIFF/WAVE (PCM 8/16/24/32 bit, IEEE float 32/64) and audio/L16 (big-endian
    /// 16-bit PCM, rate and channels from the MIME parameters). Reads over HTTP, seeks with Range requests.
    /// </summary>
    public sealed class ManagedMediaDecoderFactory : IMediaDecoderFactory, IMediaFormatSupport
    {
        static readonly string[] Mimes =
        {
            "audio/L16;rate=44100;channels=2", "audio/L16;rate=48000;channels=2",
            "audio/L16;rate=44100;channels=1", "audio/L16;rate=48000;channels=1",
            "audio/L16;rate=32000;channels=2", "audio/L16;rate=22050;channels=2", "audio/L16;rate=16000;channels=2",
            "audio/L16;rate=32000;channels=1", "audio/L16;rate=22050;channels=1", "audio/L16;rate=16000;channels=1",
            "audio/wav", "audio/x-wav", "audio/wave", "audio/vnd.wave",
        };

        /// <inheritdoc/>
        public IReadOnlyList<string> MimeTypes => Mimes;

        /// <inheritdoc/>
        public IMediaDecoder Open(Uri url, string mimeHint, long startPositionMs)
        {
            if (url == null) throw new ArgumentNullException(nameof(url));
            string hint = BaseMime(mimeHint);
            // a clear statement that this is something else (mpeg, flac…): not ours, no request
            if (hint.Length > 0 && !IsWav(hint) && hint != "audio/l16" && !IsGeneric(hint)) return null;

            // explicit nonsense in the MIME of the controller is refused before any request is made
            if (hint == "audio/l16" && !string.IsNullOrEmpty(mimeHint))
                CheckL16(ParamInt(mimeHint, "rate", 44100), ParamInt(mimeHint, "channels", 1));

            var s = HttpMediaStream.Open(url, 0);
            try
            {
                string ct = BaseMime(s.ContentType);
                if (ct == "audio/l16" || (hint == "audio/l16" && !IsWav(ct)))
                {
                    string pars = ct == "audio/l16" ? s.ContentType : mimeHint;
                    int rate = ParamInt(pars, "rate", 44100), ch = ParamInt(pars, "channels", 1);
                    CheckL16(rate, ch);
                    var fmt = new PcmFormat { Kind = PcmKind.S16BE, Channels = ch, Rate = rate, BytesPerSample = 2, BlockAlign = 2 * ch };
                    return new PcmDecoder(s, fmt, 0, s.KnownLength, startPositionMs);
                }
                var wav = TryOpenWav(s, startPositionMs);
                if (wav == null) s.Dispose();
                return wav;
            }
            catch (Exception)
            {
                s.Dispose();
                throw;
            }
        }

        const int MinRate = 8000, MaxRate = 384000, MaxChannels = 8;

        static void CheckL16(int rate, int ch)
        {
            if (rate < MinRate || rate > MaxRate || ch < 1 || ch > MaxChannels)
                throw new NotSupportedException("Параметры L16 вне допустимых пределов");
        }

        static bool IsWav(string m) => m == "audio/wav" || m == "audio/x-wav" || m == "audio/wave" || m == "audio/vnd.wave";
        static bool IsGeneric(string m) => m == "application/octet-stream" || m == "binary/octet-stream" || m == "application/x-octet-stream";

        static string BaseMime(string mime)
        {
            if (string.IsNullOrEmpty(mime)) return "";
            int i = mime.IndexOf(';');
            return (i >= 0 ? mime.Substring(0, i) : mime).Trim().ToLowerInvariant();
        }

        static int ParamInt(string mime, string name, int def)
        {
            if (string.IsNullOrEmpty(mime)) return def;
            var parts = mime.Split(';');
            for (int i = 1; i < parts.Length; i++)
            {
                int eq = parts[i].IndexOf('=');
                if (eq <= 0) continue;
                if (!parts[i].Substring(0, eq).Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                if (int.TryParse(parts[i].Substring(eq + 1).Trim().Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v)) return v;
            }
            return def;
        }

        static bool ReadExact(Stream s, byte[] buf, int n)
        {
            int got = 0;
            while (got < n)
            {
                int r = s.Read(buf, got, n - got);
                if (r <= 0) return false;
                got += r;
            }
            return true;
        }

        static uint U32(byte[] b, int o) => (uint)(b[o] | b[o + 1] << 8 | b[o + 2] << 16 | b[o + 3] << 24);
        static int U16(byte[] b, int o) => b[o] | b[o + 1] << 8;

        static IMediaDecoder TryOpenWav(HttpMediaStream s, long startMs)
        {
            var head = new byte[12];
            if (!ReadExact(s, head, 12)) return null;
            if (head[0] != 'R' || head[1] != 'I' || head[2] != 'F' || head[3] != 'F' || head[8] != 'W' || head[9] != 'A' || head[10] != 'V' || head[11] != 'E')
                return null;
            long consumed = 12;
            PcmFormat fmt = null;
            var ck = new byte[8];
            for (int guard = 0; guard < 64; guard++)
            {
                if (!ReadExact(s, ck, 8)) return null;
                consumed += 8;
                uint size = U32(ck, 4);
                string id = Encoding.ASCII.GetString(ck, 0, 4);
                if (id == "data")
                {
                    if (fmt == null) return null;
                    long len = size;
                    long totalLen = s.KnownLength;
                    if (size == 0 || size == 0xFFFFFFFFu || (totalLen >= 0 && consumed + len > totalLen))
                        len = totalLen >= 0 ? Math.Max(0, totalLen - consumed) : -1;
                    return new PcmDecoder(s, fmt, consumed, len, startMs);
                }
                long pad = size & 1;
                if (id == "fmt ")
                {
                    if (size < 16 || size > 256) return null;
                    var f = new byte[size];
                    if (!ReadExact(s, f, (int)size)) return null;
                    fmt = ParseFmt(f, (int)size);
                    if (fmt == null) return null;   // ADPCM, A-law, MP3-in-WAV…: the other decoder may take it
                    consumed += size;
                }
                else
                {
                    if (size > 16 * 1024 * 1024) return null;
                    var skip = new byte[Math.Min(size, 4096u)];
                    long left = size;
                    while (left > 0)
                    {
                        int r = s.Read(skip, 0, (int)Math.Min(skip.Length, left));
                        if (r <= 0) return null;
                        left -= r;
                    }
                    consumed += size;
                }
                if (pad == 1)
                {
                    if (s.Read(ck, 0, 1) <= 0) return null;
                    consumed++;
                }
            }
            return null;
        }

        /// <summary>
        /// Null for formats this decoder does not do (ADPCM, A-law…). For PCM / float it validates everything before
        /// any buffer exists: a header that lies (BlockAlign other than channels × bytes per sample, too many
        /// channels, a silly rate) throws <see cref="NotSupportedException"/>, so the block size can never be
        /// used to ask for a huge allocation.
        /// </summary>
        static PcmFormat ParseFmt(byte[] f, int n)
        {
            int tag = U16(f, 0), ch = U16(f, 2), bits = U16(f, 14), ba = U16(f, 12);
            long rateRaw = U32(f, 4);
            if (tag == 0xFFFE && n >= 26) tag = U16(f, 24);
            PcmKind kind;
            if (tag == 1)
            {
                switch (bits)
                {
                    case 8: kind = PcmKind.U8; break;
                    case 16: kind = PcmKind.S16; break;
                    case 24: kind = PcmKind.S24; break;
                    case 32: kind = PcmKind.S32; break;
                    default: throw new NotSupportedException("WAV: разрядность " + bits + " не поддерживается");
                }
            }
            else if (tag == 3)
            {
                if (bits == 32) kind = PcmKind.F32;
                else if (bits == 64) kind = PcmKind.F64;
                else throw new NotSupportedException("WAV: разрядность float " + bits + " не поддерживается");
            }
            else return null;
            if (ch < 1 || ch > MaxChannels) throw new NotSupportedException("WAV: число каналов " + ch);
            if (rateRaw < MinRate || rateRaw > MaxRate) throw new NotSupportedException("WAV: частота " + rateRaw);
            int bps = bits / 8;
            if (ba != bps * ch) throw new NotSupportedException("WAV: BlockAlign " + ba + " не равен каналы × байты на отсчёт");
            return new PcmFormat { Kind = kind, Channels = ch, Rate = (int)rateRaw, BytesPerSample = bps, BlockAlign = ba };
        }

        enum PcmKind { U8, S16, S24, S32, F32, F64, S16BE }

        sealed class PcmFormat
        {
            public PcmKind Kind;
            public int Channels, Rate, BytesPerSample, BlockAlign;
        }

        sealed class PcmDecoder : IMediaDecoder
        {
            readonly HttpMediaStream s;
            readonly PcmFormat fmt;
            byte[] buf = new byte[4096 * 8];
            int have;
            long remaining;   // bytes of audio left, −1 unknown
            readonly long durationMs;

            public PcmDecoder(HttpMediaStream s, PcmFormat fmt, long dataStart, long dataLen, long startMs)
            {
                this.s = s;
                this.fmt = fmt;
                long len = dataLen;
                if (len >= 0) len -= len % fmt.BlockAlign;
                durationMs = len >= 0 ? len / fmt.BlockAlign * 1000L / fmt.Rate : -1;
                remaining = len;
                if (startMs > 0)
                {
                    long off = startMs * fmt.Rate / 1000 * fmt.BlockAlign;
                    if (len >= 0 && off > len) off = len;
                    s.Seek(dataStart + off, SeekOrigin.Begin);
                    if (len >= 0) remaining = len - off;
                }
            }

            public int SampleRate => fmt.Rate;
            public long DurationMs => durationMs;

            public int Read(float[] dst, int maxFrames)
            {
                int ba = fmt.BlockAlign;
                int want = Math.Min(Math.Min(maxFrames, 4096), dst.Length / 2);
                if (want <= 0) return 0;
                if (remaining >= 0) want = (int)Math.Min(want, remaining / ba);
                if (want <= 0) return 0;
                int need = want * ba;
                if (buf.Length < need) Array.Resize(ref buf, need);
                while (have < ba)
                {
                    int n = s.Read(buf, have, need - have);
                    if (n <= 0) return 0;
                    have += n;
                }
                int frames = Math.Min(have / ba, want);
                Convert(frames, dst);
                int used = frames * ba;
                have -= used;
                if (have > 0) Buffer.BlockCopy(buf, used, buf, 0, have);
                if (remaining >= 0) remaining -= used;
                return frames;
            }

            void Convert(int frames, float[] dst)
            {
                int ba = fmt.BlockAlign, bps = fmt.BytesPerSample;
                bool stereo = fmt.Channels >= 2;
                for (int i = 0; i < frames; i++)
                {
                    int o = i * ba;
                    float l = Sample(o);
                    dst[2 * i] = l;
                    dst[2 * i + 1] = stereo ? Sample(o + bps) : l;
                }
            }

            float Sample(int o)
            {
                var b = buf;
                switch (fmt.Kind)
                {
                    case PcmKind.U8: return (b[o] - 128) / 128f;
                    case PcmKind.S16: return (short)(b[o] | b[o + 1] << 8) / 32768f;
                    case PcmKind.S16BE: return (short)(b[o] << 8 | b[o + 1]) / 32768f;
                    case PcmKind.S24: return ((b[o] << 8 | b[o + 1] << 16 | b[o + 2] << 24) >> 8) / 8388608f;
                    case PcmKind.S32: return (b[o] | b[o + 1] << 8 | b[o + 2] << 16 | b[o + 3] << 24) / 2147483648f;
                    case PcmKind.F32:
                        {
                            float v = BitConverter.ToSingle(b, o);
                            return float.IsNaN(v) ? 0f : v;
                        }
                    default:
                        {
                            double v = BitConverter.ToDouble(b, o);
                            return double.IsNaN(v) ? 0f : (float)v;
                        }
                }
            }

            public void Dispose() => s.Dispose();
        }
    }
}
