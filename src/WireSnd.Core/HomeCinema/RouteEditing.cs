using System;
using System.Collections.Generic;
using System.Linq;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>
    /// What the Frequency Router editor needs: the user's links (bass-management links are made by
    /// <see cref="BassManagement"/> and are not edited by hand) and a checked new graph built from edited links.
    /// </summary>
    public static class RouteEditing
    {
        public static bool IsManaged(RouteLink l) => l.Id != null && l.Id.StartsWith(BassManagement.LinkPrefix, StringComparison.Ordinal);

        public static List<RouteLink> UserLinks(RouteGraph g) => g.Links.Where(l => !IsManaged(l)).Select(l => l.Clone()).ToList();

        /// <summary>Ids a link may start from (inputs and buses) and go to (buses and outputs).</summary>
        public static List<string> Sources(RouteGraph g) => g.Nodes.Where(n => n.Kind != NodeKind.Output).Select(n => n.Id).ToList();
        public static List<string> Targets(RouteGraph g) => g.Nodes.Where(n => n.Kind != NodeKind.Input).Select(n => n.Id).ToList();

        /// <summary>
        /// A copy of <paramref name="g"/> with its hand-made links replaced by <paramref name="links"/> (new ids where
        /// missing or repeated), bass management applied again, and validated. Returns null when there are errors;
        /// the graph passed in is never changed.
        /// </summary>
        public static RouteGraph Rebuild(RouteGraph g, IEnumerable<RouteLink> links, BassManagementSettings bass,
            double sampleRate, out GraphValidation validation)
        {
            var copy = g.Clone();
            copy.Links.RemoveAll(l => !IsManaged(l));
            var used = new HashSet<string>(copy.Links.Select(l => l.Id));
            int next = 1;
            foreach (var src in links ?? Enumerable.Empty<RouteLink>())
            {
                var l = src.Clone();
                if (l.Action == LinkAction.Suppress) l.To = null;
                if (string.IsNullOrEmpty(l.Id) || IsManaged(l) || used.Contains(l.Id))
                {
                    while (used.Contains("L" + next)) next++;
                    l.Id = "L" + next;
                }
                used.Add(l.Id);
                copy.Links.Add(l);
            }
            if (bass != null) BassManagement.Apply(copy, bass);
            validation = copy.Validate(sampleRate);
            return validation.Ok ? copy : null;
        }
    }
}
