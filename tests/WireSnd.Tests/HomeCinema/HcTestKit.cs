using System;
using WireSnd.Core.HomeCinema;

namespace WireSnd.Tests.HomeCinema
{
    static class Hc
    {
        public static float[] Sine(double hz, double fs, int n, double amp = 0.5)
        {
            var b = new float[n];
            for (int i = 0; i < n; i++) b[i] = (float)(amp * Math.Sin(2 * Math.PI * hz * i / fs));
            return b;
        }

        /// <summary>RMS of the second half (after the filters settled).</summary>
        public static double TailRms(float[] b)
        {
            double s = 0; int n = 0;
            for (int i = b.Length / 2; i < b.Length; i++) { s += b[i] * (double)b[i]; n++; }
            return Math.Sqrt(s / n);
        }

        public static double Db(double ratio) => 20 * Math.Log10(Math.Max(ratio, 1e-12));

        public static bool AllFinite(float[] b)
        {
            foreach (var x in b) if (float.IsNaN(x) || float.IsInfinity(x)) return false;
            return true;
        }

        /// <summary>
        /// Bytes allocated by <paramref name="run"/> on this thread, the smallest of a few tries: tiered JIT can allocate
        /// once on the thread when a method is promoted, which says nothing about the code under test.
        /// </summary>
        public static long AllocatedBytes(System.Action run, int tries = 4)
        {
            long best = long.MaxValue;
            for (int t = 0; t < tries && best != 0; t++)
            {
                long before = System.GC.GetAllocatedBytesForCurrentThread();
                run();
                best = System.Math.Min(best, System.GC.GetAllocatedBytesForCurrentThread() - before);
            }
            return best;
        }

        public static float Peak(float[] b)
        {
            float p = 0;
            foreach (var x in b) p = Math.Max(p, Math.Abs(x));
            return p;
        }
    }
}
