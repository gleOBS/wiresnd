using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace WireSnd.Core.Protocol
{
    /// <summary>
    /// HMAC-SHA256 that allocates nothing per call (the framework's one allocates the digest). Keyed once; every call
    /// takes the instance's lock, so one instance may be shared by several threads. Checked against
    /// <see cref="HMACSHA256"/> in the tests.
    /// </summary>
    internal sealed class HmacSha256
    {
        static readonly uint[] K =
        {
            0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
            0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
            0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
            0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
            0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
            0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
            0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
            0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
        };
        static readonly uint[] Iv = { 0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19 };

        readonly uint[] inner = new uint[8], outer = new uint[8];
        readonly uint[] h = new uint[8], w = new uint[64];
        readonly byte[] blk = new byte[64], dig = new byte[32];
        int blkLen;
        long total;
        readonly object gate = new object();

        public HmacSha256(byte[] key)
        {
            lock (gate)
            {
                var k = key;
                if (k.Length > 64)
                {
                    Init(Iv, 0);
                    Update(new ReadOnlySpan<byte>(k));
                    k = new byte[32];
                    Final(k);
                }
                var pad = new byte[64];
                for (int i = 0; i < 64; i++) pad[i] = (byte)((i < k.Length ? k[i] : 0) ^ 0x36);
                Init(Iv, 0); Update(new ReadOnlySpan<byte>(pad)); Array.Copy(h, inner, 8);
                for (int i = 0; i < 64; i++) pad[i] ^= 0x36 ^ 0x5c;
                Init(Iv, 0); Update(new ReadOnlySpan<byte>(pad)); Array.Copy(h, outer, 8);
            }
        }

        /// <summary>HMAC of a followed by b (either may be empty) into out32.</summary>
        public void Compute(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, byte[] out32)
        {
            lock (gate)
            {
                Init(inner, 64);
                Update(a);
                Update(b);
                Final(dig);
                Init(outer, 64);
                Update(new ReadOnlySpan<byte>(dig));
                Final(out32);
            }
        }

        void Init(uint[] state, long already)
        {
            Array.Copy(state, h, 8);
            blkLen = 0;
            total = already;
        }

        void Update(ReadOnlySpan<byte> d)
        {
            total += d.Length;
            int i = 0;
            while (i < d.Length)
            {
                int n = Math.Min(64 - blkLen, d.Length - i);
                d.Slice(i, n).CopyTo(new Span<byte>(blk, blkLen, n));
                blkLen += n;
                i += n;
                if (blkLen == 64) { Compress(); blkLen = 0; }
            }
        }

        void Final(byte[] output)
        {
            long bits = total * 8;
            blk[blkLen++] = 0x80;
            if (blkLen > 56) { Array.Clear(blk, blkLen, 64 - blkLen); Compress(); blkLen = 0; }
            Array.Clear(blk, blkLen, 56 - blkLen);
            for (int i = 0; i < 8; i++) blk[56 + i] = (byte)(bits >> (56 - 8 * i));
            Compress();
            for (int i = 0; i < 8; i++)
            {
                output[4 * i] = (byte)(h[i] >> 24);
                output[4 * i + 1] = (byte)(h[i] >> 16);
                output[4 * i + 2] = (byte)(h[i] >> 8);
                output[4 * i + 3] = (byte)h[i];
            }
        }

        static uint Ror(uint x, int n) => (x >> n) | (x << (32 - n));

        void Compress()
        {
            for (int i = 0; i < 16; i++)
                w[i] = (uint)(blk[4 * i] << 24 | blk[4 * i + 1] << 16 | blk[4 * i + 2] << 8 | blk[4 * i + 3]);
            for (int i = 16; i < 64; i++)
            {
                uint s0 = Ror(w[i - 15], 7) ^ Ror(w[i - 15], 18) ^ (w[i - 15] >> 3);
                uint s1 = Ror(w[i - 2], 17) ^ Ror(w[i - 2], 19) ^ (w[i - 2] >> 10);
                w[i] = w[i - 16] + s0 + w[i - 7] + s1;
            }
            uint a = h[0], b = h[1], c = h[2], d = h[3], e = h[4], f = h[5], g = h[6], hh = h[7];
            for (int i = 0; i < 64; i++)
            {
                uint t1 = hh + (Ror(e, 6) ^ Ror(e, 11) ^ Ror(e, 25)) + ((e & f) ^ (~e & g)) + K[i] + w[i];
                uint t2 = (Ror(a, 2) ^ Ror(a, 13) ^ Ror(a, 22)) + ((a & b) ^ (a & c) ^ (b & c));
                hh = g; g = f; f = e; e = d + t1; d = c; c = b; b = a; a = t1 + t2;
            }
            h[0] += a; h[1] += b; h[2] += c; h[3] += d; h[4] += e; h[5] += f; h[6] += g; h[7] += hh;
        }
    }

    /// <summary>Keys derived from a pass phrase, shared by every node that has the same phrase (derived once, cached).</summary>
    internal sealed class GroupKeys
    {
        /// <summary>PBKDF2 iterations. Deriving takes ~0.5-1 s, once per phrase (cached), and never on a network or audio thread.</summary>
        public const int Iterations = 600_000;
        /// <summary>What <see cref="Derive"/> really uses; the tests lower it so that they do not spend seconds on every phrase.</summary>
        internal static int IterationsInUse = Iterations;
        /// <summary>Tests: extra time a phrase takes to derive (to observe the "key not ready" state).</summary>
        internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> TestDelayMs = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        static readonly byte[] Salt = Encoding.UTF8.GetBytes("WireSnd.GroupKey.v1");
        static readonly Dictionary<string, Lazy<GroupKeys>> Cache = new Dictionary<string, Lazy<GroupKeys>>();

        public readonly byte[] CtrlMac, MediaMac, ProbeMac, Enc;

        /// <summary>Keys nobody can know: what a node uses while the real ones are still being derived (nothing it seals verifies, nothing it receives does).</summary>
        public static GroupKeys Unusable()
        {
            var r = new byte[32];
            using (var g = RandomNumberGenerator.Create()) g.GetBytes(r);
            return new GroupKeys(r);
        }

        GroupKeys(byte[] master)
        {
            var m = new HmacSha256(master);
            var t = new byte[32];
            m.Compute(new ReadOnlySpan<byte>(Encoding.UTF8.GetBytes("control-mac")), default, t); CtrlMac = (byte[])t.Clone();
            m.Compute(new ReadOnlySpan<byte>(Encoding.UTF8.GetBytes("media-mac")), default, t); MediaMac = (byte[])t.Clone();
            m.Compute(new ReadOnlySpan<byte>(Encoding.UTF8.GetBytes("probe-mac")), default, t); ProbeMac = (byte[])t.Clone();
            m.Compute(new ReadOnlySpan<byte>(Encoding.UTF8.GetBytes("media-aes")), default, t);
            Enc = new byte[16];
            Array.Copy(t, Enc, 16);
        }

        /// <summary>The keys of this phrase are already derived (so asking for them does not wait).</summary>
        public static bool IsCached(string phrase)
        {
            lock (Cache) return Cache.TryGetValue(phrase, out var l) && l.IsValueCreated;
        }

        public static GroupKeys Derive(string phrase)
        {
            Lazy<GroupKeys> lazy;
            lock (Cache)   // only the table is locked: deriving one phrase does not hold up the users of another
            {
                if (!Cache.TryGetValue(phrase, out lazy))
                {
                    if (Cache.Count >= 16) Cache.Clear();
                    lazy = new Lazy<GroupKeys>(() =>
                    {
                        if (TestDelayMs.TryGetValue(phrase, out int d)) System.Threading.Thread.Sleep(d);
                        return new GroupKeys(Pbkdf2(Encoding.UTF8.GetBytes(phrase), Salt, IterationsInUse));
                    }, System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);
                    Cache[phrase] = lazy;
                }
            }
            return lazy.Value;
        }

        /// <summary>PBKDF2-HMAC-SHA256, 32 bytes (one block).</summary>
        internal static byte[] Pbkdf2(byte[] password, byte[] salt, int iterations)
        {
            var prf = new HmacSha256(password);
            var s = new byte[salt.Length + 4];
            Array.Copy(salt, s, salt.Length);
            s[s.Length - 1] = 1;
            var u = new byte[32];
            var t = new byte[32];
            prf.Compute(new ReadOnlySpan<byte>(s), default, u);
            Array.Copy(u, t, 32);
            for (int i = 1; i < iterations; i++)
            {
                prf.Compute(new ReadOnlySpan<byte>(u), default, u);
                for (int j = 0; j < 32; j++) t[j] ^= u[j];
            }
            return t;
        }
    }

    public enum AuthResult { Ok, NoTrailer, BadTag, Stale, Replay }

    /// <summary>
    /// Authentication of control packets. A sealed packet is the plain packet followed by a trailer:
    /// stamp i64 (sender's UTC time, ms, increasing; it follows the clock if that is set back) | tag 8 bytes | magic "WSK1".
    /// The tag is HMAC-SHA256 (truncated) over the whole packet including the stamp. A receiver accepts a packet
    /// whose stamp is within <see cref="MaxSkewMs"/> of its own UTC time and whose tag it has not seen within that
    /// time (two-generation set, so reordering is harmless and a captured packet cannot be replayed).
    /// </summary>
    internal sealed class ControlAuth
    {
        public const int TrailerSize = 20;
        public const long MaxSkewMs = 120_000;
        const long SetBackMs = 10_000;   // the last stamp this far ahead of the clock: the clock was set back
        const long PlausibleFrom = 1_577_836_800_000L, PlausibleTo = 4_102_444_800_000L;   // 2020 .. 2100, ms
        static readonly byte[] Magic = { 0x57, 0x53, 0x4B, 0x31 };

        readonly HmacSha256 mac;
        readonly byte[] tag32 = new byte[32];
        readonly object gate = new object();
        // Tags seen, in one-second buckets of their stamp. A stamp is accepted only within MaxSkewMs (120 s) of now, so every
        // second of stamps lives in the table for the whole 240 s in which it can be accepted; a bucket is reused only by a
        // second 256 s later, when nothing of the old one can be accepted any more.
        sealed class Bucket { public long Second = -1; public readonly HashSet<ulong> Set = new HashSet<ulong>(); }
        readonly Bucket[] buckets = MakeBuckets();
        long lastStamp;

        static Bucket[] MakeBuckets() { var b = new Bucket[256]; for (int i = 0; i < b.Length; i++) b[i] = new Bucket(); return b; }

        /// <summary>UTC milliseconds; tests replace it.</summary>
        public Func<long> NowMs = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        public ControlAuth(GroupKeys keys) { mac = new HmacSha256(keys.CtrlMac); }

        public static bool HasTrailer(byte[] buf, int len)
        {
            if (len < PacketHeader.Size + TrailerSize) return false;
            for (int i = 0; i < 4; i++) if (buf[len - 4 + i] != Magic[i]) return false;
            // the stamp must be a date between 2020 and 2100: a packet that merely ends in the four magic bytes is not "sealed"
            long st = 0;
            for (int i = 0; i < 8; i++) st |= (long)buf[len - TrailerSize + i] << (8 * i);
            return st >= PlausibleFrom && st <= PlausibleTo;
        }

        long NextStamp()
        {
            long now = NowMs();
            while (true)
            {
                long last = Interlocked.Read(ref lastStamp);
                // keeping the old stamps after such a correction would get every packet refused as stale
                long next = last - now > SetBackMs ? now : Math.Max(last + 1, now);
                if (Interlocked.CompareExchange(ref lastStamp, next, last) == last) return next;
            }
        }

        /// <summary>Appends the trailer; the buffer needs <see cref="TrailerSize"/> spare bytes.</summary>
        public int Seal(byte[] buf, int len)
        {
            long st = NextStamp();
            for (int i = 0; i < 8; i++) buf[len + i] = (byte)(st >> (8 * i));
            lock (gate)
            {
                mac.Compute(new ReadOnlySpan<byte>(buf, 0, len + 8), default, tag32);
                Array.Copy(tag32, 0, buf, len + 8, 8);
            }
            Array.Copy(Magic, 0, buf, len + 16, 4);
            return len + TrailerSize;
        }

        public AuthResult Open(byte[] buf, ref int len)
        {
            if (!HasTrailer(buf, len)) return AuthResult.NoTrailer;
            int body = len - TrailerSize;
            ulong tagKey = 0;
            lock (gate)
            {
                mac.Compute(new ReadOnlySpan<byte>(buf, 0, body + 8), default, tag32);
                int diff = 0;
                for (int i = 0; i < 8; i++) diff |= tag32[i] ^ buf[body + 8 + i];
                if (diff != 0) return AuthResult.BadTag;
            }
            for (int i = 0; i < 8; i++) tagKey |= (ulong)buf[body + 8 + i] << (8 * i);
            long stamp = 0;
            for (int i = 0; i < 8; i++) stamp |= (long)buf[body + i] << (8 * i);
            long now = NowMs();
            if (Math.Abs(stamp - now) > MaxSkewMs) return AuthResult.Stale;
            lock (gate)
            {
                long second = stamp / 1000;
                var b = buckets[(int)(second & 255)];
                if (b.Second != second) { b.Second = second; b.Set.Clear(); }
                if (!b.Set.Add(tagKey)) return AuthResult.Replay;
            }
            len = body;
            return AuthResult.Ok;
        }
    }

    /// <summary>
    /// Media packets of a keyed stream: the payload after the 32-byte header is encrypted with AES-128-CTR (counter
    /// block = streamId | seq | packet type | 3 zero bytes | block counter, so a keystream is never used twice within
    /// a stream: one packet per (seq, type)), then an 8-byte HMAC-SHA256 tag over the whole packet (header, in the
    /// clear, included) is appended. One instance per node. No allocation per packet once the buffers have grown.
    /// </summary>
    internal sealed class MediaCrypto
    {
        public const int TagSize = 8;
        readonly ICryptoTransform enc;
        readonly HmacSha256 mac, probeMac;
        readonly byte[] tag32 = new byte[32];
        byte[] ctr = new byte[16 * 128], ks = new byte[16 * 128];
        readonly object gate = new object();

        public MediaCrypto(GroupKeys keys)
        {
            var aes = Aes.Create();
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.None;
            aes.Key = keys.Enc;
            enc = aes.CreateEncryptor();
            mac = new HmacSha256(keys.MediaMac);
            probeMac = new HmacSha256(keys.ProbeMac);   // calibration streams have a key of their own
        }

        void Crypt(byte[] buf, int from, int to)
        {
            int n = to - from;
            if (n <= 0) return;
            int blocks = (n + 15) / 16;
            if (ctr.Length < blocks * 16) { ctr = new byte[blocks * 16]; ks = new byte[blocks * 16]; }
            // the frame number's bits above 32 (the Seq field holds only the low ones) go into the nonce too, so that it
            // does not repeat after 2^32 frames either
            ulong frame = 0;
            for (int i = 0; i < 8; i++) frame |= (ulong)buf[12 + i] << (8 * i);
            frame /= 480;
            byte h0 = (byte)(frame >> 32), h1 = (byte)(frame >> 40), h2 = (byte)(frame >> 48);
            for (int b = 0; b < blocks; b++)
            {
                int o = b * 16;
                ctr[o] = buf[4]; ctr[o + 1] = buf[5]; ctr[o + 2] = buf[6]; ctr[o + 3] = buf[7];       // streamId
                ctr[o + 4] = buf[8]; ctr[o + 5] = buf[9]; ctr[o + 6] = buf[10]; ctr[o + 7] = buf[11]; // seq
                ctr[o + 8] = buf[3]; ctr[o + 9] = h0; ctr[o + 10] = h1; ctr[o + 11] = h2;                // type, frame bits 32..55
                ctr[o + 12] = (byte)b; ctr[o + 13] = (byte)(b >> 8); ctr[o + 14] = 0; ctr[o + 15] = 0;
            }
            enc.TransformBlock(ctr, 0, blocks * 16, ks, 0);
            for (int i = 0; i < n; i++) buf[from + i] ^= ks[i];
        }

        void Tag(byte[] buf, int len, int at, HmacSha256 mac)
        {
            mac.Compute(new ReadOnlySpan<byte>(buf, 0, len), default, tag32);
            Array.Copy(tag32, 0, buf, at, TagSize);
        }

        bool Check(byte[] buf, int bodyLen, HmacSha256 mac)
        {
            mac.Compute(new ReadOnlySpan<byte>(buf, 0, bodyLen), default, tag32);
            int diff = 0;
            for (int i = 0; i < TagSize; i++) diff |= tag32[i] ^ buf[bodyLen + i];
            return diff == 0;
        }

        /// <summary>Encrypts in place and appends the tag (8 spare bytes needed). Returns the new length.</summary>
        public int Seal(byte[] buf, int len)
        {
            lock (gate)
            {
                Crypt(buf, PacketHeader.Size, len);
                Tag(buf, len, len, mac);
            }
            return len + TagSize;
        }

        /// <summary>Verifies the tag and decrypts in place; on success the length shrinks by the tag.</summary>
        public bool Open(byte[] buf, ref int len)
        {
            if (len < PacketHeader.Size + TagSize) return false;
            int body = len - TagSize;
            lock (gate)
            {
                if (!Check(buf, body, mac)) return false;
                Crypt(buf, PacketHeader.Size, body);
            }
            len = body;
            return true;
        }

        /// <summary>Tag only, no encryption (calibration streams carry nothing secret).</summary>
        public int TagOnly(byte[] buf, int len)
        {
            lock (gate) Tag(buf, len, len, probeMac);
            return len + TagSize;
        }

        public bool OpenTagOnly(byte[] buf, ref int len)
        {
            if (len < PacketHeader.Size + TagSize) return false;
            int body = len - TagSize;
            lock (gate) { if (!Check(buf, body, probeMac)) return false; }
            len = body;
            return true;
        }
    }

    /// <summary>The key material and per-node state of one pass phrase on one node.</summary>
    public sealed class GroupSecurity
    {
        /// <summary>Advice for the UI: a pass phrase shorter than this is weak against guessing from a recorded packet. Not enforced.</summary>
        public static int MinPassphraseLength => 8;

        /// <summary>true: the phrase (trimmed) is shorter than <see cref="MinPassphraseLength"/>. Only a hint; a weak phrase still works.</summary>
        public static bool IsWeak(string phrase) => (phrase ?? "").Trim().Length < MinPassphraseLength;

        public string Phrase { get; }
        /// <summary>false: the keys are still being derived; such an object seals and accepts nothing that anyone could verify.</summary>
        public bool Ready { get; }
        internal readonly ControlAuth Control;
        internal readonly MediaCrypto Media;

        GroupSecurity(string phrase, GroupKeys keys, bool ready)
        {
            Phrase = phrase;
            Ready = ready;
            Control = new ControlAuth(keys);
            Media = new MediaCrypto(keys);
        }

        /// <summary>The state of a node while the keys are derived: a key IS set (fail closed), but with random keys nobody has.</summary>
        internal static GroupSecurity CreatePending(string phrase) => new GroupSecurity(phrase.Trim(), GroupKeys.Unusable(), false);

        /// <summary>null or blank phrase = no protection (null result).</summary>
        internal static GroupSecurity Create(string phrase)
        {
            phrase = (phrase ?? "").Trim();
            return phrase.Length == 0 ? null : new GroupSecurity(phrase, GroupKeys.Derive(phrase), true);
        }
    }

    /// <summary>What the sockets of the clock and calibration code call to seal and check packets.</summary>
    internal interface IPacketAuth
    {
        /// <summary>Appends the control trailer if a key is set; returns the new length. Spare bytes needed: <see cref="ControlAuth.TrailerSize"/>.</summary>
        int SealControl(byte[] buf, int len);
        /// <summary>true = accepted (trailer stripped); false = reject. Without a key: true unless the packet is sealed.</summary>
        bool OpenControl(byte[] buf, ref int len, System.Net.EndPoint from);
        /// <summary>Tag-only seal of a calibration stream packet (8 spare bytes).</summary>
        int SealProbe(byte[] buf, int len);
        bool OpenProbe(byte[] buf, ref int len, System.Net.EndPoint from);
    }
}
