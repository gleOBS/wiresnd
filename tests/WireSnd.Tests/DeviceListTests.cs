using System.Linq;
using WireSnd.App.WinForms;
using Xunit;

namespace WireSnd.Tests
{
    public class DeviceListTests
    {
        static readonly (string, string) Default = (null, null);
        static readonly (string, string) Speakers = ("a", "Speakers");
        static readonly (string, string) Headset = ("b", "Headset");
        static readonly (string, string) Missing = ("b", "missing");

        [Fact]
        public void AddedDeviceAppearsAndTheSelectionStays()
        {
            var items = DeviceList.Items([Speakers, Headset], "a", "missing");
            Assert.Equal([Default, Speakers, Headset], items);
        }

        [Fact]
        public void RemovedSelectedDeviceStaysAsPlaceholder()
        {
            Assert.Equal([Default, Speakers, Missing], DeviceList.Items([Speakers], "b", "missing"));
        }

        [Fact]
        public void RemovedDeviceThatIsNotSelectedIsDropped()
        {
            Assert.Equal([Default, Speakers], DeviceList.Items([Speakers], "a", "missing"));
            Assert.Equal([Default, Speakers], DeviceList.Items([Speakers], null, "missing"));
            Assert.Equal([Default], DeviceList.Items([], "", "missing"));
        }

        [Fact]
        public void ReturningDeviceReplacesThePlaceholder()
        {
            var before = DeviceList.Items([Speakers], "b", "missing");
            var after = DeviceList.Items([Speakers, Headset], "b", "missing");
            Assert.False(before.SequenceEqual(after));
            Assert.Equal([Default, Speakers, Headset], after);
        }

        [Fact]
        public void UnchangedDevicesGiveAnIdenticalList()
        {
            Assert.True(DeviceList.Items([Speakers], "b", "missing").SequenceEqual(DeviceList.Items([Speakers], "b", "missing")));
            Assert.False(DeviceList.Items([Speakers], "a", "missing").SequenceEqual(DeviceList.Items([("a", "Renamed")], "a", "missing")));
        }
    }
}
