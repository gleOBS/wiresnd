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
    
        /// <summary>
        /// A copy of <paramref name="g"/> for "stereo on all speakers": FL goes to every left channel and FR to every right
        /// one, on each device; centre and one-channel outputs get both at −6 dB, an LFE output gets nothing. The links from
        /// the inputs are replaced; node filters and gains, buses and bass management stay.
        /// </summary>
        public static RouteGraph StereoEverywhere(RouteGraph g, IEnumerable<OutputDevice> devices, double rearGainDb = 0)
        {
            var copy = g.Clone();
            copy.Links.RemoveAll(l => copy.Node(l.From)?.Kind == NodeKind.Input);
            foreach (var d in devices)
                for (int c = 0; c < d.Channels; c++)
                {
                    string id = d.OutputId(c);
                    // A physical label can be arbitrary. Use it only for profiles predating assignments.
                    bool assigned = d.Assignments.Count == d.Channels;
                    string name = assigned ? d.Assignments[c] : c < d.ChannelNames.Count ? d.ChannelNames[c] : "";
                    if (copy.Node(id) == null || name == "LFE" || name == "-") continue;
                    if (d.Assignments.Count == 2 && d.Assignments[0] == "FC" && d.Assignments[1] == "FC")
                    {
                        // A stereo TV used as the centre is still a pair in all-speaker stereo.
                        copy.Send(c == 0 ? "FL" : "FR", id);
                        continue;
                    }
                    if (assigned && name != "FC")
                    {
                        copy.Send(name.EndsWith("L", StringComparison.Ordinal) ? "FL" : "FR", id,
                            name.StartsWith("F", StringComparison.Ordinal) ? 0 : rearGainDb);
                        continue;
                    }
                    if (name == "FC" || name == "C" || (c == d.Channels - 1 && c % 2 == 0)) { copy.Send("FL", id, -6.0206); copy.Send("FR", id, -6.0206); }
                    else copy.Send(c % 2 == 0 ? "FL" : "FR", id, c >= 2 ? rearGainDb : 0);
                }
            return copy;
        }

        /// <summary>Inputs that only <see cref="StereoCenter"/> adds: left and right while the source is stereo, else silent.</summary>
        public const string StereoLeft = "STL", StereoRight = "STR";

        /// <summary>
        /// Gives the centre speakers the same left and right as the fronts while stereo plays: a pair gets one channel each,
        /// a single speaker both at −6 dB, exactly as in <see cref="StereoEverywhere"/>.
        /// </summary>
        /// <param name="widthPercent">what <see cref="WidenCenter"/> adds already, so that the sum is as loud as the fronts</param>
        public static void StereoCenter(RouteGraph g, OutputDevice d, IReadOnlyList<string> roles, int widthPercent)
        {
            bool pair = Speakers.CenterPair(roles, out int left, out int right);
            for (int c = 0; c < roles.Count; c++)
            {
                if (roles[c] != "FC" || g.Node(d.OutputId(c))?.Kind != NodeKind.Output) continue;
                if (pair && (c == left || c == right))
                {
                    double rest = 1 - Math.Pow(10, -3.0103 / 20) * Math.Min(100, Math.Max(0, widthPercent)) * 0.01;
                    Add(c == left ? StereoLeft : StereoRight, d.OutputId(c), 20 * Math.Log10(rest));
                }
                else
                {
                    Add(StereoLeft, d.OutputId(c), -6.0206);
                    Add(StereoRight, d.OutputId(c), -6.0206);
                }
            }

            void Add(string from, string to, double gainDb)
            {
                if (g.Node(from) == null) g.AddNode(from, NodeKind.Input, "Stereo");
                if (g.Node(from).Kind == NodeKind.Input) g.Send(from, to, gainDb);
            }
        }

        /// <summary>
        /// Adds the stereo width of a centre made of two speakers: FL to its left speaker and FR to its right one. The voice
        /// stays in the middle, because the centre itself is untouched. Without bass, which small TV speakers cannot play.
        /// </summary>
        public static void WidenCenter(RouteGraph g, OutputDevice d, IReadOnlyList<string> roles, int percent)
        {
            if (percent <= 0 || !Speakers.CenterPair(roles, out int left, out int right)) return;
            Add("FL", d.OutputId(left));
            Add("FR", d.OutputId(right));

            void Add(string from, string to)
            {
                if (g.Node(from)?.Kind != NodeKind.Input || g.Node(to)?.Kind != NodeKind.Output) return;
                // at 100 % the front channel is as loud as the centre there: −3 dB on each of the two speakers
                g.Send(from, to, -3.0103 + 20 * Math.Log10(Math.Min(100, percent) * 0.01),
                    FilterSpec.HighPass(CenterStereoLowHz, FilterFamily.Butterworth, 2));
            }
        }

        const double CenterStereoLowHz = 150;

        /// <summary>
        /// Magnitude (dB) from one input to one output at log-spaced frequencies (20 Hz…20 kHz, or up to 0.45·fs), for the
        /// response plot. Silence is reported as −120 dB.
        /// </summary>
        public static (double[] Hz, double[] Db) ResponseCurve(RouteGraph g, string inputId, string outputId, double sampleRate, int points = 200)
        {
            double lo = 20, hi = Math.Min(20000, sampleRate * 0.45);
            var hz = new double[points];
            var db = new double[points];
            for (int i = 0; i < points; i++)
            {
                hz[i] = lo * Math.Pow(hi / lo, (double)i / (points - 1));
                double m = g.Response(inputId, outputId, hz[i], sampleRate).Magnitude;
                db[i] = m > 1e-6 ? 20 * Math.Log10(m) : -120;
            }
            return (hz, db);
        }
    }
}
