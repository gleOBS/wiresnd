using System.Linq;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    public class DelayChangeTests
    {
        static HardwareProfile Room(double latency, double[] trims, double tv)
        {
            var hw = DefaultProfiles.OwnerSetup().Hardware;
            hw.Devices[0].LatencyMs = latency;
            for (int c = 0; c < trims.Length; c++) hw.Devices[0].Trim(c).DelayMs = trims[c];
            hw.Devices[1].LatencyMs = tv;
            return hw;
        }

        static HardwareProfile Good() => Room(0, [1.6, 1.7, 0, 0.1], 73.4);

        /// <summary>The owner's PC, 2026-12-23: the chair hid the rears from the microphone. The fields then showed 8.1 ms at
        /// the fronts, although it was the rears that were heard late.</summary>
        [Fact]
        public void RearsHeardThroughAReflectionAreAskedAboutAndNamed()
        {
            var bad = Room(8.1, [8.1, 8.1, 0, 0], 72.7);
            Assert.True(DelayChange.NeedsQuestion(Good(), bad));
            var moved = DelayChange.Compare(Good(), bad).Where(x => x.Moved).ToList();
            Assert.Equal([2, 3], moved.Select(x => x.Channel));
            Assert.All(moved, x => Assert.Equal(0, x.Device));
            Assert.Equal(1.7, moved[0].BeforeMs, 1);
            Assert.Equal(8.1, moved[0].AfterMs, 1);
        }

        [Fact]
        public void ARepeatedGoodMeasurementNeedsNoQuestion()
        {
            Assert.False(DelayChange.NeedsQuestion(Good(), Room(1.6, [1.6, 1.6, 0, 0.1], 74.9)));
            Assert.False(DelayChange.NeedsQuestion(Good(), Good()));
        }

        [Fact]
        public void TheFirstMeasurementIsAskedAboutOnlyWhenOneDeviceIsSpreadWide()
        {
            Assert.False(DelayChange.NeedsQuestion(Room(0, [0, 0, 0, 0], 0), Good()));
            Assert.True(DelayChange.NeedsQuestion(Room(0, [0, 0, 0, 0], 0), Room(8.1, [8.1, 8.1, 0, 0], 72.7)));
        }

        [Fact]
        public void AWideRoomThatWasAcceptedIsNotAskedAboutAgain()
        {
            var wide = Room(8, [8, 8, 0, 0], 73);
            Assert.False(DelayChange.NeedsQuestion(wide, Room(8.3, [8.3, 8, 0, 0], 73.4)));
        }

        [Fact]
        public void RestoringCopiesDelaysAndNothingElse()
        {
            var now = Room(8.1, [8.1, 8.1, 0, 0], 72.7);
            now.Devices[0].Trim(2).GainDb = -3;
            Assert.True(DelayChange.Copy(Good(), now));
            Assert.Equal([1.6, 1.7, 0, 0.1], now.Devices[0].Trims.Select(t => t.DelayMs));
            Assert.Equal(-3, now.Devices[0].Trim(2).GainDb);
            Assert.Equal(73.4, now.Devices[1].LatencyMs);
        }

        [Fact]
        public void DelaysOfAnotherDeviceAreNotRestored()
        {
            var now = Room(8.1, [8.1, 8.1, 0, 0], 72.7);
            now.Devices[1].EndpointId = "another";
            Assert.False(DelayChange.Copy(Good(), now));
            Assert.Equal(8.1, now.Devices[0].LatencyMs);
            Assert.Empty(DelayChange.Compare(Good(), now));
        }
    }
}
