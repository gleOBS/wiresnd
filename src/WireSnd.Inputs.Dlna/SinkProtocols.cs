using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace WireSnd.Inputs.Dlna
{
    /// <summary>
    /// ConnectionManager.SinkProtocolInfo. Controllers differ: Windows ("Play To") and DLNA-certified controllers look for
    /// a DLNA profile in the fourth field (Microsoft's DMR requirements: audio/mpeg = MP3, audio/x-ms-wma = WMABASE / WMAFULL,
    /// audio/mp4 = AAC_ISO*, audio/vnd.dlna.adts = AAC_ADTS*, audio/L16 = LPCM), while BubbleUPnP and most Android players
    /// match the MIME type only and want a plain "*". So every decodable format is listed in both forms. Only what the
    /// decoders really handle is listed; a profile is never listed for a MIME type that is not decodable.
    /// </summary>
    internal static class SinkProtocols
    {
        // LPCM of DLNA: 1 or 2 channels, 8 … 48 kHz
        static readonly HashSet<int> LpcmRates = new HashSet<int> { 8000, 11025, 12000, 16000, 22050, 24000, 32000, 44100, 48000 };

        static readonly Dictionary<string, string[]> Profiles = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "audio/mpeg", new[] { "MP3", "MP3X" } },
            { "audio/x-ms-wma", new[] { "WMABASE", "WMAFULL" } },
            { "audio/mp4", new[] { "AAC_ISO_320", "AAC_ISO" } },
        };

        /// <summary>Extra MIME types that stand for the same content as a decodable one.</summary>
        static IEnumerable<KeyValuePair<string, string>> Aliases(string mime)
        {
            switch (mime.ToLowerInvariant())
            {
                case "audio/aac": case "audio/aacp": case "audio/x-aac":
                    yield return new KeyValuePair<string, string>("audio/vnd.dlna.adts", "AAC_ADTS");
                    yield return new KeyValuePair<string, string>("audio/vnd.dlna.adts", "AAC_ADTS_320");
                    break;
            }
        }

        static string Entry(string mime, string fourth) => "http-get:*:" + mime + ":" + fourth;

        public static List<string> Entries(IEnumerable<string> mimes)
        {
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string e) { if (seen.Add(e)) list.Add(e); }
            foreach (var raw in mimes ?? Array.Empty<string>())
            {
                string m = (raw ?? "").Trim();
                if (m.Length == 0) continue;
                string bas = m, pars = "";
                int semi = m.IndexOf(';');
                if (semi >= 0) { bas = m.Substring(0, semi).Trim(); pars = m.Substring(semi); }
                if (string.Equals(bas, "audio/L16", StringComparison.OrdinalIgnoreCase))
                {
                    int rate = Param(pars, "rate"), ch = Param(pars, "channels");
                    if (rate > 0 && ch >= 1 && ch <= 2 && LpcmRates.Contains(rate)) Add(Entry(m, "DLNA.ORG_PN=LPCM"));
                    Add(Entry(m, "*"));
                    continue;
                }
                if (Profiles.TryGetValue(bas, out var pn))
                    foreach (var p in pn) Add(Entry(m, "DLNA.ORG_PN=" + p));
                foreach (var a in Aliases(bas)) Add(Entry(a.Key, "DLNA.ORG_PN=" + a.Value));
                Add(Entry(m, "*"));
                foreach (var a in Aliases(bas)) Add(Entry(a.Key, "*"));
            }
            return list;
        }

        public static string Build(IEnumerable<string> mimes) => string.Join(",", Entries(mimes));

        static int Param(string pars, string name)
        {
            foreach (var part in pars.Split(';'))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0 || !part.Substring(0, eq).Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                if (int.TryParse(part.Substring(eq + 1).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int v)) return v;
            }
            return 0;
        }
    }
}
