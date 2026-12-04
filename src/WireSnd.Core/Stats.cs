using System;
using System.Collections.Generic;

namespace WireSnd.Core
{
    public static class Stats
    {
        /// <summary>Linear-interpolated percentile of the first <paramref name="n"/> items of an ascending array.</summary>
        public static double PercentileSorted(double[] sorted, int n, double p)
        {
            if (n <= 0) return double.NaN;
            double pos = p * (n - 1);
            int lo = (int)Math.Floor(pos);
            int hi = lo + 1 < n ? lo + 1 : n - 1;
            return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
        }

        /// <summary>Sorts a copy; for analysis code, not for real-time threads.</summary>
        public static double[] SortedCopy(IEnumerable<double> values)
        {
            var a = new List<double>(values).ToArray();
            Array.Sort(a);
            return a;
        }

        public static double Percentile(double[] sorted, double p)
        {
            return PercentileSorted(sorted, sorted.Length, p);
        }
    }
}
