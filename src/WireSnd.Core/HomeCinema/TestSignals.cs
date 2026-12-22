using System;
using System.Threading;
using System.Collections.Generic;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>Measurement and test signals (mono, float, peak never above the amplitude).</summary>
    public static class TestSignals
    {
        public static float[] Sine(double hz, double sampleRate, int frames, double amplitude, double phase = 0)
        {
            var b = new float[Math.Max(0, frames)];
            double w = 2 * Math.PI * hz / sampleRate;
            for (int i = 0; i < b.Length; i++) b[i] = (float)(amplitude * Math.Sin(w * i + phase));
            return b;
        }

        /// <summary>Exponential (Farina) sine sweep from startHz to endHz over the whole buffer.</summary>
        public static float[] LogSweep(double startHz, double endHz, double sampleRate, int frames, double amplitude)
        {
            if (!(startHz > 0) || !(endHz > startHz)) throw new ArgumentException("need 0 < startHz < endHz");
            var b = new float[Math.Max(0, frames)];
            double T = frames / sampleRate, k = Math.Log(endHz / startHz);
            for (int i = 0; i < b.Length; i++)
            {
                double t = i / sampleRate;
                b[i] = (float)(amplitude * Math.Sin(2 * Math.PI * startHz * T / k * (Math.Exp(t * k / T) - 1)));
            }
            return b;
        }

        /// <summary>Uniform white noise in ±amplitude (deterministic for a seed).</summary>
        public static float[] WhiteNoise(int frames, double amplitude, int seed = 1)
        {
            var b = new float[Math.Max(0, frames)];
            uint s = Seed(seed);
            for (int i = 0; i < b.Length; i++) b[i] = (float)(amplitude * Uniform(ref s));
            return b;
        }

        /// <summary>Pink noise (Paul Kellet's refined filter on white noise), normalised so that its peak equals amplitude.</summary>
        public static float[] PinkNoise(int frames, double amplitude, int seed = 1)
        {
            var b = new float[Math.Max(0, frames)];
            uint s = Seed(seed);
            double b0 = 0, b1 = 0, b2 = 0, b3 = 0, b4 = 0, b5 = 0, b6 = 0;
            var raw = new double[b.Length];
            for (int i = -4096; i < b.Length; i++)   // warm-up so the slow poles start settled
            {
                double white = Uniform(ref s);
                b0 = 0.99886 * b0 + white * 0.0555179;
                b1 = 0.99332 * b1 + white * 0.0750759;
                b2 = 0.96900 * b2 + white * 0.1538520;
                b3 = 0.86650 * b3 + white * 0.3104856;
                b4 = 0.55000 * b4 + white * 0.5329522;
                b5 = -0.7616 * b5 - white * 0.0168980;
                double pink = b0 + b1 + b2 + b3 + b4 + b5 + b6 + white * 0.5362;
                b6 = white * 0.115926;
                if (i >= 0) raw[i] = pink;
            }
            double mean = 0;
            foreach (var x in raw) mean += x;
            if (raw.Length > 0) mean /= raw.Length;
            double peak = 0;
            for (int i = 0; i < raw.Length; i++) { raw[i] -= mean; peak = Math.Max(peak, Math.Abs(raw[i])); }
            double g = peak > 0 ? amplitude / peak : 0;
            float lim = (float)Math.Abs(amplitude);
            for (int i = 0; i < b.Length; i++)
            {
                float x = (float)(raw[i] * g);
                b[i] = x > lim ? lim : x < -lim ? -lim : x;   // rounding never pushes the peak past the amplitude
            }
            return b;
        }

        public static float[] Impulse(int frames, double amplitude, int position = 0)
        {
            var b = new float[Math.Max(0, frames)];
            if (position >= 0 && position < b.Length) b[position] = (float)amplitude;
            return b;
        }

        static uint Seed(int seed) { uint s = (uint)seed * 2654435761u; return s == 0 ? 0x9E3779B9u : s; }

        // xorshift32 → uniform in [−1, 1)
        static double Uniform(ref uint s)
        {
            s ^= s << 13; s ^= s >> 17; s ^= s << 5;
            return s / 2147483648.0 - 1.0;
        }
    }

    /// <summary>
    /// Speaker identification test: a pink-noise burst on one physical channel at a time across every device of a
    /// hardware profile, bypassing the routing graph. Default: −20 dBFS, 1 s burst with 20 ms raised-cosine fades, 0.5 s
    /// gap. The peak never exceeds the chosen level. With <see cref="AutoAdvance"/> the test moves to the next channel
    /// after each burst + gap; otherwise it repeats the current channel until <see cref="Next"/>.
    /// </summary>
    public sealed class ChannelTest : IRenderOverride
    {
        readonly (int Device, int Channel)[] order;
        readonly int[] devChannels;
        readonly float[] burst;
        readonly int gapFrames;
        // The UI can advance while the audio thread is inside Fill. Publish one
        // index snapshot, and keep the sample cursor on the audio thread.
        int index, pos, playing = -1, generation, seenGeneration;

        public double LevelDbfs { get; }
        public bool AutoAdvance { get; set; } = true;
        public int Count => order.Length;
        public int Index => Volatile.Read(ref index);
        public bool Done => Index >= order.Length;
        /// <summary>The channel under test, or (−1, −1) when done.</summary>
        public (int Device, int Channel) Current
        {
            get { int i = Index; return i >= order.Length ? (-1, -1) : order[i]; }
        }

        public ChannelTest(HardwareProfile hardware, double sampleRate, double levelDbfs = -20, double burstSeconds = 1,
            double gapSeconds = 0.5, double fadeMs = 20, int seed = 1, int device = -1, int channel = -1, int secondChannel = -1)
        {
            if (hardware?.Devices == null || hardware.Devices.Count == 0) throw new ArgumentException("the hardware profile has no device", nameof(hardware));
            if (!(sampleRate > 0)) throw new ArgumentException("sample rate must be positive", nameof(sampleRate));
            if (!(levelDbfs <= 0 && levelDbfs >= -80)) throw new ArgumentException("level must be within −80…0 dBFS", nameof(levelDbfs));
            if (!(burstSeconds > 0) || !(gapSeconds >= 0) || !(fadeMs >= 0)) throw new ArgumentException("burst, gap and fade must be positive");

            bool all = device == -1 && channel == -1;
            if (!all && (device < 0 || channel < 0))
                throw new ArgumentException("a single speaker requires both device and channel");
            if (secondChannel >= 0 && (all || secondChannel == channel))
                throw new ArgumentException("the second channel requires another one of the same device");

            LevelDbfs = levelDbfs;
            devChannels = new int[hardware.Devices.Count];
            var list = new List<(int, int)>();
            for (int d = 0; d < hardware.Devices.Count; d++)
            {
                devChannels[d] = hardware.Devices[d].Channels;
                var roles = hardware.Devices[d].Assignments;
                if (devChannels[d] < 1 || !Speakers.ValidAssignments(hardware.Devices[d]))
                    throw new ArgumentException("invalid channel layout for testing", nameof(hardware));
                for (int c = 0; c < devChannels[d]; c++)
                    if ((all || d == device && (c == channel || c == secondChannel)) && (c >= roles.Count || roles[c] != "-")) list.Add((d, c));
            }
            if (list.Count == 0) throw new ArgumentException("no assigned speaker at the requested position");
            order = list.ToArray();

            int n = Math.Max(1, (int)Math.Round(burstSeconds * sampleRate));
            gapFrames = (int)Math.Round(gapSeconds * sampleRate);
            burst = TestSignals.PinkNoise(n, Math.Pow(10, levelDbfs / 20), seed);
            int fade = Math.Min(n / 2, (int)Math.Round(fadeMs * sampleRate / 1000));
            for (int i = 0; i < fade; i++)
            {
                float env = (float)(0.5 * (1 - Math.Cos(Math.PI * i / fade)));   // raised cosine, ≤ 1
                burst[i] *= env;
                burst[n - 1 - i] *= env;
            }
        }

        /// <summary>Moves to the next channel (restarting the burst). False when every channel was tested.</summary>
        public bool Next()
        {
            int i = Index;
            if (i < order.Length) Interlocked.CompareExchange(ref index, i + 1, i);
            return !Done;
        }

        public void Restart() { Volatile.Write(ref index, 0); Interlocked.Increment(ref generation); }

        /// <summary>
        /// Fills every device buffer (frames × channels, interleaved): silence everywhere except the burst on the current
        /// channel. Allocates nothing.
        /// </summary>
        public void Fill(float[][] deviceInterleaved, int frames)
        {
            if (frames < 0 || deviceInterleaved == null || deviceInterleaved.Length < devChannels.Length) throw new ArgumentException("one buffer per device is required");
            for (int d = 0; d < devChannels.Length; d++)
                if (deviceInterleaved[d] == null || deviceInterleaved[d].Length < (long)frames * devChannels[d])
                    throw new ArgumentException("device buffer too short");
            for (int d = 0; d < devChannels.Length; d++)
                Array.Clear(deviceInterleaved[d], 0, frames * devChannels[d]);
            int cycle = burst.Length + gapFrames;
            for (int i = 0; i < frames; i++)
            {
                int step = Index, restart = Volatile.Read(ref generation);
                if (step >= order.Length) break;
                if (playing != step || seenGeneration != restart)
                {
                    pos = 0;
                    playing = step;
                    seenGeneration = restart;
                }
                var (dev, ch) = order[step];
                if (pos < burst.Length) deviceInterleaved[dev][i * devChannels[dev] + ch] = burst[pos];
                if (++pos >= cycle)
                {
                    pos = 0;
                    if (AutoAdvance) Interlocked.CompareExchange(ref index, step + 1, step);
                }
            }
        }
    }
}
