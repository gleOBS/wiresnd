using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>Input = a source channel (FL, FC, MID, an upmixer output...), Bus = an intermediate mix point
    /// (bass bus, "Front" group...), Output = a physical channel of an endpoint ("realtek:0", "tv:1").</summary>
    public enum NodeKind { Input, Bus, Output }

    public sealed class RouteNode
    {
        public string Id { get; set; }
        public NodeKind Kind { get; set; }
        public string Name { get; set; }
        /// <summary>Free group label: Front, Rear, Center, Bass, HDMI, Realtek or anything else.</summary>
        public string Group { get; set; }
        /// <summary>Processing of the node: on an input before it branches, on a bus/output after its links are summed.</summary>
        public List<FilterSpec> Filters { get; set; } = new List<FilterSpec>();
        public double GainDb { get; set; }
        public bool Invert { get; set; }
        public double DelayMs { get; set; }
        public bool Mute { get; set; }

        public RouteNode Clone()
        {
            var c = (RouteNode)MemberwiseClone();
            c.Filters = Filters.Select(f => f.Clone()).ToList();
            return c;
        }
    }

    /// <summary>
    /// Send: a filtered copy of the source goes to the target; the source path is untouched.
    /// Redirect: the band [BandLowHz, BandHighHz] is taken out of the source by a complementary crossover and goes to the
    /// target; every other link of the source carries the rest. Suppress: like Redirect, but the band is dropped.
    /// </summary>
    public enum LinkAction { Send, Redirect, Suppress }

    public sealed class RouteLink
    {
        public string Id { get; set; }
        public string From { get; set; }
        public string To { get; set; }
        public LinkAction Action { get; set; } = LinkAction.Send;
        /// <summary>Filters of the link (for Redirect: applied to the band after the split).</summary>
        public List<FilterSpec> Filters { get; set; } = new List<FilterSpec>();
        /// <summary>Redirect/Suppress band; 0 = from the lowest frequency.</summary>
        public double BandLowHz { get; set; }
        /// <summary>Redirect/Suppress band; 0 = up to the highest frequency.</summary>
        public double BandHighHz { get; set; }
        public FilterFamily BandFamily { get; set; } = FilterFamily.LinkwitzRiley;
        public int BandOrder { get; set; } = 4;
        public double GainDb { get; set; }
        public bool Invert { get; set; }
        public double DelayMs { get; set; }
        public bool Mute { get; set; }
        /// <summary>When any link is soloed, only soloed links sound (audition of one route).</summary>
        public bool Solo { get; set; }
        /// <summary>The link does not exist for processing (no copy and no split), but stays in the profile.</summary>
        public bool Bypass { get; set; }

        public RouteLink Clone()
        {
            var c = (RouteLink)MemberwiseClone();
            c.Filters = Filters.Select(f => f.Clone()).ToList();
            return c;
        }

        public bool IsSplit => Action == LinkAction.Redirect || Action == LinkAction.Suppress;
    }

    public sealed class GraphValidation
    {
        public List<string> Errors { get; } = new List<string>();
        public List<string> Warnings { get; } = new List<string>();
        public bool Ok => Errors.Count == 0;
        public override string ToString() => string.Join("\n", Errors.Select(e => "error: " + e).Concat(Warnings.Select(w => "warning: " + w)));
    }

    /// <summary>
    /// The routing graph of Home Cinema: a validated directed acyclic graph of inputs, buses and outputs whose links
    /// carry filters, gain, polarity and delay (§11, §12). The graph is plain data; <see cref="RouteEngine"/> compiles it
    /// for real-time processing and <see cref="Response"/> computes the electrical transfer function of the same model.
    /// </summary>
    public sealed class RouteGraph
    {
        public const int MaxNodes = 128, MaxLinks = 512, MaxSections = 4096;
        public const double MaxDelayMs = 1000, MaxGainDb = 24;

        public List<RouteNode> Nodes { get; set; } = new List<RouteNode>();
        public List<RouteLink> Links { get; set; } = new List<RouteLink>();

        public RouteGraph Clone() => new RouteGraph { Nodes = Nodes.Select(n => n.Clone()).ToList(), Links = Links.Select(l => l.Clone()).ToList() };

        public RouteNode Node(string id) => Nodes.FirstOrDefault(n => n.Id == id);

        public RouteNode AddNode(string id, NodeKind kind, string group = null, string name = null)
        {
            var n = new RouteNode { Id = id, Kind = kind, Group = group, Name = name ?? id };
            Nodes.Add(n);
            return n;
        }

        public RouteLink Send(string from, string to, double gainDb = 0, params FilterSpec[] filters)
        {
            var l = new RouteLink { Id = NewLinkId(), From = from, To = to, GainDb = gainDb, Filters = filters.ToList() };
            Links.Add(l);
            return l;
        }

        public RouteLink Redirect(string from, string to, double lowHz, double highHz, double gainDb = 0)
        {
            var l = new RouteLink { Id = NewLinkId(), From = from, To = to, Action = LinkAction.Redirect, BandLowHz = lowHz, BandHighHz = highHz, GainDb = gainDb };
            Links.Add(l);
            return l;
        }

        public RouteLink Suppress(string from, double lowHz, double highHz)
        {
            var l = new RouteLink { Id = NewLinkId(), From = from, Action = LinkAction.Suppress, BandLowHz = lowHz, BandHighHz = highHz };
            Links.Add(l);
            return l;
        }

        string NewLinkId()
        {
            for (int i = Links.Count + 1; ; i++)
            {
                var id = "L" + i.ToString(CultureInfo.InvariantCulture);
                if (!Links.Any(l => l.Id == id)) return id;
            }
        }

        internal IEnumerable<RouteLink> Active => Links.Where(l => !l.Bypass);

        // ---------------------------------------------------------------- validation

        public GraphValidation Validate(double sampleRate)
        {
            var v = new GraphValidation();
            // Identical terminal copies add physical channels, not new signal paths to analyse.
            // Charge a distinct path once. Custom filters, delays, splits and buses always count.
            var copies = new Dictionary<string, string>();
            var representatives = new Dictionary<string, string>();
            var incoming = Links.ToLookup(l => l.To);
            int duplicateLinks = 0;
            foreach (var o in Nodes)
            {
                if (string.IsNullOrEmpty(o.Id) || o.Kind != NodeKind.Output || o.Mute || o.Invert ||
                    o.DelayMs != 0 || o.GainDb != 0 || o.Filters.Count != 0) continue;
                var terminal = incoming[o.Id].ToArray();
                if (terminal.Length > 8 || terminal.Any(l => l.Action != LinkAction.Send || l.Mute || l.Invert ||
                    l.Solo || l.Bypass || l.DelayMs != 0 || l.Filters.Count > 0 || string.IsNullOrEmpty(l.From))) continue;
                string path = string.Concat(terminal.Select(l => l.From.Length + ":" + l.From + "=" +
                    l.GainDb.ToString("R", CultureInfo.InvariantCulture) + ";"));
                if (!representatives.TryGetValue(path, out string first)) representatives[path] = o.Id;
                else { copies[o.Id] = first; duplicateLinks += terminal.Length; }
            }
            if (Nodes.Count - copies.Count > MaxNodes) v.Errors.Add("too many distinct nodes (limit " + MaxNodes + ")");
            if (Links.Count - duplicateLinks > MaxLinks) v.Errors.Add("too many distinct links (limit " + MaxLinks + ")");
            var ids = new HashSet<string>();
            foreach (var n in Nodes)
            {
                if (string.IsNullOrEmpty(n.Id)) { v.Errors.Add("a node has no id"); continue; }
                if (!ids.Add(n.Id)) v.Errors.Add("duplicate node id " + n.Id);
                CheckCommon(v, "node " + n.Id, n.Filters, n.GainDb, n.DelayMs, sampleRate);
            }
            var linkIds = new HashSet<string>();
            foreach (var l in Links)
            {
                string what = "link " + (l.Id ?? "?");
                if (string.IsNullOrEmpty(l.Id) || !linkIds.Add(l.Id)) v.Errors.Add("missing or duplicate link id " + l.Id);
                var from = Node(l.From);
                var to = l.Action == LinkAction.Suppress ? null : Node(l.To);
                if (from == null) v.Errors.Add(what + ": unknown source " + l.From);
                else if (from.Kind == NodeKind.Output) v.Errors.Add(what + ": an output cannot feed another node");
                if (l.Action != LinkAction.Suppress)
                {
                    if (to == null) v.Errors.Add(what + ": unknown target " + l.To);
                    else if (to.Kind == NodeKind.Input) v.Errors.Add(what + ": an input cannot be a target");
                    if (l.From == l.To) v.Errors.Add(what + ": a node cannot feed itself");
                }
                CheckCommon(v, what, l.Filters, l.GainDb, l.DelayMs, sampleRate);
                if (l.IsSplit) CheckBand(v, what, l, sampleRate);
            }
            if (!v.Ok) return v;

            foreach (var group in Active.Where(l => l.IsSplit).GroupBy(l => l.From))
            {
                var list = group.OrderBy(l => l.BandLowHz).ToList();
                if (list.Select(l => (l.BandFamily, l.BandOrder)).Distinct().Count() > 1)
                    v.Errors.Add("node " + group.Key + ": all its Redirect/Suppress bands must use the same filter family and order");
                for (int i = 1; i < list.Count; i++)
                    if (Hi(list[i - 1], sampleRate) > list[i].BandLowHz * 1.0001)
                        v.Errors.Add("node " + group.Key + ": bands of " + list[i - 1].Id + " and " + list[i].Id + " overlap; one band can leave a node only once");
                if (list[0].BandFamily != FilterFamily.LinkwitzRiley && list.Count > 0)
                    v.Warnings.Add("node " + group.Key + ": only Linkwitz–Riley bands sum back flat; this split changes the level near its frequencies");
            }

            if (TopologicalOrder() == null) v.Errors.Add("the graph has a cycle (feedback is not allowed)");
            if (!v.Ok) return v;

            int sections = 0;
            try { sections = CountSections(sampleRate); } catch (ArgumentException e) { v.Errors.Add(e.Message); }
            if (sections > MaxSections) v.Errors.Add("graph is too heavy: " + sections + " filter sections (limit " + MaxSections + ")");
            if (!v.Ok) return v;

            foreach (var n in Nodes)
            {
                bool hasIn = Active.Any(l => l.To == n.Id), hasOut = Active.Any(l => l.From == n.Id && l.Action != LinkAction.Suppress);
                if (n.Kind == NodeKind.Output && !hasIn) v.Warnings.Add("output " + n.Id + " receives nothing");
                if (n.Kind != NodeKind.Output && !hasOut) v.Warnings.Add(n.Kind.ToString().ToLowerInvariant() + " " + n.Id + " goes nowhere");
            }
            var gains = new Dictionary<string, double>();
            foreach (var o in Nodes.Where(n => n.Kind == NodeKind.Output))
            {
                string id = copies.TryGetValue(o.Id, out string first) ? first : o.Id;
                if (!gains.TryGetValue(id, out double worst)) gains[id] = worst = WorstCaseGain(id, sampleRate);
                if (worst > 1.0001)
                    v.Warnings.Add("output " + o.Id + " can reach " + (20 * Math.Log10(worst)).ToString("+0.0", CultureInfo.InvariantCulture)
                        + " dBFS when every input is at full scale; the limiter will act");
            }
            return v;
        }

        static double Hi(RouteLink l, double fs) => l.BandHighHz > 0 ? l.BandHighHz : fs;

        static void CheckCommon(GraphValidation v, string what, List<FilterSpec> filters, double gainDb, double delayMs, double fs)
        {
            foreach (var f in filters)
            {
                foreach (var e in f.Validate(fs)) v.Errors.Add(what + ": " + e);
                if (f.Type == FilterType.BandStop && f.Family != FilterFamily.Biquad)
                    v.Errors.Add(what + ": use a Suppress link for an order-based band-stop (it is built as a complementary split)");
            }
            if (double.IsNaN(gainDb) || gainDb > MaxGainDb) v.Errors.Add(what + ": gain above +" + MaxGainDb + " dB is refused");
            if (double.IsNaN(delayMs) || delayMs < 0 || delayMs > MaxDelayMs) v.Errors.Add(what + ": delay must be within 0–" + MaxDelayMs + " ms");
        }

        static void CheckBand(GraphValidation v, string what, RouteLink l, double fs)
        {
            double max = FilterSpec.MaxFrequency(fs);
            bool lowEdge = l.BandLowHz > 0, highEdge = l.BandHighHz > 0;
            if (!lowEdge && !highEdge) { v.Errors.Add(what + ": a Redirect/Suppress needs at least one band edge"); return; }
            if (lowEdge && (l.BandLowHz < FilterSpec.MinFrequency || l.BandLowHz > max)) v.Errors.Add(what + ": lower band edge out of range");
            if (highEdge && (l.BandHighHz < FilterSpec.MinFrequency || l.BandHighHz > max)) v.Errors.Add(what + ": upper band edge out of range");
            if (lowEdge && highEdge && l.BandHighHz <= l.BandLowHz * 1.05) v.Errors.Add(what + ": upper band edge must be above the lower one");
            if (l.BandFamily == FilterFamily.Biquad) v.Errors.Add(what + ": a band needs an order-based family");
            else foreach (var e in FilterSpec.LowPass(1000, l.BandFamily, l.BandOrder).Validate(fs)) v.Errors.Add(what + ": " + e);
        }

        int CountSections(double fs)
        {
            int n = 0;
            foreach (var node in Nodes) n += node.Filters.Sum(f => FilterDesign.Design(f, fs).Length);
            foreach (var l in Active) n += l.Filters.Sum(f => FilterDesign.Design(f, fs).Length);
            foreach (var s in SplitsByNode(fs).Values) n += Enumerable.Range(0, s.Crossover.BandCount).Sum(k => s.Crossover.BandSections(k).Length);
            return n;
        }

        /// <summary>Nodes in processing order, or null when there is a cycle.</summary>
        public List<RouteNode> TopologicalOrder()
        {
            var indeg = Nodes.ToDictionary(n => n.Id, n => 0);
            var edges = Active.Where(l => l.Action != LinkAction.Suppress && indeg.ContainsKey(l.From) && indeg.ContainsKey(l.To)).ToList();
            foreach (var l in edges) indeg[l.To]++;
            var queue = new Queue<RouteNode>(Nodes.Where(n => indeg[n.Id] == 0));
            var order = new List<RouteNode>();
            while (queue.Count > 0)
            {
                var n = queue.Dequeue();
                order.Add(n);
                foreach (var l in edges.Where(e => e.From == n.Id))
                    if (--indeg[l.To] == 0) queue.Enqueue(Node(l.To));
            }
            return order.Count == Nodes.Count ? order : null;
        }

        // ---------------------------------------------------------------- splits shared by engine and analysis

        internal sealed class NodeSplit
        {
            public Crossover Crossover;
            /// <summary>For each crossover band: the Redirect/Suppress link that takes it, or null = the band stays (rest).</summary>
            public RouteLink[] Owner;
        }

        internal Dictionary<string, NodeSplit> SplitsByNode(double fs)
        {
            var d = new Dictionary<string, NodeSplit>();
            foreach (var g in Active.Where(l => l.IsSplit).GroupBy(l => l.From))
            {
                var list = g.ToList();
                var edges = new SortedSet<double>();
                foreach (var l in list) { if (l.BandLowHz > 0) edges.Add(l.BandLowHz); if (l.BandHighHz > 0) edges.Add(l.BandHighHz); }
                var x = new Crossover(fs, edges, list[0].BandFamily, list[0].BandOrder);
                var owner = new RouteLink[x.BandCount];
                var e = edges.ToArray();
                for (int k = 0; k < x.BandCount; k++)
                {
                    double lo = k == 0 ? 0 : e[k - 1], hi = k == e.Length ? double.MaxValue : e[k];
                    double mid = k == 0 ? hi / 2 : (k == e.Length ? lo * 2 : Math.Sqrt(lo * hi));
                    owner[k] = list.FirstOrDefault(l => mid > l.BandLowHz && (l.BandHighHz <= 0 || mid < l.BandHighHz));
                }
                d[g.Key] = new NodeSplit { Crossover = x, Owner = owner };
            }
            return d;
        }

        internal bool AnySolo => Active.Any(l => l.Solo);

        internal static double LinkGain(RouteLink l, bool anySolo)
        {
            if (l.Mute || (anySolo && !l.Solo) || l.Action == LinkAction.Suppress) return 0;
            return Math.Pow(10, l.GainDb / 20) * (l.Invert ? -1 : 1);
        }

        internal static double NodeGain(RouteNode n) => n.Mute ? 0 : Math.Pow(10, n.GainDb / 20) * (n.Invert ? -1 : 1);

        internal static int DelaySamples(double ms, double fs) => (int)Math.Round(ms * fs / 1000.0);

        // ---------------------------------------------------------------- analysis

        /// <summary>
        /// Electrical transfer function from an input to an output at one frequency, summed over every path, including
        /// complementary splits, delays and polarity. This is the model, not an acoustic measurement.
        /// </summary>
        public Complex Response(string inputId, string outputId, double hz, double sampleRate)
        {
            var splits = SplitsByNode(sampleRate);
            var memo = new Dictionary<string, Complex>();
            bool solo = AnySolo;
            Complex Proc(RouteNode n) => NodeGain(n) * Filters(n.Filters, hz, sampleRate) * DelayResp(n.DelayMs, hz, sampleRate);
            Complex After(string id)   // from "after processing of node id" to the output
            {
                if (id == outputId) return Complex.One;
                if (memo.TryGetValue(id, out var m)) return m;
                memo[id] = Complex.Zero;   // acyclic, but guard anyway
                splits.TryGetValue(id, out var sp);
                Complex rest = Complex.One;
                if (sp != null)
                {
                    rest = Complex.Zero;
                    for (int k = 0; k < sp.Owner.Length; k++) if (sp.Owner[k] == null) rest += sp.Crossover.Response(k, hz);
                }
                Complex sum = Complex.Zero;
                foreach (var l in Active.Where(x => x.From == id && x.Action != LinkAction.Suppress))
                {
                    var target = Node(l.To);
                    Complex band = rest;
                    if (l.Action == LinkAction.Redirect)
                    {
                        band = Complex.Zero;
                        for (int k = 0; k < sp.Owner.Length; k++) if (sp.Owner[k] == l) band += sp.Crossover.Response(k, hz);
                    }
                    sum += band * LinkGain(l, solo) * Filters(l.Filters, hz, sampleRate) * DelayResp(l.DelayMs, hz, sampleRate) * Proc(target) * After(l.To);
                }
                memo[id] = sum;
                return sum;
            }
            var input = Node(inputId) ?? throw new ArgumentException("unknown input " + inputId);
            return Proc(input) * After(inputId);
        }

        static Complex Filters(List<FilterSpec> f, double hz, double fs)
        {
            Complex r = Complex.One;
            foreach (var s in f) r *= FilterDesign.Response(FilterDesign.Design(s, fs), hz, fs);
            return r;
        }

        static Complex DelayResp(double ms, double hz, double fs) =>
            Complex.FromPolarCoordinates(1, -2 * Math.PI * hz * DelaySamples(ms, fs) / fs);

        /// <summary>Upper bound of an output's peak for full-scale inputs: Σ over inputs of max over frequency of |H|
        /// (log grid), a practical headroom estimate for warnings.</summary>
        public double WorstCaseGain(string outputId, double sampleRate)
        {
            double total = 0, hi = Math.Min(20000, FilterSpec.MaxFrequency(sampleRate));
            foreach (var i in Nodes.Where(n => n.Kind == NodeKind.Input))
            {
                double m = 0;
                for (int p = 0; p < 60; p++) m = Math.Max(m, Response(i.Id, outputId, 20 * Math.Pow(hi / 20, p / 59.0), sampleRate).Magnitude);
                total += m;
            }
            return total;
        }

        /// <summary>Where an input actually sounds: outputs with their peak gain over 20 Hz–20 kHz.</summary>
        public List<(string Output, double PeakDb)> Trace(string inputId, double sampleRate)
        {
            var r = new List<(string, double)>();
            double hi = Math.Min(20000, FilterSpec.MaxFrequency(sampleRate));
            foreach (var o in Nodes.Where(n => n.Kind == NodeKind.Output))
            {
                double m = 0;
                for (int p = 0; p < 60; p++) m = Math.Max(m, Response(inputId, o.Id, 20 * Math.Pow(hi / 20, p / 59.0), sampleRate).Magnitude);
                if (m > 1e-6) r.Add((o.Id, 20 * Math.Log10(m)));
            }
            return r;
        }
    }
}
