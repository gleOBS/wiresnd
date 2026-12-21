using System;
using System.Collections.Generic;
using System.Linq;

namespace WireSnd.Core.HomeCinema
{
    public enum SpeakerScheme { Stereo, StereoSub, Quad, Surround51, Surround71, Center, Rear, Pair, Custom }
    public enum SetupError { None, Missing, Feedback, Duplicate, Channels, TooLarge }

    public static class Speakers
    {
        static readonly string[] MatrixInputs = { "MID", "SIDE" };
        public static readonly string[] Roles = { "FL", "FR", "FC", "LFE", "SL", "SR", "BL", "BR", "-" };
        const double Fold = -3.0103;
        /// <summary>For a new setup whose centre is a pair of speakers.</summary>
        public const int DefaultCenterStereo = 50;

        public static bool SameAssignments(HomeCinemaProfile profile, HardwareProfile draft) =>
            profile.Hardware.Devices.Count == draft.Devices.Count &&
            profile.Hardware.Devices.Zip(draft.Devices, (old, proposed) =>
                old.EndpointId == proposed.EndpointId && old.Channels == proposed.Channels &&
                Describe(profile, old).SequenceEqual(proposed.Assignments)).All(equal => equal);

        public static bool Fits(SpeakerScheme scheme, int channels)
        {
            switch (scheme)
            {
                case SpeakerScheme.Center:
                case SpeakerScheme.Custom: return channels >= 1;
                case SpeakerScheme.StereoSub: return channels >= 3;
                case SpeakerScheme.Quad: return channels >= 4;
                case SpeakerScheme.Surround51: return channels >= 6;
                case SpeakerScheme.Surround71: return channels >= 8;
                default: return channels >= 2;
            }
        }

        public static List<string> Layout(SpeakerScheme scheme, int channels)
        {
            if (channels < 1 || channels > 32) throw new ArgumentOutOfRangeException(nameof(channels));
            string[] names;
            switch (scheme)
            {
                case SpeakerScheme.Stereo:
                case SpeakerScheme.Pair: names = new[] { "FL", "FR" }; break;
                case SpeakerScheme.StereoSub: names = new[] { "FL", "FR", "LFE" }; break;
                case SpeakerScheme.Quad: names = new[] { "FL", "FR", "BL", "BR" }; break;
                case SpeakerScheme.Surround51: names = new[] { "FL", "FR", "FC", "LFE", "SL", "SR" }; break;
                case SpeakerScheme.Surround71: names = new[] { "FL", "FR", "FC", "LFE", "BL", "BR", "SL", "SR" }; break;
                case SpeakerScheme.Center: names = channels == 1 ? new[] { "FC" } : new[] { "FC", "FC" }; break;
                case SpeakerScheme.Rear: names = new[] { "SL", "SR" }; break;
                default: names = Array.Empty<string>(); break;
            }
            if (names.Length > channels) throw new ArgumentException("Too few channels for this speaker scheme", nameof(channels));
            return names.Concat(Enumerable.Repeat("-", channels - names.Length)).ToList();
        }

        public static List<string> Suggest(uint mask, int channels, out bool confirmed)
        {
            var roles = Layout(SpeakerScheme.Custom, channels);
            confirmed = false;
            var bits = Enumerable.Range(0, 32).Where(b => (mask & (1u << b)) != 0).ToList();
            if (mask != 0 && bits.Count == channels)
            {
                for (int i = 0; i < channels; i++)
                {
                    string role = ((Speaker)bits[i]).ToString();
                    if (Roles.Contains(role)) roles[i] = role;
                }
                confirmed = !roles.Contains("-");
                return roles;
            }
            switch (channels)
            {
                case 1: return Layout(SpeakerScheme.Center, 1);
                case 3: return Layout(SpeakerScheme.StereoSub, 3);
                case 4: return Layout(SpeakerScheme.Quad, 4);
                case 6: return Layout(SpeakerScheme.Surround51, 6);
                case 8: return Layout(SpeakerScheme.Surround71, 8);
                default: return Layout(SpeakerScheme.Stereo, channels);
            }
        }

        // Older profiles store physical labels, sometimes unrelated to the signal (TV L/R = FC).
        // Infer an editable suggestion without rewriting a single link or label.
        public static List<string> Describe(HomeCinemaProfile profile, OutputDevice d)
        {
            if (d.Assignments.Count == d.Channels && d.Assignments.All(Roles.Contains))
                return d.Assignments.ToList();
            var names = Layout(SpeakerScheme.Custom, d.Channels);
            for (int c = 0; c < d.Channels; c++)
            {
                var link = profile.Routing.Links.Where(l => l.To == d.OutputId(c) && !l.Bypass && Roles.Contains(l.From))
                    .OrderByDescending(l => l.GainDb).FirstOrDefault();
                string label = d.ChannelNames.ElementAtOrDefault(c);
                if (link != null) names[c] = link.From;
                else if (Roles.Contains(label)) names[c] = label;
                else if (profile.Bass.Destinations.Any(x => x.OutputId == d.OutputId(c))) names[c] = "LFE";
            }
            return names;
        }

        /// <summary>One device plays the centre on exactly two of its speakers, e.g. a stereo TV. The lower channel is the left one.</summary>
        public static bool CenterPair(IReadOnlyList<string> roles, out int left, out int right)
        {
            left = right = -1;
            for (int c = 0; c < roles.Count; c++)
            {
                if (roles[c] != "FC") continue;
                if (left < 0) left = c;
                else if (right < 0) right = c;
                else return false;
            }
            return right >= 0;
        }

        /// <summary>A two-channel output with the centre on one speaker and LFE on the other: right for a centre/subwoofer
        /// jack, but on a TV half of the sound is lost.</summary>
        public static bool CenterOnOneSpeaker(IReadOnlyList<string> roles) =>
            roles.Count == 2 && roles.Contains("FC") && roles.Contains("LFE");

        /// <summary>A new profile in which both speakers of that output play the centre and the bass goes where the new
        /// layout sends it. Levels, delays and the sound preset stay; the routes are rebuilt.</summary>
        public static HomeCinemaProfile CenterOnBothSpeakers(HomeCinemaProfile profile, int device)
        {
            var hardware = profile.Hardware.Clone();
            foreach (var d in hardware.Devices) d.Assignments = Describe(profile, d);
            if (!CenterOnOneSpeaker(hardware.Devices[device].Assignments)) throw new ArgumentException("not a centre/LFE pair", nameof(device));
            hardware.Devices[device].Assignments = Layout(SpeakerScheme.Center, 2);
            return Build(hardware, profile);
        }

        // Empty assignments belong to v1 profiles where the route graph defines each channel.
        internal static bool ValidAssignments(OutputDevice device, bool allowLegacy = true)
        {
            var roles = device.Assignments;
            if (roles == null) return false;
            if (roles.Count == 0) return allowLegacy;
            return roles.Count == device.Channels && roles.All(Roles.Contains) && roles.Any(role => role != "-");
        }

        public static SetupError Validate(HardwareProfile hardware)
        {
            if (string.IsNullOrEmpty(hardware.CaptureEndpointId) || hardware.Devices.Count == 0) return SetupError.Missing;
            var endpoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var keys = new HashSet<string>();
            foreach (var d in hardware.Devices)
            {
                if (string.IsNullOrEmpty(d.EndpointId)) return SetupError.Missing;
                if (string.Equals(d.EndpointId, hardware.CaptureEndpointId, StringComparison.OrdinalIgnoreCase)) return SetupError.Feedback;
                if (!endpoints.Add(d.EndpointId) || !keys.Add(d.Key)) return SetupError.Duplicate;
                if (string.IsNullOrEmpty(d.Key) || d.Key.Contains(":") ||
                    d.Channels < 1 || !ValidAssignments(d, allowLegacy: false)) return SetupError.Channels;
                if (d.Channels > 32) return SetupError.TooLarge;
            }
            return SetupError.None;
        }

        public static HomeCinemaProfile Build(HardwareProfile hardware, HomeCinemaProfile previous = null)
        {
            var error = Validate(hardware);
            if (error != SetupError.None) throw new ArgumentException(error.ToString());
            if (previous != null && SameAssignments(previous, hardware))
            {
                // This is a live edit, not an external file. Keep the exact graph, custom gains
                // and legacy labels, but isolate preview changes until the wizard finishes.
                var copy = previous.Hardware.Clone();
                copy.CaptureEndpointId = hardware.CaptureEndpointId;
                for (int i = 0; i < copy.Devices.Count; i++)
                {
                    copy.Devices[i].LatencyMs = hardware.Devices[i].LatencyMs;
                    copy.Devices[i].ReportedMask = hardware.Devices[i].ReportedMask;
                    copy.Devices[i].Trims = hardware.Devices[i].Clone().Trims;
                    copy.Devices[i].Verified = hardware.Devices[i].Verified;
                }
                return new HomeCinemaProfile
                {
                    Name = previous.Name, Hardware = copy, Sound = previous.Sound.Clone(),
                    Routing = previous.Routing.Clone(), Bass = previous.Bass.Clone(),
                    LimiterThresholdDbfs = previous.LimiterThresholdDbfs
                };
            }
            hardware = hardware.Clone();
            bool HadPair(OutputDevice d) => CenterPair(Describe(previous, d), out _, out _);
            if (hardware.CenterStereo == 0 && hardware.Devices.Any(d => CenterPair(d.Assignments, out _, out _)) &&
                (previous == null || !previous.Hardware.Devices.Any(HadPair)))
                hardware.CenterStereo = DefaultCenterStereo;
            var g = new RouteGraph();
            foreach (var role in Roles.Take(8).Concat(MatrixInputs)) g.AddNode(role, NodeKind.Input);
            var active = new HashSet<string>(hardware.Devices.SelectMany(d => d.Assignments));
            var bass = new BassManagementSettings { SharedHardwareSubwoofer = !active.Contains("LFE") };
            if (!bass.SharedHardwareSubwoofer)
                bass.SmallChannels.AddRange(Roles.Take(8).Where(r => r != "LFE").OrderBy(r => r, StringComparer.Ordinal));

            foreach (var d in hardware.Devices)
            {
                d.ChannelNames = d.Assignments.ToList();
                for (int c = 0; c < d.Channels; c++)
                {
                    string id = d.OutputId(c), role = d.Assignments[c];
                    g.AddNode(id, NodeKind.Output, d.Name, d.Name + " " + (c + 1) + " " + role);
                    if (role == "-") continue;
                    if (role == "LFE") { bass.Destinations.Add(new BassDestination { OutputId = id }); continue; }
                    g.Send(role, id, role == "FC" && d.Assignments.Count(x => x == role) > 1 ? Fold : 0);
                    string side = role.Substring(1);
                    if (role == "FL" || role == "FR")
                    {
                        if (!active.Contains("FC")) g.Send("FC", id, Fold);
                        if (!active.Contains("S" + side) && !active.Contains("B" + side))
                        {
                            g.Send("S" + side, id, Fold);
                            g.Send("B" + side, id, Fold);
                        }
                        if (bass.SharedHardwareSubwoofer) bass.Destinations.Add(new BassDestination { OutputId = id, GainDb = -6 });
                    }
                    if (role[0] == 'S' && !active.Contains("B" + side)) g.Send("B" + side, id, Fold);
                    if (role[0] == 'B' && !active.Contains("S" + side)) g.Send("S" + side, id);
                }
            }
            BassManagement.Apply(g, bass);
            return new HomeCinemaProfile
            {
                Name = previous?.Name, Hardware = hardware, Routing = g, Bass = bass,
                Sound = previous?.Sound?.Clone() ?? FactoryPresets.Get(FactoryPresets.Universal),
                LimiterThresholdDbfs = previous?.LimiterThresholdDbfs ?? -1
            };
        }
    }

    public enum PlaybackMode { Multiroom, Cinema }
    public static class PlaybackRules
    {
        public static bool NeedsConfirmation(PlaybackMode next, bool source, bool sink, bool cinemaActive) =>
            next == PlaybackMode.Cinema ? source || sink : cinemaActive;

        public static bool CanStart(PlaybackMode selected, PlaybackMode requested, bool source, bool sink, bool cinemaActive) =>
            selected == requested && !NeedsConfirmation(requested, source, sink, cinemaActive);
    }
}
