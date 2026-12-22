using System;
using System.Collections.Generic;
using System.Linq;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>A room is a set of logical positions, independent of endpoint boundaries.</summary>
    public static class RoomLayout
    {
        static readonly string[] FrontPair = { "FL", "FR" };
        static readonly string[] BackPair = { "BL", "BR" };
        static readonly string[] SidePair = { "SL", "SR" };
        public static readonly IReadOnlyList<string> Names = Array.AsReadOnly(new[]
            { "2.0", "2.1", "3.0", "3.1", "4.0", "4.1", "5.0", "5.1", "7.0", "7.1" });

        static string[] Roles(string name)
        {
            if (!Names.Contains(name)) throw new ArgumentException("Unknown room layout", nameof(name));
            int count = name[0] - '0';
            var roles = new List<string> { "FL", "FR" };
            if (count % 2 == 1) roles.Add("FC");
            if (name[2] == '1') roles.Add("LFE");
            if (count == 4 || count == 7) roles.AddRange(BackPair);
            if (count >= 5) roles.AddRange(SidePair);
            return roles.ToArray();
        }

        public static string Describe(HomeCinemaProfile profile)
        {
            var roles = new HashSet<string>(profile.Hardware.Devices.SelectMany(d => Speakers.Describe(profile, d)));
            roles.Remove("-");
            foreach (var name in Names)
            {
                var target = Roles(name);
                if (roles.SetEquals(target)) return name;
                if (target.Contains("SL") != target.Contains("BL") &&
                    roles.SetEquals(target.Select(x => x[0] == 'B' ? "S" + x[1] : x[0] == 'S' ? "B" + x[1] : x)))
                    return name;
            }
            return null;
        }

        public static bool Fits(HardwareProfile hardware, string name) =>
            hardware.Devices.Sum(x => x.Channels) >= Roles(name).Length && hardware.Devices.Count <= Roles(name).Length;

        /// <summary>The layouts to offer. With one or two outputs, a layout that would give one speaker of a stereo output to
        /// the centre and the other to LFE is left out: that output is a TV, and a TV is no subwoofer. Separate centre/subwoofer
        /// jacks are still assigned by channel.</summary>
        public static List<string> Offered(HardwareProfile hardware) => Names.Where(name =>
        {
            if (!Fits(hardware, name)) return false;
            if (hardware.Devices.Count > 2) return true;
            var trial = hardware.Clone();
            Assign(trial, name);
            return !trial.Devices.Any(d => Speakers.CenterOnOneSpeaker(d.Assignments));
        }).ToList();

        // First keep positions reported by Windows. Then distribute the missing roles in physical order.
        // Reserve at least one position per selected device. This only modifies the wizard's draft.
        public static void Assign(HardwareProfile hardware, string name)
        {
            if (!Fits(hardware, name)) throw new ArgumentException("Layout does not fit the selected outputs", nameof(name));
            var remaining = Roles(name).ToList();
            // A quad plus a stereo TV is common. Keep the four satellites together even if
            // the TV is the master. Two speakers sharing FC receive the existing fold gain.
            var quad = hardware.Devices.FirstOrDefault(x => x.Channels == 4);
            if (quad != null && hardware.Devices.Count == 2 && (name == "5.0" || name == "5.1"))
            {
                var pair = hardware.Devices.First(d => d != quad);
                if (pair.Channels == 2)
                {
                    var satellites = Speakers.Suggest((uint)quad.ReportedMask, 4, out _);
                    // Only an explicit mask can suggest LFE here; that slot never gets a satellite.
                    if (satellites.Contains("LFE"))
                    {
                        bool surround = satellites.Contains("SL") && satellites.Contains("SR") ||
                            satellites.Contains("BL") && satellites.Contains("BR");
                        bool front = satellites.Contains("FL") && satellites.Contains("FR");
                        var others = (surround && !front ? FrontPair : SidePair).ToList();
                        var own = remaining.Except(others).ToList();
                        Set(quad, Map(quad, own, own.Count, true));
                        Set(pair, Map(pair, others, 2, true));
                        return;
                    }
                    if (!satellites.Contains("FL") || !satellites.Contains("FR") ||
                        !(satellites.Contains("SL") && satellites.Contains("SR") ||
                          satellites.Contains("BL") && satellites.Contains("BR")))
                        satellites = Speakers.Layout(SpeakerScheme.Quad, 4);
                    Set(quad, satellites);
                    Set(pair, new List<string> { "FC", name == "5.0" ? "FC" : "LFE" });
                    return;
                }
            }
            int left = hardware.Devices.Count;
            // Allocate the most constrained endpoint first without changing the clock master.
            foreach (var d in hardware.Devices.OrderByDescending(d => d.Channels))
            {
                int count = Math.Min(d.Channels, remaining.Count - --left);
                Set(d, Map(d, remaining, count, name[0] == '4' || name[0] == '5'));
            }
        }

        public static List<string> ForDevice(OutputDevice device, SpeakerScheme scheme)
        {
            var roles = Speakers.Layout(scheme, device.Channels).Where(x => x != "-").ToList();
            if (scheme == SpeakerScheme.Center &&
                Speakers.Suggest((uint)device.ReportedMask, device.Channels, out _).Contains("FC"))
                roles = new List<string> { "FC" };
            return Map(device, roles, roles.Count, scheme == SpeakerScheme.Quad ||
                scheme == SpeakerScheme.Surround51 || scheme == SpeakerScheme.Rear);
        }

        static List<string> Map(OutputDevice device, List<string> remaining, int count, bool singleSurroundPair)
        {
            var slots = Speakers.Suggest((uint)device.ReportedMask, device.Channels, out _);
            var result = Speakers.Layout(SpeakerScheme.Custom, device.Channels);
            for (int c = 0; c < slots.Count && count > 0; c++)
                if (remaining.Remove(slots[c])) { result[c] = slots[c]; count--; }

            // A single surround pair may use either the side or the back mask.
            if (singleSurroundPair)
                for (int c = 0; c < slots.Count && count > 0; c++)
                {
                    string role = slots[c];
                    if (result[c] != "-" || (role[0] != 'S' && role[0] != 'B')) continue;
                    if (!remaining.Remove((role[0] == 'S' ? "B" : "S") + role[1])) continue;
                    result[c] = role;
                    count--;
                }

            foreach (int c in Enumerable.Range(0, slots.Count).Where(c => result[c] == "-")
                .OrderBy(c => slots[c] == "LFE").Take(count))
            {
                result[c] = remaining[0];
                remaining.RemoveAt(0);
            }
            return result;
        }

        static void Set(OutputDevice device, List<string> roles)
        {
            if (!roles.SequenceEqual(device.Assignments)) device.Verified = false;
            device.Assignments = roles;
        }

        public static bool FormatChanged(OutputDevice device, int channels, uint mask) =>
            channels != device.Channels || device.ReportedMask != 0 && mask != 0 && (uint)device.ReportedMask != mask;
    }
}
