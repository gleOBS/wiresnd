using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Text;

namespace WireSnd.Inputs.AirPlay
{
    /// <summary>One RTSP request.</summary>
    internal sealed class RtspRequest
    {
        internal static int VersionFrom(string agent)
        {
            int marker = agent?.IndexOf("AirPlay/", StringComparison.Ordinal) ?? -1;
            if (marker < 0) return 0;
            int start = marker + 8, end = start;
            while (end < agent.Length && agent[end] >= '0' && agent[end] <= '9') end++;
            return int.TryParse(agent.Substring(start, end - start), NumberStyles.None, CultureInfo.InvariantCulture, out int version)
                ? version : 0;
        }

        public string Method = "";
        public string Uri = "";
        public readonly Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public byte[] Body = Array.Empty<byte>();

        public string Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
    }

    /// <summary>One RTSP response.</summary>
    internal sealed class RtspResponse
    {
        public int Code = 200;
        public readonly List<KeyValuePair<string, string>> Headers = new List<KeyValuePair<string, string>>();
        public byte[] Body;

        public void Add(string name, string value) => Headers.Add(new KeyValuePair<string, string>(name, value));

        static string Reason(int code)
        {
            switch (code)
            {
                case 200: return "OK";
                case 400: return "Bad Request";
                case 403: return "Forbidden";
                case 404: return "Not Found";
                case 413: return "Request Entity Too Large";
                case 415: return "Unsupported Media Type";
                case 453: return "Not Enough Bandwidth";
                case 454: return "Session Not Found";
                case 455: return "Method Not Valid In This State";
                case 456: return "Header Field Not Valid for Resource";
                case 461: return "Unsupported Transport";
                case 500: return "Internal Server Error";
                case 501: return "Not Implemented";
                default: return "Error";
            }
        }

        /// <summary>The bytes to put on the wire.</summary>
        public byte[] Serialize()
        {
            var sb = new StringBuilder();
            sb.Append("RTSP/1.0 ").Append(Code).Append(' ').Append(Reason(Code)).Append("\r\n");
            foreach (var h in Headers) sb.Append(h.Key).Append(": ").Append(h.Value).Append("\r\n");
            if (Body != null && Body.Length > 0) sb.Append("Content-Length: ").Append(Body.Length).Append("\r\n");
            sb.Append("\r\n");
            var head = Encoding.UTF8.GetBytes(sb.ToString());
            if (Body == null || Body.Length == 0) return head;
            var all = new byte[head.Length + Body.Length];
            Buffer.BlockCopy(head, 0, all, 0, head.Length);
            Buffer.BlockCopy(Body, 0, all, head.Length, Body.Length);
            return all;
        }
    }

    /// <summary>Why reading a request stopped.</summary>
    internal enum RtspReadResult { Ok, Closed, Bad, TooLarge, Timeout }

    /// <summary>Reads RTSP requests from a stream with hard limits.</summary>
    internal static class RtspReader
    {
        static readonly string[] LineBreak = { "\r\n" };
        public const int MaxHeaderBytes = 16 * 1024;
        public const int MaxBodyBytes = 2 * 1024 * 1024;
        public const int MaxHeaderLines = 64;

        /// <summary>Reads one request. Never throws; I/O errors and timeouts are reported in the result.</summary>
        public static RtspReadResult Read(Stream s, out RtspRequest req)
        {
            req = null;
            try
            {
                var head = new List<byte>(512);
                var one = new byte[1];
                int state = 0;   // matching \r\n\r\n
                var chunk = new byte[1024];
                // read byte-wise only until the end of the headers; the stream is buffered by the OS
                while (true)
                {
                    int n = s.Read(one, 0, 1);
                    if (n <= 0) return head.Count == 0 ? RtspReadResult.Closed : RtspReadResult.Bad;
                    byte b = one[0];
                    if (head.Count == 0 && (b == '\r' || b == '\n')) continue;   // stray line breaks between requests
                    head.Add(b);
                    if (head.Count > MaxHeaderBytes) return RtspReadResult.TooLarge;
                    if ((state == 0 || state == 2) && b == '\r') state++;
                    else if ((state == 1 || state == 3) && b == '\n') state++;
                    else state = b == '\r' ? 1 : 0;
                    if (state == 4) break;
                }
                var text = Encoding.UTF8.GetString(head.ToArray());
                var lines = text.Split(LineBreak, StringSplitOptions.None);
                if (lines.Length > MaxHeaderLines) return RtspReadResult.TooLarge;
                var rl = lines[0].Split(' ');
                if (rl.Length != 3 || !rl[2].StartsWith("RTSP/", StringComparison.Ordinal) || rl[0].Length == 0 || rl[0].Length > 32)
                    return RtspReadResult.Bad;
                foreach (char c in rl[0]) if ((c < 'A' || c > 'Z') && c != '_') return RtspReadResult.Bad;
                var r = new RtspRequest { Method = rl[0], Uri = rl[1] };
                for (int i = 1; i < lines.Length; i++)
                {
                    if (lines[i].Length == 0) continue;
                    int colon = lines[i].IndexOf(':');
                    if (colon <= 0) return RtspReadResult.Bad;
                    r.Headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
                }
                int len = 0;
                string cl = r.Header("Content-Length");
                if (cl != null && (!int.TryParse(cl, out len) || len < 0)) return RtspReadResult.Bad;
                if (len > MaxBodyBytes) return RtspReadResult.TooLarge;
                if (len > 0)
                {
                    var body = new byte[len];
                    int got = 0;
                    while (got < len)
                    {
                        int n = s.Read(body, got, Math.Min(chunk.Length * 16, len - got));
                        if (n <= 0) return RtspReadResult.Bad;
                        got += n;
                    }
                    r.Body = body;
                }
                req = r;
                return RtspReadResult.Ok;
            }
            catch (IOException) { return RtspReadResult.Timeout; }
            catch (Exception) { return RtspReadResult.Closed; }
        }
    }

    /// <summary>The parts of an ANNOUNCE SDP that a receiver needs.</summary>
    internal sealed class SdpInfo
    {
        static readonly char[] Whitespace = { ' ', '\t' };
        /// <summary>True for "AppleLossless" (a=rtpmap), false for uncompressed L16.</summary>
        public bool IsAlac;
        public bool IsL16;
        /// <summary>An L16 rtpmap that is not exactly 44100 Hz, 2 channels (or two different codecs in one SDP).</summary>
        public bool UnsupportedFormat;
        /// <summary>0 = the SDP was parsed; otherwise the RTSP status to answer with (413 too long, 400 too many lines).</summary>
        public int Rejected;
        public int[] Fmtp;
        public string RsaAesKey;
        public string AesIv;
        public int MinLatency, MaxLatency;
        public string ClientName;
        public const int MaxSdpBytes = 16 * 1024;
        public const int MaxSdpLines = 128;
        /// <summary>Frames per packet the receiver is willing to buffer (ALAC frames are at most 4096).</summary>
        public const int MaxFramesPerPacket = 4096;
        public const int SupportedRate = 44100;

        /// <summary>Every a= attribute (last wins).</summary>
        public readonly Dictionary<string, string> Attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Parses the SDP text. Never throws; unknown lines are ignored.</summary>
        public static SdpInfo Parse(string sdp)
        {
            var r = new SdpInfo();
            if (sdp == null) return r;
            // limits first, parsing second: a huge or endless SDP is not even split into lines
            if (sdp.Length > MaxSdpBytes) { r.Rejected = 413; return r; }
            int lineCount = 1;
            foreach (char ch in sdp) if (ch == '\n' && ++lineCount > MaxSdpLines) { r.Rejected = 400; return r; }
            foreach (var raw in sdp.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length < 3 || line[1] != '=') continue;
                if (line[0] == 'i') { r.ClientName = line.Substring(2); continue; }
                if (line[0] != 'a') continue;
                string a = line.Substring(2);
                int colon = a.IndexOf(':');
                string name = colon < 0 ? a : a.Substring(0, colon);
                string val = colon < 0 ? "" : a.Substring(colon + 1);
                r.Attributes[name] = val;
                switch (name.ToLowerInvariant())
                {
                    case "rtpmap":
                        ParseRtpmap(val, r);
                        break;
                    case "fmtp":
                        r.Fmtp = ParseFmtp(val);
                        break;
                    case "rsaaeskey": r.RsaAesKey = val.Trim(); break;
                    case "aesiv": r.AesIv = val.Trim(); break;
                    case "min-latency": r.MinLatency = OptionalLatency(val); break;
                    case "max-latency": r.MaxLatency = OptionalLatency(val); break;
                }
            }
            // Inconsistent optional hints cannot constrain the sync packet.
            if (r.MaxLatency > 0 && r.MinLatency > r.MaxLatency) r.MinLatency = r.MaxLatency = 0;
            return r;
        }

        static int OptionalLatency(string text) =>
            int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int frames)
            && frames > 0 && frames <= RaopStream.MaxLatencyFrames ? frames : 0;

        /// <summary>"96 AppleLossless" or "96 L16/44100/2". L16 must say 44100 Hz and 2 channels explicitly.</summary>
        static void ParseRtpmap(string val, SdpInfo r)
        {
            var parts = val.Split(Whitespace, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return;
            string enc = parts[1];
            if (enc.StartsWith("AppleLossless", StringComparison.OrdinalIgnoreCase))
            {
                if (r.IsL16) r.UnsupportedFormat = true;
                r.IsAlac = true;
            }
            else if (enc.StartsWith("L16", StringComparison.OrdinalIgnoreCase))
            {
                var f = enc.Split('/');
                bool ok = f.Length == 3 && string.Equals(f[0], "L16", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(f[1], out int rate) && rate == SupportedRate
                    && int.TryParse(f[2], out int ch) && ch == 2;
                if (!ok || r.IsAlac) r.UnsupportedFormat = true;
                else r.IsL16 = true;
            }
        }

        /// <summary>
        /// Checks the numbers of a=fmtp for ALL formats before anything is allocated or opened: frames per packet
        /// 1..4096, 16 bit, 2 channels, 44100 Hz. Null fmtp is fine (L16 then means 352 frames).
        /// </summary>
        public bool FmtpAcceptable()
        {
            if (Fmtp == null) return true;
            return Fmtp.Length >= 12 && Fmtp[1] >= 1 && Fmtp[1] <= MaxFramesPerPacket
                && Fmtp[3] == 16 && Fmtp[7] == 2 && Fmtp[11] == SupportedRate;
        }

        /// <summary>Frames in one packet: fmtp says, otherwise the AirPlay default of 352. Valid after <see cref="FmtpAcceptable"/>.</summary>
        public int FramesPerPacket => Fmtp != null ? Fmtp[1] : 352;

        /// <summary>"96 352 0 16 40 10 14 2 255 0 0 44100" → numbers; null when not all are numbers or there are fewer than 12.</summary>
        public static int[] ParseFmtp(string v)
        {
            var parts = (v ?? "").Split(Whitespace, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 12 || parts.Length > 32) return null;
            var res = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++) if (!int.TryParse(parts[i], out res[i])) return null;
            return res;
        }
    }

    /// <summary>DMAP ("application/x-dmap-tagged") metadata, as iOS sends it in SET_PARAMETER.</summary>
    internal static class Dmap
    {
        static readonly HashSet<string> containers = new HashSet<string> { "mlit", "mcon", "mdcl" };

        /// <summary>
        /// Walks the items, descending into containers, and returns text for the tags minm (title), asar (artist),
        /// asal (album) and the other string items. Bad lengths stop the walk; never throws.
        /// </summary>
        public static Dictionary<string, string> ParseStrings(byte[] data)
        {
            var res = new Dictionary<string, string>();
            try { Walk(data, 0, data == null ? 0 : data.Length, res, 0); } catch (Exception) { }
            return res;
        }

        static void Walk(byte[] d, int start, int end, Dictionary<string, string> res, int depth)
        {
            if (d == null || depth > 4) return;
            int off = start;
            while (off + 8 <= end)
            {
                string tag = Encoding.ASCII.GetString(d, off, 4);
                long len = ((long)d[off + 4] << 24) | ((long)d[off + 5] << 16) | ((long)d[off + 6] << 8) | d[off + 7];
                off += 8;
                if (len < 0 || off + len > end) return;
                if (containers.Contains(tag)) Walk(d, off, off + (int)len, res, depth + 1);
                else if (tag == "minm" || tag == "asar" || tag == "asal" || tag == "asgn" || tag == "asaa")
                    res[tag] = Encoding.UTF8.GetString(d, off, (int)len);
                off += (int)len;
            }
        }

        /// <summary>"artist — title", or just the title or artist, or "" when neither is present.</summary>
        public static string Title(Dictionary<string, string> items)
        {
            items.TryGetValue("minm", out var title);
            items.TryGetValue("asar", out var artist);
            title = (title ?? "").Trim(); artist = (artist ?? "").Trim();
            if (title.Length > 0 && artist.Length > 0) return artist + " — " + title;
            return title.Length > 0 ? title : artist;
        }

        /// <summary>Builds a metadata item list for tests.</summary>
        internal static byte[] Build(params KeyValuePair<string, string>[] items)
        {
            var inner = new MemoryStream();
            foreach (var kv in items)
            {
                var v = Encoding.UTF8.GetBytes(kv.Value);
                inner.Write(Encoding.ASCII.GetBytes(kv.Key), 0, 4);
                inner.Write(new[] { (byte)(v.Length >> 24), (byte)(v.Length >> 16), (byte)(v.Length >> 8), (byte)v.Length }, 0, 4);
                inner.Write(v, 0, v.Length);
            }
            var all = new MemoryStream();
            int n = (int)inner.Length;
            all.Write(Encoding.ASCII.GetBytes("mlit"), 0, 4);
            all.Write(new[] { (byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n }, 0, 4);
            inner.WriteTo(all);
            return all.ToArray();
        }
    }
}
