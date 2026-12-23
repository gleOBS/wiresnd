using System;
using System.Collections.Generic;
using System.Linq;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>One speaker before and after a measurement: how much later than the earliest speaker it is heard.</summary>
    public sealed class SpeakerDelay
    {
        public int Device { get; set; }
        public int Channel { get; set; }
        public double BeforeMs { get; set; }
        public double AfterMs { get; set; }
        /// <summary>The change differs from what the other speakers did, so this one deserves a look.</summary>
        public bool Moved { get; set; }
    }

    /// <summary>
    /// Compares measured delays with the saved ones. A microphone behind the back of a chair hears a reflection from the
    /// rears every time, so repeating a sweep cannot reveal it; a jump from the last good result can (2026-12-23: 8 ms).
    /// </summary>
    public static class DelayChange
    {
        /// <summary>3 ms is about one metre of air.</summary>
        public const double MovedMs = 3;
        /// <summary>Speakers of one device further apart than this (1.7 m) are worth a question even the first time.</summary>
        public const double WideSpreadMs = 5;

        public static List<SpeakerDelay> Compare(HardwareProfile before, HardwareProfile after)
        {
            var list = new List<SpeakerDelay>();
            if (!SameDevices(before, after)) return list;
            for (int d = 0; d < after.Devices.Count; d++)
                for (int c = 0; c < after.Devices[d].Channels; c++)
                    if (Used(after.Devices[d], c))
                        list.Add(new SpeakerDelay { Device = d, Channel = c, BeforeMs = Lateness(before.Devices[d], c), AfterMs = Lateness(after.Devices[d], c) });
            if (list.Count == 0) return list;
            // Only differences between speakers matter, so take out what all of them did together. The median keeps one
            // wrong speaker from making the good ones look moved.
            var shifts = list.Select(x => x.AfterMs - x.BeforeMs).OrderBy(x => x).ToList();
            double common = (shifts[(shifts.Count - 1) / 2] + shifts[shifts.Count / 2]) / 2;
            double oldest = list.Min(x => x.BeforeMs), newest = list.Min(x => x.AfterMs);
            foreach (var x in list)
            {
                x.Moved = Math.Abs(x.AfterMs - x.BeforeMs - common) > MovedMs + 0.05;   // values are rounded to 0.1 ms
                x.BeforeMs = Math.Round(x.BeforeMs - oldest, 1);
                x.AfterMs = Math.Round(x.AfterMs - newest, 1);
            }
            return list;
        }

        /// <summary>True when the measured delays should be shown to the user before they replace the saved ones.</summary>
        public static bool NeedsQuestion(HardwareProfile before, HardwareProfile after)
        {
            var list = Compare(before, after);
            if (HasDelays(before) && list.Any(x => x.Moved)) return true;
            // A subwoofer is measured less exactly and its crossover delays the sound.
            return list.Where(x => !IsSub(after.Devices[x.Device], x.Channel)).GroupBy(x => x.Device)
                .Any(g => g.Max(x => x.AfterMs) - g.Min(x => x.AfterMs) > WideSpreadMs + 0.05 &&
                    g.Max(x => x.BeforeMs) - g.Min(x => x.BeforeMs) <= WideSpreadMs + 0.05);
        }

        public static bool HasDelays(HardwareProfile hardware) =>
            hardware.Devices.Any(d => d.LatencyMs != 0 || d.Trims.Any(t => t.DelayMs != 0));

        /// <summary>Copies only the delays. Nothing changes unless every device is the same one with the same channels.</summary>
        public static bool Copy(HardwareProfile from, HardwareProfile to)
        {
            if (!SameDevices(from, to)) return false;
            for (int d = 0; d < to.Devices.Count; d++)
            {
                to.Devices[d].LatencyMs = from.Devices[d].LatencyMs;
                for (int c = 0; c < to.Devices[d].Channels; c++) to.Devices[d].Trim(c).DelayMs = Trim(from.Devices[d], c);
            }
            return true;
        }

        static bool SameDevices(HardwareProfile a, HardwareProfile b)
        {
            if (a?.Devices == null || b?.Devices == null || a.Devices.Count != b.Devices.Count) return false;
            for (int d = 0; d < a.Devices.Count; d++)
                if (a.Devices[d].Key != b.Devices[d].Key || a.Devices[d].EndpointId != b.Devices[d].EndpointId ||
                    a.Devices[d].Channels != b.Devices[d].Channels) return false;
            return true;
        }

        static double Trim(OutputDevice device, int channel) => channel < device.Trims.Count ? device.Trims[channel].DelayMs : 0;
        static double Lateness(OutputDevice device, int channel) => device.LatencyMs - Trim(device, channel);
        static bool Used(OutputDevice device, int channel) =>
            channel >= device.Assignments.Count || device.Assignments[channel] != "-";
        static bool IsSub(OutputDevice device, int channel) =>
            channel < device.Assignments.Count && device.Assignments[channel] == "LFE";
    }
}
