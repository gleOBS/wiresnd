using System;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    public class DeviceSelectionTests
    {
        [Fact]
        public void OnlyAcceptedEndpointsSurviveFailureDisappearanceAndReordering()
        {
            var hardware = new HardwareProfile { CaptureEndpointId = "saved" };
            var device = new OutputDevice { Key = "pair", EndpointId = "A", Channels = 2, ReportedMask = 3 };
            hardware.Devices.Add(device);
            var draft = new DeviceSelection(hardware) { Source = "source", Microphone = "mic" };
            Assert.True(draft.TrySelect(device, "B", _ => (2, 3u)));
            Assert.False(draft.TrySelect(device, "C", _ => (2, 12u)));
            Assert.False(draft.TrySelect(device, "C", _ => (6, 0u)));
            Assert.Throws<InvalidOperationException>(() => draft.TrySelect(device, "C", _ => throw new InvalidOperationException()));
            Assert.Equal("B", draft.Output(device));
            Assert.Equal("A", device.EndpointId);
            Assert.Equal("saved", hardware.CaptureEndpointId);
            var a = new { Id = "A", Name = "Same" };
            var b = new { Id = "B", Name = "Same" };
            Assert.Null(DeviceSelection.Resolve(new[] { a }, x => x.Id, draft.Output(device)));
            Assert.Same(b, DeviceSelection.Resolve(new[] { b, a }, x => x.Id, draft.Output(device)));
            Assert.Same(b, DeviceSelection.Resolve(new[] { a, b }, x => x.Id, draft.Output(device)));
            Assert.Null(DeviceSelection.Resolve(Array.Empty<string>(), x => x, draft.Source));
            Assert.Null(DeviceSelection.Resolve(new[] { "default" }, x => x, draft.Microphone));
        }
    }
}
