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
