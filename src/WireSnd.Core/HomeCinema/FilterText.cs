using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>
    /// Short text form of a filter list for one table cell, separated by ";". Numbers use a dot.
    /// <code>
    /// peq 1000 -3 1.4      peak: Hz, dB, Q          ls 100 3 [Q]   low shelf     hs 8000 -2 [Q]  high shelf
    /// hp 80 [lr4]          high-pass                lp 120 [bw2]   low-pass      ap 1000 [Q]     all-pass
    /// bp 200 2000 [lr4]    band-pass edges          bs 200 2000    band-stop     notch 1000 [Q]  narrow band-stop
    /// family/order: lr2 lr4 lr6 lr8 (Linkwitz–Riley), bw1…bw8 (Butterworth), be2…be4 (Bessel), q0.7 (one biquad, Q)
    /// a leading ! bypasses the filter: "!peq 1000 -3 1.4"
    /// </code>
    /// </summary>
    public static class FilterText
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static string Format(IEnumerable<FilterSpec> filters) => string.Join("; ", (filters ?? Enumerable.Empty<FilterSpec>()).Select(Format));

        public static string Format(FilterSpec f)
        {
            string b = f.Bypass ? "!" : "";
            switch (f.Type)
            {
                case FilterType.Peak: return b + "peq " + N(f.Frequency) + " " + N(f.GainDb) + " " + N(f.Q);
                case FilterType.LowShelf: return b + "ls " + N(f.Frequency) + " " + N(f.GainDb) + " " + N(f.Q);
                case FilterType.HighShelf: return b + "hs " + N(f.Frequency) + " " + N(f.GainDb) + " " + N(f.Q);
                case FilterType.AllPass: return b + "ap " + N(f.Frequency) + " " + N(f.Q);
                case FilterType.LowPass: return b + "lp " + N(f.Frequency) + " " + Fam(f);
                case FilterType.HighPass: return b + "hp " + N(f.Frequency) + " " + Fam(f);
                case FilterType.BandPass:
                    return f.Family == FilterFamily.Biquad ? b + "bp " + N(f.Frequency) + " " + Fam(f) : b + "bp " + N(f.Frequency) + " " + N(f.Frequency2) + " " + Fam(f);
                case FilterType.BandStop:
                    return f.Family == FilterFamily.Biquad ? b + "notch " + N(f.Frequency) + " " + N(f.Q) : b + "bs " + N(f.Frequency) + " " + N(f.Frequency2) + " " + Fam(f);
                default: return b + "flat";
            }
        }

        static string N(double v) => v.ToString("0.###", Inv);

        static string Fam(FilterSpec f)
        {
            switch (f.Family)
            {
                case FilterFamily.LinkwitzRiley: return "lr" + f.Order;
                case FilterFamily.Butterworth: return "bw" + f.Order;
                case FilterFamily.Bessel: return "be" + f.Order;
                default: return "q" + N(f.Q);
            }
        }

        /// <summary>Parses a cell; problems go to <paramref name="errors"/> and that filter is left out.</summary>
        public static List<FilterSpec> Parse(string text, List<string> errors)
        {
            var list = new List<FilterSpec>();
            if (string.IsNullOrWhiteSpace(text)) return list;
            foreach (var raw in text.Split(';'))
            {
                var part = raw.Trim();
                if (part.Length == 0) continue;
                try { list.Add(ParseOne(part)); }
                catch (FormatException e) { errors?.Add("“" + part + "”: " + e.Message); }
            }
            return list;
        }

        static FilterSpec ParseOne(string part)
        {
            bool bypass = part.StartsWith("!", StringComparison.Ordinal);
            if (bypass) part = part.Substring(1).Trim();
            var t = part.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            string kind = t[0].ToLowerInvariant();
            var nums = new List<double>();
            string fam = null;
            for (int i = 1; i < t.Length; i++)
            {
                if (double.TryParse(t[i], NumberStyles.Float, Inv, out double v)) nums.Add(v);
                else if (fam == null && IsFamily(t[i])) fam = t[i].ToLowerInvariant();
                else throw new FormatException("unknown word " + t[i]);
            }
            double Num(int i, string what)
            {
                if (i < nums.Count) return nums[i];
                throw new FormatException(what + " is missing");
            }
            double Opt(int i, double def) => i < nums.Count ? nums[i] : def;
            var f = new FilterSpec { Bypass = bypass };
            switch (kind)
            {
                case "peq": f.Type = FilterType.Peak; f.Family = FilterFamily.Biquad; f.Frequency = Num(0, "Hz"); f.GainDb = Num(1, "dB"); f.Q = Opt(2, 1); break;
                case "ls": f.Type = FilterType.LowShelf; f.Family = FilterFamily.Biquad; f.Frequency = Num(0, "Hz"); f.GainDb = Num(1, "dB"); f.Q = Opt(2, 0.7071067811865476); break;
                case "hs": f.Type = FilterType.HighShelf; f.Family = FilterFamily.Biquad; f.Frequency = Num(0, "Hz"); f.GainDb = Num(1, "dB"); f.Q = Opt(2, 0.7071067811865476); break;
                case "ap": f.Type = FilterType.AllPass; f.Family = FilterFamily.Biquad; f.Frequency = Num(0, "Hz"); f.Q = Opt(1, 0.7071067811865476); break;
                case "lp": f.Type = FilterType.LowPass; f.Frequency = Num(0, "Hz"); ApplyFamily(f, fam ?? "lr4"); break;
                case "hp": f.Type = FilterType.HighPass; f.Frequency = Num(0, "Hz"); ApplyFamily(f, fam ?? "lr4"); break;
                case "bp":
                    f.Type = FilterType.BandPass; f.Frequency = Num(0, "Hz");
                    if (fam != null && fam.StartsWith("q")) ApplyFamily(f, fam);
                    else { f.Frequency2 = Num(1, "upper Hz"); ApplyFamily(f, fam ?? "lr4"); }
                    break;
                case "bs": f.Type = FilterType.BandStop; f.Frequency = Num(0, "Hz"); f.Frequency2 = Num(1, "upper Hz"); ApplyFamily(f, fam ?? "bw2"); break;
                case "notch": f.Type = FilterType.BandStop; f.Family = FilterFamily.Biquad; f.Frequency = Num(0, "Hz"); f.Q = Opt(1, 4); break;
                default: throw new FormatException("unknown filter " + kind + " (peq ls hs ap lp hp bp bs notch)");
            }
            return f;
        }

        static bool IsFamily(string s)
        {
            s = s.ToLowerInvariant();
            if (s.StartsWith("q")) return double.TryParse(s.Substring(1), NumberStyles.Float, Inv, out _);
            return (s.StartsWith("lr") || s.StartsWith("bw") || s.StartsWith("be")) && int.TryParse(s.Substring(2), NumberStyles.Integer, Inv, out _);
        }

        static void ApplyFamily(FilterSpec f, string fam)
        {
            if (fam.StartsWith("q")) { f.Family = FilterFamily.Biquad; f.Q = double.Parse(fam.Substring(1), Inv); f.Order = 2; return; }
            f.Order = int.Parse(fam.Substring(2), Inv);
            f.Family = fam.StartsWith("lr") ? FilterFamily.LinkwitzRiley : fam.StartsWith("bw") ? FilterFamily.Butterworth : FilterFamily.Bessel;
        }
    }

    /// <summary>Applied graphs of the router editor, for undo and redo (bounded).</summary>
    public sealed class RouteHistory
    {
        readonly List<(RouteGraph Graph, BassManagementSettings Bass)> items = new List<(RouteGraph, BassManagementSettings)>();
        int index = -1;
        public int Capacity { get; }
        public RouteHistory(int capacity = 50) { Capacity = Math.Max(2, capacity); }
        public bool CanUndo => index > 0;
        public bool CanRedo => index >= 0 && index < items.Count - 1;

        /// <summary>Records a new state; anything that was undone is dropped.</summary>
        public void Push(RouteGraph g, BassManagementSettings bass)
        {
            if (index < items.Count - 1) items.RemoveRange(index + 1, items.Count - index - 1);
            items.Add((g.Clone(), bass?.Clone()));
            if (items.Count > Capacity) items.RemoveAt(0);
            index = items.Count - 1;
        }

        public (RouteGraph Graph, BassManagementSettings Bass) Undo()
        {
            if (!CanUndo) throw new InvalidOperationException("nothing to undo");
            var s = items[--index];
            return (s.Graph.Clone(), s.Bass?.Clone());
        }

        public (RouteGraph Graph, BassManagementSettings Bass) Redo()
        {
            if (!CanRedo) throw new InvalidOperationException("nothing to redo");
            var s = items[++index];
            return (s.Graph.Clone(), s.Bass?.Clone());
        }
    }
}
