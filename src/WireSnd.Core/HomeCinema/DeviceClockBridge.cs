using System;
using System.Threading;
using WireSnd.Core.Clock;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>
    /// The per-device ASRC of §9/§10: carries the engine's output (rendered in the master device's callback) to a
    /// secondary device that runs on its own crystal. The writer (master callback) pushes frames into a preallocated
    /// lock-free single-producer/single-consumer ring; the reader (secondary callback) resamples them with a ratio that a
    /// PI controller steers so that the ring holds <see cref="TargetFillFrames"/> on average.
    /// <para>
    /// Fill measurement: the writer publishes (frames written, time of the write); the reader extrapolates the writer's
    /// production to its own callback time with the nominal rate. This removes the block-size sawtooth that a plain
    /// "frames in the ring" reading would alias into the controller when two callbacks beat against each other.
    /// The fill error is low-pass filtered (τ 0.5 s) before the PI controller (critically damped, ωn 0.3 rad/s); the
    /// ratio is limited to 1 ± 0.5 % with conditional integration as anti-windup.
    /// </para>
    /// <para>
    /// Interpolator: 24-tap Kaiser-windowed sinc (β 8, 256 phases, linear interpolation between phases), as the playout
    /// kernel; latency 12 frames. On underrun the reader outputs silence, counts it and waits until the ring is back at
    /// the target. On overflow the writer overwrites (drops) the oldest frames and counts it; the reader then jumps
    /// forward to the target fill.
    /// </para>
    /// </summary>
    public sealed class DeviceClockBridge
    {
        public const double MaxCorrection = 0.005;
        const int Taps = 24, Half = Taps / 2, Phases = 256;
        const double LowPassTauS = 0.5, LoopOmega = 0.3, LoopDamping = 1.0;

        static readonly float[] Kernel = BuildKernel(Taps, Phases, 1.0, 8.0);

        public int Channels { get; }
        public double SampleRate { get; }
        public int TargetFillFrames { get; }
        public int CapacityFrames { get; }
        /// <summary>Delay of the interpolator itself, in frames.</summary>
        public int InterpolatorLatencyFrames => Half;

        readonly IMonotonicClock clock;
        readonly float[] ring;
        readonly long mask;
        readonly float[] coef = new float[Taps];
        readonly double kp, ki;

        // writer-owned
        long wFrames, reservedEnd;
        long overruns;
        // published by the writer (seqlock: odd = writing)
        int seq;
        long pubFrames, pubTimeNs;
        int pubBlock;
        // published by the reader: oldest frame it may still read
        long readFloor = -(Half - 1);
        // reader-owned
        long rBase;
        double rFrac, errLp, integ, fill;
        double ratio = 1;
        bool priming = true;
        long underruns;

        /// <param name="targetFillFrames">should exceed one reader block + one writer block + callback jitter</param>
        /// <param name="capacityFrames">ring size (rounded up to a power of two); 0 = 4 × target</param>
        /// <param name="clock">time source for the fill estimate (tests inject a simulated clock)</param>
        public DeviceClockBridge(int channels, double sampleRate, int targetFillFrames, int capacityFrames = 0, IMonotonicClock clock = null)
        {
            if (channels < 1 || channels > 64) throw new ArgumentException("channels must be within 1…64", nameof(channels));
            if (!(sampleRate > 0) || double.IsInfinity(sampleRate)) throw new ArgumentException("sample rate must be positive", nameof(sampleRate));
            if (targetFillFrames <= Taps) throw new ArgumentException("target fill must exceed " + Taps + " frames", nameof(targetFillFrames));
            // Rounding up to a power of two must not wrap the signed shift back to zero.
            const int largestPower = 1 << 30;
            if (targetFillFrames > largestPower / 2 || (capacityFrames <= 0 && targetFillFrames > largestPower / 4))
                throw new ArgumentOutOfRangeException(nameof(targetFillFrames));
            if (capacityFrames > largestPower) throw new ArgumentOutOfRangeException(nameof(capacityFrames));
            if (capacityFrames <= 0) capacityFrames = 4 * targetFillFrames;
            if (capacityFrames < 2 * targetFillFrames) throw new ArgumentException("capacity must be at least twice the target fill", nameof(capacityFrames));
            int cap = 1;
            while (cap < capacityFrames) cap <<= 1;
            if ((long)cap * channels > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(capacityFrames));

            Channels = channels;
            SampleRate = sampleRate;
            TargetFillFrames = targetFillFrames;
            CapacityFrames = cap;
            mask = cap - 1;
            ring = new float[(long)cap * channels];
            this.clock = clock ?? StopwatchClock.Instance;
            // x'' = −fs·Kp·x' − fs·Ki·x  →  fs·Ki = ωn², fs·Kp = 2ζωn
            kp = 2 * LoopDamping * LoopOmega / sampleRate;
            ki = LoopOmega * LoopOmega / sampleRate;
        }

        /// <summary>Input frames consumed per output frame (reader). Above 1 = the reader catches up.</summary>
        public double Ratio => Volatile.Read(ref ratio);
        /// <summary>Estimated ring fill at the last read, in frames.</summary>
        public double FillFrames => Volatile.Read(ref fill);
        public long Underruns => Interlocked.Read(ref underruns);
        public long Overruns => Interlocked.Read(ref overruns);

        /// <summary>Writer side (master device callback only). Never blocks; on overflow the oldest frames are dropped.</summary>
        public void Write(float[] interleaved, int frames)
        {
            if (frames <= 0) return;
            if (interleaved == null || interleaved.Length < (long)frames * Channels) throw new ArgumentException("buffer is shorter than frames × channels", nameof(interleaved));
            int ch = Channels;
            long w = wFrames;
            if (w + frames - Interlocked.Read(ref readFloor) > CapacityFrames) Interlocked.Increment(ref overruns);
            // Publish the range at risk before touching the first sample. The timestamp and
            // the readable end still describe the last fully committed packet until the copy ends.
            Interlocked.Exchange(ref reservedEnd, w + frames);
            int skip = frames > CapacityFrames ? frames - CapacityFrames : 0;
            // Only the retained tail can be read. It spans at most two contiguous ranges.
            int start = (int)((w + skip) & mask);
            int count = frames - skip;
            int first = Math.Min(count, CapacityFrames - start);
            Array.Copy(interleaved, skip * ch, ring, start * ch, first * ch);
            if (count > first)
                Array.Copy(interleaved, (skip + first) * ch, ring, 0, (count - first) * ch);
            w += frames;
            wFrames = w;

            long timestamp = clock.NowNs;
            Volatile.Write(ref seq, seq + 1);
            Volatile.Write(ref pubTimeNs, timestamp);
            Volatile.Write(ref pubBlock, frames);
            Volatile.Write(ref pubFrames, w);
            Volatile.Write(ref seq, seq + 1);
        }

        /// <summary>Reader side (secondary device callback only). Always fills <paramref name="frames"/> frames.</summary>
        public void Read(float[] interleaved, int frames)
        {
            if (frames <= 0) return;
            if (interleaved == null || interleaved.Length < (long)frames * Channels) throw new ArgumentException("buffer is shorter than frames × channels", nameof(interleaved));
            int ch = Channels;

            long w, tW;
            int block;
            while (true)
            {
                int s1 = Volatile.Read(ref seq);
                w = Volatile.Read(ref pubFrames);
                tW = Volatile.Read(ref pubTimeNs);
                block = Volatile.Read(ref pubBlock);
                if ((s1 & 1) == 0 && Volatile.Read(ref seq) == s1) break;
            }
            long now = clock.NowNs;
            // writer production extrapolated to now: lower edge of the write staircase, never beyond what is written
            double est = w - block + (now - tW) * 1e-9 * SampleRate;
            if (est < w - block) est = w - block;
            if (est > w) est = w;

            double pos = rBase + rFrac;
            if (!priming && w - (rBase - (Half - 1)) > CapacityFrames) priming = true;   // overwritten: resync below
            if (priming)
            {
                if (est - pos < TargetFillFrames && w - (rBase - (Half - 1)) <= CapacityFrames)
                {
                    Array.Clear(interleaved, 0, frames * ch);
                    Volatile.Write(ref fill, est - pos);
                    return;
                }
                // A burst may have overwritten even the estimated target and the sinc look-behind.
                // In that case re-prime against the published end, never a wrapped, unrelated position.
                if (est - TargetFillFrames - (Half - 1) < w - CapacityFrames) est = w;
                pos = est - TargetFillFrames;
                rBase = (long)Math.Floor(pos);
                rFrac = pos - rBase;
                errLp = 0;
                priming = false;
            }

            // PI controller on the low-passed fill error
            double f = est - (rBase + rFrac);
            Volatile.Write(ref fill, f);
            double dt = frames / SampleRate;
            errLp += (1 - Math.Exp(-dt / LowPassTauS)) * (f - TargetFillFrames - errLp);
            double nextInteg = integ + errLp * dt;
            double u = kp * errLp + ki * nextInteg;
            if (u > MaxCorrection) u = MaxCorrection;
            else if (u < -MaxCorrection) u = -MaxCorrection;
            else integ = nextInteg;   // anti-windup: integrate only while not saturated
            double r = 1 + u;
            Volatile.Write(ref ratio, r);

            long firstNeeded = rBase - (Half - 1);
            int o = 0;
            for (; o < frames; o++)
            {
                if (rBase + Half >= w)
                {
                    Array.Clear(interleaved, o * ch, (frames - o) * ch);
                    Interlocked.Increment(ref underruns);
                    priming = true;
                    break;
                }
                double fp = rFrac * Phases;
                int p = (int)fp;
                if (p >= Phases) p = Phases - 1;
                float b = (float)(fp - p), a = 1 - b;
                int t0 = p * Taps, t1 = t0 + Taps;
                for (int k = 0; k < Taps; k++) coef[k] = Kernel[t0 + k] * a + Kernel[t1 + k] * b;
                long start = rBase - (Half - 1);
                int ob = o * ch;
                for (int c = 0; c < ch; c++)
                {
                    float acc = 0;
                    for (int k = 0; k < Taps; k++) acc += ring[((start + k) & mask) * ch + c] * coef[k];
                    interleaved[ob + c] = acc;
                }
                rFrac += r;
                if (rFrac >= 1) { long step = (long)rFrac; rBase += step; rFrac -= step; }
            }
            // A wrap can race even a consistent timestamp snapshot. Do not play a mixture
            // of generations or wait for the writer on the audio thread.
            if (Interlocked.Read(ref reservedEnd) - firstNeeded > CapacityFrames)
            {
                Array.Clear(interleaved, 0, frames * ch);
                priming = true;
                rBase = firstNeeded + (Half - 1);
                rFrac = 0;
            }
            Interlocked.Exchange(ref readFloor, rBase - (Half - 1));
        }

        // Kaiser-windowed sinc, (phases + 1) rows of taps, each row normalised to unity DC gain (as SincKernel).
        static float[] BuildKernel(int taps, int phases, double cutoff, double beta)
        {
            int half = taps / 2;
            var table = new float[(phases + 1) * taps];
            var row = new double[taps];
            double i0Beta = BesselI0(beta);
            for (int p = 0; p <= phases; p++)
            {
                double frac = (double)p / phases, sum = 0;
                for (int k = 0; k < taps; k++)
                {
                    double x = k - (half - 1) - frac;
                    double u = x / half;
                    double w = u * u >= 1 ? 0 : BesselI0(beta * Math.Sqrt(1 - u * u)) / i0Beta;
                    double arg = Math.PI * cutoff * x;
                    row[k] = (Math.Abs(arg) < 1e-12 ? 1 : Math.Sin(arg) / arg) * cutoff * w;
                    sum += row[k];
                }
                for (int k = 0; k < taps; k++) table[p * taps + k] = (float)(row[k] / sum);
            }
            return table;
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
    }
}
