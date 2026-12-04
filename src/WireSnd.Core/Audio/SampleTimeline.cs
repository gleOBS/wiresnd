using System;

namespace WireSnd.Core.Audio
{
    /// <summary>
    /// The source's continuous 48 kHz sample scale and its mapping to the source's monotonic clock.
    /// Pairs (sample index, host time) from the capture device are fitted by least squares, so the slope is the
    /// real rate of the capture card. Across gaps (loopback goes quiet, the device glitches) a block is placed
    /// where the model says it belongs; the caller fills the hole with zeros or drops the overlap.
    /// Not thread-safe.
    /// </summary>
    public sealed class SampleTimeline
    {
        public const int SampleRate = 48000;
        public const double NominalNsPerSample = 1e9 / SampleRate;

        const int MaxPairs = 1024;
        const double MaxDeviation = 1e-3;                         // ±1000 ppm
        const double ContinuitySamples = SampleRate * 0.003;     // 3 ms
        const double MinSpreadSamples = SampleRate * 0.1;

        readonly long[] idx = new long[MaxPairs];
        readonly long[] ns = new long[MaxPairs];
        int count, next;
        long refIndex;
        double refNs;
        double nsPerSample = NominalNsPerSample;

        public bool HasModel => count > 0;
        public double NsPerSample => nsPerSample;

        public void Anchor(long index, long hostNs)
        {
            count = 0;
            next = 0;
            nsPerSample = NominalNsPerSample;
            AddPair(index, hostNs);
            Fit();
        }

        /// <returns>sample index of the block's first frame</returns>
        public long Place(int frames, long hostNs, bool discontinuity, long nextIndex)
        {
            if (count == 0)
            {
                Anchor(nextIndex, hostNs);
                return nextIndex;
            }
            double predicted = IndexAt(hostNs);
            long start = !discontinuity && Math.Abs(predicted - nextIndex) <= ContinuitySamples
                ? nextIndex
                : (long)Math.Round(predicted);
            AddPair(start, hostNs);
            Fit();
            return start;
        }

        public double IndexAt(long hostNs) => refIndex + (hostNs - refNs) / nsPerSample;

        public long TimeOf(long index) => (long)Math.Round(refNs + (index - refIndex) * nsPerSample);

        void AddPair(long i, long t)
        {
            idx[next] = i;
            ns[next] = t;
            next = (next + 1) % MaxPairs;
            if (count < MaxPairs) count++;
        }

        void Fit()
        {
            int last = (next - 1 + MaxPairs) % MaxPairs;
            long i0 = idx[last], t0 = ns[last];

            double sx = 0, sy = 0;
            for (int k = 0; k < count; k++) { sx += idx[k] - i0; sy += ns[k] - t0; }
            double mx = sx / count, my = sy / count;

            double sxx = 0, sxy = 0;
            for (int k = 0; k < count; k++)
            {
                double x = idx[k] - i0 - mx, y = ns[k] - t0 - my;
                sxx += x * x;
                sxy += x * y;
            }

            double slope = NominalNsPerSample;
            if (count > 1 && sxx / count > MinSpreadSamples * MinSpreadSamples / 4)
            {
                slope = sxy / sxx;
                double lo = NominalNsPerSample * (1 - MaxDeviation), hi = NominalNsPerSample * (1 + MaxDeviation);
                if (slope < lo) slope = lo;
                if (slope > hi) slope = hi;
            }
            nsPerSample = slope;
            refIndex = i0;
            refNs = t0 + (my - slope * mx);
        }
    }
}
