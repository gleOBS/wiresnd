using System;
using System.Collections.Generic;

namespace WireSnd.Core.Clock
{
    /// <summary>One NTP-lite exchange: T1/T4 on the local clock, T2/T3 on the remote clock, ns.</summary>
    public struct ClockSample
    {
        public long T1 { get; set; }
        public long T2 { get; set; }
        public long T3 { get; set; }
        public long T4 { get; set; }

        public ClockSample(long t1, long t2, long t3, long t4) { T1 = t1; T2 = t2; T3 = t3; T4 = t4; }

        // Both endpoints measure monotonic intervals. A backwards server clock
        // would otherwise look like extra network delay and shift the offset.
        internal bool Usable => T4 >= T1 && T3 >= T2 && T4 - T1 >= 0 && T3 - T2 >= 0 && RttNs >= 0;

        public long RttNs => (T4 - T1) - (T3 - T2);

        /// <summary>Remote minus local: ((T2 - T1) + (T3 - T4)) / 2.</summary>
        public double OffsetNs => ((T2 - T1) + (double)(T3 - T4)) / 2.0;

        public long LocalMidNs => T1 + (T4 - T1) / 2;
    }

    /// <summary>Linear model remote(t) = t + OffsetNs + SkewPpm * 1e-6 * (t - RefLocalNs).</summary>
    public struct ClockEstimate
    {
        public bool Valid { get; set; }
        public bool Converged { get; set; }          // skew is being fitted, not assumed zero
        public long RefLocalNs { get; set; }
        public double OffsetNs { get; set; }
        public double SkewPpm { get; set; }
        public long RttMinNs { get; set; }
        public long RttP20Ns { get; set; }
        public long RttP50Ns { get; set; }
        public long RttP95Ns { get; set; }
        public int Points { get; set; }
        public double ResidualRmsNs { get; set; }

        public double OffsetAt(long localNs) => OffsetNs + SkewPpm * 1e-6 * (localNs - RefLocalNs);

        public long ToRemote(long localNs) => localNs + (long)Math.Round(OffsetAt(localNs));

        public long ToLocal(long remoteNs)
        {
            // Solve the affine model for local time. One fixed-point iteration
            // leaves an error proportional to elapsed time times skew squared.
            double scale = 1 + SkewPpm * 1e-6;
            return remoteNs - (long)Math.Round(OffsetAt(remoteNs) / scale);
        }

        /// <summary>Worst case error from path asymmetry; it cannot be measured, only bounded.</summary>
        public double AsymmetryBoundNs => RttMinNs / 2.0;
    }

    /// <summary>
    /// Offset + skew from NTP-lite exchanges. Wi-Fi delays are asymmetric and heavy-tailed, so only the
    /// fastest exchange of each 2 s bucket is used (about the best 10-20 % at 4 exchanges/s), slow buckets
    /// are rejected by a median/MAD test, and the rest is fitted by weighted least squares with exponential
    /// forgetting. Not thread-safe: the caller serialises access.
    /// </summary>
    public sealed class ClockEstimator
    {
        public long WindowNs { get; set; } = 45_000_000_000L;
        public long BucketNs { get; set; } = 2_000_000_000L;
        public double ForgetTauSec { get; set; } = 30;
        public long MinSkewSpanNs { get; set; } = 10_000_000_000L;
        public double MaxSkewPpm { get; set; } = 1000;

        readonly List<ClockSample> window = new List<ClockSample>(4096);
        readonly List<ClockSample> points = new List<ClockSample>(64);
        double[] scratch = new double[1024];
        ClockEstimate current;

        public ClockEstimate Current => current;
        public int WindowCount => window.Count;

        public void Reset()
        {
            window.Clear();
            current = default;
        }

        public void Add(ClockSample s)
        {
            if (!s.Usable) return;

            // replies may arrive out of order; keep the window sorted by time
            int i = window.Count;
            while (i > 0 && window[i - 1].LocalMidNs > s.LocalMidNs) i--;
            window.Insert(i, s);

            long cutoff = window[window.Count - 1].LocalMidNs - WindowNs;
            int drop = 0;
            while (drop < window.Count && window[drop].LocalMidNs < cutoff) drop++;
            if (drop > 0) window.RemoveRange(0, drop);

            Recompute();
        }

        /// <summary>Out-of-sample error of the current model for a new exchange (NaN until converged).</summary>
        public double PredictionErrorNs(ClockSample s)
        {
            return current.Converged ? s.OffsetNs - current.OffsetAt(s.LocalMidNs) : double.NaN;
        }

        void Recompute()
        {
            int n = window.Count;
            if (scratch.Length < n) scratch = new double[n * 2];

            for (int i = 0; i < n; i++) scratch[i] = window[i].RttNs;
            Array.Sort(scratch, 0, n);
            var e = new ClockEstimate
            {
                Valid = true,
                RttMinNs = (long)scratch[0],
                RttP20Ns = (long)Stats.PercentileSorted(scratch, n, 0.2),
                RttP50Ns = (long)Stats.PercentileSorted(scratch, n, 0.5),
                RttP95Ns = (long)Stats.PercentileSorted(scratch, n, 0.95),
                RefLocalNs = window[n - 1].LocalMidNs,
            };

            SelectBucketMinima();

            long span = points.Count > 1 ? points[points.Count - 1].LocalMidNs - points[0].LocalMidNs : 0;
            if (points.Count < 4 || span < MinSkewSpanNs)
                FitOffsetOnly(ref e);
            else
                FitOffsetAndSkew(ref e);

            current = e;
        }

        void SelectBucketMinima()
        {
            points.Clear();
            long key = long.MinValue;
            for (int i = 0; i < window.Count; i++)
            {
                var s = window[i];
                long k = s.LocalMidNs / BucketNs;
                if (k != key) { points.Add(s); key = k; }
                else if (s.RttNs < points[points.Count - 1].RttNs) points[points.Count - 1] = s;
            }

            // a bucket whose best exchange was still slow (retries, background scan) is an outlier
            int m = points.Count;
            if (m < 3) return;
            for (int i = 0; i < m; i++) scratch[i] = points[i].RttNs;
            Array.Sort(scratch, 0, m);
            double med = Stats.PercentileSorted(scratch, m, 0.5);
            for (int i = 0; i < m; i++) scratch[i] = Math.Abs(points[i].RttNs - med);
            Array.Sort(scratch, 0, m);
            double mad = Stats.PercentileSorted(scratch, m, 0.5);
            double limit = med + Math.Max(3 * 1.4826 * mad, 500_000);

            int w = 0;
            for (int i = 0; i < m; i++)
                if (points[i].RttNs <= limit) points[w++] = points[i];
            points.RemoveRange(w, m - w);
        }

        void FitOffsetOnly(ref ClockEstimate e)
        {
            // start-up: too short to see skew; average the fastest ~15 % of exchanges
            int n = window.Count;
            int k = Math.Max(1, (int)Math.Ceiling(n * 0.15));
            for (int i = 0; i < n; i++) scratch[i] = window[i].RttNs;
            Array.Sort(scratch, 0, n);
            double thr = scratch[k - 1];

            double sum = 0;
            int c = 0;
            for (int i = 0; i < n; i++)
            {
                if (window[i].RttNs > thr) continue;
                double o = window[i].OffsetNs;
                sum += o;
                scratch[c++] = o;
            }
            e.OffsetNs = sum / c;
            e.SkewPpm = 0;
            e.Points = c;
            // Uptime differences can be orders of magnitude larger than jitter.
            // Subtract the mean before squaring to retain small residuals.
            double residuals = 0;
            for (int i = 0; i < c; i++)
            {
                double delta = scratch[i] - e.OffsetNs;
                residuals += delta * delta;
            }
            e.ResidualRmsNs = Math.Sqrt(residuals / c);
            e.Converged = false;
        }

        void FitOffsetAndSkew(ref ClockEstimate e)
        {
            long tRef = e.RefLocalNs;
            double sw = 0, sx = 0, sy = 0;
            double y0 = points[points.Count - 1].OffsetNs;   // centre y to keep doubles well-conditioned
            foreach (var p in points)
            {
                double x = (p.LocalMidNs - tRef) / 1e9;
                double w = Math.Exp(x / ForgetTauSec);
                sw += w; sx += w * x; sy += w * (p.OffsetNs - y0);
            }
            double mx = sx / sw, my = sy / sw;

            double sxx = 0, sxy = 0;
            foreach (var p in points)
            {
                double x = (p.LocalMidNs - tRef) / 1e9;
                double w = Math.Exp(x / ForgetTauSec);
                sxx += w * (x - mx) * (x - mx);
                sxy += w * (x - mx) * (p.OffsetNs - y0 - my);
            }

            double slope = sxx > 0 ? sxy / sxx : 0;                     // ns per second
            double maxSlope = MaxSkewPpm * 1000;
            if (slope > maxSlope) slope = maxSlope;
            if (slope < -maxSlope) slope = -maxSlope;
            double a = my - slope * mx;

            double r2 = 0;
            foreach (var p in points)
            {
                double x = (p.LocalMidNs - tRef) / 1e9;
                double w = Math.Exp(x / ForgetTauSec);
                double r = p.OffsetNs - y0 - (a + slope * x);
                r2 += w * r * r;
            }

            e.OffsetNs = y0 + a;
            e.SkewPpm = slope / 1000.0;
            e.Points = points.Count;
            e.ResidualRmsNs = Math.Sqrt(r2 / sw);
            e.Converged = true;
        }
    }
}
