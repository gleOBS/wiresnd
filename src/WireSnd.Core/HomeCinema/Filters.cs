using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;

namespace WireSnd.Core.HomeCinema
{
    public enum FilterType { FullRange, LowPass, HighPass, BandPass, BandStop, LowShelf, HighShelf, Peak, AllPass }

    /// <summary>
    /// Filter family for low/high-pass (and band) filters. <see cref="Biquad"/> is one second-order section with a free Q
    /// (expert mode); the others take an order. Linkwitz–Riley exists only for even orders (LR2 = 12 dB/oct,
    /// LR4 = 24 dB/oct, LR8 = 48 dB/oct), Bessel only for orders 2–4 (−3 dB normalised).
    /// </summary>
    public enum FilterFamily { Butterworth, LinkwitzRiley, Bessel, Biquad }

    /// <summary>One user filter. Frequencies in Hz, gain in dB. For BandPass/BandStop of family ≠ Biquad, Frequency is the
    /// lower and Frequency2 the upper edge; for a Biquad band filter Frequency is the center and Q the width.</summary>
    public sealed class FilterSpec
    {
        public FilterType Type { get; set; } = FilterType.FullRange;
        public FilterFamily Family { get; set; } = FilterFamily.LinkwitzRiley;
        public double Frequency { get; set; } = 1000;
        public double Frequency2 { get; set; }
        public double Q { get; set; } = 0.7071067811865476;
        public double GainDb { get; set; }
        public int Order { get; set; } = 4;
        public bool Bypass { get; set; }

        public FilterSpec Clone() => (FilterSpec)MemberwiseClone();

        public static FilterSpec LowPass(double hz, FilterFamily family = FilterFamily.LinkwitzRiley, int order = 4) =>
            new FilterSpec { Type = FilterType.LowPass, Frequency = hz, Family = family, Order = order };
        public static FilterSpec HighPass(double hz, FilterFamily family = FilterFamily.LinkwitzRiley, int order = 4) =>
            new FilterSpec { Type = FilterType.HighPass, Frequency = hz, Family = family, Order = order };
        public static FilterSpec Band(double lowHz, double highHz, FilterFamily family = FilterFamily.LinkwitzRiley, int order = 4) =>
            new FilterSpec { Type = FilterType.BandPass, Frequency = lowHz, Frequency2 = highHz, Family = family, Order = order };
        public static FilterSpec Peak(double hz, double gainDb, double q) =>
            new FilterSpec { Type = FilterType.Peak, Frequency = hz, GainDb = gainDb, Q = q, Family = FilterFamily.Biquad };

        /// <summary>Highest frequency a filter may use: a safe margin below Nyquist where bilinear designs stay well-behaved.</summary>
        public static double MaxFrequency(double sampleRate) => sampleRate * 0.45;
        public const double MinFrequency = 5;

        /// <summary>Errors that make the filter unusable; an empty list means valid.</summary>
        public List<string> Validate(double sampleRate)
        {
            var e = new List<string>();
            bool badGain = double.IsNaN(GainDb) || GainDb < -36 || GainDb > 24;
            if (Type == FilterType.FullRange)
            {
                // A flat filter still applies its gain.
                if (badGain) e.Add("gain must be within −36…+24 dB");
                return e;
            }
            double max = MaxFrequency(sampleRate);
            bool Bad(double f) => double.IsNaN(f) || double.IsInfinity(f) || f < MinFrequency || f > max;
            string R(double f) => f.ToString("0.#", CultureInfo.InvariantCulture);
            if (Bad(Frequency)) e.Add("frequency " + R(Frequency) + " Hz is outside " + R(MinFrequency) + "–" + R(max) + " Hz");
            bool twoEdges = (Type == FilterType.BandPass || Type == FilterType.BandStop) && Family != FilterFamily.Biquad;
            if (twoEdges)
            {
                if (Bad(Frequency2)) e.Add("upper frequency " + R(Frequency2) + " Hz is outside " + R(MinFrequency) + "–" + R(max) + " Hz");
                else if (Frequency2 <= Frequency * 1.01) e.Add("upper frequency must be above the lower one");
            }
            bool usesQ = Family == FilterFamily.Biquad || Type == FilterType.Peak || Type == FilterType.LowShelf
                || Type == FilterType.HighShelf || Type == FilterType.AllPass;
            if (usesQ && (double.IsNaN(Q) || Q < 0.1 || Q > 30)) e.Add("Q must be within 0.1–30");
            if (badGain) e.Add("gain must be within −36…+24 dB");
            bool usesOrder = !usesQ;
            if (usesOrder)
            {
                switch (Family)
                {
                    case FilterFamily.Butterworth: if (Order < 1 || Order > 8) e.Add("Butterworth order must be 1–8"); break;
                    case FilterFamily.LinkwitzRiley: if (Order < 2 || Order > 8 || Order % 2 != 0) e.Add("Linkwitz–Riley order must be 2, 4, 6 or 8"); break;
                    case FilterFamily.Bessel: if (Order < 2 || Order > 4) e.Add("Bessel order must be 2–4"); break;
                }
            }
            return e;
        }

        /// <summary>Slope in dB per octave for order-based filters (6 dB per order).</summary>
        public int SlopeDbPerOctave => 6 * Order;
    }

    /// <summary>Normalised biquad: y = b0 x + b1 x1 + b2 x2 − a1 y1 − a2 y2.</summary>
    public struct BiquadCoefficients
    {
        public double B0 { get; set; }
        public double B1 { get; set; }
        public double B2 { get; set; }
        public double A1 { get; set; }
        public double A2 { get; set; }

        public static readonly BiquadCoefficients Identity = new BiquadCoefficients { B0 = 1 };

        public Complex Response(double hz, double sampleRate)
        {
            double w = 2 * Math.PI * hz / sampleRate;
            var z1 = Complex.FromPolarCoordinates(1, -w);
            var z2 = z1 * z1;
            return (B0 + B1 * z1 + B2 * z2) / (1 + A1 * z1 + A2 * z2);
        }

        /// <summary>Poles inside the unit circle with a margin.</summary>
        public bool IsStable => Math.Abs(A2) < 0.99999 && Math.Abs(A1) < 1 + A2;

        public bool IsFinite => !(double.IsNaN(B0) || double.IsNaN(B1) || double.IsNaN(B2) || double.IsNaN(A1) || double.IsNaN(A2)
            || double.IsInfinity(B0) || double.IsInfinity(B1) || double.IsInfinity(B2) || double.IsInfinity(A1) || double.IsInfinity(A2));

        public BiquadCoefficients Scaled(double g) => new BiquadCoefficients { B0 = B0 * g, B1 = B1 * g, B2 = B2 * g, A1 = A1, A2 = A2 };
    }

    /// <summary>A cascade of biquads with 64-bit state (transposed direct form II). Not thread-safe; one per audio path.</summary>
    public sealed class BiquadCascade
    {
        readonly BiquadCoefficients[] c;
        readonly double[] z1, z2;

        public BiquadCascade(BiquadCoefficients[] sections)
        {
            c = sections == null || sections.Length == 0 ? Array.Empty<BiquadCoefficients>() : (BiquadCoefficients[])sections.Clone();
            z1 = new double[c.Length];
            z2 = new double[c.Length];
        }

        public int Sections => c.Length;

        public void Reset() { Array.Clear(z1, 0, z1.Length); Array.Clear(z2, 0, z2.Length); }

        public double Process(double x)
        {
            for (int k = 0; k < c.Length; k++)
            {
                double y = c[k].B0 * x + z1[k];
                z1[k] = c[k].B1 * x - c[k].A1 * y + z2[k];
                z2[k] = c[k].B2 * x - c[k].A2 * y;
                // After sound stops the state decays into subnormal numbers, which the CPU computes many times slower.
                if (Math.Abs(z1[k]) < 1e-30) z1[k] = 0;
                if (Math.Abs(z2[k]) < 1e-30) z2[k] = 0;
                x = y;
            }
            return x;
        }

        public void Process(float[] buf, int offset, int count)
        {
            if (c.Length == 0) return;
            for (int i = offset, end = offset + count; i < end; i++)
            {
                double y = Process((double)buf[i]);
                // flush denormals and guard against runaway state (should never trigger with validated coefficients)
                if (Math.Abs(y) < 1e-30) y = 0;
                else if (double.IsNaN(y) || Math.Abs(y) > 1e6) { Reset(); y = 0; }
                buf[i] = (float)y;
            }
        }

        public Complex Response(double hz, double sampleRate)
        {
            Complex r = Complex.One;
            for (int k = 0; k < c.Length; k++) r *= c[k].Response(hz, sampleRate);
            return r;
        }
    }

    /// <summary>
    /// Filter design. Second-order sections follow the RBJ "Audio EQ Cookbook" (bilinear transform with pre-warping),
    /// so a low-pass and a high-pass of the same prototype keep the analog complementarity exactly.
    /// </summary>
    public static class FilterDesign
    {
        public static BiquadCoefficients LowPass2(double fs, double f, double q) => Rbj(fs, f, q, 0, Kind.LP);
        public static BiquadCoefficients HighPass2(double fs, double f, double q) => Rbj(fs, f, q, 0, Kind.HP);
        public static BiquadCoefficients BandPass2(double fs, double f, double q) => Rbj(fs, f, q, 0, Kind.BP);
        public static BiquadCoefficients Notch2(double fs, double f, double q) => Rbj(fs, f, q, 0, Kind.Notch);
        public static BiquadCoefficients AllPass2(double fs, double f, double q) => Rbj(fs, f, q, 0, Kind.AP);
        public static BiquadCoefficients PeakEq(double fs, double f, double q, double gainDb) => Rbj(fs, f, q, gainDb, Kind.Peak);
        public static BiquadCoefficients LowShelf(double fs, double f, double q, double gainDb) => Rbj(fs, f, q, gainDb, Kind.LowShelf);
        public static BiquadCoefficients HighShelf(double fs, double f, double q, double gainDb) => Rbj(fs, f, q, gainDb, Kind.HighShelf);

        public static BiquadCoefficients LowPass1(double fs, double f)
        {
            double k = Math.Tan(Math.PI * f / fs), n = 1 / (1 + k);
            return new BiquadCoefficients { B0 = k * n, B1 = k * n, A1 = (k - 1) * n };
        }

        public static BiquadCoefficients HighPass1(double fs, double f)
        {
            double k = Math.Tan(Math.PI * f / fs), n = 1 / (1 + k);
            return new BiquadCoefficients { B0 = n, B1 = -n, A1 = (k - 1) * n };
        }

        /// <summary>First-order all-pass (1 − s)/(1 + s) at f.</summary>
        public static BiquadCoefficients AllPass1(double fs, double f)
        {
            double k = Math.Tan(Math.PI * f / fs), a = (k - 1) / (k + 1);
            return new BiquadCoefficients { B0 = a, B1 = 1, A1 = a };
        }

        enum Kind { LP, HP, BP, Notch, AP, Peak, LowShelf, HighShelf }

        static BiquadCoefficients Rbj(double fs, double f, double q, double gainDb, Kind kind)
        {
            double w0 = 2 * Math.PI * f / fs, cos = Math.Cos(w0), sin = Math.Sin(w0);
            double alpha = sin / (2 * q), A = Math.Pow(10, gainDb / 40);
            double b0, b1, b2, a0, a1, a2;
            switch (kind)
            {
                case Kind.LP: b0 = (1 - cos) / 2; b1 = 1 - cos; b2 = b0; a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha; break;
                case Kind.HP: b0 = (1 + cos) / 2; b1 = -(1 + cos); b2 = b0; a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha; break;
                case Kind.BP: b0 = alpha; b1 = 0; b2 = -alpha; a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha; break;
                case Kind.Notch: b0 = 1; b1 = -2 * cos; b2 = 1; a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha; break;
                case Kind.AP: b0 = 1 - alpha; b1 = -2 * cos; b2 = 1 + alpha; a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha; break;
                case Kind.Peak: b0 = 1 + alpha * A; b1 = -2 * cos; b2 = 1 - alpha * A; a0 = 1 + alpha / A; a1 = -2 * cos; a2 = 1 - alpha / A; break;
                case Kind.LowShelf:
                    {
                        double sq = 2 * Math.Sqrt(A) * alpha;
                        b0 = A * ((A + 1) - (A - 1) * cos + sq); b1 = 2 * A * ((A - 1) - (A + 1) * cos); b2 = A * ((A + 1) - (A - 1) * cos - sq);
                        a0 = (A + 1) + (A - 1) * cos + sq; a1 = -2 * ((A - 1) + (A + 1) * cos); a2 = (A + 1) + (A - 1) * cos - sq;
                        break;
                    }
                default:
                    {
                        double sq = 2 * Math.Sqrt(A) * alpha;
                        b0 = A * ((A + 1) + (A - 1) * cos + sq); b1 = -2 * A * ((A - 1) + (A + 1) * cos); b2 = A * ((A + 1) + (A - 1) * cos - sq);
                        a0 = (A + 1) - (A - 1) * cos + sq; a1 = 2 * ((A - 1) - (A + 1) * cos); a2 = (A + 1) - (A - 1) * cos - sq;
                        break;
                    }
            }
            return new BiquadCoefficients { B0 = b0 / a0, B1 = b1 / a0, B2 = b2 / a0, A1 = a1 / a0, A2 = a2 / a0 };
        }

        /// <summary>Q of each second-order section of an N-th order Butterworth prototype; a trailing NaN marks the
        /// first-order section of an odd order.</summary>
        public static double[] ButterworthQs(int order)
        {
            var q = new List<double>();
            for (int k = 0; k < order / 2; k++) q.Add(1 / (2 * Math.Sin(Math.PI * (2 * k + 1) / (2.0 * order))));
            if (order % 2 == 1) q.Add(double.NaN);
            return q.ToArray();
        }

        // Bessel, −3 dB at the cutoff: (frequency multiplier for low-pass, Q) per section; Q NaN = first-order section.
        static readonly (double, double)[][] BesselSections =
        {
            null, null,
            new[] { (1.27201965, 0.57735027) },
            new[] { (1.32267579, double.NaN), (1.44761713, 0.69104914) },
            new[] { (1.43017155, 0.52193748), (1.60391575, 0.80545699) },
        };

        static void Pass(List<BiquadCoefficients> s, double fs, double f, FilterFamily fam, int order, bool high)
        {
            switch (fam)
            {
                case FilterFamily.Butterworth:
                case FilterFamily.LinkwitzRiley:
                    {
                        int n = fam == FilterFamily.LinkwitzRiley ? order / 2 : order;
                        int times = fam == FilterFamily.LinkwitzRiley ? 2 : 1;
                        for (int t = 0; t < times; t++)
                            foreach (var q in ButterworthQs(n))
                                s.Add(double.IsNaN(q) ? (high ? HighPass1(fs, f) : LowPass1(fs, f)) : (high ? HighPass2(fs, f, q) : LowPass2(fs, f, q)));
                        break;
                    }
                case FilterFamily.Bessel:
                    foreach (var (m, q) in BesselSections[order])
                    {
                        // Scale the pre-warped cutoff, not the frequency in Hz: f · m can pass Nyquist and turn unstable.
                        double fc = fs / Math.PI * Math.Atan(Math.Tan(Math.PI * f / fs) * (high ? 1 / m : m));
                        s.Add(double.IsNaN(q) ? (high ? HighPass1(fs, fc) : LowPass1(fs, fc)) : (high ? HighPass2(fs, fc, q) : LowPass2(fs, fc, q)));
                    }
                    break;
                default:
                    throw new ArgumentException("free-Q biquads are designed elsewhere");
            }
        }

        /// <summary>
        /// The sign that makes LP + sign·HP of one crossover point an all-pass: (−1)^(N/2) for Linkwitz–Riley of order N,
        /// used for LR2 (inverted) and LR6. Other families: +1 (their sums are not flat anyway, see <see cref="Crossover"/>).
        /// </summary>
        public static int HighPassSign(FilterFamily family, int order) =>
            family == FilterFamily.LinkwitzRiley && (order / 2) % 2 == 1 ? -1 : 1;

        /// <summary>All-pass equal to LP + sign·HP of a Linkwitz–Riley crossover of this order (product of the
        /// Butterworth sections turned into all-passes).</summary>
        public static BiquadCoefficients[] LinkwitzRileyAllPass(double fs, double f, int order)
        {
            var s = new List<BiquadCoefficients>();
            foreach (var q in ButterworthQs(order / 2)) s.Add(double.IsNaN(q) ? AllPass1(fs, f) : AllPass2(fs, f, q));
            return s.ToArray();
        }

        /// <summary>Second-order sections for a validated spec. Throws on an invalid spec.</summary>
        public static BiquadCoefficients[] Design(FilterSpec spec, double fs)
        {
            var err = spec.Validate(fs);
            if (err.Count > 0) throw new ArgumentException(string.Join("; ", err));
            var s = new List<BiquadCoefficients>();
            if (spec.Bypass) return s.ToArray();
            double f = spec.Frequency;
            switch (spec.Type)
            {
                case FilterType.FullRange: break;
                case FilterType.Peak: s.Add(PeakEq(fs, f, spec.Q, spec.GainDb)); break;
                case FilterType.LowShelf: s.Add(LowShelf(fs, f, spec.Q, spec.GainDb)); break;
                case FilterType.HighShelf: s.Add(HighShelf(fs, f, spec.Q, spec.GainDb)); break;
                case FilterType.AllPass: s.Add(AllPass2(fs, f, spec.Q)); break;
                case FilterType.LowPass:
                case FilterType.HighPass:
                    if (spec.Family == FilterFamily.Biquad) s.Add(spec.Type == FilterType.LowPass ? LowPass2(fs, f, spec.Q) : HighPass2(fs, f, spec.Q));
                    else Pass(s, fs, f, spec.Family, spec.Order, spec.Type == FilterType.HighPass);
                    break;
                case FilterType.BandPass:
                    if (spec.Family == FilterFamily.Biquad) s.Add(BandPass2(fs, f, spec.Q));
                    else { Pass(s, fs, f, spec.Family, spec.Order, true); Pass(s, fs, spec.Frequency2, spec.Family, spec.Order, false); }
                    break;
                case FilterType.BandStop:
                    if (spec.Family == FilterFamily.Biquad) s.Add(Notch2(fs, f, spec.Q));
                    else throw new ArgumentException("an order-based band-stop is built by the router as a complementary split (Redirect/Suppress)");
                    break;
            }
            if (spec.Type != FilterType.Peak && spec.Type != FilterType.LowShelf && spec.Type != FilterType.HighShelf && spec.GainDb != 0 && s.Count > 0)
                s[0] = s[0].Scaled(Math.Pow(10, spec.GainDb / 20));
            else if (spec.Type == FilterType.FullRange && spec.GainDb != 0)
                s.Add(BiquadCoefficients.Identity.Scaled(Math.Pow(10, spec.GainDb / 20)));
            foreach (var c in s)
                if (!c.IsFinite || !c.IsStable) throw new ArgumentException("filter coefficients are unstable");
            return s.ToArray();
        }

        public static Complex Response(BiquadCoefficients[] sections, double hz, double fs)
        {
            Complex r = Complex.One;
            foreach (var c in sections) r *= c.Response(hz, fs);
            return r;
        }

        public static double Db(Complex h) => 20 * Math.Log10(Math.Max(h.Magnitude, 1e-12));
    }
}
