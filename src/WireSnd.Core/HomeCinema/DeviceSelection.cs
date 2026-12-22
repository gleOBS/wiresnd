using System;
using System.Collections.Generic;
using System.Linq;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>Accepted endpoint choices, separate from the profile until playback starts.</summary>
    public sealed class DeviceSelection
    {
        readonly Dictionary<string, (string Id, int Mask)> outputs = new Dictionary<string, (string Id, int Mask)>(StringComparer.Ordinal);
        public string Source { get; set; }
        public string Microphone { get; set; }

        public DeviceSelection(HardwareProfile hardware)
        {
            Source = hardware.CaptureEndpointId;
            foreach (var device in hardware.Devices) outputs[device.Key] = (device.EndpointId, device.ReportedMask);
        }

        // Wizard comparisons must use the accepted endpoints too. Otherwise changing
        // an endpoint alone can rebuild a custom graph when confirming the wizard.
        public HomeCinemaProfile Preview(HomeCinemaProfile profile)
        {
            var hardware = profile.Hardware.Clone();
            hardware.CaptureEndpointId = Source;
            foreach (var device in hardware.Devices)
            {
                string id = Output(device);
                if (device.EndpointId != id) device.Verified = false;
                device.EndpointId = id;
                if (device.ReportedMask == 0) device.ReportedMask = outputs[device.Key].Mask;
            }
            return new HomeCinemaProfile
            {
                Name = profile.Name, Hardware = hardware, Sound = profile.Sound.Clone(),
                Routing = profile.Routing.Clone(), Bass = profile.Bass?.Clone(),
                LimiterThresholdDbfs = profile.LimiterThresholdDbfs
            };
        }

        public string Output(OutputDevice device) => outputs[device.Key].Id;

        // Pass the previous description only for the same endpoint and channel count.
        public static int KnownMask(OutputDevice previous, uint reported) =>
            reported != 0 ? (int)reported : previous?.ReportedMask ?? 0;

        public bool TrySelect(OutputDevice device, string id, Func<string, (int Channels, uint Mask)> inspect)
        {
            var format = inspect(id);
            if (RoomLayout.FormatChanged(device, format.Channels, format.Mask)) return false;
            var previous = outputs[device.Key];
            // Missing format information is not evidence that a known layout changed.
            // Do not carry the old endpoint's inferred mask to a different device.
            int mask = (int)format.Mask;
            if (previous.Id == id && previous.Mask != 0)
            {
                if (mask != 0 && mask != previous.Mask) return false;
                mask = previous.Mask;
            }
            outputs[device.Key] = (id, mask);
            return true;
        }

        public static T Resolve<T>(IEnumerable<T> devices, Func<T, string> key, string id) where T : class =>
            string.IsNullOrEmpty(id) ? null : devices.FirstOrDefault(item => key(item) == id);
    }
}
