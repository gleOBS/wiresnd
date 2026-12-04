using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace WireSnd.Core.Localization
{
    /// <summary>
    /// The texts of the program in five languages (English, Russian, Ukrainian, Spanish, German). The dictionaries are text
    /// files embedded in this assembly (Strings.xx.txt: one "key=value" per line, UTF-8, "\n" and "\\" escapes), so the
    /// program stays one exe. <c>L.T("key", args)</c> returns the text in the current language; a key missing there falls
    /// back to English, and a key missing in English is returned as it is.
    /// </summary>
    public static class L
    {
        public const string Default = "en";
        /// <summary>The codes of the supported languages; English is the fallback.</summary>
        public static readonly string[] Languages = { "en", "ru", "uk", "es", "de" };
        public const string Auto = "auto";

        static readonly object gate = new object();
        static readonly Dictionary<string, Dictionary<string, string>> tables = new Dictionary<string, Dictionary<string, string>>();
        static string setting = Auto;
        static volatile string current = Resolve(CultureInfo.CurrentUICulture);

        /// <summary>Raised after the language changed (from whatever thread called <see cref="Use"/>).</summary>
        public static event Action Changed;

        /// <summary>The language in use now: one of <see cref="Languages"/>.</summary>
        public static string Language => current;

        /// <summary>What was chosen: "auto" or a language code.</summary>
        public static string Setting => setting;

        /// <summary>The culture for numbers and dates in the language in use.</summary>
        public static CultureInfo Culture => CultureOf(current);

        public static CultureInfo CultureOf(string lang)
        {
            string name;
            switch (lang)
            {
                case "ru": name = "ru-RU"; break;
                case "uk": name = "uk-UA"; break;
                case "es": name = "es-ES"; break;
                case "de": name = "de-DE"; break;
                default: name = "en-US"; break;
            }
            try { return CultureInfo.GetCultureInfo(name); }
            catch (CultureNotFoundException) { return CultureInfo.InvariantCulture; }
        }

        /// <summary>The language for a culture: ru, uk, es, de by the language part, English for everything else.</summary>
        public static string Resolve(CultureInfo culture)
        {
            string two = culture == null ? "" : culture.TwoLetterISOLanguageName.ToLowerInvariant();
            foreach (string l in Languages) if (l == two) return l;
            return Default;
        }

        /// <summary>"auto" or a language code; anything else is "auto".</summary>
        public static string Normalize(string value)
        {
            string v = (value ?? "").Trim().ToLowerInvariant();
            foreach (string l in Languages) if (l == v) return l;
            return Auto;
        }

        /// <summary>Chooses the language: "auto" follows the display language of Windows.</summary>
        public static void Use(string value)
        {
            string s = Normalize(value);
            string lang = s == Auto ? Resolve(CultureInfo.CurrentUICulture) : s;
            bool changed;
            lock (gate)
            {
                changed = lang != current;
                setting = s;
                current = lang;
            }
            if (changed) Changed?.Invoke();
        }

        /// <summary>The text of <paramref name="key"/> in the current language.</summary>
        public static string T(string key) => Get(current, key);

        /// <summary>The text of <paramref name="key"/> with {0}, {1}… filled in (numbers in the culture of the language).</summary>
        public static string T(string key, params object[] args) => Format(current, Get(current, key), args);

        /// <summary>The same in a given language (tests, the language names).</summary>
        public static string In(string lang, string key, params object[] args) =>
            args == null || args.Length == 0 ? Get(lang, key) : Format(lang, Get(lang, key), args);

        /// <summary>The text for a count: key.one / key.few / key.many by the rules of the language ("{0}" is the number).</summary>
        public static string Plural(string key, int n) => PluralIn(current, key, n);

        public static string PluralIn(string lang, string key, int n)
        {
            string form = PluralForm(lang, n);
            if (form == "few" && !Has(lang, key + ".few")) form = "many";
            return In(lang, key + "." + form, n);
        }

        public static string PluralForm(string lang, int n)
        {
            if (lang == "ru" || lang == "uk")
            {
                int a = Math.Abs(n) % 100, b = a % 10;
                if (a > 10 && a < 20) return "many";
                return b == 1 ? "one" : b >= 2 && b <= 4 ? "few" : "many";
            }
            return Math.Abs(n) == 1 ? "one" : "many";
        }

        static string Format(string lang, string fmt, object[] args)
        {
            if (args == null || args.Length == 0) return fmt;
            try { return string.Format(CultureOf(lang), fmt, args); }
            catch (FormatException) { return fmt; }
        }

        static string Get(string lang, string key)
        {
            if (key == null) return "";
            string v;
            if (Table(lang).TryGetValue(key, out v)) return v;
            if (lang != Default && Table(Default).TryGetValue(key, out v)) return v;
            return key;
        }

        /// <summary>Does the language itself (not the English fallback) have the key?</summary>
        public static bool Has(string lang, string key) => Table(lang).ContainsKey(key);

        /// <summary>Every key of a language.</summary>
        public static IReadOnlyCollection<string> Keys(string lang) => Table(lang).Keys;

        /// <summary>The raw text of a language (with placeholders), or null.</summary>
        public static string Raw(string lang, string key)
        {
            string v;
            return Table(lang).TryGetValue(key, out v) ? v : null;
        }

        static Dictionary<string, string> Table(string lang)
        {
            lock (gate)
            {
                Dictionary<string, string> t;
                if (!tables.TryGetValue(lang ?? Default, out t)) tables[lang ?? Default] = t = Load(lang ?? Default);
                return t;
            }
        }

        static Dictionary<string, string> Load(string lang)
        {
            var t = new Dictionary<string, string>(StringComparer.Ordinal);
            using (Stream s = typeof(L).Assembly.GetManifestResourceStream("WireSnd.Strings." + lang + ".txt"))
            {
                if (s == null) return t;
                using (var r = new StreamReader(s, new UTF8Encoding(false)))
                {
                    string line;
                    while ((line = r.ReadLine()) != null)
                    {
                        if (line.Length == 0 || line[0] == '#') continue;
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        t[line.Substring(0, eq).Trim()] = Unescape(line.Substring(eq + 1));
                    }
                }
            }
            return t;
        }

        static string Unescape(string v)
        {
            if (v.IndexOf('\\') < 0) return v;
            var sb = new StringBuilder(v.Length);
            for (int i = 0; i < v.Length; i++)
            {
                char c = v[i];
                if (c == '\\' && i + 1 < v.Length)
                {
                    char n = v[++i];
                    sb.Append(n == 'n' ? '\n' : n == 'r' ? '\r' : n);
                }
                else sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
