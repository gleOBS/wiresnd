using System;
using WireSnd.Core.Localization;
using System.Text;

namespace WireSnd.Core.Inputs
{
    /// <summary>Readable device names from the raw text that controllers send, and a ranking so a good name is never replaced by a worse one.</summary>
    public static class DeviceNames
    {
        static readonly char[] Spaces = { ' ' };
        const string Dot = " · ";

        /// <summary>
        /// "Android/11 UPnP/1.0 BubbleUPnP/3.8" → "Android 11 · BubbleUPnP"; "Microsoft-Windows/10.0 UPnP/1.0 Windows-Media-Player/12"
        /// → "Windows · Проигрыватель"; "FDSSDP" → "". Never returns the raw string of an unknown shape longer than 60 characters.
        /// </summary>
        public static string FromUserAgent(string ua)
        {
            if (string.IsNullOrWhiteSpace(ua)) return "";
            var sb = new StringBuilder();
            int depth = 0;
            foreach (char c in ua)
            {
                if (c == '(') { depth++; sb.Append(' '); continue; }
                if (c == ')') { if (depth > 0) depth--; sb.Append(' '); continue; }
                if (depth > 0) continue;
                sb.Append(c < ' ' || c == ';' || c == ',' ? ' ' : c);
            }
            string platform = "", app = "";
            foreach (string tok in sb.ToString().Split(Spaces, StringSplitOptions.RemoveEmptyEntries))
            {
                int slash = tok.IndexOf('/');
                string name = slash > 0 ? tok.Substring(0, slash) : tok;
                string ver = slash > 0 ? tok.Substring(slash + 1) : "";
                string low = name.ToLowerInvariant();
                switch (low)
                {
                    case "upnp": case "dlnadoc": case "dlna": case "fdssdp": case "upnp-device-host": case "microsoft-dlna": case "http": case "mozilla":
                        continue;
                    case "microsoft-windows": case "windows": case "windows_nt":
                        if (platform.Length == 0) platform = "Windows";
                        continue;
                    case "android":
                        if (platform.Length == 0) platform = "Android" + (ver.Length > 0 ? " " + Major(ver) : "");
                        continue;
                    case "linux": case "darwin": case "ios": case "iphone": case "macos":
                        if (platform.Length == 0) platform = name == "ios" ? "iOS" : name.Substring(0, 1).ToUpperInvariant() + name.Substring(1);
                        continue;
                    case "windows-media-player": case "wmplayer": case "wmpnss": case "wmpnetworksharingservice": case "microsoft-windows-media-player":
                        if (app.Length == 0) app = L.T("dev.player");
                        continue;
                }
                if (app.Length == 0 && name.Length > 1 && !char.IsDigit(name[0])) app = name;
            }
            string r = app.Length > 0 && platform.Length > 0 ? platform + Dot + app : app.Length > 0 ? app : platform;
            return Trim(r);
        }

        static string Major(string v)
        {
            int i = 0;
            while (i < v.Length && char.IsDigit(v[i])) i++;
            return i > 0 ? v.Substring(0, i) : "";
        }

        static string Trim(string s)
        {
            s = (s ?? "").Trim();
            return s.Length > 60 ? s.Substring(0, 60) : s;
        }

        /// <summary>0 empty, 1 a service signature or only a platform, 2 a real application / device name.</summary>
        public static int Rank(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return 0;
            string n = name.Trim();
            string low = n.ToLowerInvariant();
            if (low == "fdssdp" || low == "upnp/1.0" || low == "windows" || low == "linux" || low == "android" || low == "ios") return 1;
            if (low.StartsWith("microsoft-windows/", StringComparison.Ordinal) || low.StartsWith("upnp/", StringComparison.Ordinal)) return 1;
            if (low.StartsWith("android ", StringComparison.Ordinal) && n.IndexOf(Dot, StringComparison.Ordinal) < 0 && low.Length <= 12) return 1;   // "Android 11"
            // raw signatures made only of UPnP / platform tokens
            if (FromUserAgent(n).Length == 0 && n.IndexOf('/') >= 0) return 1;
            return 2;
        }

        /// <summary>True when <paramref name="candidate"/> should replace <paramref name="current"/>: the first non-empty name stays unless the new one is more meaningful.</summary>
        public static bool IsBetter(string candidate, string current) => Rank(candidate) > Rank(current);

        /// <summary>A user-given title: no separators or line breaks, at most 60 characters.</summary>
        public static string CleanAlias(string alias)
        {
            if (alias == null) return "";
            var sb = new StringBuilder();
            foreach (char c in alias)
            {
                if (c == '|' || c < ' ') sb.Append(' ');
                else sb.Append(c);
            }
            string s = string.Join(" ", sb.ToString().Split(Spaces, StringSplitOptions.RemoveEmptyEntries));
            return s.Length > 60 ? s.Substring(0, 60).Trim() : s;
        }
    }
}
