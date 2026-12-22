using System;
using System.Collections.Generic;
using System.Numerics;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>
    /// A multi-band crossover built as a tree: split 0 separates band 0 from the rest, split 1 separates band 1 from the
    /// rest of the rest, and so on. Band k = HP(split 0..k−1) · LP(split k) · AP(split k+1..n−1), where AP is the all-pass
    /// that LP + sign·HP of a later split forms. For Linkwitz–Riley this makes the sum of all bands an exact all-pass:
    /// flat magnitude, no hole and no doubling at any split (checked on complex responses, not magnitudes).
    /// Other families have no exact compensation; <see cref="MaxSumDeviationDb"/> tells how far from flat their sum is
    /// and the UI must show it.
    /// </summary>
    public sealed class Crossover
    {
        public double SampleRate { get; }
        public IReadOnlyList<double> Splits => splits;
        public FilterFamily Family { get; }
        public int Order { get; }
        public int BandCount => splits.Length + 1;
        /// <summary>True when the band sum is an all-pass by construction.</summary>
        public bool ExactSum => Family == FilterFamily.LinkwitzRiley;

        readonly double[] splits;
        readonly BiquadCoefficients[][] bands;
        readonly int[] signs;

        public Crossover(double sampleRate, IEnumerable<double> splitFrequencies, FilterFamily family = FilterFamily.LinkwitzRiley, int order = 4)
        {
            SampleRate = sampleRate;
            Family = family;
            Order = order;
            splits = new List<double>(splitFrequencies).ToArray();
            for (int i = 0; i < splits.Length; i++)
            {
                var probe = FilterSpec.LowPass(splits[i], family, order);
                var err = probe.Validate(sampleRate);
                if (err.Count > 0) throw new ArgumentException(string.Join("; ", err));
                if (i > 0 && splits[i] <= splits[i - 1] * 1.05) throw new ArgumentException("split frequencies must ascend (at least 5 % apart)");
            }
            if (family == FilterFamily.Biquad) throw new ArgumentException("a crossover needs an order-based family");

            int sign = FilterDesign.HighPassSign(family, order);
            int n = splits.Length;
            bands = new BiquadCoefficients[n + 1][];
            signs = new int[n + 1];
            for (int k = 0; k <= n; k++)
            {
                var s = new List<BiquadCoefficients>();
                for (int j = 0; j < k; j++) s.AddRange(FilterDesign.Design(FilterSpec.HighPass(splits[j], family, order), sampleRate));
                if (k < n) s.AddRange(FilterDesign.Design(FilterSpec.LowPass(splits[k], family, order), sampleRate));
                if (family == FilterFamily.LinkwitzRiley)
                    for (int j = k + 1; j < n; j++) s.AddRange(FilterDesign.LinkwitzRileyAllPass(sampleRate, splits[j], order));
                bands[k] = s.ToArray();
                signs[k] = k % 2 == 1 && sign < 0 ? -1 : 1;
            }
        }

        /// <summary>Sections of band k; multiply its output by <see cref="BandSign"/>.</summary>
        public BiquadCoefficients[] BandSections(int k) => (BiquadCoefficients[])bands[k].Clone();
        public int BandSign(int k) => signs[k];

        public Complex Response(int band, double hz) => signs[band] * FilterDesign.Response(bands[band], hz, SampleRate);

        public Complex SumResponse(double hz)
        {
            Complex s = Complex.Zero;
            for (int k = 0; k < bands.Length; k++) s += Response(k, hz);
            return s;
        }

        /// <summary>Largest |20·log10|sum|| on a log grid from 20 Hz to min(20 kHz, 0.45·fs).</summary>
        public double MaxSumDeviationDb(int points = 200)
        {
            double lo = 20, hi = Math.Min(20000, FilterSpec.MaxFrequency(SampleRate)), worst = 0;
            for (int i = 0; i < points; i++)
            {
                double f = lo * Math.Pow(hi / lo, i / (points - 1.0));
                worst = Math.Max(worst, Math.Abs(FilterDesign.Db(SumResponse(f))));
            }
            return worst;
        }

        /// <summary>A processor with its own filter state (one per audio channel).</summary>
        public Splitter CreateSplitter() => new Splitter(this);

        public sealed class Splitter
        {
            readonly BiquadCascade[] cascades;
            readonly float[] gains;

            internal Splitter(Crossover x)
            {
                cascades = new BiquadCascade[x.bands.Length];
                gains = new float[x.bands.Length];
                for (int k = 0; k < cascades.Length; k++) { cascades[k] = new BiquadCascade(x.bands[k]); gains[k] = x.signs[k]; }
            }

            public int BandCount => cascades.Length;

            /// <summary>Split <paramref name="input"/> into band buffers (each at least <paramref name="count"/> long).</summary>
            public void Process(float[] input, int count, float[][] bandsOut)
            {
                for (int k = 0; k < cascades.Length; k++)
                {
                    var o = bandsOut[k];
                    float g = gains[k];
                    for (int i = 0; i < count; i++) o[i] = input[i] * g;
                    cascades[k].Process(o, 0, count);
                }
            }

            public void Reset() { foreach (var c in cascades) c.Reset(); }
        }
    }
}
