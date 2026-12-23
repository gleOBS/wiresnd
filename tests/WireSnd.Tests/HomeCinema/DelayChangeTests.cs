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

        /// <summary>Half of the speakers moved: the later half is the suspicious one, and the whole jump counts.</summary>
        [Fact]
        public void AnEvenSplitDoesNotHideHalfOfTheJump()
        {
            HardwareProfile Quad(double latency, params double[] trims)
            {
                var hw = Room(latency, trims, 0);
                hw.Devices.RemoveAt(1);
                return hw;
            }
            var before = Quad(3, 0, 0, 3, 3);    // the fronts are 3 ms farther
            var after = Quad(3, 3, 3, 0, 0);     // the rears are heard 6 ms later than they were
            Assert.True(DelayChange.NeedsQuestion(before, after));
            Assert.Equal([2, 3], DelayChange.Compare(before, after).Where(x => x.Moved).Select(x => x.Channel));
        }

        [Fact]
        public void WithOneChannelPerDeviceTheWrongDeviceIsNamed()
        {
            // the card's only sweep was heard 8 ms late, which shows as an earlier TV
            var after = Room(0, [0, 0, 0, 0], 65.4);
            var before = Room(0, [0, 0, 0, 0], 73.4);
            Assert.True(DelayChange.NeedsQuestion(before, after, perChannel: false));
            Assert.All(DelayChange.Compare(before, after, perChannel: false), x => Assert.Equal(x.Device == 0, x.Moved));
        }

        [Fact]
        public void EveryoneLaterByTheSameIsNoChange() =>
            Assert.False(DelayChange.NeedsQuestion(Good(), Room(5, [1.6, 1.7, 0, 0.1], 78.4)));

        [Theory]
        [InlineData(7, false)]
        [InlineData(6.9, true)]
        public void ASpeakerMayMoveThreeMilliseconds(double trim, bool asked)
        {
            HardwareProfile before = Room(10, [10, 10, 10, 10], 73), after = Room(10, [10, 10, trim, 10], 73);
            Assert.Equal(asked, DelayChange.NeedsQuestion(before, after));
            Assert.Equal(asked, DelayChange.NeedsQuestion(after, before));   // earlier counts as well
        }

        [Theory]
        [InlineData(5, false)]
        [InlineData(4.9, true)]
        public void AFirstResultMaySpreadFiveMilliseconds(double trim, bool asked) =>
            Assert.Equal(asked, DelayChange.NeedsQuestion(Room(0, [0, 0, 0, 0], 0), Room(10, [10, 10, trim, 10], 73)));

        [Fact]
        public void ASubwooferAndAnUnusedChannelDoNotCountAsSpread()
        {
            foreach (string role in new[] { "LFE", "-" })
            {
                HardwareProfile before = Room(0, [0, 0, 0, 0], 0), after = Room(8, [8, 8, 8, 0], 73);
                foreach (var hw in new[] { before, after }) hw.Devices[0].Assignments = ["FL", "FR", "SL", role];
                Assert.False(DelayChange.NeedsQuestion(before, after));
                Assert.Equal(role == "-" ? 5 : 6, DelayChange.Compare(before, after).Count);
            }
        }

        [Fact]
        public void DifferSeesDelaysOnly()
        {
            var other = Good();
            other.Devices[0].Trim(0).GainDb = -2;
            Assert.False(DelayChange.Differ(Good(), other));
            other.Devices[0].Trim(3).DelayMs = 0.2;
            Assert.True(DelayChange.Differ(Good(), other));
        }

        [Fact]
        public void RestoringFromAProfileWithoutChannelDelaysClearsThem()
        {
            var from = DefaultProfiles.OwnerSetup().Hardware;
            foreach (var d in from.Devices) d.Trims.Clear();
            var now = Good();
            Assert.True(DelayChange.Copy(from, now));
            Assert.All(now.Devices[0].Trims, t => Assert.Equal(0, t.DelayMs));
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
