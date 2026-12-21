using System;
using System.Collections.Generic;
using System.Linq;

namespace WireSnd.Core.HomeCinema
{
    public sealed class SpeakerPosition
    {
        public string DeviceKey { get; }
        public int Channel { get; }
        public int DeviceIndex { get; }
        public string Role { get; }
        public int OrdinalInRole { get; }
        public int RoleCount { get; }

        internal SpeakerPosition(string key, int channel, int deviceIndex, string role, int ordinal, int count)
        {
            DeviceKey = key;
            Channel = channel;
            DeviceIndex = deviceIndex;
            Role = role;
            OrdinalInRole = ordinal;
            RoleCount = count;
        }
    }

    /// <summary>Physical positions in profile order. Only the device key and channel survive a reorder.</summary>
    public sealed class SpeakerSelection
    {
        public IReadOnlyList<SpeakerPosition> Positions { get; }
        readonly Dictionary<string, int[]> indicesByRole;

        SpeakerSelection(SpeakerPosition[] positions, Dictionary<string, int[]> groups)
        {
            Positions = Array.AsReadOnly(positions);
            indicesByRole = groups;
        }

        public static SpeakerSelection Build(HomeCinemaProfile profile)
        {
            if (profile == null) throw new ArgumentNullException(nameof(profile));
            var slots = new List<(string Key, int Channel, int Device, string Role)>();
            var devices = profile.Hardware.Devices;
            for (int d = 0; d < devices.Count; d++)
            {
                var roles = Speakers.Describe(profile, devices[d]);
                for (int c = 0; c < roles.Count; c++)
                    if (roles[c] != "-") slots.Add((devices[d].Key, c, d, roles[c]));
            }

            var positions = new SpeakerPosition[slots.Count];
            var groups = new Dictionary<string, int[]>(StringComparer.Ordinal);
            foreach (var group in Enumerable.Range(0, slots.Count).GroupBy(i => slots[i].Role))
            {
                var indices = group.ToArray();
                groups.Add(group.Key, indices);
                for (int n = 0; n < indices.Length; n++)
                {
                    int index = indices[n];
                    var slot = slots[index];
                    positions[index] = new SpeakerPosition(slot.Key, slot.Channel, slot.Device, slot.Role, n, indices.Length);
                }
            }
            return new SpeakerSelection(positions, groups);
        }

        public int Find(string key, int channel)
        {
            if (string.IsNullOrEmpty(key)) return -1;
            for (int i = 0; i < Positions.Count; i++)
                if (Positions[i].Channel == channel && Positions[i].DeviceKey == key) return i;
            return -1;
        }

        public int At(int deviceIndex, int channel)
        {
            for (int i = 0; i < Positions.Count; i++)
                if (Positions[i].Channel == channel && Positions[i].DeviceIndex == deviceIndex) return i;
            return -1;
        }

        /// <summary>The two speakers of one device that share the role of <paramref name="index"/> (a stereo TV as the centre):
        /// the lower channel is the left one. Null for anything else.</summary>
        public (int Left, int Right)? Pair(int index)
        {
            if (index < 0 || index >= Positions.Count || Positions[index].RoleCount != 2) return null;
            var pair = indicesByRole[Positions[index].Role];
            return Positions[pair[0]].DeviceIndex == Positions[pair[1]].DeviceIndex ? (pair[0], pair[1]) : ((int, int)?)null;
        }

        /// <summary>Arrow navigation follows the list, including each member of a shared role.</summary>
        public int Move(int index, int delta)
        {
            int count = Positions.Count;
            if (count == 0) return -1;
            if (index < 0 || index >= count) return delta == 0 ? -1 : delta > 0 ? 0 : count - 1;
            int next = (int)(((long)index + delta) % count);
            return next < 0 ? next + count : next;
        }

        /// <summary>The two halves indicate channel order, independent of physical speaker orientation.</summary>
        public int Hit(string role, int dx, int dy, int radius, int selectedIndex)
        {
            if (role == null || !indicesByRole.TryGetValue(role, out var indices) || radius <= 0) return -1;
            if ((long)dx * dx > (long)radius * radius - (long)dy * dy) return -1;
            if (indices.Length == 1) return indices[0];
            if (indices.Length == 2) return indices[dx < 0 ? 0 : 1];
            int current = Array.IndexOf(indices, selectedIndex);
            return indices[(current + 1) % indices.Length];
        }
    }
}
