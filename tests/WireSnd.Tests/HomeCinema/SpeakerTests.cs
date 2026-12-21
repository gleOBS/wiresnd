using System;
using System.Linq;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    public class SpeakerTests
    {
        static OutputDevice Device(string id, params string[] roles) => new OutputDevice
        {
            EndpointId = id, Key = id, Channels = roles.Length, Assignments = roles.ToList()
        };

        static HardwareProfile Hardware(params OutputDevice[] devices) =>
            new HardwareProfile { CaptureEndpointId = "source", Devices = devices.ToList() };

        [Theory]
        [InlineData(0x33, "FL FR BL BR")]
        [InlineData(0xB, "FL FR LFE")]
        [InlineData(0x3F, "FL FR FC LFE BL BR")]
        [InlineData(0x60F, "FL FR FC LFE SL SR")]
        [InlineData(0x63F, "FL FR FC LFE BL BR SL SR")]
        public void MasksFollowPhysicalBitOrder(int mask, string expected)
        {
            Assert.Equal(expected.Split(' '), Speakers.Suggest((uint)mask, expected.Split(' ').Length, out bool confirmed));
            Assert.True(confirmed);
            Assert.Equal(new[] { "FL", "FR", "-" }, Speakers.Suggest(0x803, 3, out confirmed));
            Assert.False(confirmed);
            Assert.Equal(new[] { "FL", "FR" }, Speakers.Suggest(0, 2, out confirmed));
            Assert.False(confirmed);
        }

        [Fact]
        public void AllSchemesCompileForAllBasicPresets()
        {
            foreach (SpeakerScheme scheme in Enum.GetValues(typeof(SpeakerScheme)))
            {
                if (scheme == SpeakerScheme.Custom) continue;
                var d = Device("box", Speakers.Layout(scheme, 8).ToArray());
                var profile = Speakers.Build(Hardware(d));
                foreach (var preset in FactoryPresets.Basic)
                {
                    profile.Sound = FactoryPresets.Get(preset);
                    var engine = new HomeCinemaEngine(profile, 48000, ChannelLayout.Surround71);
                    Assert.Equal(8, engine.Routing.OutputIds.Count);
                }
                Assert.Equal(d.Assignments, ProfileJson.Read(ProfileJson.Write(profile)).Profile.Hardware.Devices.Single().Assignments);
            }
            Assert.Throws<ArgumentException>(() => Speakers.Layout(SpeakerScheme.Quad, 2));
        }

        [Fact]
        public void LegacyProfileKeepsCustomGraphLabelsDelaysAndEndpoints()
        {
            var original = DefaultProfiles.OwnerSetup();
            original.Hardware.CaptureEndpointId = "test-source";
            original.Hardware.Devices[1].LatencyMs = 71.5;
            original.Hardware.Devices[1].EndpointId = "test-screen";
            original.Routing.Links[0].DelayMs = 3.25;
            string current = ProfileJson.Write(original);
            var legacy = System.Text.Json.Nodes.JsonNode.Parse(current);
            foreach (var device in legacy["hardware"]["devices"].AsArray()) device.AsObject().Remove("assignments");
            var migrated = ProfileJson.Read(legacy.ToJsonString()).Profile;
            Assert.Equal(new[] { "FC", "FC" }, Speakers.Describe(migrated, migrated.Hardware.Devices[1]));
            Assert.Equal(new[] { "FL", "FR", "SL", "SR" }, Speakers.Describe(migrated, migrated.Hardware.Devices[0]));
            Assert.Equal(current, ProfileJson.Write(migrated));
            var draft = ProfileJson.Read(current).Profile.Hardware;
            foreach (var d in draft.Devices) d.Assignments = Speakers.Describe(migrated, d);
            Assert.True(Speakers.SameAssignments(migrated, draft));
            draft.Devices[1].Assignments[0] = "FL";
            Assert.False(Speakers.SameAssignments(migrated, draft));
        }

        [Fact]
        public void RepeatingSetupKeepsLiveRoutingAndMeasuredDelaysSeparateFromSavedProfile()
        {
            var original = DefaultProfiles.OwnerSetup();
            original.Hardware.CaptureEndpointId = "old";
            foreach (var d in original.Hardware.Devices) d.EndpointId = d.Key;
            original.Routing.Links[0].GainDb = 7; // manual edit, not an import
            original.Bass.ChannelCrossoverHz["SL"] = 93;
            original.Routing.Node("tv:0").Filters.Add(FilterSpec.Peak(1500, -2, 1));
            string before = ProfileJson.Write(original);
            var draft = Hardware(original.Hardware.Devices.Select(d => Device(d.Key, Speakers.Describe(original, d).ToArray())).ToArray());
            draft.Devices[1].LatencyMs = 73.2;
            var preview = Speakers.Build(draft, original);
            Assert.Equal("source", preview.Hardware.CaptureEndpointId);
            Assert.Equal(73.2, preview.Hardware.Devices[1].LatencyMs);
            Assert.Equal(7, preview.Routing.Links[0].GainDb);
            Assert.Equal(93, preview.Bass.ChannelCrossoverHz["SL"]);
            Assert.Equal("L", preview.Hardware.Devices[1].ChannelNames[0]);
            Assert.Empty(preview.Hardware.Devices[1].Assignments);
            preview.Hardware.Devices[1].LatencyMs = 61;
            preview.Routing.Node("tv:0").Filters.Clear();
            preview.Bass.ChannelCrossoverHz.Clear();
            preview.Sound.Upmix.DialogFocus = 0;
            Assert.Equal(before, ProfileJson.Write(original));
            Assert.Equal(73.2, draft.Devices[1].LatencyMs);
        }

        [Fact]
        public void RoutesOwnerAndCustomChannelsWithoutHardcodedKeys()
        {
            var p = Speakers.Build(Hardware(Device("card", "FL", "FR", "BL", "BR"), Device("screen", "FC", "FC")));
            Assert.Equal(2, p.Routing.Links.Count(l => l.From == "FC" && l.To.StartsWith("screen", StringComparison.Ordinal)));
            Assert.Contains(p.Routing.Links, l => l.From == "SL" && l.To == "card:2");
            Assert.Equal(2, p.Bass.Destinations.Count);
            var everywhere = RouteEditing.StereoEverywhere(p.Routing, p.Hardware.Devices);
            Assert.Equal("FL", everywhere.Links.Single(l => l.To == "screen:0").From);
            Assert.Equal("FR", everywhere.Links.Single(l => l.To == "screen:1").From);
            var custom = Speakers.Build(Hardware(Device("box", "FR", "FL", "-", "LFE")));
            Assert.Equal("box:3", custom.Bass.Destinations.Single().OutputId);
            var stereo = RouteEditing.StereoEverywhere(custom.Routing, custom.Hardware.Devices);
            Assert.Contains(stereo.Links, l => l.From == "FR" && l.To == "box:0");
            Assert.DoesNotContain(stereo.Links, l => l.To == "box:2");
            Assert.Contains(custom.Routing.Links, l => l.From == "FC" && l.To == "box:0");
        }

        [Fact]
        public void ImportRejectsInvalidChannelPositionsBeforeMeasurement()
        {
            var profile = Speakers.Build(Hardware(Device("pair", "FL", "FR")));
            var d = profile.Hardware.Devices[0];
            foreach (var roles in new[] { new[] { "-", "-", "FR" }, new[] { "FL" }, new[] { "FL", "bad" },
                new[] { "-", "-" }, new[] { "FL", null, "FR" } })
            {
                d.Assignments = roles.ToList();
                var result = ProfileJson.Read(ProfileJson.Write(profile));
                Assert.Null(result.Profile);
                Assert.NotEmpty(result.Errors);
                Assert.Throws<ArgumentException>(() => new LatencyCalibration(profile.Hardware, 48000, 30));
                Assert.Throws<ArgumentException>(() => new HomeCinemaEngine(profile, 48000, ChannelLayout.Stereo));
            }
        }

        [Fact]
        public void StereoUsesAssignmentsEvenWithCustomPhysicalLabels()
        {
            var profile = Speakers.Build(Hardware(Device("box", "FR", "FL", "FC", "LFE", "-")));
            profile.Hardware.Devices.Single().ChannelNames = new[] { "A", "B", "C", "Sub", "Spare" }.ToList();
            profile = ProfileJson.Read(ProfileJson.Write(profile)).Profile;
            var d = profile.Hardware.Devices.Single();
            Assert.Equal("Sub", d.ChannelNames[3]);
            var g = RouteEditing.StereoEverywhere(profile.Routing, profile.Hardware.Devices);
            Assert.Equal("FR", g.Links.Single(l => l.To == d.OutputId(0)).From);
            Assert.Equal("FL", g.Links.Single(l => l.To == d.OutputId(1)).From);
            Assert.Equal(new[] { "FL", "FR" }, g.Links.Where(l => l.To == d.OutputId(2)).Select(l => l.From));
            Assert.DoesNotContain(g.Links, l => l.To == d.OutputId(3) && l.From != "BASS" || l.To == d.OutputId(4));
        }

        [Fact]
        public void RejectsFeedbackDuplicateAndEmptyAssignments()
        {
            Assert.Equal(SetupError.Feedback, Speakers.Validate(Hardware(Device("SOURCE", "FL"))));
            Assert.Equal(SetupError.Duplicate, Speakers.Validate(Hardware(Device("a", "FL"), Device("A", "FR"))));
            Assert.Equal(SetupError.Missing, Speakers.Validate(Hardware()));
            Assert.Equal(SetupError.Channels, Speakers.Validate(Hardware(Device("a", "-"))));
            Assert.Equal(SetupError.Channels, Speakers.Validate(Hardware(Device("a", "bad"))));
            var many = Hardware(Enumerable.Range(0, 65).Select(i => Device("pair" + i, "FL", "FR")).ToArray());
            Assert.Equal(130, new HomeCinemaEngine(Speakers.Build(many), 48000, ChannelLayout.Stereo).Routing.OutputIds.Count);
        }

        [Fact]
        public void TestAndCalibrationSkipDisconnectedChannels()
        {
            var hardware = Hardware(Device("pair", "-", "FR"));
            var signal = new ChannelTest(hardware, 48000, -30);
            Assert.Equal(1, signal.Count);
            Assert.Equal((0, 1), signal.Current);
            var cal = new LatencyCalibration(hardware, 48000, 30, leadSeconds: 0);
            var buf = new float[9600];
            cal.Fill(new[] { buf }, 4800);
            Assert.All(buf.Where((_, i) => i % 2 == 0), x => Assert.Equal(0, x));
            Assert.Contains(buf.Where((_, i) => i % 2 == 1), x => x > 0.01);
        }

        [Fact]
        public void NativeSurroundReachesTheAssignedPhysicalOutputOnly()
        {
            var profile = Speakers.Build(Hardware(Device("a", "SR", "FL"), Device("b", "FR", "SL")));
            var engine = new HomeCinemaEngine(profile, 48000, ChannelLayout.Surround51Side);
            var source = new float[4800 * 6];
            var outs = new[] { new float[9600], new float[9600] };
            for (int i = 0; i < 4800; i++) source[6 * i + 5] = 0.25f;
            engine.Process(source, 4800, outs);
            Assert.InRange(outs[0][9598], 0.24f, 0.26f);
            Assert.All(outs[0].Where((_, i) => i % 2 == 1), x => Assert.Equal(0, x));
            Assert.All(outs[1], x => Assert.Equal(0, x));
        }

        [Fact]
        public void LowVolumeHintsCanIdentifySeveralCausesWithoutTreatingUnknownAsMuted()
        {
            Assert.Equal(LevelHint.Windows | LevelHint.Slider, CinemaLevels.Diagnose(true, true, false, -20, true, 15));
            Assert.Equal(LevelHint.None, CinemaLevels.Diagnose(true, true, false, -6, false, null));
            Assert.Equal(LevelHint.Default, CinemaLevels.Diagnose(false, false, false, -6, false, 50));
            Assert.Equal(LevelHint.Player, CinemaLevels.Diagnose(false, false, false, -6, true, 50));
            Assert.Equal(LevelHint.Routing, CinemaLevels.Diagnose(true, false, false, -6, true, 50));
            Assert.Equal(LevelHint.Muted, CinemaLevels.Diagnose(true, false, true, -6, true, 50));
        }

        [Fact]
        public void ModeSwitchIncludesWaitingCinemaAndBothMultiroomRoles()
        {
            const PlaybackMode c = PlaybackMode.Cinema, m = PlaybackMode.Multiroom;
            Assert.False(PlaybackRules.CanStart(c, m, false, false, false));
            Assert.False(PlaybackRules.CanStart(m, m, false, false, true));
            Assert.False(PlaybackRules.CanStart(c, c, true, false, false));
            Assert.False(PlaybackRules.CanStart(c, c, false, true, false));
            Assert.True(PlaybackRules.CanStart(c, c, false, false, false));
            Assert.True(PlaybackRules.CanStart(m, m, true, false, false));
        }
    }
}
