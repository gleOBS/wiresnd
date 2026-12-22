using System;

namespace WireSnd.Core.Dsp
{
    /// <summary>
    /// Kaiser-windowed sinc as a polyphase table: Phases + 1 rows of Taps coefficients, linearly interpolated
    /// between rows. Every row is normalised to unity DC gain.
    /// </summary>
    public sealed class SincKernel
    {
        /// <summary>Fractional-delay kernel for the playout rate correction (ratio within 1 ± 0.5 %).</summary>
        public static readonly SincKernel Playout = new SincKernel(24, 256, 1.0, 8.0);

        public int Taps { get; }
        public int Half { get; }
        public int Phases { get; }
        readonly float[] table;

        /// <param name="cutoff">relative to the input Nyquist frequency; below 1 when downsampling</param>
        public SincKernel(int taps, int phases, double cutoff, double beta)
        {
            Taps = taps;
            Half = taps / 2;
            Phases = phases;
            table = new float[(phases + 1) * taps];
            var row = new double[taps];
            double i0Beta = BesselI0(beta);
            for (int p = 0; p <= phases; p++)
            {
                double frac = (double)p / phases, sum = 0;
                for (int k = 0; k < taps; k++)
                {
                    double x = k - (Half - 1) - frac;
                    double u = x / Half;
                    double w = u * u >= 1 ? 0 : BesselI0(beta * Math.Sqrt(1 - u * u)) / i0Beta;
                    double a = Math.PI * cutoff * x;
                    row[k] = (Math.Abs(a) < 1e-12 ? 1 : Math.Sin(a) / a) * cutoff * w;
                    sum += row[k];
                }
                for (int k = 0; k < taps; k++) table[p * taps + k] = (float)(row[k] / sum);
            }
        }

        static double BesselI0(double x)
        {
            double sum = 1, term = 1, q = x * x / 4;
            for (int k = 1; k < 64; k++)
            {
                term *= q / ((double)k * k);
                sum += term;
                if (term < sum * 1e-17) break;
            }
            return sum;
        }

        /// <summary>
        /// Value of interleaved stereo <paramref name="buf"/> at frame position baseIndex + frac (0 ≤ frac &lt; 1).
        /// Reads frames baseIndex − (Half − 1) … baseIndex + Half.
        /// </summary>
        public void Interpolate(float[] buf, int baseIndex, double frac, out float left, out float right)
        {
            double fp = frac * Phases;
            int p = (int)fp;
            float b = (float)(fp - p), a = 1 - b;
            int t0 = p * Taps, t1 = t0 + Taps;
            int s = (baseIndex - (Half - 1)) * 2;
            float l = 0, r = 0;
            for (int k = 0; k < Taps; k++)
            {
                float c = table[t0 + k] * a + table[t1 + k] * b;
                l += buf[s] * c;
                r += buf[s + 1] * c;
                s += 2;
            }
            left = l;
            right = r;
        }
    }

    /// <summary>
    /// Fixed-ratio streaming stereo resampler for device-rate conversion (e.g. 44.1 ↔ 48 kHz).
    /// Adds a constant delay of half the kernel length.
    /// </summary>
    public sealed class SincResampler
    {
        const int Taps = 32;

        readonly SincKernel kernel;
        readonly double step;   // input frames per output frame
        float[] buf;            // interleaved input history
        int count;              // frames in buf
        double pos;             // read position in buf, frames

        public SincResampler(int inRate, int outRate) : this(inRate, outRate, 0) { }

        /// <summary>Reserve the largest expected input packet plus the filter's retained history.</summary>
        public SincResampler(int inRate, int outRate, int maxInputFrames)
        {
            if (inRate <= 0) throw new ArgumentOutOfRangeException(nameof(inRate));
            if (outRate <= 0) throw new ArgumentOutOfRangeException(nameof(outRate));
            if (maxInputFrames < 0) throw new ArgumentOutOfRangeException(nameof(maxInputFrames));
            step = (double)inRate / outRate;
            kernel = new SincKernel(Taps, 512, Math.Min(1.0, (double)outRate / inRate) * 0.96, 9.0);
            buf = new float[Math.Max(4096, checked((maxInputFrames + Taps) * 2))];
            count = kernel.Half - 1;   // leading zeros: the first output sits on the first input frame
            pos = kernel.Half - 1;
        }

        /// <summary>Input frames by which an output frame trails the input that produced it.</summary>
        public int DelayInputFrames => kernel.Half;

        public int MaxOutput(int inFrames) => (int)(inFrames / step) + 2;

        /// <returns>output frames written</returns>
        public int Process(float[] input, int inFrames, float[] output)
        {
            if (inFrames <= 0) return 0;
            if (buf.Length < (count + inFrames) * 2) Array.Resize(ref buf, (count + inFrames) * 2 + 1024);
            Array.Copy(input, 0, buf, count * 2, inFrames * 2);
            count += inFrames;

            int produced = 0, half = kernel.Half;
            while (true)
            {
                int i = (int)pos;
                if (i + half >= count) break;
                kernel.Interpolate(buf, i, pos - i, out output[2 * produced], out output[2 * produced + 1]);
                produced++;
                pos += step;
            }

            // A high downsampling ratio may step beyond this packet. Keep the remaining skip in pos.
            int drop = Math.Min(count, (int)pos - (half - 1));
            if (drop > 0)
            {
                Array.Copy(buf, drop * 2, buf, 0, (count - drop) * 2);
                count -= drop;
                pos -= drop;
            }
            return produced;
        }
    }
}
