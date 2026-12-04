using System;
using System.Numerics;
using System.Security.Cryptography;

namespace WireSnd.Inputs.AirPlay
{
    /// <summary>
    /// The cryptography of classic AirPlay 1: RSA-OAEP decryption of the stream key (ANNOUNCE rsaaeskey),
    /// the Apple-Challenge signature (RSA, PKCS#1 type 1 padding over the raw data) and AES-128-CBC for the
    /// audio payload. The key is the AirPort Express key (see <see cref="RaopKeyPem"/>).
    /// </summary>
    internal static class RaopCrypto
    {
        static readonly object sync = new object();
        static RSAParameters? parsed;

        /// <summary>The key as .NET parameters (private part included).</summary>
        public static RSAParameters Key
        {
            get
            {
                lock (sync)
                {
                    if (parsed == null) parsed = ParsePkcs1(Convert.FromBase64String(RaopKeyPem.Base64));
                    return parsed.Value;
                }
            }
        }

        /// <summary>Only the public half: what a sender encrypts the stream key with.</summary>
        public static RSAParameters PublicKey
        {
            get { var k = Key; return new RSAParameters { Modulus = k.Modulus, Exponent = k.Exponent }; }
        }

        /// <summary>Decrypts the ANNOUNCE rsaaeskey (RSA-OAEP, SHA-1). Returns null when it is not valid.</summary>
        public static byte[] DecryptStreamKey(byte[] encrypted)
        {
            try
            {
                if (encrypted == null || encrypted.Length != 256) return null;
                using (var rsa = RSA.Create())
                {
                    rsa.ImportParameters(Key);
                    return rsa.Decrypt(encrypted, RSAEncryptionPadding.OaepSHA1);
                }
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// The Apple-Response: base64 (no padding) of the RSA private-key operation with PKCS#1 type 1 padding
        /// over challenge ‖ server address ‖ hardware address, zero-padded to 32 bytes (shairport-sync rtsp.c,
        /// <c>apple_challenge</c>). Returns null for a challenge that is not valid.
        /// </summary>
        public static string AppleResponse(string challengeBase64, byte[] serverAddress, byte[] mac)
        {
            try
            {
                var chall = FromBase64Lenient(challengeBase64);
                if (chall == null || chall.Length > 16 || serverAddress == null || mac == null) return null;
                int len = chall.Length + serverAddress.Length + 6;
                var buf = new byte[Math.Max(len, 32)];
                Buffer.BlockCopy(chall, 0, buf, 0, chall.Length);
                Buffer.BlockCopy(serverAddress, 0, buf, chall.Length, serverAddress.Length);
                Buffer.BlockCopy(mac, 0, buf, chall.Length + serverAddress.Length, 6);
                var sig = SignRaw(buf);
                return Convert.ToBase64String(sig).TrimEnd('=');
            }
            catch (Exception) { return null; }
        }

        /// <summary>RSA private-key operation with PKCS#1 v1.5 type 1 padding over <paramref name="data"/> (no digest prefix).</summary>
        internal static byte[] SignRaw(byte[] data)
        {
            var k = Key;
            int size = k.Modulus.Length;
            if (data.Length > size - 11) throw new ArgumentException("data too long");
            var em = new byte[size];
            em[1] = 1;
            for (int i = 2; i < size - data.Length - 1; i++) em[i] = 0xFF;
            Buffer.BlockCopy(data, 0, em, size - data.Length, data.Length);
            var m = new BigInteger(Reverse(em, true));
            var n = new BigInteger(Reverse(k.Modulus, true));
            var d = new BigInteger(Reverse(k.D, true));
            var c = BigInteger.ModPow(m, d, n);
            var raw = c.ToByteArray();                 // little endian, may carry a sign byte
            var res = new byte[size];
            for (int i = 0; i < size && i < raw.Length; i++) res[size - 1 - i] = raw[i];
            return res;
        }

        /// <summary>Decrypts the audio payload in place: whole 16-byte blocks only, the tail stays plain; IV restarts every packet.</summary>
        public static void DecryptAudio(byte[] key, byte[] iv, byte[] data, int offset, int length)
        {
            int blocks = length / 16 * 16;
            if (blocks == 0) return;
            using (var aes = Aes.Create())
            {
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.None;
                aes.KeySize = 128;
                aes.Key = key;
                aes.IV = iv;
                using (var dec = aes.CreateDecryptor())
                {
                    var tmp = dec.TransformFinalBlock(data, offset, blocks);
                    Buffer.BlockCopy(tmp, 0, data, offset, blocks);
                }
            }
        }

        /// <summary>Encrypts like a sender does (used by tests and by nothing else).</summary>
        internal static byte[] EncryptAudio(byte[] key, byte[] iv, byte[] data)
        {
            var res = (byte[])data.Clone();
            int blocks = data.Length / 16 * 16;
            if (blocks == 0) return res;
            using (var aes = Aes.Create())
            {
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.None;
                aes.Key = key;
                aes.IV = iv;
                using (var enc = aes.CreateEncryptor())
                {
                    var tmp = enc.TransformFinalBlock(data, 0, blocks);
                    Buffer.BlockCopy(tmp, 0, res, 0, blocks);
                }
            }
            return res;
        }

        /// <summary>Base64 with or without padding and with whitespace.</summary>
        internal static byte[] FromBase64Lenient(string s)
        {
            if (s == null) return null;
            s = s.Trim();
            if (s.Length == 0 || s.Length > 4096) return null;
            s = s.TrimEnd('=');
            switch (s.Length % 4)
            {
                case 1: return null;
                case 2: s += "=="; break;
                case 3: s += "="; break;
            }
            try { return Convert.FromBase64String(s); }
            catch (FormatException) { return null; }
        }

        static byte[] Reverse(byte[] be, bool addSignByte)
        {
            var r = new byte[be.Length + (addSignByte ? 1 : 0)];
            for (int i = 0; i < be.Length; i++) r[i] = be[be.Length - 1 - i];
            return r;
        }

        // PKCS#1 RSAPrivateKey ::= SEQUENCE { version, n, e, d, p, q, dp, dq, qinv }
        static RSAParameters ParsePkcs1(byte[] der)
        {
            int pos = 0;
            ExpectTag(der, ref pos, 0x30);
            ReadLen(der, ref pos);
            ReadInt(der, ref pos);                       // version
            var n = ReadInt(der, ref pos);
            var e = ReadInt(der, ref pos);
            var d = ReadInt(der, ref pos);
            var p = ReadInt(der, ref pos);
            var q = ReadInt(der, ref pos);
            var dp = ReadInt(der, ref pos);
            var dq = ReadInt(der, ref pos);
            var qi = ReadInt(der, ref pos);
            int half = n.Length / 2;
            return new RSAParameters
            {
                Modulus = n, Exponent = e, D = Pad(d, n.Length),
                P = Pad(p, half), Q = Pad(q, half), DP = Pad(dp, half), DQ = Pad(dq, half), InverseQ = Pad(qi, half),
            };
        }

        static void ExpectTag(byte[] b, ref int pos, byte tag)
        {
            if (pos >= b.Length || b[pos++] != tag) throw new FormatException("DER");
        }

        static int ReadLen(byte[] b, ref int pos)
        {
            int l = b[pos++];
            if (l < 0x80) return l;
            int n = l & 0x7F, v = 0;
            for (int i = 0; i < n; i++) v = (v << 8) | b[pos++];
            return v;
        }

        static byte[] ReadInt(byte[] b, ref int pos)
        {
            ExpectTag(b, ref pos, 0x02);
            int len = ReadLen(b, ref pos);
            int start = pos;
            pos += len;
            while (len > 1 && b[start] == 0) { start++; len--; }
            var r = new byte[len];
            Buffer.BlockCopy(b, start, r, 0, len);
            return r;
        }

        static byte[] Pad(byte[] v, int size)
        {
            if (v.Length == size) return v;
            var r = new byte[size];
            Buffer.BlockCopy(v, 0, r, size - v.Length, v.Length);
            return r;
        }
    }
}
