using System;
using System.Linq;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    public class JsonTests
    {
        [Fact]
        public void ParsesEscapesUnicodeNestingAndNumbers()
        {
            var v = Json.Parse(" {\"a\": \"q\\\"b\\\\s\\/n\\n\\t\\u0041\\u00e9\\ud83d\\ude00\", \"n\": [1, -1.5e-3, 0, 2E+2, {\"x\": [true, false, null]}], \"ü\": {}} ");
            Assert.Equal(JsonType.Object, v.Type);
            Assert.Equal("q\"b\\s/n\n\tAé\U0001F600", v["a"].AsString);
            var n = v["n"];
            Assert.Equal(5, n.Count);
            Assert.Equal(1.0, n[0].AsNumber);
            Assert.Equal(-1.5e-3, n[1].AsNumber);
            Assert.Equal(200.0, n[3].AsNumber);
            var x = n[4]["x"];
            Assert.True(x[0].AsBool);
            Assert.False(x[1].AsBool);
            Assert.Equal(JsonType.Null, x[2].Type);
            Assert.Equal(0, v["ü"].Count);
            Assert.Null(v["missing"]);
            Assert.Equal<string>(["a", "n", "ü"], v.Properties.Select(p => p.Key));
        }

        [Fact]
        public void WriterEscapesAndRoundTrips()
        {
            var o = JsonValue.NewObject()
                .Set("s", JsonValue.From("a\"b\\c\nd\te\u0001"))
                .Set("pi", JsonValue.From(Math.PI))
                .Set("tiny", JsonValue.From(-1.5e-3))
                .Set("arr", JsonValue.NewArray().Add(JsonValue.From(1)).Add(JsonValue.Null));
            string compact = Json.Write(o, false);
            Assert.Equal("{\"s\":\"a\\\"b\\\\c\\nd\\te\\u0001\",\"pi\":3.141592653589793,\"tiny\":-0.0015,\"arr\":[1,null]}", compact);
            var back = Json.Parse(Json.Write(o));
            Assert.Equal(Math.PI, back["pi"].AsNumber);
            Assert.Equal("a\"b\\c\nd\te\u0001", back["s"].AsString);
            Assert.Equal(compact, Json.Write(back, false));
        }

        [Fact]
        public void WriterRejectsNaNAndInfinity()
        {
            Assert.Throws<ArgumentException>(() => Json.Write(JsonValue.From(double.NaN)));
            Assert.Throws<ArgumentException>(() => Json.Write(JsonValue.From(double.PositiveInfinity)));
        }

        [Theory]
        [InlineData("")]
        [InlineData("{")]
        [InlineData("{\"a\" 1}")]
        [InlineData("[1,]")]
        [InlineData("{\"a\":1,}")]
        [InlineData("01")]
        [InlineData("1.")]
        [InlineData("-")]
        [InlineData("1e")]
        [InlineData("tru")]
        [InlineData("\"abc")]
        [InlineData("\"a\\x\"")]
        [InlineData("\"\\u12\"")]
        [InlineData("\"a\nb\"")]
        [InlineData("NaN")]
        [InlineData("1e999")]
        [InlineData("[1] 2")]
        [InlineData("{'a':1}")]
        public void BadInputThrowsFormatExceptionWithPosition(string text)
        {
            var e = Assert.Throws<FormatException>(() => Json.Parse(text));
            Assert.Contains("position", e.Message);
        }
    }

    public class ProfileTests
    {
        const double Fs = 48000;

        // Independent of the writer: a round trip generated from today's types alone would
        // miss a member accidentally removed from both sides of the reflection mapping.
        [Fact]
        public void VersionOneKeepsEveryPersistedMemberAcrossTwoImports()
        {
            const string original = """
                {
                  "schema": "wiresnd.homecinema", "version": 1, "name": "Example",
                  "hardware": {
                    "name": "Pair", "surroundFill": 37, "dialogDb": -2, "bassDb": -3, "surroundDb": -4,
                    "devices": [{
                      "key": "pair", "name": "Pair", "endpointId": "synthetic-output", "channels": 2,
                      "channelNames": ["One","Two"], "assignments": ["FC","FC"],
                      "latencyMs": 12.5, "verified": true, "reportedMask": 3,
                      "trims": [{"gainDb": -2.5, "delayMs": 1.5, "muted": true}]
                    }],
                    "captureEndpointId": "synthetic-source"
                  },
                  "sound": {
                    "id": "example", "name": "Mix",
                    "upmix": {
                      "mode": "AdaptiveCinema", "intensity": 0.75, "dialogFocus": 0.25,
                      "centerGainDb": -0.5, "centerWidth": 0.5, "preserveFront": true,
                      "frontWidth": 0.875, "surroundLevelDb": -5, "frontRearBalance": 0.125,
                      "decorrelation": 0.75, "rearDelayMs": 14, "rearHighPassHz": 90, "rearLowPassHz": 8500,
                      "sensitivity": 0.25, "attackMs": 11, "releaseMs": 150, "bandLowHz": 175, "bandHighHz": 3500,
                      "lowBandIntensity": 0.25, "midBandIntensity": 0.75, "highBandIntensity": 0.5,
                      "allSpeakerFill": true, "allSpeakerFillDb": -16
                    },
                    "native": "DownmixToStereoAndUpmix", "nightMode": true, "nightThresholdDb": -22,
                    "nightRatio": 2, "factory": true
                  },
                  "routing": {
                    "nodes": [{
                      "id": "FC", "kind": "Input", "name": "Center", "group": "Front",
                      "filters": [{"type": "Peak", "family": "Biquad", "frequency": 900, "frequency2": 1400,
                                   "q": 1.25, "gainDb": -1, "order": 2, "bypass": true}],
                      "gainDb": -2, "invert": true, "delayMs": 3, "mute": true
                    }, {
                      "id": "pair:0", "kind": "Output", "name": "First", "group": "Front",
                      "filters": [], "gainDb": -1, "invert": false, "delayMs": 2, "mute": false
                    }],
                    "links": [{
                      "id": "route", "from": "FC", "to": "pair:0", "action": "Redirect", "filters": [],
                      "bandLowHz": 50, "bandHighHz": 150, "bandFamily": "Butterworth", "bandOrder": 2,
                      "gainDb": -3, "invert": true, "delayMs": 4, "mute": true, "solo": true, "bypass": true
                    }]
                  },
                  "bass": {
                    "enabled": false, "bassBusId": "Low", "crossoverHz": 95, "family": "Butterworth", "order": 2,
                    "smallChannels": ["FC"], "channelCrossoverHz": {"FC": 87.5}, "lfeInputId": "Sub",
                    "lfe": "RedirectedOnly", "lfeGainDb": -5, "lfeLowPassHz": 110,
                    "destinations": [{"outputId": "pair:0", "gainDb": -4, "invert": true, "delayMs": 8}],
                    "sharedHardwareSubwoofer": false
                  },
                  "limiterThresholdDbfs": -2.5
                }
                """;

            string expected = Json.Write(Json.Parse(original));
            string json = original;
            for (int pass = 0; pass < 2; pass++)
            {
                var imported = ProfileJson.Read(json);
                Assert.Empty(imported.Errors);
                Assert.Empty(imported.Warnings);
                json = ProfileJson.Write(imported.Profile);
                Assert.Equal(expected, json);
            }
        }

        [Fact]
        public void OwnerSetupRoundTripsExactly()
        {
            var p = DefaultProfiles.OwnerSetup();
            p.Routing.Node("tv:0").Filters.Add(FilterSpec.Peak(2500, -3.5, 1.4));
            var red = p.Routing.Redirect("FC", "rl:0", 0, 150);
            red.BandFamily = FilterFamily.Butterworth;
            red.BandOrder = 2;
            p.Bass.ChannelCrossoverHz["SL"] = 100;
            p.Bass.ChannelCrossoverHz["FL"] = 60.5;

            string a = ProfileJson.Write(p);
            var imp = ProfileJson.Read(a);
            Assert.Empty(imp.Errors);
            Assert.Empty(imp.Warnings);
            var q = imp.Profile;
            Assert.Equal(a, ProfileJson.Write(q));

            Assert.Contains("\"schema\": \"wiresnd.homecinema\"", a);
            Assert.Contains("\"version\": 1", a);
            Assert.Equal(p.Routing.Nodes.Count, q.Routing.Nodes.Count);
            Assert.Equal(p.Routing.Links.Count, q.Routing.Links.Count);
            var f = q.Routing.Node("tv:0").Filters.Single();
            Assert.Equal(FilterType.Peak, f.Type);
            Assert.Equal(FilterFamily.Biquad, f.Family);
            Assert.Equal(2500, f.Frequency);
            Assert.Equal(-3.5, f.GainDb);
            Assert.Equal(1.4, f.Q);
            var r = q.Routing.Links.Single(l => l.Id == red.Id);
            Assert.Equal(LinkAction.Redirect, r.Action);
            Assert.Equal(150, r.BandHighHz);
            Assert.Equal(FilterFamily.Butterworth, r.BandFamily);
            Assert.Equal(2, r.BandOrder);
            var lfe = q.Routing.Links.Single(l => l.Id == "BM.LFE");
            Assert.Equal(120, lfe.Filters.Single().Frequency);
            Assert.Equal(-3.0103, q.Routing.Links.First(l => l.From == "FC" && l.To == "tv:0").GainDb);
            Assert.Equal<string>(["FL", "FR", "RL", "RR"], q.Hardware.Devices[0].ChannelNames);
            Assert.False(q.Hardware.Devices[0].Verified);
            Assert.Equal(100, q.Bass.ChannelCrossoverHz["SL"]);
            Assert.Equal(60.5, q.Bass.ChannelCrossoverHz["FL"]);
            Assert.Equal(2, q.Bass.Destinations.Count);
            Assert.Equal(UpmixMode.AdaptiveCinema, q.Sound.Upmix.Mode);
            Assert.Equal(p.Sound.Upmix.DialogFocus, q.Sound.Upmix.DialogFocus);
            Assert.Equal(p.Sound.Upmix.AllSpeakerFillDb, q.Sound.Upmix.AllSpeakerFillDb);
            Assert.Equal(p.Sound.Id, q.Sound.Id);
            Assert.True(q.Sound.Factory);
            Assert.Equal(-1, q.LimiterThresholdDbfs);
        }

        [Fact]
        public void EnumsAreWrittenAsNames()
        {
            string a = ProfileJson.Write(DefaultProfiles.OwnerSetup());
            Assert.Contains("\"mode\": \"AdaptiveCinema\"", a);
            Assert.Contains("\"kind\": \"Output\"", a);
            Assert.Contains("\"native\": \"Original\"", a);
        }

        [Theory]
        [InlineData("garbage")]
        [InlineData("")]
        [InlineData(null)]
        [InlineData("[1,2]")]
        [InlineData("{\"schema\":\"other\",\"version\":1}")]
        [InlineData("{\"version\":1}")]
        [InlineData("{\"schema\":\"wiresnd.homecinema\",\"version\":99}")]
        [InlineData("{\"schema\":\"wiresnd.homecinema\"}")]
        [InlineData("{\"schema\":\"wiresnd.homecinema\",\"version\":1.5}")]
        public void BadFilesGiveErrorsNotExceptions(string json)
        {
            var r = ProfileJson.Read(json);
            Assert.NotEmpty(r.Errors);
            Assert.Null(r.Profile);
        }

        [Fact]
        public void MissingAndUnknownFieldsUseDefaults()
        {
            var r = ProfileJson.Read("{\"schema\":\"wiresnd.homecinema\",\"version\":1,\"name\":\"x\",\"futureThing\":{\"a\":1},\"sound\":{\"nightRatio\":4}}");
            Assert.Empty(r.Errors);
            Assert.Equal("x", r.Profile.Name);
            Assert.Equal(4, r.Profile.Sound.NightRatio);
            Assert.Equal(-30, r.Profile.Sound.NightThresholdDb);
            Assert.Equal(-1, r.Profile.LimiterThresholdDbfs);
            Assert.NotNull(r.Profile.Routing);
            Assert.Empty(r.Profile.Routing.Nodes);
        }

        [Fact]
        public void DangerousGainIsResetOnImport()
        {
            var p = DefaultProfiles.OwnerSetup();
            var link = p.Routing.Links.First(l => l.From == "FL");
            link.GainDb = 20;
            p.Routing.Node("rl:1").GainDb = 9;
            p.Bass.LfeGainDb = 10;
            p.Bass.Destinations[0].GainDb = 7;
            p.Routing.Node("rl:2").GainDb = 6;   // exactly +6 is allowed

            var r = ProfileJson.Read(ProfileJson.Write(p));
            Assert.Empty(r.Errors);
            Assert.Equal(0, r.Profile.Routing.Links.Single(l => l.Id == link.Id).GainDb);
            Assert.Equal(0, r.Profile.Routing.Node("rl:1").GainDb);
            Assert.Equal(6, r.Profile.Routing.Node("rl:2").GainDb);
            Assert.Equal(0, r.Profile.Bass.LfeGainDb);
            Assert.Equal(0, r.Profile.Bass.Destinations[0].GainDb);
            Assert.Equal(4, r.Warnings.Count);
            Assert.Contains(r.Warnings, w => w.Contains("link " + link.Id) && w.Contains("dangerous gain"));
        }

        [Fact]
        public void FactoryPresetsAreValidAndUnique()
        {
            var all = FactoryPresets.All();
            Assert.Equal(12, all.Count);
            Assert.All(FactoryPresets.Basic, id => Assert.NotNull(FactoryPresets.Get(id)));
            foreach (var old in new[] { "competitive", "custom", "party" }) Assert.NotNull(FactoryPresets.Get(FactoryPresets.ReplacementFor(old)));
            Assert.Null(FactoryPresets.Get("competitive"));   // was the same as pure-direct
            Assert.Equal(all.Count, all.Select(p => p.Id).Distinct().Count());
            foreach (var p in all)
            {
                Assert.True(p.Factory);
                Assert.False(string.IsNullOrEmpty(p.Name));
                Assert.Empty(p.Upmix.Validate());
            }
            Assert.All(all, p => Assert.Contains(FactoryPresets.ModeFor(p.Id), FactoryPresets.Basic));
            Assert.Equal(FactoryPresets.StereoAll, FactoryPresets.ModeFor("party"));
            Assert.Equal(FactoryPresets.Surround, FactoryPresets.ModeFor("night"));
            Assert.Null(FactoryPresets.ModeFor("somebody's own"));
            Assert.True(FactoryPresets.Get("night").NightMode);
            Assert.Equal(UpmixMode.Direct, FactoryPresets.Get("pure-direct").Upmix.Mode);
            Assert.Null(FactoryPresets.Get("nope"));
            // Get returns copies: changing one does not change the factory values.
            FactoryPresets.Get("music").Upmix.CenterGainDb = 10;
            Assert.Equal(-6, FactoryPresets.Get("music").Upmix.CenterGainDb);
        }

        [Fact]
        public void OwnerSetupRoutesCenterToTvAndLfeToFronts()
        {
            var p = DefaultProfiles.OwnerSetup();
            var v = p.Routing.Validate(Fs);
            Assert.True(v.Ok, v.ToString());

            var fc = p.Routing.Trace("FC", Fs);
            Assert.Equal<string>(["tv:0", "tv:1"], fc.Select(t => t.Output).OrderBy(s => s));
            foreach (var t in fc) Assert.InRange(t.PeakDb, -3.05, -2.97);

            var lfe = p.Routing.Trace("LFE", Fs).Select(t => t.Output).ToList();
            Assert.Contains("rl:0", lfe);
            Assert.Contains("rl:1", lfe);
            Assert.DoesNotContain("tv:0", lfe);
        }

        [Theory]
        [InlineData("trim", "muted", "\"true\"")]
        [InlineData("trim", "gainDb", "\"-24\"")]
        [InlineData("trim", "delayMs", "null")]
        [InlineData("link", "mute", "1")]
        [InlineData("link", "bypass", "\"true\"")]
        [InlineData("link", "solo", "[]")]
        [InlineData("node", "mute", "null")]
        [InlineData("node", "gainDb", "false")]
        [InlineData("profile", "limiterThresholdDbfs", "\"-10\"")]
        public void MalformedAudioControlsNeverFallBackToAnAudibleDefault(string section, string key, string value)
        {
            var p = DefaultProfiles.OwnerSetup();
            p.Hardware.Devices[0].Trim(0).Muted = true;
            var root = Json.Parse(ProfileJson.Write(p));
            var target = section == "trim" ? root["hardware"]["devices"][0]["trims"][0] :
                section == "node" ? root["routing"]["nodes"][0] :
                section == "link" ? root["routing"]["links"][0] : root;
            target.Set(key, Json.Parse(value));
            var result = ProfileJson.Read(root.ToString());
            Assert.Null(result.Profile);
            Assert.Contains(result.Errors, error => error.Contains(key));
        }

        [Theory]
        [InlineData("null")]
        [InlineData("false")]
        public void BadDeviceEntryCannotShiftTheClockMaster(string bad)
        {
            var root = Json.Parse(ProfileJson.Write(DefaultProfiles.OwnerSetup()));
            var hardware = root["hardware"];
            hardware.Set("devices", JsonValue.NewArray().Add(Json.Parse(bad)).Add(hardware["devices"][1]));
            var result = ProfileJson.Read(root.ToString());
            Assert.Null(result.Profile);
            Assert.Contains(result.Errors, error => error.Contains("devices"));
        }
    }
}
