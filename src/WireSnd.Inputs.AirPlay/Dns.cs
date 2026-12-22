using System;
using System.Collections.Generic;
using System.Net;
using System.Text;

namespace WireSnd.Inputs.AirPlay
{
    /// <summary>DNS record types used by multicast DNS service discovery.</summary>
    internal static class DnsType
    {
        public const ushort A = 1, Ptr = 12, Txt = 16, Aaaa = 28, Srv = 33, Any = 255;
    }

    /// <summary>A question of a DNS message.</summary>
    internal sealed class DnsQuestion
    {
        /// <summary>Name, labels joined by dots (a dot inside a label is written as backslash-dot).</summary>
        public string Name = "";
        public ushort Type;
        /// <summary>The mDNS "QU" bit: the asker wants a unicast reply.</summary>
        public bool UnicastResponse;
    }

    /// <summary>A resource record. Which fields apply depends on <see cref="Type"/>.</summary>
    internal sealed class DnsRecord
    {
        public string Name = "";
        public ushort Type;
        /// <summary>The mDNS cache-flush bit.</summary>
        public bool CacheFlush;
        public uint Ttl;
        /// <summary>Raw data for A, AAAA, TXT and unknown types.</summary>
        public byte[] Data = Array.Empty<byte>();
        /// <summary>PTR target or SRV target host.</summary>
        public string Target = "";
        public ushort Port, Priority, Weight;

        /// <summary>Same name, type and data (TTL and cache-flush ignored): the test for known-answer suppression.</summary>
        public bool SameData(DnsRecord o)
        {
            if (o == null || Type != o.Type || !DnsMessage.NameEquals(Name, o.Name)) return false;
            switch (Type)
            {
                case DnsType.Ptr: return DnsMessage.NameEquals(Target, o.Target);
                case DnsType.Srv: return Port == o.Port && Priority == o.Priority && Weight == o.Weight && DnsMessage.NameEquals(Target, o.Target);
                default: return DnsMessage.BytesEqual(Data, o.Data);
            }
        }

        public static DnsRecord MakeA(string name, IPAddress ip, uint ttl) =>
            new DnsRecord { Name = name, Type = DnsType.A, Ttl = ttl, CacheFlush = true, Data = ip.GetAddressBytes() };
        public static DnsRecord MakePtr(string name, string target, uint ttl) =>
            new DnsRecord { Name = name, Type = DnsType.Ptr, Ttl = ttl, Target = target };
        public static DnsRecord MakeSrv(string name, string host, ushort port, uint ttl) =>
            new DnsRecord { Name = name, Type = DnsType.Srv, Ttl = ttl, CacheFlush = true, Target = host, Port = port };
        public static DnsRecord MakeTxt(string name, IEnumerable<string> strings, uint ttl) =>
            new DnsRecord { Name = name, Type = DnsType.Txt, Ttl = ttl, CacheFlush = true, Data = DnsMessage.TxtData(strings) };
    }

    /// <summary>A DNS / multicast DNS message: parsing with name decompression and building with compression.</summary>
    internal sealed class DnsMessage
    {
        public ushort Id;
        public ushort Flags;
        public readonly List<DnsQuestion> Questions = new List<DnsQuestion>();
        public readonly List<DnsRecord> Answers = new List<DnsRecord>();
        public readonly List<DnsRecord> Authority = new List<DnsRecord>();
        public readonly List<DnsRecord> Additional = new List<DnsRecord>();

        public bool IsResponse => (Flags & 0x8000) != 0;

        const int MaxRecords = 200;

        // ---- names ----------------------------------------------------------------------------------

        /// <summary>Case-insensitive name comparison (a trailing dot is ignored).</summary>
        public static bool NameEquals(string a, string b) =>
            string.Equals((a ?? "").TrimEnd('.'), (b ?? "").TrimEnd('.'), StringComparison.OrdinalIgnoreCase);

        public static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null) return a == b;
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        static string EscapeLabel(byte[] b, int start, int len)
        {
            var s = Encoding.UTF8.GetString(b, start, len);
            return s.Replace("\\", "\\\\").Replace(".", "\\.");
        }

        static List<string> SplitLabels(string name)
        {
            var labels = new List<string>();
            var sb = new StringBuilder();
            name = name ?? "";
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (c == '\\' && i + 1 < name.Length) { sb.Append(name[++i]); }
                else if (c == '.') { labels.Add(sb.ToString()); sb.Clear(); }
                else sb.Append(c);
            }
            if (sb.Length > 0) labels.Add(sb.ToString());
            labels.RemoveAll(l => l.Length == 0);
            return labels;
        }

        /// <summary>Joins labels into the dotted form used everywhere in this project.</summary>
        public static string JoinLabels(params string[] labels)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < labels.Length; i++)
            {
                if (i > 0) sb.Append('.');
                sb.Append(labels[i].Replace("\\", "\\\\").Replace(".", "\\."));
            }
            return sb.ToString();
        }

        /// <summary>TXT rdata: length-prefixed strings; an empty list is a single zero byte.</summary>
        public static byte[] TxtData(IEnumerable<string> strings)
        {
            var ms = new System.IO.MemoryStream();
            foreach (var s in strings)
            {
                var b = Encoding.UTF8.GetBytes(s);
                int n = Math.Min(255, b.Length);
                ms.WriteByte((byte)n);
                ms.Write(b, 0, n);
            }
            if (ms.Length == 0) ms.WriteByte(0);
            return ms.ToArray();
        }

        /// <summary>Splits TXT rdata into its strings.</summary>
        public static List<string> TxtStrings(byte[] data)
        {
            var res = new List<string>();
            int i = 0;
            while (data != null && i < data.Length)
            {
                int n = data[i++];
                if (n == 0) continue;
                if (i + n > data.Length) break;
                res.Add(Encoding.UTF8.GetString(data, i, n));
                i += n;
            }
            return res;
        }

        // ---- parsing --------------------------------------------------------------------------------

        /// <summary>Parses a datagram. Returns null for anything malformed; never throws.</summary>
        public static DnsMessage Parse(byte[] buf, int length)
        {
            try
            {
                if (buf == null || length < 12 || length > buf.Length) return null;
                var m = new DnsMessage { Id = U16(buf, 0), Flags = U16(buf, 2) };
                int qd = U16(buf, 4), an = U16(buf, 6), ns = U16(buf, 8), ar = U16(buf, 10);
                if (qd + an + ns + ar > MaxRecords) return null;
                int pos = 12;
                for (int i = 0; i < qd; i++)
                {
                    string name = ReadName(buf, length, ref pos);
                    if (name == null || pos + 4 > length) return null;
                    ushort type = U16(buf, pos), cls = U16(buf, pos + 2);
                    pos += 4;
                    m.Questions.Add(new DnsQuestion { Name = name, Type = type, UnicastResponse = (cls & 0x8000) != 0 });
                }
                if (!ReadRecords(buf, length, ref pos, an, m.Answers)) return null;
                if (!ReadRecords(buf, length, ref pos, ns, m.Authority)) return null;
                if (!ReadRecords(buf, length, ref pos, ar, m.Additional)) return null;
                return m;
            }
            catch (Exception) { return null; }
        }

        static bool ReadRecords(byte[] buf, int length, ref int pos, int count, List<DnsRecord> into)
        {
            for (int i = 0; i < count; i++)
            {
                string name = ReadName(buf, length, ref pos);
                if (name == null || pos + 10 > length) return false;
                ushort type = U16(buf, pos), cls = U16(buf, pos + 2);
                uint ttl = ((uint)U16(buf, pos + 4) << 16) | U16(buf, pos + 6);
                int rdlen = U16(buf, pos + 8);
                pos += 10;
                if (pos + rdlen > length) return false;
                var r = new DnsRecord { Name = name, Type = type, Ttl = ttl, CacheFlush = (cls & 0x8000) != 0 };
                int rdStart = pos;
                switch (type)
                {
                    case DnsType.Ptr:
                    {
                        int p = pos;
                        r.Target = ReadName(buf, length, ref p);
                        if (r.Target == null) return false;
                        break;
                    }
                    case DnsType.Srv:
                    {
                        if (rdlen < 7) return false;
                        r.Priority = U16(buf, pos); r.Weight = U16(buf, pos + 2); r.Port = U16(buf, pos + 4);
                        int p = pos + 6;
                        r.Target = ReadName(buf, length, ref p);
                        if (r.Target == null) return false;
                        break;
                    }
                    default:
                        r.Data = new byte[rdlen];
                        Buffer.BlockCopy(buf, rdStart, r.Data, 0, rdlen);
                        break;
                }
                pos = rdStart + rdlen;
                into.Add(r);
            }
            return true;
        }

        static string ReadName(byte[] buf, int length, ref int pos)
        {
            var sb = new StringBuilder();
            int p = pos;
            int next = -1;
            int jumps = 0, total = 0;
            while (true)
            {
                if (p >= length) return null;
                int len = buf[p];
                if (len == 0) { p++; break; }
                if ((len & 0xC0) == 0xC0)
                {
                    if (p + 1 >= length) return null;
                    int ptr = ((len & 0x3F) << 8) | buf[p + 1];
                    if (next < 0) next = p + 2;
                    if (++jumps > 64 || ptr >= length) return null;
                    p = ptr;
                    continue;
                }
                if ((len & 0xC0) != 0) return null;
                if (p + 1 + len > length) return null;
                total += len + 1;
                if (total > 255) return null;
                if (sb.Length > 0) sb.Append('.');
                sb.Append(EscapeLabel(buf, p + 1, len));
                p += 1 + len;
            }
            pos = next >= 0 ? next : p;
            return sb.ToString();
        }

        static ushort U16(byte[] b, int i) => (ushort)((b[i] << 8) | b[i + 1]);

        // ---- building -------------------------------------------------------------------------------

        /// <summary>Serialises the message with name compression.</summary>
        public byte[] Build()
        {
            var ms = new System.IO.MemoryStream();
            var names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            W16(ms, Id); W16(ms, Flags);
            W16(ms, (ushort)Questions.Count); W16(ms, (ushort)Answers.Count);
            W16(ms, (ushort)Authority.Count); W16(ms, (ushort)Additional.Count);
            foreach (var q in Questions)
            {
                WName(ms, names, q.Name);
                W16(ms, q.Type);
                W16(ms, (ushort)(1 | (q.UnicastResponse ? 0x8000 : 0)));
            }
            foreach (var r in Answers) WRecord(ms, names, r);
            foreach (var r in Authority) WRecord(ms, names, r);
            foreach (var r in Additional) WRecord(ms, names, r);
            return ms.ToArray();
        }

        static void WRecord(System.IO.MemoryStream ms, Dictionary<string, int> names, DnsRecord r)
        {
            WName(ms, names, r.Name);
            W16(ms, r.Type);
            W16(ms, (ushort)(1 | (r.CacheFlush ? 0x8000 : 0)));
            W16(ms, (ushort)(r.Ttl >> 16)); W16(ms, (ushort)(r.Ttl & 0xFFFF));
            long lenAt = ms.Length;
            W16(ms, 0);
            long start = ms.Length;
            switch (r.Type)
            {
                case DnsType.Ptr:
                    WName(ms, names, r.Target);
                    break;
                case DnsType.Srv:
                    W16(ms, r.Priority); W16(ms, r.Weight); W16(ms, r.Port);
                    WName(ms, names, r.Target);
                    break;
                default:
                    ms.Write(r.Data, 0, r.Data.Length);
                    break;
            }
            long end = ms.Length;
            ms.Position = lenAt;
            W16(ms, (ushort)(end - start));
            ms.Position = end;
        }

        static void WName(System.IO.MemoryStream ms, Dictionary<string, int> names, string name)
        {
            var labels = SplitLabels(name);
            for (int i = 0; i < labels.Count; i++)
            {
                string suffix = string.Join(".", labels.GetRange(i, labels.Count - i).ToArray());
                if (names.TryGetValue(suffix, out int off))
                {
                    ms.WriteByte((byte)(0xC0 | (off >> 8)));
                    ms.WriteByte((byte)(off & 0xFF));
                    return;
                }
                if (ms.Length < 0x3FFF) names[suffix] = (int)ms.Length;
                var b = Encoding.UTF8.GetBytes(labels[i]);
                int n = Math.Min(63, b.Length);
                ms.WriteByte((byte)n);
                ms.Write(b, 0, n);
            }
            ms.WriteByte(0);
        }

        static void W16(System.IO.MemoryStream ms, ushort v)
        {
            ms.WriteByte((byte)(v >> 8));
            ms.WriteByte((byte)(v & 0xFF));
        }
    }
}
