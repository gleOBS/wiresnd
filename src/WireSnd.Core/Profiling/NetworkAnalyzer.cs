using System;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using WireSnd.Core.Clock;

namespace WireSnd.Core.Profiling
{
    public sealed class ProfileReport
    {
        public int Rate { get; internal set; }
        public int PacketSize { get; internal set; }
        public double DurationSec { get; internal set; }
        public long Expected { get; internal set; }
        public long Received { get; internal set; }
        public long Duplicates { get; internal set; }
        public double LossPct { get; internal set; }
        public int LossEvents { get; internal set; }
        public int MaxBurst { get; internal set; }
        public int[] BurstHistogram { get; } = new int[11];   // [1..9] exact length, [10] = 10 and more
        public int Reordered { get; internal set; }
        public int MaxReorderDistance { get; internal set; }

        public double VarP50Ms { get; internal set; }
        public double VarP95Ms { get; internal set; }
        public double VarP99Ms { get; internal set; }
        public double VarP999Ms { get; internal set; }
        public double VarMaxMs { get; internal set; }   // one-way delay above the moving floor
        public double OneWayMs { get; internal set; } = double.NaN;   // absolute, within ± asymmetry bound
        public double GapP50Ms { get; internal set; }
        public double GapP99Ms { get; internal set; }
        public double GapMaxMs { get; internal set; }
        public int RttSamples { get; internal set; }
        public double RttP50Ms { get; internal set; }
        public double RttP95Ms { get; internal set; }
        public double RttP99Ms { get; internal set; }
        public double RttP999Ms { get; internal set; }

        public bool ClockConverged { get; internal set; }
        public double OffsetMs { get; internal set; }
        public double SkewPpm { get; internal set; }
        public double ClockResidualMs { get; internal set; }
        public double AsymmetryBoundMs { get; internal set; }
        public int PredictionSamples { get; internal set; }
        public double PredictionP50Ms { get; internal set; } = double.NaN;
        public double PredictionP95Ms { get; internal set; } = double.NaN;

        public int RecommendedDelayMs { get; internal set; }
        public int RedDepth { get; internal set; }
        public int ParityGroup { get; internal set; }
        public int WiredDelayMs { get; internal set; }
        public string Verdict { get; internal set; }

        public string ToText()
        {
            var sb = new StringBuilder();
            void Line(string key, params object[] a) => sb.AppendLine(L.T(key, a));

            Line("net.head", DurationSec, Rate, PacketSize);
            Line("net.packets", Expected, Received, Duplicates, LossPct);
            if (LossEvents > 0)
            {
                var parts = new List<string>();
                for (int i = 1; i < BurstHistogram.Length; i++)
                    if (BurstHistogram[i] > 0) parts.Add((i == 10 ? "10+" : i.ToString(CultureInfo.InvariantCulture)) + ":" + BurstHistogram[i]);
                Line("net.bursts",
                    string.Join("  ", parts), MaxBurst, MaxBurst * 1000.0 / Rate);
            }
            Line("net.reorder", Reordered, MaxReorderDistance);
            Line("net.var",
                VarP50Ms, VarP95Ms, VarP99Ms, VarP999Ms, VarMaxMs);
            if (!double.IsNaN(OneWayMs)) Line("net.oneway", OneWayMs, AsymmetryBoundMs);
            Line("net.gaps", GapP50Ms, GapP99Ms, GapMaxMs, 1000.0 / Rate);
            Line("net.rtt", RttSamples, RttP50Ms, RttP95Ms, RttP99Ms, RttP999Ms);
            Line("net.clock",
                OffsetMs, SkewPpm, ClockResidualMs, ClockConverged ? "" : L.T("net.clockNoDrift"));
            if (PredictionSamples > 0)
                Line("net.predict",
                    PredictionSamples, PredictionP50Ms, PredictionP95Ms, L.T(PredictionP95Ms < 0.5 ? "net.met" : "net.notMet"));
            Line("net.asym", AsymmetryBoundMs);
            sb.AppendLine();
            Line("net.recommended", RecommendedDelayMs, WiredDelayMs);
            Line("net.protect", RedDepth, RedDepth == 3 ? "N-1, N-2, N-4" : "N-1, N-2", ParityGroup);
            Line("net.verdictLine", Verdict);
            return sb.ToString();
        }
    }

    public static class NetworkAnalyzer
    {
        const double FloorWindowSec = 2.5;

        public static ProfileReport Analyze(ProbeRecording rec, IList<ClockSample> clockLog, double[] predictionErrorsNs, ClockEstimate clock)
        {
            var r = new ProfileReport { Rate = rec.Rate, PacketSize = rec.PacketSize };
            int n = rec.Count;

            uint maxSeq = 0;
            for (int i = 0; i < n; i++) if (rec.Seq[i] > maxSeq) maxSeq = rec.Seq[i];
            long expected = rec.TotalSent > 0 ? rec.TotalSent : (n > 0 ? maxSeq + 1L : 0);
            r.Expected = expected;
            r.DurationSec = rec.Rate > 0 ? expected / (double)rec.Rate : 0;

            // unique arrivals, duplicates, reordering (in arrival order)
            var first = new int[expected];
            for (long i = 0; i < expected; i++) first[i] = -1;
            long highest = -1;
            for (int i = 0; i < n; i++)
            {
                long s = rec.Seq[i];
                if (s >= expected) continue;
                if (first[s] >= 0) { r.Duplicates++; continue; }
                first[s] = i;
                r.Received++;
                if (s < highest)
                {
                    r.Reordered++;
                    r.MaxReorderDistance = (int)Math.Max(r.MaxReorderDistance, highest - s);
                }
                else highest = s;
            }
            r.LossPct = expected > 0 ? 100.0 * (expected - r.Received) / expected : 0;

            // loss bursts
            int run = 0, bursts3 = 0;
            for (long s = 0; s <= expected; s++)
            {
                bool lost = s < expected && first[s] < 0;
                if (lost) { run++; continue; }
                if (run > 0)
                {
                    r.LossEvents++;
                    r.BurstHistogram[Math.Min(run, 10)]++;
                    if (run >= 3) bursts3++;
                    if (run > r.MaxBurst) r.MaxBurst = run;
                    run = 0;
                }
            }

            AnalyzeDelay(rec, first, expected, clock, r);
            AnalyzeGaps(rec, r);
            AnalyzeRtt(rec, clockLog, r);

            r.ClockConverged = clock.Converged;
            r.OffsetMs = clock.OffsetNs / 1e6;
            r.SkewPpm = clock.SkewPpm;
            r.ClockResidualMs = clock.ResidualRmsNs / 1e6;
            r.AsymmetryBoundMs = clock.AsymmetryBoundNs / 1e6;
            if (predictionErrorsNs != null && predictionErrorsNs.Length > 0)
            {
                var abs = new double[predictionErrorsNs.Length];
                for (int i = 0; i < abs.Length; i++) abs[i] = Math.Abs(predictionErrorsNs[i]) / 1e6;
                Array.Sort(abs);
                r.PredictionSamples = abs.Length;
                r.PredictionP50Ms = Stats.Percentile(abs, 0.5);
                r.PredictionP95Ms = Stats.Percentile(abs, 0.95);
            }

            r.RecommendedDelayMs = DelayPolicy.RecommendDelayMs(r.VarP999Ms, r.RttP95Ms);
            r.WiredDelayMs = DelayPolicy.RecommendDelayMs(2, 1);
            r.RedDepth = DelayPolicy.RecommendRedDepth(r.LossEvents, bursts3);
            r.ParityGroup = DelayPolicy.RecommendParityGroup(r.LossPct);
            r.Verdict = Verdict(r);
            return r;
        }

        /// <summary>
        /// Variation = (arrival − send) minus its minimum within ±2.5 s. The moving floor removes clock offset
        /// and skew, so this part does not depend on clock sync at all.
        /// </summary>
        static void AnalyzeDelay(ProbeRecording rec, int[] first, long expected, ClockEstimate clock, ProfileReport r)
        {
            var t = new List<double>();
            var d = new List<double>();
            var arrival = new List<long>();
            for (long s = 0; s < expected; s++)
            {
                int i = first[s];
                if (i < 0) continue;
                t.Add(rec.SrcTimeNs[i] / 1e9);
                d.Add(rec.ArrivalNs[i] - rec.SrcTimeNs[i]);
                arrival.Add(rec.ArrivalNs[i]);
            }
            int n = t.Count;
            if (n == 0) { r.VarP50Ms = r.VarP95Ms = r.VarP99Ms = r.VarP999Ms = r.VarMaxMs = double.NaN; return; }

            var v = new double[n];
            var dq = new int[n];
            int head = 0, tail = 0, right = 0;
            for (int i = 0; i < n; i++)
            {
                while (right < n && t[right] <= t[i] + FloorWindowSec)
                {
                    while (tail > head && d[dq[tail - 1]] >= d[right]) tail--;
                    dq[tail++] = right++;
                }
                while (t[dq[head]] < t[i] - FloorWindowSec) head++;
                v[i] = (d[i] - d[dq[head]]) / 1e6;
            }
            Array.Sort(v);
            r.VarP50Ms = Stats.Percentile(v, 0.5);
            r.VarP95Ms = Stats.Percentile(v, 0.95);
            r.VarP99Ms = Stats.Percentile(v, 0.99);
            r.VarP999Ms = Stats.Percentile(v, 0.999);
            r.VarMaxMs = v[n - 1];

            if (clock.Valid)
            {
                // only the tail is inside the estimator's window, so the offset model is trustworthy there
                int from = Math.Max(0, n - Math.Max(1, rec.Rate * 30));
                var owd = new double[n - from];
                for (int i = from; i < n; i++) owd[i - from] = (d[i] + clock.OffsetAt(arrival[i])) / 1e6;
                Array.Sort(owd);
                r.OneWayMs = Stats.Percentile(owd, 0.5);
            }
        }

        static void AnalyzeGaps(ProbeRecording rec, ProfileReport r)
        {
            if (rec.Count < 2) { r.GapP50Ms = r.GapP99Ms = r.GapMaxMs = double.NaN; return; }
            var g = new double[rec.Count - 1];
            for (int i = 1; i < rec.Count; i++) g[i - 1] = (rec.ArrivalNs[i] - rec.ArrivalNs[i - 1]) / 1e6;
            Array.Sort(g);
            r.GapP50Ms = Stats.Percentile(g, 0.5);
            r.GapP99Ms = Stats.Percentile(g, 0.99);
            r.GapMaxMs = g[g.Length - 1];
        }

        static void AnalyzeRtt(ProbeRecording rec, IList<ClockSample> log, ProfileReport r)
        {
            var rtt = new List<double>();
            if (log != null)
            {
                long from = long.MinValue, to = long.MaxValue;
                if (rec.Count > 0) { from = rec.ArrivalNs[0] - 1_000_000_000L; to = rec.ArrivalNs[rec.Count - 1] + 1_000_000_000L; }
                foreach (var s in log)
                    if (s.T1 >= from && s.T1 <= to) rtt.Add(s.RttNs / 1e6);
            }
            r.RttSamples = rtt.Count;
            if (rtt.Count == 0) { r.RttP50Ms = r.RttP95Ms = r.RttP99Ms = r.RttP999Ms = double.NaN; return; }
            var a = rtt.ToArray();
            Array.Sort(a);
            r.RttP50Ms = Stats.Percentile(a, 0.5);
            r.RttP95Ms = Stats.Percentile(a, 0.95);
            r.RttP99Ms = Stats.Percentile(a, 0.99);
            r.RttP999Ms = Stats.Percentile(a, 0.999);
        }

        static string Verdict(ProfileReport r)
        {
            double net = r.VarP999Ms + 2 * r.RttP95Ms;
            var sb = new StringBuilder();
            if (double.IsNaN(net))
                sb.Append(L.T("net.v.noRtt", r.RecommendedDelayMs));
            else if (net >= 40)
                sb.Append(L.T("net.v.bad", r.VarP999Ms, 2 * r.RttP95Ms, net, r.RecommendedDelayMs, r.WiredDelayMs));
            else
                sb.Append(L.T("net.v.good", net, r.RecommendedDelayMs));

            if (r.LossPct > 1)
                sb.Append(L.T("net.v.loss", r.LossPct));
            if (r.Rate > 0 && r.MaxBurst * 1000.0 / r.Rate > 1000)
                sb.Append(L.T("net.v.gaps"));
            if (r.DurationSec < 25)
                sb.Append(L.T("net.v.short"));
            return sb.ToString();
        }
    }
}
