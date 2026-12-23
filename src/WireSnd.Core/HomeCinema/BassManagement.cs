using System;
using System.Collections.Generic;
using System.Linq;

namespace WireSnd.Core.HomeCinema
{
    public enum LfePolicy { LfeAndRedirected, LfeOnly, RedirectedOnly, Off }

    public sealed class BassDestination
    {
        public string OutputId { get; set; }
        public double GainDb { get; set; }
        public bool Invert { get; set; }
        public double DelayMs { get; set; }
    }

    /// <summary>
    /// Bass management (§13) is not bass boost: "Small" channels give their content below the crossover to a bass bus
    /// (complementary split, so nothing is doubled or lost), the LFE channel is low-passed and added to the same bus,
    /// and the bus feeds the chosen destinations. With the Logitech Z-540 the destinations are satellite channels: the
    /// subwoofer is shared, built into the system and has no separate input; its hardware crossover stays in effect.
    /// </summary>
    public sealed class BassManagementSettings
    {
        public bool Enabled { get; set; } = true;
        public string BassBusId { get; set; } = "BASS";
        public double CrossoverHz { get; set; } = 80;
        public FilterFamily Family { get; set; } = FilterFamily.LinkwitzRiley;
        public int Order { get; set; } = 4;
        /// <summary>Channels (input or bus ids) treated as Small: their bass goes to the bass bus.</summary>
        public List<string> SmallChannels { get; set; } = new List<string>();
        /// <summary>Per-channel crossover overrides (Hz).</summary>
        public Dictionary<string, double> ChannelCrossoverHz { get; set; } = new Dictionary<string, double>();
        public string LfeInputId { get; set; } = "LFE";
        public LfePolicy Lfe { get; set; } = LfePolicy.LfeAndRedirected;
        /// <summary>
        /// LFE level. Film tracks record LFE 10 dB low and a decoder normally adds +10 dB in band; whether this chain
        /// already does is unknown, so the safe start is 0 dB and the user raises it after listening/measuring.
        /// </summary>
        public double LfeGainDb { get; set; }
        /// <summary>LFE low-pass (Hz); 0 = none. Separate from the main channels' crossover.</summary>
        public double LfeLowPassHz { get; set; } = 120;
        public List<BassDestination> Destinations { get; set; } = new List<BassDestination>();
        /// <summary>True for a system like the Z-540: no independent LFE input; the UI says so.</summary>
        public bool SharedHardwareSubwoofer { get; set; } = true;

        public BassManagementSettings Clone()
        {
            var c = (BassManagementSettings)MemberwiseClone();
            c.SmallChannels = SmallChannels.ToList();
            c.ChannelCrossoverHz = new Dictionary<string, double>(ChannelCrossoverHz);
            c.Destinations = Destinations.Select(d => new BassDestination { OutputId = d.OutputId, GainDb = d.GainDb, Invert = d.Invert, DelayMs = d.DelayMs }).ToList();
            return c;
        }
    }

    public static class BassManagement
    {
        public const string LinkPrefix = "BM.";
        static readonly string[] RearRoles = { "SL", "SR", "BL", "BR" };

        static List<string> Outputs(HomeCinemaProfile p, Func<string, bool> role)
        {
            var ids = new List<string>();
            foreach (var d in p.Hardware.Devices)
            {
                var roles = Speakers.Describe(p, d);
                for (int c = 0; c < roles.Count; c++) if (role(roles[c])) ids.Add(d.OutputId(c));
            }
            return ids;
        }

        // The rears are measured against the front: 100 % = as loud as there.
        static BassDestination FrontBass(HomeCinemaProfile p)
        {
            if (p.Bass == null || !p.Bass.Enabled || !p.Bass.SharedHardwareSubwoofer) return null;
            var fronts = Outputs(p, r => r == "FL" || r == "FR");
            return p.Bass.Destinations.FirstOrDefault(x => fronts.Contains(x.OutputId));
        }

        /// <summary>The bass goes to the front speakers of a system without an LFE input, and there are rear ones to add it to.</summary>
        public static bool CanFeedRears(HomeCinemaProfile p) => CanFeedRears(p, out _);

        public static bool CanFeedRears(HomeCinemaProfile p, out bool manual)
        {
            manual = false;
            if (FrontBass(p) == null) return false;
            var rears = Outputs(p, RearRoles.Contains);
            // A direct route can carry its own gain, polarity, filters and delay.
            // The shared control must neither overwrite it nor add a parallel feed.
            manual = p.Routing.Links.Any(link => !link.Bypass && link.Action != LinkAction.Suppress &&
                link.Id?.StartsWith(LinkPrefix, StringComparison.Ordinal) != true &&
                (link.From == p.Bass.BassBusId || link.From == p.Bass.LfeInputId) && rears.Contains(link.To));
            return rears.Count > 0 && !manual;
        }

        /// <summary>How much of the bass (LFE) the rear speakers get, in percent of the front level.</summary>
        public static int RearShare(HomeCinemaProfile p)
        {
            var front = FrontBass(p);
            if (front == null) return 0;
            var rears = Outputs(p, RearRoles.Contains);
            var fed = p.Bass.Destinations.Where(x => rears.Contains(x.OutputId)).ToList();
            return fed.Count == 0 ? 0 : (int)Math.Round(100 * Math.Min(1, Math.Pow(10, (fed.Max(x => x.GainDb) - front.GainDb) / 20)));
        }

        /// <summary>Adds the bass to every rear speaker at <paramref name="percent"/> of the front level, or takes it away (0).
        /// The front speakers keep theirs.</summary>
        public static void SetRearShare(HomeCinemaProfile p, int percent)
        {
            if (percent < 0 || percent > 100) throw new ArgumentOutOfRangeException(nameof(percent));
            if (!CanFeedRears(p)) return;
            double gain = FrontBass(p).GainDb + 20 * Math.Log10(Math.Max(1, percent) * 0.01);
            foreach (string id in Outputs(p, RearRoles.Contains))
            {
                if (percent == 0) { p.Bass.Destinations.RemoveAll(x => x.OutputId == id); continue; }
                var to = p.Bass.Destinations.FirstOrDefault(x => x.OutputId == id);
                if (to == null) p.Bass.Destinations.Add(to = new BassDestination { OutputId = id });
                to.GainDb = gain;
            }
            Apply(p.Routing, p.Bass);
        }

        /// <summary>
        /// The shared subwoofer setup: the rears always get the same bass as the front, both LFE and the bass of plain
        /// stereo. A manual rear bass route, a separate subwoofer or a system without rears is left as it is.
        /// </summary>
        /// <returns>true when the profile was changed</returns>
        public static bool ShareBassWithRears(HomeCinemaProfile p)
        {
            if (!CanFeedRears(p)) return false;
            bool changed = false;
            if (RearShare(p) != 100) { SetRearShare(p, 100); changed = true; }
            if (p.Hardware.StereoRearBass != 100) { p.Hardware.StereoRearBass = 100; changed = true; }
            return changed;
        }

        /// <summary>
        /// Replace the bass-management links of the graph (ids starting with "BM.") according to the settings.
        /// Returns notes for the user. A channel whose low band is already redirected by the user's own Frequency Router
        /// links is skipped, so bass is never redirected twice.
        /// </summary>
        public static List<string> Apply(RouteGraph g, BassManagementSettings s)
        {
            var notes = new List<string>();
            g.Links.RemoveAll(l => l.Id != null && l.Id.StartsWith(LinkPrefix, StringComparison.Ordinal));
            if (s == null || !s.Enabled) return notes;

            if (g.Node(s.BassBusId) == null) g.AddNode(s.BassBusId, NodeKind.Bus, "Bass", "Bass bus");
            if (s.SharedHardwareSubwoofer)
                notes.Add("shared hardware subwoofer: no independent LFE input; bass reaches the subwoofer through the satellite inputs");

            bool redirected = s.Lfe == LfePolicy.LfeAndRedirected || s.Lfe == LfePolicy.RedirectedOnly;
            bool lfe = s.Lfe == LfePolicy.LfeAndRedirected || s.Lfe == LfePolicy.LfeOnly;

            if (redirected)
                foreach (var ch in s.SmallChannels.Distinct())
                {
                    if (g.Node(ch) == null) { notes.Add("channel " + ch + " is not in the graph"); continue; }
                    if (g.Links.Any(l => !l.Bypass && l.From == ch && l.IsSplit && l.BandLowHz <= 0))
                    {
                        notes.Add("channel " + ch + ": its low band is already routed by your own link; bass management leaves it alone");
                        continue;
                    }
                    if (g.Links.Any(l => !l.Bypass && l.From == ch && l.IsSplit && (l.BandFamily != s.Family || l.BandOrder != s.Order)))
                    {
                        notes.Add("channel " + ch + ": its other bands use another filter type; bass management skipped");
                        continue;
                    }
                    double hz = s.ChannelCrossoverHz.TryGetValue(ch, out var o) ? o : s.CrossoverHz;
                    if (g.Links.Any(l => !l.Bypass && l.From == ch && l.IsSplit && l.BandLowHz > 0 && l.BandLowHz < hz * 1.0001))
                    {
                        notes.Add("channel " + ch + ": another band of it starts below " + hz + " Hz; bass management skipped");
                        continue;
                    }
                    g.Links.Add(new RouteLink
                    {
                        Id = LinkPrefix + ch, From = ch, To = s.BassBusId, Action = LinkAction.Redirect,
                        BandLowHz = 0, BandHighHz = hz, BandFamily = s.Family, BandOrder = s.Order,
                    });
                }

            if (lfe && g.Node(s.LfeInputId) != null)
            {
                var l = new RouteLink { Id = LinkPrefix + "LFE", From = s.LfeInputId, To = s.BassBusId, GainDb = s.LfeGainDb };
                if (s.LfeLowPassHz > 0) l.Filters.Add(FilterSpec.LowPass(s.LfeLowPassHz, FilterFamily.LinkwitzRiley, 4));
                g.Links.Add(l);
            }

            int i = 0;
            foreach (var d in s.Destinations)
            {
                if (g.Node(d.OutputId) == null) { notes.Add("bass destination " + d.OutputId + " is not in the graph"); continue; }
                if (g.Links.Any(l => !l.Bypass && l.From == s.BassBusId && l.To == d.OutputId))
                    notes.Add("the bass bus already feeds " + d.OutputId + " through your own link: that output gets the bass twice");
                g.Links.Add(new RouteLink
                {
                    Id = LinkPrefix + "OUT" + (++i), From = s.BassBusId, To = d.OutputId, GainDb = d.GainDb, Invert = d.Invert, DelayMs = d.DelayMs,
                });
            }
            if (s.Destinations.Count == 0) notes.Add("the bass bus has no destination: redirected bass is silent");
            return notes;
        }
    }
}
