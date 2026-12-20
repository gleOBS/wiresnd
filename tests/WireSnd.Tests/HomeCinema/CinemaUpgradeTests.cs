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
    }
}
