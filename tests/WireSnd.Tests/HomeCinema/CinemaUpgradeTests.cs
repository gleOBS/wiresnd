using System;
using System.Linq;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    public class CinemaUpgradeTests
    {
        static HardwareProfile Hardware(params int[] channels) => new HardwareProfile
        {
            CaptureEndpointId = "source",
            Devices = channels.Select((n, i) => new OutputDevice
            {
                Channels = n, EndpointId = "out" + i, Key = "d" + i,
                Assignments = Speakers.Suggest(0, n, out _)
            }).ToList()
        };

        [Theory]
        [InlineData("ru-RU")]
        [InlineData("en-US")]
        public void RoomIdentifiersAndProfilesKeepTheirWireFormat(string culture)
        {
            var previous = System.Globalization.CultureInfo.CurrentCulture;
            try
            {
                System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(culture);
                var room = new WireSnd.Core.Session.RoomInfo(0xBEEF, "Test", 0, false, 0, 0, false, false, true, true, false);
                Assert.Equal("Test #0000BEEF", room.ToString());
                var profile = Speakers.Build(Hardware(2));
                profile.Hardware.Devices[0].LatencyMs = 12.75;
                string json = ProfileJson.Write(profile);
                Assert.Contains("12.75", json);
                Assert.Equal(12.75, ProfileJson.Read(json).Profile.Hardware.Devices[0].LatencyMs);
            }
            finally { System.Globalization.CultureInfo.CurrentCulture = previous; }
        }

        [Fact]
        public void InvalidSetupArgumentsIdentifyTheRejectedField()
        {
            var hardware = Hardware(2);
            Assert.Throws<ArgumentException>("name", () => RoomLayout.Fits(hardware, "invalid"));
            Assert.Throws<ArgumentException>("name", () => RoomLayout.Assign(hardware, "7.1"));
            Assert.Throws<ArgumentException>("channels", () => Speakers.Layout(SpeakerScheme.Quad, 2));
            var library = new ProfileLibrary(System.IO.Path.GetTempPath());
            Assert.Throws<ArgumentException>("name", () => library.Read("../invalid"));
            Assert.Throws<ArgumentNullException>("profile", () => library.Write("invalid", null, false));
        }

        [Fact]
        public void InvalidFrameCountsDoNotStartProcessingOrChangeSamples()
        {
            var hw = Hardware(2);
            var engine = new HomeCinemaEngine(Speakers.Build(hw), 48000, ChannelLayout.Stereo);
            var cal = new LatencyCalibration(hw, 48000, 0);
            var test = new ChannelTest(hw, 48000);
            var data = new[] { new[] { 1f, 1f } };
            Assert.ThrowsAny<ArgumentException>(() => engine.Process(data[0], int.MaxValue, data));
            Assert.ThrowsAny<ArgumentException>(() => test.Fill(data, int.MaxValue));
            Assert.ThrowsAny<ArgumentException>(() => cal.Fill(data, int.MaxValue));
            Assert.ThrowsAny<ArgumentException>(() => cal.Record(data[0], -1, 2));
            Assert.Equal(0, cal.RecordedFrames);
            Assert.Equal(1f, data[0][0]);
        }

        [Fact]
        public void RepeatedRoomChangesKeepDeviceBindingsAndIsolateManualEdits()
        {
            var saved = Hardware(4, 2);
            var draft = saved.Clone();
            var pair = draft.Devices[1];
            foreach (string layout in new[] { "5.0", "5.1", "5.0" })
            {
                RoomLayout.Assign(draft, layout);
                Assert.Same(pair, draft.Devices[1]);
                Assert.Equal(layout == "5.0" ? "FC" : "LFE", pair.Assignments[1]);
            }
            pair.Assignments[1] = "LFE";
            Assert.Equal("5.1", RoomLayout.Describe(new HomeCinemaProfile { Hardware = draft }));
            Assert.Collection(saved.Devices[1].Assignments, left => Assert.Equal("FL", left), right => Assert.Equal("FR", right));
        }

        [Fact]
        public void WholeRoomPresetsCompileAndRoundTrip()
        {
            foreach (string name in RoomLayout.Names)
            {
                var hardware = Hardware(8);
                RoomLayout.Assign(hardware, name);
                var p = ProfileJson.Read(ProfileJson.Write(Speakers.Build(hardware))).Profile;
                Assert.Equal(name, RoomLayout.Describe(p));
                _ = new HomeCinemaEngine(p, 48000, ChannelLayout.Surround71);
            }
        }

        [Fact]
        public void FourPairsCanMakeOneRoomAndAChangedMaskRequiresReview()
        {
            var hw = Hardware(2, 2, 2, 2);
            RoomLayout.Assign(hw, "7.1");
            Assert.Equal("FL FR FC LFE BL BR SL SR", string.Join(" ", hw.Devices.SelectMany(d => d.Assignments)));
            Assert.False(RoomLayout.Fits(Hardware(4, 2), "7.1"));
            var d = Hardware(6).Devices[0];
            d.ReportedMask = 0x3f;
            Assert.True(RoomLayout.FormatChanged(d, 6, 0x60f));
            Assert.False(RoomLayout.FormatChanged(d, 6, 0));
            Assert.False(RoomLayout.FormatChanged(d, 6, 0x3f));
        }

        static HomeCinemaProfile DirectGraph()
        {
            var p = Speakers.Build(Hardware(8));
            p.Routing = new RouteGraph();
            p.Bass = null;
            var d = p.Hardware.Devices[0];
            for (int i = 0; i < 8; i++)
            {
                p.Routing.AddNode(d.Assignments[i], NodeKind.Input);
                p.Routing.AddNode(d.OutputId(i), NodeKind.Output);
                p.Routing.Send(d.Assignments[i], d.OutputId(i), 0);
            }
            return p;
        }

        static float[] Render(HomeCinemaProfile p, ChannelLayout layout, int channel)
        {
            var engine = new HomeCinemaEngine(p, 48000, layout);
            var buf = new float[layout.Count * 4800];
            var output = new float[8 * 4800];
            for (int i = channel; i < buf.Length; i += layout.Count) buf[i] = 0.25f;
            // Let the master fade-in settle before comparing individual path gains.
            var silence = new float[buf.Length];
            for (int i = 0; i < 3; i++) engine.Process(silence, 4800, new[] { output });
            engine.Process(buf, 4800, new[] { output });
            return output.Skip(output.Length - 8).ToArray();
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        [InlineData(6)]
        [InlineData(7)]
        public void EightDiscreteChannelsStayIndependent(int input)
        {
            var output = Render(DirectGraph(), ChannelLayout.Surround71, input);
            for (int i = 0; i < 8; i++) Assert.Equal(i == input ? 0.25f : 0f, output[i], 5);
        }

        [Theory]
        [InlineData(false, 100)]
        [InlineData(true, 100)]
        [InlineData(true, 50)]
        [InlineData(false, 0)]
        public void FiveOneExpansionPreservesSurroundPower(bool side, int amount)
        {
            var p = DirectGraph();
            p.Hardware.SurroundFill = amount;
            var output = Render(p, side ? ChannelLayout.Surround51Side : ChannelLayout.Surround51Back, 4);
            float main = output[side ? 6 : 4], other = output[side ? 4 : 6];
            Assert.Equal(0.0625f, main * main + other * other, 5);
            Assert.Equal(amount / 100f, other / main, 5);
        }

        [Fact]
        public void SpeakerGainDelayAndMuteAreIndependentAndValidated()
        {
            var p = DirectGraph();
            var d = p.Hardware.Devices[0];
            d.Trim(0).GainDb = -6;
            d.Trim(0).DelayMs = 10;
            d.Trim(1).Muted = true;
            var engine = new HomeCinemaEngine(p, 48000, ChannelLayout.Surround71);
            var buf = new float[8 * 4800];
            buf[3000 * 8] = buf[3000 * 8 + 1] = 0.25f;
            var output = new float[buf.Length];
            // Let the master fade-in settle before comparing individual path gains.
            var silence = new float[buf.Length];
            for (int i = 0; i < 3; i++) engine.Process(silence, 4800, new[] { output });
            engine.Process(buf, 4800, new[] { output });
            Assert.InRange(output[3480 * 8], 0.125f, 0.126f);
            Assert.Single(output, v => v != 0);
            var profile = Speakers.Build(p.Hardware);
            Assert.True(ProfileJson.Read(ProfileJson.Write(profile)).Profile.Hardware.Devices[0].Trim(1).Muted);
            profile.Hardware.Devices[0].Trim(0).GainDb = 90;
            Assert.Null(ProfileJson.Read(ProfileJson.Write(profile)).Profile);
        }

        [Fact]
        public void IndividualSweepsAndSelectedChannelTestUsePhysicalIndices()
        {
            var hw = Hardware(3);
            var test = new ChannelTest(hw, 48000, -30, device: 0, channel: 2);
            Assert.Equal(1, test.Count);
            Assert.Equal((0, 2), test.Current);
            var cal = new LatencyCalibration(hw, 48000, 0, perChannel: true);
            var data = new float[cal.TotalFrames * 3];
            cal.Fill(new[] { data }, cal.TotalFrames);
            var mic = new float[cal.TotalFrames];
            for (int i = 0; i < mic.Length - 960; i++)
                for (int c = 0; c < 3; c++) mic[i + c * 480] += data[3 * i + c];
            cal.Record(mic, mic.Length, 1);
            var results = cal.Analyze();
            Assert.Equal(3, results.Count);
            Assert.True(cal.Apply(hw, results));
            Assert.Equal(20, hw.Devices[0].LatencyMs, 1);
            Assert.Equal(20, hw.Devices[0].Trim(0).DelayMs, 1);
            Assert.Equal(10, hw.Devices[0].Trim(1).DelayMs, 1);
            Assert.Equal(0, hw.Devices[0].Trim(2).DelayMs, 1);
            results[0].LatencyMs = 150;
            results[2].Heard = false;
            Assert.False(cal.Apply(hw, results));
            Assert.Equal(20, hw.Devices[0].LatencyMs, 1);
        }

        [Fact]
        public void SnapshotsAreIndependentAndCannotEscapeTheLibrary()
        {
            string root = System.IO.Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
            var library = new ProfileLibrary(root);
            var p = Speakers.Build(Hardware(2));
            Assert.Throws<ArgumentException>(() => library.Write("../test", p, false));
            try
            {
                library.Write("A", p, false);
                p.Hardware.Devices[0].Trim(1).Muted = true;
                library.Write("B", p, false);
                Assert.ThrowsAny<System.IO.IOException>(() => library.Write("A", p, false));
                Assert.Equal<string>(["A", "B"], library.Names());
                Assert.False(library.Read("A").Profile.Hardware.Devices[0].Trim(1).Muted);
                library.Write("A", p, true);
                Assert.True(library.Read("A").Profile.Hardware.Devices[0].Trim(1).Muted);
            }
            finally
            {
                if (System.IO.Directory.Exists(root))
                {
                    foreach (var file in System.IO.Directory.GetFiles(root)) System.IO.File.Delete(file);
                    System.IO.Directory.Delete(root);
                }
            }
        }

        [Fact]
        public void SharedBassTrimAffectsLowFrequenciesWithoutChangingTheOverallVolume()
        {
            double Level(double frequency, double gain)
            {
                var p = Speakers.Build(Hardware(2));
                p.Hardware.BassDb = gain;
                p.Sound = FactoryPresets.Get("pure-direct");
                var engine = new HomeCinemaEngine(p, 48000, ChannelLayout.Stereo);
                var source = new float[48000];
                for (int i = 0; i < source.Length; i += 2) source[i] = (float)(0.1 * Math.Sin(Math.PI * i * frequency / 48000));
                var output = new float[source.Length];
                engine.Process(source, source.Length / 2, new[] { output });
                return output.Skip(24000).Max();
            }
            Assert.InRange(Level(25, -6) / Level(25, 0), 0.48, 0.53);
            Assert.InRange(Level(2000, -6) / Level(2000, 0), 0.99, 1.01);
        }

        [Fact]
        public void ExpandedStereoToFourPairsStaysBoundedAndDoesNotAllocate()
        {
            var hw = Hardware(2, 2, 2, 2);
            RoomLayout.Assign(hw, "7.1");
            hw.SurroundFill = 50;
            hw.SurroundDb = 6;
            hw.Devices[0].Trim(0).DelayMs = 1.5;
            var engine = new HomeCinemaEngine(Speakers.Build(hw), 48000, ChannelLayout.Stereo);
            var input = TestSignals.WhiteNoise(960, 0.1);
            var output = hw.Devices.Select(_ => new float[960]).ToArray();
            for (int i = 0; i < 20; i++) engine.Process(input, 480, output);
            Assert.InRange(Hc.Peak(output[2]) / Hc.Peak(output[3]), 0.49, 0.51);
            Assert.Equal(0, Hc.AllocatedBytes(() =>
            {
                for (int i = 0; i < 100; i++) engine.Process(input, 480, output);
            }));
            Assert.All(output, b => Assert.InRange(Hc.Peak(b), 0.00001f, 0.892f));
        }

        [Fact]
        public void OldRoomWithoutSoundOrTuningLoadsASelectableMode()
        {
            var original = DefaultProfiles.OwnerSetup();
            var json = System.Text.Json.Nodes.JsonNode.Parse(ProfileJson.Write(original));
            json.AsObject().Remove("sound");
            var hardware = json["hardware"].AsObject();
            foreach (var name in new[] { "surroundFill", "bassDb", "dialogDb", "surroundDb" }) hardware.Remove(name);
            foreach (var device in hardware["devices"].AsArray())
            {
                device.AsObject().Remove("trims");
                device.AsObject().Remove("reportedMask");
            }
            var p = ProfileJson.Read(json.ToJsonString()).Profile;
            Assert.Equal(FactoryPresets.Universal, p.Sound.Id);
            Assert.Equal(100, p.Hardware.SurroundFill);
            Assert.Equal("5.0", RoomLayout.Describe(p));
            Assert.All(p.Hardware.Devices, d => Assert.Empty(d.Trims));
            _ = new HomeCinemaEngine(p, 48000, ChannelLayout.Surround71);
        }

        [Fact]
        public void MutatingTheWizardPreviewCannotChangeSavedTrims()
        {
            var p = Speakers.Build(Hardware(8));
            p.Hardware.Devices[0].Trim(2).DelayMs = 12;
            var draft = p.Hardware.Clone();
            draft.Devices[0].Trim(2).DelayMs = 17;
            var preview = Speakers.Build(draft, p);
            Assert.Equal(17, preview.Hardware.Devices[0].Trim(2).DelayMs);
            preview.Hardware.Devices[0].Trim(2).DelayMs = 99;
            Assert.Equal(17, draft.Devices[0].Trim(2).DelayMs);
            Assert.Equal(12, p.Hardware.Devices[0].Trim(2).DelayMs);
        }

        [Theory]
        [InlineData(true, "5.0")]
        [InlineData(false, "5.0")]
        [InlineData(true, "5.1")]
        [InlineData(false, "5.1")]
        public void QuadAndTvKeepSatellitesTogetherRegardlessOfMaster(bool tvFirst, string layout)
        {
            var hardware = tvFirst ? Hardware(2, 4) : Hardware(4, 2);
            RoomLayout.Assign(hardware, layout);
            var quad = hardware.Devices.Single(d => d.Channels == 4);
            var pair = hardware.Devices.Single(d => d.Channels == 2);
            Assert.Equal<string>(["FL", "FR", "BL", "BR"], quad.Assignments);
            Assert.Equal(new[] { "FC", layout == "5.0" ? "FC" : "LFE" }, pair.Assignments);
            var profile = Speakers.Build(hardware);
            Assert.Equal(layout, RoomLayout.Describe(profile));
            Assert.Equal(layout == "5.0", profile.Bass.SharedHardwareSubwoofer);
            if (layout == "5.0")
                Assert.Equal(2, profile.Routing.Links.Count(l => l.From == "FC" && l.To.StartsWith(pair.Key + ":", StringComparison.Ordinal)));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public void SilentChannelCannotBorrowTheFollowingSweep(int silent)
        {
            var hw = Hardware(8);
            hw.Devices[0].LatencyMs = 45;
            var cal = new LatencyCalibration(hw, 48000, 0, perChannel: true);
            var data = new float[cal.TotalFrames * 8];
            cal.Fill(new[] { data }, cal.TotalFrames);
            var mic = new float[cal.TotalFrames];
            for (int i = 0; i < mic.Length; i++)
                for (int c = 0; c < 8; c++)
                    if (c != silent) mic[i] += data[8 * i + c];
            cal.Record(mic, mic.Length, 1);
            var result = cal.Analyze();
            Assert.False(result[silent].Heard, "confidence " + result[silent].Confidence);
            Assert.Equal(7, result.Count(x => x.Heard));
            Assert.False(cal.Apply(hw, result));
            Assert.Equal(45, hw.Devices[0].LatencyMs);
        }

        [Fact]
        public void CalibrationRejectsATruncatedRecordingButAcceptsALateInvertedSweep()
        {
            var hw = Hardware(1);
            var cal = new LatencyCalibration(hw, 48000, 0);
            var signal = new float[cal.TotalFrames];
            cal.Fill(new[] { signal }, signal.Length);
            var mic = new float[signal.Length + 57600];
            for (int i = 0; i < signal.Length; i++) mic[i + 57600] = -0.01f * signal[i];
            int cut = 57600 + cal.ScheduledFrame(0) + 12000;
            cal.Record(mic, cut, 1);
            Assert.False(cal.Analyze().Single().Heard);
            cal.Record(mic.Skip(cut).ToArray(), mic.Length - cut, 1);
            Assert.True(cal.Analyze().Single().Heard);
        }

        [Theory]
        [InlineData(8, 0, "7.0", "FL FR FC - BL BR SL SR")]
        [InlineData(8, 0, "2.1", "FL FR - LFE - - - -")]
        [InlineData(6, 0x60f, "4.0", "FL FR - - SL SR")]
        [InlineData(6, 0x3f, "5.1", "FL FR FC LFE BL BR")]
        public void SmallerRoomUsesPhysicalSlotsWithoutSendingSurroundsToTheSub(int channels, int mask, string layout, string order)
        {
            var hw = Hardware(channels);
            hw.Devices[0].ReportedMask = mask;
            RoomLayout.Assign(hw, layout);
            Assert.Equal(order, string.Join(" ", hw.Devices[0].Assignments));
        }

        [Theory]
        [InlineData(0x3f, "FL FR FC LFE BL BR", "SL SR")]
        [InlineData(0x60f, "FL FR FC LFE SL SR", "BL BR")]
        public void StereoMasterDoesNotShiftCentreAndSubOnSixChannelCard(int mask, string card, string pair)
        {
            var hw = Hardware(2, 6);
            var master = hw.Devices[0];
            hw.Devices[1].ReportedMask = mask;
            RoomLayout.Assign(hw, "7.1");
            Assert.Same(master, hw.Devices[0]);
            Assert.Equal(card, string.Join(" ", hw.Devices[1].Assignments));
            Assert.Equal(pair, string.Join(" ", master.Assignments));
        }

        [Theory]
        [InlineData(SpeakerScheme.Center, "- - FC - - - - -")]
        [InlineData(SpeakerScheme.StereoSub, "FL FR - LFE - - - -")]
        [InlineData(SpeakerScheme.Rear, "- - - - - - SL SR")]
        [InlineData(SpeakerScheme.Quad, "FL FR - - BL BR - -")]
        public void DevicePresetsUseTheSamePhysicalPositionsAsTheRoom(SpeakerScheme scheme, string order)
        {
            var d = Hardware(8).Devices[0];
            d.ReportedMask = 0x63f;
            Assert.Equal(order, string.Join(" ", RoomLayout.ForDevice(d, scheme)));
            Assert.Equal(8, d.Assignments.Count(x => x != "-"));
        }

        [Theory]
        [InlineData("order")]
        [InlineData("endpoint")]
        [InlineData("mask")]
        [InlineData("roles")]
        public void MeasurementCannotFollowAChangedOutput(string change)
        {
            var hw = Hardware(2, 2);
            var cal = new LatencyCalibration(hw, 48000, 30, perChannel: true);
            var results = Enumerable.Range(0, 4).Select(i => new DeviceLatencyResult
                { Device = i / 2, Channel = i % 2, Heard = true, LatencyMs = i * 12 }).ToArray();
            Assert.True(cal.Apply(hw.Clone(), results));
            switch (change)
            {
                case "order": hw.Devices.Reverse(); break;
                case "endpoint": hw.Devices[1].EndpointId = "another"; break;
                case "mask": hw.Devices[1].ReportedMask = 0x30; break;
                case "roles": hw.Devices[1].Assignments.Reverse(); break;
            }
            Assert.False(cal.Apply(hw, results));
            Assert.All(hw.Devices, d => { Assert.Equal(0, d.LatencyMs); Assert.Empty(d.Trims); });
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void SharedCentreShowsTheLoudestAvailableUnmutedChannel(bool activeFirst)
        {
            var level = new SpeakerLevel();
            if (activeFirst) level.Observe(-25, false, false);
            level.Observe(-2, false, true);
            level.Observe(-3, true, false);
            if (!activeFirst) level.Observe(-25, false, false);
            level.Observe(-41, false, false);
            Assert.False(level.Muted);
            Assert.False(level.Missing);
            Assert.Equal(-25, level.Db);
        }

        [Fact]
        public void MissingCentreAndMutedCentreHaveDistinctStates()
        {
            var level = new SpeakerLevel();
            Assert.False(level.Missing);
            level.Observe(-10, false, true);
            Assert.True(level.Missing);
            Assert.False(level.Muted);
            level.Observe(-12, true, false);
            Assert.False(level.Missing);
            Assert.True(level.Muted);
            Assert.Equal(-90, level.Db);
        }

        [Theory]
        [InlineData(-1, 1)]
        [InlineData(0, -1)]
        [InlineData(-2, -1)]
        [InlineData(1, 0)]
        [InlineData(0, 2)]
        [InlineData(0, 1)]
        public void InvalidSoloNeverTurnsIntoAnEmptyOrFullTest(int device, int channel)
        {
            var hw = Hardware(2);
            hw.Devices[0].Assignments[1] = "-";
            Assert.ThrowsAny<ArgumentException>(() => new ChannelTest(hw, 48000, device: device, channel: channel));
        }

        [Fact]
        public void ChannelTestValidatesAllOutputsBeforeChangingAnySamples()
        {
            var signal = new ChannelTest(Hardware(2, 2), 48000);
            var data = new[] { new[] { 1f, 1f }, new float[1] };
            Assert.ThrowsAny<ArgumentException>(() => signal.Fill(data, 1));
            Assert.Equal<float>([1f, 1f], data[0]);
            Assert.Equal((0, 0), signal.Current);
        }

        static HardwareProfile QuadAndPair(int mask, bool pairFirst)
        {
            var hw = pairFirst ? Hardware(2, 4) : Hardware(4, 2);
            hw.Devices.Single(d => d.Channels == 4).ReportedMask = mask;
            return hw;
        }

        public static TheoryData<int, bool, string, string, string> LfeQuadRooms()
        {
            var data = new TheoryData<int, bool, string, string, string>();
            foreach (var (mask, quad, pair) in new[]
            {
                (0x0F, "FL FR FC LFE", "SL SR"), (0x10B, "FL FR LFE FC", "SL SR"),
                (0x3C, "FC LFE BL BR", "FL FR"), (0x60C, "FC LFE SL SR", "FL FR")
            })
                foreach (bool pairFirst in new[] { false, true })
                {
                    data.Add(mask, pairFirst, "5.0", quad.Replace("LFE", "-"), pair);
                    data.Add(mask, pairFirst, "5.1", quad, pair);
                }
            return data;
        }

        [Theory]
        [MemberData(nameof(LfeQuadRooms))]
        public void ReportedSubwooferSlotNeverReceivesASatellite(
            int mask, bool pairFirst, string room, string quadRoles, string pairRoles)
        {
            var hw = QuadAndPair(mask, pairFirst);
            var order = hw.Devices.ToList();
            RoomLayout.Assign(hw, room);
            Assert.Equal(order, hw.Devices);
            var quad = hw.Devices.Single(d => d.Channels == 4);
            var pair = hw.Devices.Single(d => d.Channels == 2);
            Assert.Equal(quadRoles.Split(' '), quad.Assignments);
            Assert.Equal(pairRoles.Split(' '), pair.Assignments);

            var profile = Speakers.Build(hw);
            Assert.Equal(room, RoomLayout.Describe(profile));
            var engine = new HomeCinemaEngine(profile, 48000, ChannelLayout.Stereo);
            var input = Enumerable.Range(0, 9600).Select(i => (float)(0.25 * Math.Sin(i * (i % 2 == 0 ? 0.01 : 0.013)))).ToArray();
            var outputs = hw.Devices.Select(d => new float[d.Channels * 4800]).ToArray();
            for (int i = 0; i < 4; i++) engine.Process(input, 4800, outputs);
            for (int d = 0; d < hw.Devices.Count; d++)
                for (int c = 0; c < hw.Devices[d].Channels; c++)
                {
                    bool sounds = outputs[d].Where((_, i) => i % hw.Devices[d].Channels == c).Any(x => x != 0);
                    Assert.Equal(hw.Devices[d].Assignments[c] != "-", sounds);
                }
        }

        [Theory]
        [InlineData(0, false, "5.0", "FC FC")]
        [InlineData(0, true, "5.1", "FC LFE")]
        [InlineData(0x33, false, "5.1", "FC LFE")]
        [InlineData(0x33, true, "5.0", "FC FC")]
        public void QuadWithoutReportedSubwooferKeepsFourSatellites(int mask, bool pairFirst, string room, string pairRoles)
        {
            var hw = QuadAndPair(mask, pairFirst);
            RoomLayout.Assign(hw, room);
            Assert.Equal("FL FR BL BR".Split(' '), hw.Devices.Single(d => d.Channels == 4).Assignments);
            Assert.Equal(pairRoles.Split(' '), hw.Devices.Single(d => d.Channels == 2).Assignments);
        }
    }
}
