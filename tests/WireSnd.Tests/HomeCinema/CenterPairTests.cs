using System;
using System.Linq;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    /// <summary>A stereo TV as the centre: two speakers, a stereo width of their own, and the "5.1" trap that gives one to LFE.</summary>
    public class CenterPairTests
    {
        const double Fs = 48000;

        static OutputDevice Device(string key, params string[] roles) => new OutputDevice
        {
            Key = key, Name = key, EndpointId = key, Channels = roles.Length, Assignments = roles.ToList()
        };

        static HardwareProfile Room(params string[] tv) => new HardwareProfile
        {
            CaptureEndpointId = "source", Devices = { Device("box", "FL", "FR", "BL", "BR"), Device("tv", tv) }
        };

        static HomeCinemaProfile Profile(int stereo)
        {
            var p = Speakers.Build(Room("FC", "FC"));
            p.Hardware.CenterStereo = stereo;
            return p;
        }

        /// <summary>RMS of the box and TV channels while one channel of a real 5.1 source plays a tone.</summary>
        static double[][] Play(HomeCinemaProfile p, int source, double hz = 1000, double amplitude = 0.1)
        {
            var engine = new HomeCinemaEngine(p, Fs, ChannelLayout.Surround51Back);
            const int frames = 24000;
            var input = new float[frames * 6];
            for (int i = 0; i < frames; i++)
            {
                input[i * 6 + source] = (float)(amplitude * Math.Sin(2 * Math.PI * hz * i / Fs));
                // something in the rear, so that the source is not taken for plain stereo
                input[i * 6 + 4] += (float)(0.001 * Math.Sin(2 * Math.PI * 3000 * i / Fs));
            }
            var output = new[] { new float[frames * 4], new float[frames * 2] };
            engine.Process(input, frames, output);
            return output.Select((buffer, d) => Enumerable.Range(0, d == 0 ? 4 : 2).Select(c =>
            {
                double sum = 0;
                int ch = d == 0 ? 4 : 2;
                for (int i = frames / 2; i < frames; i++) sum += buffer[i * ch + c] * (double)buffer[i * ch + c];
                return Math.Sqrt(2 * sum / (frames / 2)) / amplitude;
            }).ToArray()).ToArray();
        }

        [Fact]
        public void ZeroWidthKeepsTheSameCenterOnBothSpeakers()
        {
            foreach (int front in new[] { 0, 1 })
            {
                var tv = Play(Profile(0), front)[1];
                Assert.True(tv[0] < 1e-3 && tv[1] < 1e-3);
            }
        }

        [Theory]
        [InlineData(50, 0.3536)]
        [InlineData(100, 0.7071)]
        public void WidthPutsEachFrontOnItsOwnSideOfTheTv(int stereo, double expected)
        {
            var left = Play(Profile(stereo), 0);
            Assert.InRange(left[1][0], expected * 0.97, expected * 1.03);
            Assert.True(left[1][1] < 1e-3);
            var right = Play(Profile(stereo), 1);
            Assert.InRange(right[1][1], expected * 0.97, expected * 1.03);
            Assert.True(right[1][0] < 1e-3);
            Assert.InRange(left[0][0], 0.98, 1.02);   // the front speakers keep their own sound
        }

        [Fact]
        public void TheVoiceStaysInTheMiddleAndAtItsLevel()
        {
            var plain = Play(Profile(0), 2);
            var wide = Play(Profile(100), 2);
            Assert.Equal(plain[1][0], wide[1][0], 6);
            Assert.Equal(wide[1][0], wide[1][1], 6);
            Assert.InRange(wide[1][0], 0.69, 0.72);
        }

        [Fact]
        public void TvSpeakersGetNoAddedBass()
        {
            Assert.True(Play(Profile(100), 0, 40)[1][0] < 0.08);
        }

        [Fact]
        public void DirectModeAndASingleCenterIgnoreTheWidth()
        {
            var direct = Profile(100);
            direct.Sound = FactoryPresets.Get("pure-direct");
            Assert.True(Play(direct, 0)[1][0] < 1e-3);

            var single = Speakers.Build(Room("FC", "-"));
            single.Hardware.CenterStereo = 100;
            Assert.True(Play(single, 0)[1][0] < 1e-3);
        }

        [Fact]
        public void LoudCorrelatedSoundStaysUnderTheLimiter()
        {
            var p = Profile(100);
            var engine = new HomeCinemaEngine(p, Fs, ChannelLayout.Stereo);
            const int frames = 24000;
            var input = new float[frames * 2];
            for (int i = 0; i < input.Length; i++) input[i] = (float)Math.Sin(2 * Math.PI * 700 * (i / 2) / Fs);
            var output = new[] { new float[frames * 4], new float[frames * 2] };
            engine.Process(input, frames, output);
            double limit = Math.Pow(10, p.LimiterThresholdDbfs / 20) + 1e-6;
            Assert.All(output, buffer => Assert.True(buffer.Max(x => Math.Abs(x)) <= limit));
        }

        [Fact]
        public void NewPairStartsWithStereoAndASavedOneIsNotChanged()
        {
            Assert.Equal(Speakers.DefaultCenterStereo, Speakers.Build(Room("FC", "FC")).Hardware.CenterStereo);
            Assert.Equal(0, Speakers.Build(Room("FC", "LFE")).Hardware.CenterStereo);

            var saved = Profile(0);
            Assert.Equal(0, Speakers.Build(saved.Hardware.Clone(), saved).Hardware.CenterStereo);
            var moved = saved.Hardware.Clone();
            moved.Devices[0].Assignments = ["FL", "FR", "SL", "SR"];
            Assert.Equal(0, Speakers.Build(moved, saved).Hardware.CenterStereo);
        }

        [Fact]
        public void WidthIsSavedOnlyWhenSet()
        {
            Assert.DoesNotContain("centerStereo", ProfileJson.Write(Profile(0)), StringComparison.Ordinal);
            var back = ProfileJson.Read(ProfileJson.Write(Profile(35)));
            Assert.Empty(back.Errors);
            Assert.Empty(back.Warnings);
            Assert.Equal(35, back.Profile.Hardware.CenterStereo);
            Assert.Throws<ArgumentException>(() => new HomeCinemaEngine(Profile(101), Fs, ChannelLayout.Stereo));
            Assert.Throws<ArgumentException>(() => new HomeCinemaEngine(Profile(-1), Fs, ChannelLayout.Stereo));
        }

        [Fact]
        public void LayoutWithLfeOnTheTvIsRepairedWithoutLosingLevels()
        {
            var room = Room("FC", "FC");
            RoomLayout.Assign(room, "5.1");
            var p = Speakers.Build(room);
            Assert.True(Speakers.CenterOnOneSpeaker(p.Hardware.Devices[1].Assignments));
            Assert.True(Play(p, 2)[1][1] < 1e-3);   // the reported fault: only one speaker of the TV plays the centre
            p.Hardware.Devices[1].LatencyMs = 70;
            p.Hardware.Devices[1].Trim(0).GainDb = -3;
            p.Hardware.DialogDb = 2;

            var repaired = Speakers.CenterOnBothSpeakers(p, 1);
            Assert.Equal<string>(["FC", "FC"], repaired.Hardware.Devices[1].Assignments);
            Assert.Equal(70, repaired.Hardware.Devices[1].LatencyMs);
            Assert.Equal(-3, repaired.Hardware.Devices[1].Trim(0).GainDb);
            Assert.Equal(2, repaired.Hardware.DialogDb);
            Assert.Equal(Speakers.DefaultCenterStereo, repaired.Hardware.CenterStereo);
            Assert.True(repaired.Bass.SharedHardwareSubwoofer);
            Assert.True(Play(repaired, 3, 50)[0][0] > 0.3);   // LFE now reaches the front pair
            Assert.Equal("LFE", p.Hardware.Devices[1].Assignments[1]);
            Assert.Throws<ArgumentException>(() => Speakers.CenterOnBothSpeakers(repaired, 1));
        }

        [Theory]
        [InlineData(0, 0)]
        [InlineData(50, 0.25)]
        [InlineData(100, 0.5)]
        public void LfeIsAddedToTheRearsAndTheFrontsKeepTheirs(int percent, double expected)
        {
            var p = Profile(0);
            Assert.True(BassManagement.CanFeedRears(p));
            Assert.Equal(0, BassManagement.RearShare(p));
            double front = Play(p, 3, 50)[0][0];
            BassManagement.SetRearShare(p, percent);
            Assert.Equal(percent, BassManagement.RearShare(p));

            var back = ProfileJson.Read(ProfileJson.Write(p)).Profile;
            Assert.Equal(percent, BassManagement.RearShare(back));
            var levels = Play(back, 3, 50);
            Assert.Equal(front, levels[0][0], 6);
            foreach (int rear in new[] { 2, 3 }) Assert.InRange(levels[0][rear], expected * 0.95, expected * 1.05 + 0.02);
            Assert.True(levels[1][0] < 0.02 && levels[1][1] < 0.02);   // never on the TV
            Assert.True(Play(back, 3, 1000)[0][2] < 0.02);

            BassManagement.SetRearShare(p, 0);
            Assert.Equal(2, p.Bass.Destinations.Count);
            Assert.Equal(0, BassManagement.RearShare(p));
        }

        [Theory]
        [InlineData("BASS")]
        [InlineData("LFE")]
        public void RearShareDoesNotDoubleAManualBassFeed(string from)
        {
            var p = DefaultProfiles.OwnerSetup();
            var link = p.Routing.Send(from, "rl:2", -6);
            link.DelayMs = 3;
            string before = ProfileJson.Write(p);
            double level = Play(p, 3, 50)[0][2];
            Assert.True(level > 0.1);
            BassManagement.SetRearShare(p, 100);
            Assert.Equal(level, Play(p, 3, 50)[0][2], 6);
            Assert.False(BassManagement.CanFeedRears(p));
            Assert.Equal(before, ProfileJson.Write(p));
            p.Routing.Links.Remove(link);
            Assert.True(BassManagement.CanFeedRears(p));
        }

        [Fact]
        public void RearLfeNeedsRearsAndASharedSubwoofer()
        {
            Assert.True(BassManagement.CanFeedRears(DefaultProfiles.OwnerSetup()));
            var separate = Speakers.Build(Room("FC", "LFE"));
            Assert.False(BassManagement.CanFeedRears(separate));
            BassManagement.SetRearShare(separate, 100);
            Assert.Single(separate.Bass.Destinations);
            var front = new HardwareProfile { CaptureEndpointId = "source", Devices = { Device("box", "FL", "FR") } };
            Assert.False(BassManagement.CanFeedRears(Speakers.Build(front)));
        }

        [Fact]
        public void LayoutsThatMakeTheTvASubwooferAreNotOffered()
        {
            var offered = RoomLayout.Offered(Room("FC", "FC"));
            Assert.Contains("5.0", offered);
            Assert.DoesNotContain("5.1", offered);

            var one = new HardwareProfile { CaptureEndpointId = "source", Devices = { Device("box", "FL", "FR", "FC", "LFE", "SL", "SR") } };
            Assert.Contains("5.1", RoomLayout.Offered(one));
            var jacks = new HardwareProfile
            {
                CaptureEndpointId = "source", Devices = { Device("a", "FL", "FR"), Device("b", "SL", "SR"), Device("c", "FC", "LFE") }
            };
            Assert.Contains("5.1", RoomLayout.Offered(jacks));
        }

        [Theory]
        [InlineData(0, 0)]
        [InlineData(50, 0.5)]
        [InlineData(100, 1)]
        public void StereoBassReachesTheRearsOnlyWhenAsked(int percent, double expected)
        {
            var p = Profile(0);
            p.Hardware.StereoRearBass = percent;
            string json = ProfileJson.Write(p);
            Assert.Equal(percent > 0, json.Contains("stereoRearBass", StringComparison.Ordinal));
            p = ProfileJson.Read(json).Profile;
            Assert.Equal(percent, p.Hardware.StereoRearBass);
            foreach (var layout in new[] { ChannelLayout.Stereo, ChannelLayout.Surround51Back })
            {
                var bass = PlayStereo(p, layout, 45);
                Assert.InRange(bass[0], 0.95, 1.05);                         // the front keeps its own
                Assert.InRange(bass[2], expected * 0.9 - 0.01, expected * 1.05 + 0.11);
                Assert.True(PlayStereo(p, layout, 2000)[2] < PlayStereo(Profile(0), layout, 2000)[2] + 0.02);
            }
            // a real 5.1 track has LFE of its own and is left alone
            Assert.Equal(Play(Profile(0), 0, 45)[0][2], Play(p, 0, 45)[0][2], 6);
        }

        /// <summary>RMS of the box channels, relative to the input, while the left channel alone plays a tone for two seconds.</summary>
        static double[] PlayStereo(HomeCinemaProfile p, ChannelLayout layout, double hz)
        {
            var engine = new HomeCinemaEngine(p, Fs, layout);
            const int frames = 96000, tail = 24000;
            int ch = layout.Count;
            var input = new float[frames * ch];
            for (int i = 0; i < frames; i++) input[i * ch] = (float)(0.1 * Math.Sin(2 * Math.PI * hz * i / Fs));
            var output = new[] { new float[frames * 4], new float[frames * 2] };
            engine.Process(input, frames, output);
            return Enumerable.Range(0, 4).Select(c =>
            {
                double sum = 0;
                for (int i = frames - tail; i < frames; i++) sum += output[0][i * 4 + c] * (double)output[0][i * 4 + c];
                return Math.Sqrt(2 * sum / tail) / 0.1;
            }).ToArray();
        }

        [Fact]
        public void PairIsOneDeviceWithTwoSpeakersOfARole()
        {
            var map = SpeakerSelection.Build(Profile(0));
            Assert.Equal((4, 5), map.Pair(4));
            Assert.Equal((4, 5), map.Pair(5));
            Assert.Null(map.Pair(0));
            Assert.Null(map.Pair(-1));
            Assert.Null(map.Pair(6));

            var apart = new HardwareProfile { CaptureEndpointId = "source", Devices = { Device("a", "FL", "FC"), Device("b", "FR", "FC") } };
            Assert.Null(SpeakerSelection.Build(Speakers.Build(apart)).Pair(1));

            // one more centre elsewhere does not hide the pair of the TV
            var extra = Room("FC", "FC");
            extra.Devices.Add(Device("mono", "FC"));
            map = SpeakerSelection.Build(Speakers.Build(extra));
            Assert.Equal((4, 5), map.Pair(5));
            Assert.Null(map.Pair(6));
        }

        [Fact]
        public void PairTestPlaysLeftThenRight()
        {
            var test = new ChannelTest(Profile(0).Hardware, 1000, burstSeconds: 0.1, gapSeconds: 0.05, device: 1, channel: 0, secondChannel: 1);
            var data = new[] { new float[150 * 4], new float[150 * 2] };
            foreach (int side in new[] { 0, 1 })
            {
                Assert.Equal((1, side), test.Current);
                test.Fill(data, 150);
                Assert.True(Enumerable.Range(0, 150).Max(i => Math.Abs(data[1][i * 2 + side])) > 0.01);
                Assert.True(Enumerable.Range(0, 150).All(i => data[1][i * 2 + 1 - side] == 0));
                Assert.All(data[0], x => Assert.Equal(0, x));
            }
            Assert.True(test.Done);
            Assert.Throws<ArgumentException>(() => new ChannelTest(Profile(0).Hardware, 1000, secondChannel: 1));
        }
    }
}
