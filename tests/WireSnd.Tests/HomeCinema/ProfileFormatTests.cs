using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    /// <summary>Pins the v1 profile file format byte for byte. Nothing here derives names or values from the
    /// profile types by reflection: a changed expectation means a changed file format.</summary>
    public class ProfileFormatTests
    {
        const string Head = "\"schema\":\"wiresnd.homecinema\",\"version\":1";

        // A comma as the decimal separator and another minus sign must not reach the file or the messages.
        static T Hostile<T>(Func<T> action)
        {
            var old = CultureInfo.CurrentCulture;
            var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            culture.NumberFormat.NumberDecimalSeparator = ",";
            culture.NumberFormat.NegativeSign = "~";
            culture.NumberFormat.PositiveSign = "#";
            CultureInfo.CurrentCulture = culture;
            try { return action(); }
            finally { CultureInfo.CurrentCulture = old; }
        }

        static string Write(HomeCinemaProfile p) => Hostile(() => ProfileJson.Write(p));

        static ProfileImport Read(string json) => Hostile(() => ProfileJson.Read(json));

        static string Compact(string json) => Json.Write(Json.Parse(json), false);

        static string Sha(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        static string Lines(string literal) => literal.Replace("\r\n", "\n");

        [Fact]
        public void EmptyProfileText()
        {
            Assert.Equal(Lines(EmptyText), Write(new HomeCinemaProfile()));
        }

        [Fact]
        public void OwnerSetupText()
        {
            Assert.Equal("E5AB5413F78EF66D4A9690DADBC115BACB10A337FB0FD7C94016490D7B7ED3B2",
                Sha(Write(DefaultProfiles.OwnerSetup())));
        }

        [Fact]
        public void FactoryPresetTexts()
        {
            var actual = FactoryPresets.All().Select(s => s.Id + " " + Sha(Write(new HomeCinemaProfile { Sound = s })));
            Assert.Equal(new List<string>
            {
                "universal 6CC710C0DDEA8CB7686F4FDE14B38D98E119E205DC86D99910D062196C499376",
                "auto F59FF4C06C63919B56BC4C570260C948BC4EA8968296FF2610A439176A0A420B",
                "surround 297C4BB138AB858BDC73026C15D0471F893864A39B2B640622D035AE6BA0EC66",
                "stereo-all 54533F5B516C8F6592B51D234B758BA95146AF4A60B51972DE4AC1CC1F0FA2B8",
                "pure-direct 004CE6EAB0F03A7C8306EB43B3702383CC7C19E529A00EB9B08C91E3EF45C961",
                "gaming 271576BFE3F81C5B88A697218EC31BF4B2B6CA1596DF62527A1A614F0E371421",
                "cinema 453AF2CDDE6AA8F2DB834F4488571A00137F394EDAEDA5619F924B088F0D77F1",
                "youtube 040234B191972D58F31DA96A713FD9D4C1E995415AAF96A3374017E426F516CF",
                "music 0A6DB5267D25A7525818B367E51B0CEDFBD034ADF42F6AD2F01AA728DE1557B0",
                "concert E18660EF0EF8D8BE17D07B81EF75D75FA260AE57B6A983C61C5F7D58A9309724",
                "voice 1AD3A893C296640899511AD574ED44674A8EEF0EBD309D2BB9BEB858723017C1",
                "night 2086A57097EBE8F235B873C8272193B4E9F49BA7DCDB7FF3236C391E1E5D11A4",
            }, actual.ToList());
        }

        [Fact]
        public void EveryMemberSetToAnotherValue()
        {
            string text = Write(EveryMember());
            Assert.Equal(Lines(EveryMemberText), text);

            var back = Read(text);
            Assert.Empty(back.Errors);
            Assert.Empty(back.Warnings);
            Assert.Equal(Lines(EveryMemberText), Write(back.Profile));
        }

        [Fact]
        public void EveryTypeHasExactlyTheseMembers()
        {
            var root = Json.Parse(Write(EveryMember()));
            static void Names(JsonValue o, string expected) =>
                Assert.Equal(expected, string.Join(" ", o.Properties.Select(p => p.Key)));

            Names(root, "schema version name hardware sound routing bass limiterThresholdDbfs");
            var hardware = root["hardware"];
            Names(hardware, "name surroundFill dialogDb bassDb surroundDb devices captureEndpointId");
            var device = hardware["devices"][0];
            Names(device, "key name endpointId channels channelNames assignments latencyMs verified reportedMask trims");
            Names(device["trims"][0], "gainDb delayMs muted");
            Names(root["sound"], "id name upmix native nightMode nightThresholdDb nightRatio factory");
            Names(root["sound"]["upmix"], "mode intensity dialogFocus centerGainDb centerWidth preserveFront frontWidth " +
                "surroundLevelDb frontRearBalance decorrelation rearDelayMs rearHighPassHz rearLowPassHz sensitivity attackMs " +
                "releaseMs bandLowHz bandHighHz lowBandIntensity midBandIntensity highBandIntensity allSpeakerFill allSpeakerFillDb");
            Names(root["routing"], "nodes links");
            var node = root["routing"]["nodes"][0];
            Names(node, "id kind name group filters gainDb invert delayMs mute");
            Names(node["filters"][0], "type family frequency frequency2 q gainDb order bypass");
            var link = root["routing"]["links"][0];
            Names(link, "id from to action filters bandLowHz bandHighHz bandFamily bandOrder gainDb invert delayMs mute solo bypass");
            Names(root["bass"], "enabled bassBusId crossoverHz family order smallChannels channelCrossoverHz lfeInputId lfe " +
                "lfeGainDb lfeLowPassHz destinations sharedHardwareSubwoofer");
            Names(root["bass"]["destinations"][0], "outputId gainDb invert delayMs");
        }

        static HomeCinemaProfile EveryMember() => new HomeCinemaProfile
        {
            Name = "Every member",
            Hardware = new HardwareProfile
            {
                Name = "Rig", SurroundFill = 55, DialogDb = -1.5, BassDb = -2.5, SurroundDb = -3.5,
                Devices = new List<OutputDevice>
                {
                    new OutputDevice
                    {
                        Key = "out", Name = "Box", EndpointId = "synthetic-output", Channels = 4,
                        ChannelNames = new List<string> { "A", "B", "C", "D" },
                        Assignments = new List<string> { "FL", "FR", "FC", "-" },
                        LatencyMs = 12.25, Verified = true, ReportedMask = 51,
                        Trims = new List<ChannelTrim> { new ChannelTrim { GainDb = -4.5, DelayMs = 1.25, Muted = true } },
                    },
                },
                CaptureEndpointId = "synthetic-source",
            },
            Sound = new SoundPreset
            {
                Id = "mine", Name = "Mine",
                Upmix = new UpmixSettings
                {
                    Mode = UpmixMode.MusicAmbience, Intensity = 0.5, DialogFocus = 0.25, CenterGainDb = -0.5,
                    CenterWidth = 0.75, PreserveFront = true, FrontWidth = 1.25, SurroundLevelDb = -5,
                    FrontRearBalance = 0.125, Decorrelation = 0.875, RearDelayMs = 14, RearHighPassHz = 90,
                    RearLowPassHz = 8500, Sensitivity = 0.45, AttackMs = 11, ReleaseMs = 150, BandLowHz = 175,
                    BandHighHz = 3500, LowBandIntensity = 0.25, MidBandIntensity = 0.75, HighBandIntensity = 0.5,
                    AllSpeakerFill = true, AllSpeakerFillDb = -16,
                },
                Native = NativeSurroundPolicy.DownmixToStereoAndUpmix, NightMode = true, NightThresholdDb = -22,
                NightRatio = 2, Factory = true,
            },
            Routing = new RouteGraph
            {
                Nodes = new List<RouteNode>
                {
                    new RouteNode
                    {
                        Id = "FC", Kind = NodeKind.Bus, Name = "Centre", Group = "Front",
                        Filters = new List<FilterSpec>
                        {
                            new FilterSpec
                            {
                                Type = FilterType.Peak, Family = FilterFamily.Biquad, Frequency = 900, Frequency2 = 1400,
                                Q = 1.25, GainDb = -1, Order = 2, Bypass = true,
                            },
                        },
                        GainDb = -2, Invert = true, DelayMs = 3, Mute = true,
                    },
                },
                Links = new List<RouteLink>
                {
                    new RouteLink
                    {
                        Id = "r", From = "FC", To = "out:0", Action = LinkAction.Redirect,
                        Filters = new List<FilterSpec>(), BandLowHz = 50, BandHighHz = 150,
                        BandFamily = FilterFamily.Butterworth, BandOrder = 2, GainDb = -3, Invert = true, DelayMs = 4,
                        Mute = true, Solo = true, Bypass = true,
                    },
                },
            },
            Bass = new BassManagementSettings
            {
                Enabled = false, BassBusId = "Low", CrossoverHz = 95, Family = FilterFamily.Butterworth, Order = 2,
                SmallChannels = new List<string> { "FC" },
                ChannelCrossoverHz = new Dictionary<string, double> { ["SL"] = 110, ["FC"] = 87.5 },
                LfeInputId = "Sub", Lfe = LfePolicy.RedirectedOnly, LfeGainDb = -5, LfeLowPassHz = 110,
                Destinations = new List<BassDestination> { new BassDestination { OutputId = "out:0", GainDb = -4, Invert = true, DelayMs = 8 } },
                SharedHardwareSubwoofer = false,
            },
            LimiterThresholdDbfs = -2.5,
        };

        [Fact]
        public void MissingMembersKeepTheDefaults()
        {
            var bare = Read("{" + Head + "}");
            Assert.Empty(bare.Errors);
            Assert.Empty(bare.Warnings);
            Assert.Equal("6CC710C0DDEA8CB7686F4FDE14B38D98E119E205DC86D99910D062196C499376",
                Sha(Write(bare.Profile)));

            var r = Read("{" + Head + ",\"hardware\":{\"devices\":[{\"trims\":[{}]}]},\"sound\":{\"upmix\":{}}," +
                "\"routing\":{\"nodes\":[{\"filters\":[{}]}],\"links\":[{}]},\"bass\":{\"destinations\":[{}]}}");
            Assert.Empty(r.Errors);
            Assert.Empty(r.Warnings);
            Assert.Equal(Lines(DefaultMembersText), Write(r.Profile));
        }

        [Fact]
        public void WrongValuesWarnInMemberOrderAndKeepTheDefaults()
        {
            var r = Read("{" + Head + ",\"name\":1," +
                "\"hardware\":{\"name\":2,\"surroundFill\":1.5,\"captureEndpointId\":false,\"devices\":[{" +
                    "\"key\":1,\"name\":2,\"endpointId\":3,\"channels\":\"2\",\"channelNames\":[null,4,\"x\"]," +
                    "\"latencyMs\":\"1\",\"verified\":1,\"reportedMask\":true}]}," +
                "\"sound\":{\"id\":1,\"name\":2,\"upmix\":{\"mode\":\"nope\",\"intensity\":\"1\",\"dialogFocus\":null," +
                    "\"centerGainDb\":true,\"centerWidth\":[],\"preserveFront\":1,\"frontWidth\":{},\"surroundLevelDb\":\"1\"," +
                    "\"frontRearBalance\":\"1\",\"decorrelation\":\"1\",\"rearDelayMs\":\"1\",\"rearHighPassHz\":\"1\"," +
                    "\"rearLowPassHz\":\"1\",\"sensitivity\":\"1\",\"attackMs\":\"1\",\"releaseMs\":\"1\",\"bandLowHz\":\"1\"," +
                    "\"bandHighHz\":\"1\",\"lowBandIntensity\":\"1\",\"midBandIntensity\":\"1\",\"highBandIntensity\":\"1\"," +
                    "\"allSpeakerFill\":\"true\",\"allSpeakerFillDb\":\"1\"}," +
                    "\"native\":0,\"nightMode\":0,\"nightThresholdDb\":\"1\",\"nightRatio\":\"1\",\"factory\":null}," +
                "\"routing\":{\"nodes\":[null,7,{\"id\":1,\"kind\":1,\"name\":1,\"group\":1,\"filters\":[null,{" +
                    "\"type\":\"nope\",\"family\":1,\"frequency\":\"1\",\"frequency2\":\"1\",\"q\":\"1\",\"gainDb\":\"1\"," +
                    "\"order\":2.5,\"bypass\":\"1\"}]}]," +
                    "\"links\":[{\"id\":1,\"from\":1,\"to\":1,\"action\":\"send\",\"filters\":1,\"bandFamily\":\"x\",\"bandOrder\":\"4\"}]}," +
                "\"bass\":{\"enabled\":1,\"bassBusId\":1,\"crossoverHz\":\"1\",\"family\":\"x\",\"order\":\"1\"," +
                    "\"smallChannels\":[null,1],\"channelCrossoverHz\":{\"a\":\"1\",\"b\":2},\"lfeInputId\":1,\"lfe\":\"x\"," +
                    "\"lfeGainDb\":\"1\",\"lfeLowPassHz\":\"1\",\"destinations\":[null,{\"outputId\":1}],\"sharedHardwareSubwoofer\":1}}");
            Assert.Empty(r.Errors);
            Assert.Equal(new List<string>
            {
                "profile.name: unexpected value type, default kept",
                "profile.hardware.name: unexpected value type, default kept",
                "profile.hardware.surroundFill: unexpected value type, default kept",
                "profile.hardware.devices[0].key: unexpected value type, default kept",
                "profile.hardware.devices[0].name: unexpected value type, default kept",
                "profile.hardware.devices[0].endpointId: unexpected value type, default kept",
                "profile.hardware.devices[0].channels: unexpected value type, default kept",
                "profile.hardware.devices[0].channelNames[0]: null item skipped",
                "profile.hardware.devices[0].channelNames[1]: unexpected value type, default kept",
                "profile.hardware.devices[0].latencyMs: unexpected value type, default kept",
                "profile.hardware.devices[0].verified: unexpected value type, default kept",
                "profile.hardware.devices[0].reportedMask: unexpected value type, default kept",
                "profile.hardware.captureEndpointId: unexpected value type, default kept",
                "profile.sound.id: unexpected value type, default kept",
                "profile.sound.name: unexpected value type, default kept",
                "profile.sound.upmix.mode: unknown value, default kept",
                "profile.sound.upmix.intensity: unexpected value type, default kept",
                "profile.sound.upmix.dialogFocus: unexpected value type, default kept",
                "profile.sound.upmix.centerGainDb: unexpected value type, default kept",
                "profile.sound.upmix.centerWidth: unexpected value type, default kept",
                "profile.sound.upmix.preserveFront: unexpected value type, default kept",
                "profile.sound.upmix.frontWidth: unexpected value type, default kept",
                "profile.sound.upmix.surroundLevelDb: unexpected value type, default kept",
                "profile.sound.upmix.frontRearBalance: unexpected value type, default kept",
                "profile.sound.upmix.decorrelation: unexpected value type, default kept",
                "profile.sound.upmix.rearDelayMs: unexpected value type, default kept",
                "profile.sound.upmix.rearHighPassHz: unexpected value type, default kept",
                "profile.sound.upmix.rearLowPassHz: unexpected value type, default kept",
                "profile.sound.upmix.sensitivity: unexpected value type, default kept",
                "profile.sound.upmix.attackMs: unexpected value type, default kept",
                "profile.sound.upmix.releaseMs: unexpected value type, default kept",
                "profile.sound.upmix.bandLowHz: unexpected value type, default kept",
                "profile.sound.upmix.bandHighHz: unexpected value type, default kept",
                "profile.sound.upmix.lowBandIntensity: unexpected value type, default kept",
                "profile.sound.upmix.midBandIntensity: unexpected value type, default kept",
                "profile.sound.upmix.highBandIntensity: unexpected value type, default kept",
                "profile.sound.upmix.allSpeakerFill: unexpected value type, default kept",
                "profile.sound.upmix.allSpeakerFillDb: unexpected value type, default kept",
                "profile.sound.native: unknown value, default kept",
                "profile.sound.nightMode: unexpected value type, default kept",
                "profile.sound.nightThresholdDb: unexpected value type, default kept",
                "profile.sound.nightRatio: unexpected value type, default kept",
                "profile.sound.factory: unexpected value type, default kept",
                "profile.routing.nodes[0]: null item skipped",
                "profile.routing.nodes[1]: unexpected value type, default kept",
                "profile.routing.nodes[2].id: unexpected value type, default kept",
                "profile.routing.nodes[2].kind: unknown value, default kept",
                "profile.routing.nodes[2].name: unexpected value type, default kept",
                "profile.routing.nodes[2].group: unexpected value type, default kept",
                "profile.routing.nodes[2].filters[0]: null item skipped",
                "profile.routing.nodes[2].filters[1].type: unknown value, default kept",
                "profile.routing.nodes[2].filters[1].family: unknown value, default kept",
                "profile.routing.nodes[2].filters[1].frequency: unexpected value type, default kept",
                "profile.routing.nodes[2].filters[1].frequency2: unexpected value type, default kept",
                "profile.routing.nodes[2].filters[1].q: unexpected value type, default kept",
                "profile.routing.nodes[2].filters[1].gainDb: unexpected value type, default kept",
                "profile.routing.nodes[2].filters[1].order: unexpected value type, default kept",
                "profile.routing.nodes[2].filters[1].bypass: unexpected value type, default kept",
                "profile.routing.links[0].id: unexpected value type, default kept",
                "profile.routing.links[0].from: unexpected value type, default kept",
                "profile.routing.links[0].to: unexpected value type, default kept",
                "profile.routing.links[0].action: unknown value, default kept",
                "profile.routing.links[0].filters: unexpected value type, default kept",
                "profile.routing.links[0].bandFamily: unknown value, default kept",
                "profile.routing.links[0].bandOrder: unexpected value type, default kept",
                "profile.bass.enabled: unexpected value type, default kept",
                "profile.bass.bassBusId: unexpected value type, default kept",
                "profile.bass.crossoverHz: unexpected value type, default kept",
                "profile.bass.family: unknown value, default kept",
                "profile.bass.order: unexpected value type, default kept",
                "profile.bass.smallChannels[0]: null item skipped",
                "profile.bass.smallChannels[1]: unexpected value type, default kept",
                "profile.bass.channelCrossoverHz.a: not a number, skipped",
                "profile.bass.lfeInputId: unexpected value type, default kept",
                "profile.bass.lfe: unknown value, default kept",
                "profile.bass.lfeGainDb: unexpected value type, default kept",
                "profile.bass.lfeLowPassHz: unexpected value type, default kept",
                "profile.bass.destinations[0]: null item skipped",
                "profile.bass.destinations[1].outputId: unexpected value type, default kept",
                "profile.bass.sharedHardwareSubwoofer: unexpected value type, default kept",
            }, r.Warnings);
            Assert.Equal("6ED6DA8958124FC1A07516A5F3008AB4EA528F6ED5B5D44CC9E93659DAFF4CAA",
                Sha(Write(r.Profile)));
        }

        [Fact]
        public void WrongContainersWarnAndKeepTheDefaults()
        {
            var r = Read("{" + Head + ",\"hardware\":1,\"sound\":[],\"routing\":\"x\",\"bass\":true}");
            Assert.Empty(r.Errors);
            Assert.Equal(new List<string>
            {
                "profile.hardware: unexpected value type, default kept",
                "profile.sound: unexpected value type, default kept",
                "profile.routing: unexpected value type, default kept",
                "profile.bass: unexpected value type, default kept",
            }, r.Warnings);
            Assert.Equal("3135ED067D962A7806B97C62E5AB38320EB84C5BB29C45E416EED6B28F0BD439",
                Sha(Write(r.Profile)));

            var inner = Read("{" + Head + ",\"sound\":{\"upmix\":1},\"routing\":{\"nodes\":1,\"links\":{}}," +
                "\"bass\":{\"smallChannels\":1,\"channelCrossoverHz\":[],\"destinations\":1}}");
            Assert.Empty(inner.Errors);
            Assert.Equal(new List<string>
            {
                "profile.sound.upmix: unexpected value type, default kept",
                "profile.routing.nodes: unexpected value type, default kept",
                "profile.routing.links: unexpected value type, default kept",
                "profile.bass.smallChannels: unexpected value type, default kept",
                "profile.bass.channelCrossoverHz: unexpected value type, default kept",
                "profile.bass.destinations: unexpected value type, default kept",
            }, inner.Warnings);
            Assert.Equal("3135ED067D962A7806B97C62E5AB38320EB84C5BB29C45E416EED6B28F0BD439",
                Sha(Write(inner.Profile)));
        }

        [Theory]
        [InlineData("hardware.devices[0].trims[0].gainDb")]
        [InlineData("hardware.devices[0].trims[0].delayMs")]
        [InlineData("hardware.devices[0].trims[0].muted")]
        [InlineData("hardware.dialogDb")]
        [InlineData("hardware.bassDb")]
        [InlineData("hardware.surroundDb")]
        [InlineData("routing.nodes[0].gainDb")]
        [InlineData("routing.nodes[0].invert")]
        [InlineData("routing.nodes[0].delayMs")]
        [InlineData("routing.nodes[0].mute")]
        [InlineData("routing.links[0].bandLowHz")]
        [InlineData("routing.links[0].bandHighHz")]
        [InlineData("routing.links[0].gainDb")]
        [InlineData("routing.links[0].invert")]
        [InlineData("routing.links[0].delayMs")]
        [InlineData("routing.links[0].mute")]
        [InlineData("routing.links[0].solo")]
        [InlineData("routing.links[0].bypass")]
        [InlineData("bass.destinations[0].gainDb")]
        [InlineData("bass.destinations[0].invert")]
        [InlineData("bass.destinations[0].delayMs")]
        [InlineData("limiterThresholdDbfs")]
        public void WrongSafetyControlRefusesTheProfile(string path)
        {
            // Build the nested document from the path, the innermost value being a string.
            string json = "\"x\"";
            foreach (var step in path.Split('.').Reverse())
                json = step.EndsWith("[0]", StringComparison.Ordinal)
                    ? "{\"" + step[..^3] + "\":[" + json + "]}"
                    : "{\"" + step + "\":" + json + "}";
            var r = Read("{" + Head + "," + json[1..]);
            Assert.Null(r.Profile);
            Assert.Equal(new List<string> { "profile could not be read: profile." + path + ": invalid audio control" }, r.Errors);
            Assert.Empty(r.Warnings);
        }

        [Theory]
        [InlineData("1", "devices: invalid output list")]
        [InlineData("[null]", "devices: invalid output list")]
        [InlineData("[{\"trims\":1}]", "devices[0]: invalid channel trims")]
        [InlineData("[{\"trims\":[null]}]", "devices[0]: invalid channel trims")]
        [InlineData("[{\"trims\":[{},{},{}]}]", "devices[0]: invalid channel trims")]
        [InlineData("[{\"trims\":[{\"gainDb\":7}]}]", "devices[0]: invalid channel trims")]
        [InlineData("[{\"assignments\":1}]", "devices[0]: invalid speaker assignments")]
        [InlineData("[{\"assignments\":[null]}]", "devices[0]: invalid speaker assignments")]
        [InlineData("[{\"assignments\":[\"FL\"]}]", "devices[0]: invalid speaker assignments")]
        public void BrokenOutputListRefusesTheProfile(string devices, string error)
        {
            var r = Read("{" + Head + ",\"hardware\":{\"devices\":" + devices + "}}");
            Assert.Null(r.Profile);
            Assert.Equal(new List<string> { "profile could not be read: profile.hardware." + error }, r.Errors);
        }

        const string EmptyText = """
            {
              "schema": "wiresnd.homecinema",
              "version": 1,
              "name": null,
              "hardware": {
                "name": null,
                "surroundFill": 100,
                "dialogDb": 0,
                "bassDb": 0,
                "surroundDb": 0,
                "devices": [],
                "captureEndpointId": null
              },
              "sound": {
                "id": null,
                "name": null,
                "upmix": {
                  "mode": "MatrixLowLatency",
                  "intensity": 1,
                  "dialogFocus": 0.7,
                  "centerGainDb": 0,
                  "centerWidth": 0.3,
                  "preserveFront": false,
                  "frontWidth": 1,
                  "surroundLevelDb": -3,
                  "frontRearBalance": 0,
                  "decorrelation": 0.5,
                  "rearDelayMs": 10,
                  "rearHighPassHz": 100,
                  "rearLowPassHz": 0,
                  "sensitivity": 0.3,
                  "attackMs": 15,
                  "releaseMs": 200,
                  "bandLowHz": 200,
                  "bandHighHz": 4000,
                  "lowBandIntensity": 0,
                  "midBandIntensity": 1,
                  "highBandIntensity": 0.6,
                  "allSpeakerFill": false,
                  "allSpeakerFillDb": -18
                },
                "native": "Original",
                "nightMode": false,
                "nightThresholdDb": -30,
                "nightRatio": 3,
                "factory": false
              },
              "routing": {
                "nodes": [],
                "links": []
              },
              "bass": {
                "enabled": true,
                "bassBusId": "BASS",
                "crossoverHz": 80,
                "family": "LinkwitzRiley",
                "order": 4,
                "smallChannels": [],
                "channelCrossoverHz": {},
                "lfeInputId": "LFE",
                "lfe": "LfeAndRedirected",
                "lfeGainDb": 0,
                "lfeLowPassHz": 120,
                "destinations": [],
                "sharedHardwareSubwoofer": true
              },
              "limiterThresholdDbfs": -1
            }
            """;

        const string EveryMemberText = """
            {
              "schema": "wiresnd.homecinema",
              "version": 1,
              "name": "Every member",
              "hardware": {
                "name": "Rig",
                "surroundFill": 55,
                "dialogDb": -1.5,
                "bassDb": -2.5,
                "surroundDb": -3.5,
                "devices": [
                  {
                    "key": "out",
                    "name": "Box",
                    "endpointId": "synthetic-output",
                    "channels": 4,
                    "channelNames": [
                      "A",
                      "B",
                      "C",
                      "D"
                    ],
                    "assignments": [
                      "FL",
                      "FR",
                      "FC",
                      "-"
                    ],
                    "latencyMs": 12.25,
                    "verified": true,
                    "reportedMask": 51,
                    "trims": [
                      {
                        "gainDb": -4.5,
                        "delayMs": 1.25,
                        "muted": true
                      }
                    ]
                  }
                ],
                "captureEndpointId": "synthetic-source"
              },
              "sound": {
                "id": "mine",
                "name": "Mine",
                "upmix": {
                  "mode": "MusicAmbience",
                  "intensity": 0.5,
                  "dialogFocus": 0.25,
                  "centerGainDb": -0.5,
                  "centerWidth": 0.75,
                  "preserveFront": true,
                  "frontWidth": 1.25,
                  "surroundLevelDb": -5,
                  "frontRearBalance": 0.125,
                  "decorrelation": 0.875,
                  "rearDelayMs": 14,
                  "rearHighPassHz": 90,
                  "rearLowPassHz": 8500,
                  "sensitivity": 0.45,
                  "attackMs": 11,
                  "releaseMs": 150,
                  "bandLowHz": 175,
                  "bandHighHz": 3500,
                  "lowBandIntensity": 0.25,
                  "midBandIntensity": 0.75,
                  "highBandIntensity": 0.5,
                  "allSpeakerFill": true,
                  "allSpeakerFillDb": -16
                },
                "native": "DownmixToStereoAndUpmix",
                "nightMode": true,
                "nightThresholdDb": -22,
                "nightRatio": 2,
                "factory": true
              },
              "routing": {
                "nodes": [
                  {
                    "id": "FC",
                    "kind": "Bus",
                    "name": "Centre",
                    "group": "Front",
                    "filters": [
                      {
                        "type": "Peak",
                        "family": "Biquad",
                        "frequency": 900,
                        "frequency2": 1400,
                        "q": 1.25,
                        "gainDb": -1,
                        "order": 2,
                        "bypass": true
                      }
                    ],
                    "gainDb": -2,
                    "invert": true,
                    "delayMs": 3,
                    "mute": true
                  }
                ],
                "links": [
                  {
                    "id": "r",
                    "from": "FC",
                    "to": "out:0",
                    "action": "Redirect",
                    "filters": [],
                    "bandLowHz": 50,
                    "bandHighHz": 150,
                    "bandFamily": "Butterworth",
                    "bandOrder": 2,
                    "gainDb": -3,
                    "invert": true,
                    "delayMs": 4,
                    "mute": true,
                    "solo": true,
                    "bypass": true
                  }
                ]
              },
              "bass": {
                "enabled": false,
                "bassBusId": "Low",
                "crossoverHz": 95,
                "family": "Butterworth",
                "order": 2,
                "smallChannels": [
                  "FC"
                ],
                "channelCrossoverHz": {
                  "FC": 87.5,
                  "SL": 110
                },
                "lfeInputId": "Sub",
                "lfe": "RedirectedOnly",
                "lfeGainDb": -5,
                "lfeLowPassHz": 110,
                "destinations": [
                  {
                    "outputId": "out:0",
                    "gainDb": -4,
                    "invert": true,
                    "delayMs": 8
                  }
                ],
                "sharedHardwareSubwoofer": false
              },
              "limiterThresholdDbfs": -2.5
            }
            """;

        const string DefaultMembersText = """
            {
              "schema": "wiresnd.homecinema",
              "version": 1,
              "name": null,
              "hardware": {
                "name": null,
                "surroundFill": 100,
                "dialogDb": 0,
                "bassDb": 0,
                "surroundDb": 0,
                "devices": [
                  {
                    "key": null,
                    "name": null,
                    "endpointId": null,
                    "channels": 2,
                    "channelNames": [],
                    "assignments": [],
                    "latencyMs": 0,
                    "verified": false,
                    "reportedMask": 0,
                    "trims": [
                      {
                        "gainDb": 0,
                        "delayMs": 0,
                        "muted": false
                      }
                    ]
                  }
                ],
                "captureEndpointId": null
              },
              "sound": {
                "id": null,
                "name": null,
                "upmix": {
                  "mode": "MatrixLowLatency",
                  "intensity": 1,
                  "dialogFocus": 0.7,
                  "centerGainDb": 0,
                  "centerWidth": 0.3,
                  "preserveFront": false,
                  "frontWidth": 1,
                  "surroundLevelDb": -3,
                  "frontRearBalance": 0,
                  "decorrelation": 0.5,
                  "rearDelayMs": 10,
                  "rearHighPassHz": 100,
                  "rearLowPassHz": 0,
                  "sensitivity": 0.3,
                  "attackMs": 15,
                  "releaseMs": 200,
                  "bandLowHz": 200,
                  "bandHighHz": 4000,
                  "lowBandIntensity": 0,
                  "midBandIntensity": 1,
                  "highBandIntensity": 0.6,
                  "allSpeakerFill": false,
                  "allSpeakerFillDb": -18
                },
                "native": "Original",
                "nightMode": false,
                "nightThresholdDb": -30,
                "nightRatio": 3,
                "factory": false
              },
              "routing": {
                "nodes": [
                  {
                    "id": null,
                    "kind": "Input",
                    "name": null,
                    "group": null,
                    "filters": [
                      {
                        "type": "FullRange",
                        "family": "LinkwitzRiley",
                        "frequency": 1000,
                        "frequency2": 0,
                        "q": 0.7071067811865476,
                        "gainDb": 0,
                        "order": 4,
                        "bypass": false
                      }
                    ],
                    "gainDb": 0,
                    "invert": false,
                    "delayMs": 0,
                    "mute": false
                  }
                ],
                "links": [
                  {
                    "id": null,
                    "from": null,
                    "to": null,
                    "action": "Send",
                    "filters": [],
                    "bandLowHz": 0,
                    "bandHighHz": 0,
                    "bandFamily": "LinkwitzRiley",
                    "bandOrder": 4,
                    "gainDb": 0,
                    "invert": false,
                    "delayMs": 0,
                    "mute": false,
                    "solo": false,
                    "bypass": false
                  }
                ]
              },
              "bass": {
                "enabled": true,
                "bassBusId": "BASS",
                "crossoverHz": 80,
                "family": "LinkwitzRiley",
                "order": 4,
                "smallChannels": [],
                "channelCrossoverHz": {},
                "lfeInputId": "LFE",
                "lfe": "LfeAndRedirected",
                "lfeGainDb": 0,
                "lfeLowPassHz": 120,
                "destinations": [
                  {
                    "outputId": null,
                    "gainDb": 0,
                    "invert": false,
                    "delayMs": 0
                  }
                ],
                "sharedHardwareSubwoofer": true
              },
              "limiterThresholdDbfs": -1
            }
            """;
    }
}
