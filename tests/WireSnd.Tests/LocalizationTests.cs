using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using WireSnd.Core.Localization;
using Xunit;

namespace WireSnd.Tests
{
    /// <summary>
    /// The dictionaries of the five languages. None of these tests changes the current language (it is a process-wide
    /// setting and other tests read it): they ask a given language with <see cref="L.In"/>.
    /// </summary>
    public class LocalizationTests
    {
        static readonly string[] Others = L.Languages.Where(l => l != L.Default).ToArray();
        static readonly Regex Placeholder = new Regex(@"\{(\d+)(?::[^}]*)?\}");

        static string[] Slots(string text) =>
            Placeholder.Matches(text).Cast<Match>().Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray();

        [Fact]
        public void The_languages_are_English_first_then_the_four()
        {
            Assert.Equal<string>(["en", "ru", "uk", "es", "de"], L.Languages);
            Assert.Equal("en", L.Default);
        }

        [Fact]
        public void English_is_there_and_big_enough_to_be_the_reference()
        {
            Assert.True(L.Keys("en").Count > 300);
        }

        [Fact]
        public void Every_language_has_every_key_of_English()
        {
            var en = L.Keys("en");
            foreach (string lang in Others)
            {
                var missing = en.Where(k => !L.Has(lang, k)).OrderBy(k => k).ToList();
                Assert.True(missing.Count == 0, lang + " lacks: " + string.Join(", ", missing));
            }
        }

        [Fact]
        public void No_language_has_a_key_that_English_does_not_have()
        {
            var en = new HashSet<string>(L.Keys("en"));
            foreach (string lang in Others)
            {
                var extra = L.Keys(lang).Where(k => !en.Contains(k)).OrderBy(k => k).ToList();
                Assert.True(extra.Count == 0, lang + " has extra keys: " + string.Join(", ", extra));
            }
        }

        [Fact]
        public void The_placeholders_of_every_language_are_those_of_English()
        {
            foreach (string key in L.Keys("en"))
            {
                string[] want = Slots(L.Raw("en", key));
                foreach (string lang in Others)
                {
                    string text = L.Raw(lang, key);
                    Assert.True(text != null && Slots(text).SequenceEqual(want),
                        lang + " / " + key + ": placeholders {" + string.Join(",", Slots(text ?? "")) + "} instead of {" + string.Join(",", want) + "}");
                }
            }
        }

        [Fact]
        public void Every_text_formats_without_an_exception()
        {
            foreach (string lang in L.Languages)
                foreach (string key in L.Keys(lang))
                {
                    int n = Slots(L.Raw(lang, key)).Length;
                    var args = Enumerable.Range(0, n == 0 ? 0 : 20).Select(i => (object)(i + 1)).ToArray();
                    Assert.True(L.In(lang, key, args).Length > 0, lang + " / " + key);
                }
        }

        [Fact]
        public void No_text_is_empty()
        {
            foreach (string lang in L.Languages)
                foreach (string key in L.Keys(lang))
                    Assert.False(string.IsNullOrWhiteSpace(L.Raw(lang, key)), lang + " / " + key + " is empty");
        }

        [Fact]
        public void A_missing_key_comes_back_as_the_key()
        {
            Assert.Equal("no.such.key", L.In("en", "no.such.key"));
            Assert.Equal("no.such.key", L.In("de", "no.such.key"));
        }

        [Fact]
        public void An_unknown_language_falls_back_to_English()
        {
            Assert.Equal(L.In("en", "st.stopped"), L.In("xx", "st.stopped"));
        }

        [Theory]
        [InlineData("ru-RU", "ru")]
        [InlineData("ru", "ru")]
        [InlineData("uk-UA", "uk")]
        [InlineData("es-MX", "es")]
        [InlineData("es-ES", "es")]
        [InlineData("de-AT", "de")]
        [InlineData("de-DE", "de")]
        [InlineData("fr-FR", "en")]
        [InlineData("en-GB", "en")]
        [InlineData("pl-PL", "en")]
        [InlineData("ja-JP", "en")]
        public void The_language_follows_the_culture(string culture, string expected)
        {
            Assert.Equal(expected, L.Resolve(CultureInfo.GetCultureInfo(culture)));
        }

        [Fact]
        public void No_culture_means_English()
        {
            Assert.Equal("en", L.Resolve(null));
            Assert.Equal("en", L.Resolve(CultureInfo.InvariantCulture));
        }

        [Theory]
        [InlineData("auto", "auto")]
        [InlineData("AUTO", "auto")]
        [InlineData(" de ", "de")]
        [InlineData("RU", "ru")]
        [InlineData("", "auto")]
        [InlineData(null, "auto")]
        [InlineData("klingon", "auto")]
        public void The_setting_is_normalised(string value, string expected)
        {
            Assert.Equal(expected, L.Normalize(value));
        }

        [Fact]
        public void Each_language_names_itself()
        {
            Assert.Equal("English", L.In("en", "lang.name"));
            Assert.Equal("Русский", L.In("ru", "lang.name"));
            Assert.Equal("Українська", L.In("uk", "lang.name"));
            Assert.Equal("Español", L.In("es", "lang.name"));
            Assert.Equal("Deutsch", L.In("de", "lang.name"));
            // and every language shows all five names the same way (the choice list is the same everywhere)
            foreach (string l in L.Languages) Assert.Equal(L.In(l, "lang.name"), L.Raw(l, "lang.name"));
        }

        [Fact]
        public void The_Russian_texts_are_the_original_ones()
        {
            Assert.Equal("Остановлено.", L.In("ru", "stat.stopped"));
            Assert.Equal("работает", L.In("ru", "in.running"));
            Assert.Equal("работает · подключено 1", L.In("ru", "in.runningDetail", "подключено 1"));
            Assert.Equal("Этот ПК (Windows)", L.In("ru", "local.name"));
            Assert.Equal("Трансляция", L.In("ru", "nav.source"));
        }

        [Theory]
        [InlineData("ru", 1, "one")]
        [InlineData("ru", 2, "few")]
        [InlineData("ru", 4, "few")]
        [InlineData("ru", 5, "many")]
        [InlineData("ru", 11, "many")]
        [InlineData("ru", 12, "many")]
        [InlineData("ru", 21, "one")]
        [InlineData("ru", 22, "few")]
        [InlineData("ru", 25, "many")]
        [InlineData("uk", 1, "one")]
        [InlineData("uk", 3, "few")]
        [InlineData("uk", 14, "many")]
        [InlineData("en", 1, "one")]
        [InlineData("en", 2, "many")]
        [InlineData("es", 1, "one")]
        [InlineData("es", 21, "many")]
        [InlineData("de", 1, "one")]
        [InlineData("de", 0, "many")]
        public void The_plural_form_follows_the_language(string lang, int n, string form)
        {
            Assert.Equal(form, L.PluralForm(lang, n));
        }

        [Fact]
        public void The_number_of_rooms_reads_right_in_every_language()
        {
            Assert.Equal("1 room", L.PluralIn("en", "plural.rooms", 1));
            Assert.Equal("3 rooms", L.PluralIn("en", "plural.rooms", 3));
            Assert.Equal("1 комнату", L.PluralIn("ru", "plural.rooms", 1));
            Assert.Equal("2 комнаты", L.PluralIn("ru", "plural.rooms", 2));
            Assert.Equal("5 комнат", L.PluralIn("ru", "plural.rooms", 5));
            Assert.Equal("5 кімнат", L.PluralIn("uk", "plural.rooms", 5));
            Assert.Equal("1 sala", L.PluralIn("es", "plural.rooms", 1));
            Assert.Equal("2 Räume", L.PluralIn("de", "plural.rooms", 2));
        }

        [Fact]
        public void The_tray_tip_fits_the_63_characters_of_Windows_in_every_language_in_the_worst_case()
        {
            string[] sinkTips = { "tip.direct", "tip.synced", "tip.adjusting", "tip.bad", "tip.waitSource", "tip.noDevice", "tip.waitSound" };
            string[] sourceTips = { "tip.nosound", "tip.waitSinks" };
            foreach (string lang in L.Languages)
            {
                var source = sourceTips.Select(k => L.In(lang, k)).ToList();
                // every count of rooms the program can show (up to 99) in every form of the language
                for (int n = 0; n <= 99; n++) source.Add(L.In(lang, "tip.sendTo", L.PluralIn(lang, "plural.rooms", n)));
                var sinks = sinkTips.Select(k => L.In(lang, k)).ToList();
                source.Add("");
                sinks.Add("");
                int worst = 0;
                foreach (string a in source)
                    foreach (string b in sinks)
                    {
                        string both = a.Length == 0 ? b : b.Length == 0 ? a : a + ", " + b;
                        if (both.Length == 0) continue;
                        string tip = L.In(lang, "tip.prefix", both);
                        worst = Math.Max(worst, tip.Length);
                        Assert.True(tip.Length <= 63, lang + ": \"" + tip + "\" is " + tip.Length + " characters");
                    }
                Assert.True(L.In(lang, "tip.stopped").Length <= 63);
                Assert.True(worst > 20, lang + ": the check did not look at the tips");
            }
        }

        [Fact]
        public void The_audio_output_messages_of_the_sink_start_with_the_prefix_the_window_filters_by()
        {
            foreach (string lang in L.Languages)
            {
                string prefix = L.Raw(lang, "sink.outPrefix");
                Assert.False(string.IsNullOrEmpty(prefix));
                foreach (string key in new[] { "sink.outOff", "sink.outReplaced" })
                    Assert.StartsWith(prefix, L.In(lang, key, "x"), StringComparison.Ordinal);
            }
        }

        [Fact]
        public void The_states_of_a_bluetooth_device_differ_so_the_program_can_tell_them_apart()
        {
            string[] keys = ["bt.state.connected", "bt.state.blocked", "bt.state.waiting"];
            foreach (string lang in L.Languages)
            {
                var states = keys.Select(k => L.In(lang, k)).ToList();
                Assert.Equal(states.Count, states.Distinct().Count());
            }
        }

        [Fact]
        public void Every_key_the_code_asks_for_exists_and_every_key_is_asked_for_by_something()
        {
            string root = FindRepositoryRoot();
            if (root == null) return;   // the sources are not next to the tests (a copy of the binaries): nothing to scan
            var asked = new HashSet<string>();
            var call = new Regex("\\bL\\.(?:T|In|Plural|PluralIn)\\(\\s*(?:\"[a-z]{2}\"\\s*,\\s*)?\"([A-Za-z0-9_.]+)\"");
            var literal = new Regex("\"([a-z][A-Za-z0-9_]*(?:\\.[A-Za-z0-9_]+)+)\"");
            var allText = new System.Text.StringBuilder();
            foreach (string file in Directory.GetFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) || file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)) continue;
                if (file.Contains(Path.DirectorySeparatorChar + "Localization" + Path.DirectorySeparatorChar)) continue;   // the class itself talks about "key"
                string text = File.ReadAllText(file);
                allText.AppendLine(text);
                foreach (Match m in call.Matches(text)) asked.Add(m.Groups[1].Value);
            }
            var en = new HashSet<string>(L.Keys("en"));
            // keys made of a prefix and a value ("bitrate." + 96000) or a plural form
            Func<string, bool> dynamic = k => k.StartsWith("bitrate.", StringComparison.Ordinal) || k.StartsWith("plural.", StringComparison.Ordinal);
            var unknown = asked.Where(k => !en.Contains(k) && !dynamic(k) && !k.EndsWith('.')).OrderBy(k => k).ToList();
            Assert.True(unknown.Count == 0, "keys without an English text: " + string.Join(", ", unknown));

            string source = allText.ToString();
            var unused = en.Where(k => !dynamic(k) && !asked.Contains(k) && source.IndexOf("\"" + k + "\"", StringComparison.Ordinal) < 0).OrderBy(k => k).ToList();
            Assert.True(unused.Count == 0, "texts nobody asks for: " + string.Join(", ", unused));
        }

        static string FindRepositoryRoot()
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "WireSnd.slnx")) && Directory.Exists(Path.Combine(d.FullName, "src"))) return d.FullName;
            return null;
        }
    }
}
