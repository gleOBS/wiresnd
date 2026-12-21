using System;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    public class DeviceSelectionTests
    {
        [Fact]
        public void WizardUsesAcceptedEndpointsWithoutChangingLegacyRoutesOrSavedValues()
        {
            var saved = DefaultProfiles.OwnerSetup();
            var old = saved.Hardware.Devices[1];
            old.Verified = true;
            string before = ProfileJson.Write(saved);
            var choices = new DeviceSelection(saved.Hardware) { Source = "new-source" };
            Assert.True(choices.TrySelect(old, "new-output", _ => (2, 0u)));
            var preview = choices.Preview(saved);
            Assert.False(preview.Hardware.Devices[1].Verified);
            var draft = preview.Hardware.Clone();
            foreach (var device in draft.Devices)
                device.Assignments = Speakers.Describe(preview, device);
            draft.Devices[0].EndpointId = preview.Hardware.Devices[0].EndpointId = "other";
            var result = Speakers.Build(draft, preview);
            Assert.Equal("new-output", result.Hardware.Devices[1].EndpointId);
            Assert.Equal("new-source", result.Hardware.CaptureEndpointId);
            Assert.NotSame(saved.Routing, result.Routing);
            result.Hardware = saved.Hardware;
            Assert.Equal(before, ProfileJson.Write(result));
            Assert.Equal(before, ProfileJson.Write(saved));
        }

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
            Assert.Null(DeviceSelection.Resolve(new[] { new { Id = "default" } }, x => x.Id, draft.Microphone));
        }
    }
}
