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
    }
}
