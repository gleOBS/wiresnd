using System;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>Smooth gain changes (one-pole, about <c>timeMs</c> to settle 63 %); used for start-up fade-in, mute and
    /// master volume so that nothing jumps.</summary>
    public sealed class GainRamp
    {
        readonly double coef;
        double gain, target;

        public GainRamp(double sampleRate, double timeMs = 20, double initial = 0)
        {
            coef = Math.Exp(-1000.0 / (timeMs * sampleRate));
            gain = target = initial;
        }

        public double Target { get => target; set => target = value; }
        public double Gain => gain;

        /// <summary>Applies the same ramp to every channel (planar).</summary>
        public void Process(float[][] channels, int frames)
        {
            for (int i = 0; i < frames; i++)
            {
                gain = target + (gain - target) * coef;
                if (Math.Abs(gain - target) < 1e-7) gain = target;
                float g = (float)gain;
                foreach (var c in channels) if (c != null) c[i] *= g;
            }
        }
    }

    /// <summary>
    /// Protective peak limiter linked across a set of channels (one physical device). Zero latency by default: the gain
    /// drops instantly to keep peaks under the threshold and recovers with the release time; an optional look-ahead delays
    /// the audio so the gain can drop before the peak. A final clamp at ±1 is the last safety net.
    /// </summary>
    public sealed class PeakLimiter
    {
        readonly double release;
        readonly float threshold;
        readonly int lookahead;
        readonly float[][] delay;
        int dpos;
        double gain = 1;
        // peak over the look-ahead window, recomputed per sample (window is short)

        public PeakLimiter(int channels, double sampleRate, double thresholdDbfs = -1, double releaseMs = 150, double lookaheadMs = 0)
        {
            threshold = (float)Math.Pow(10, thresholdDbfs / 20);
            release = Math.Exp(-1000.0 / (releaseMs * sampleRate));
            lookahead = (int)Math.Round(lookaheadMs * sampleRate / 1000);
            if (lookahead > 0)
            {
                delay = new float[channels][];
                for (int c = 0; c < channels; c++) delay[c] = new float[lookahead];
            }
        }

        public int LatencySamples => lookahead;
        /// <summary>Current gain reduction in dB (0 = none), for the UI.</summary>
        public double ReductionDb => -20 * Math.Log10(gain);

        public void Process(float[][] ch, int frames)
        {
            for (int i = 0; i < frames; i++)
            {
                float peak = 0;
                for (int c = 0; c < ch.Length; c++) if (ch[c] != null) peak = Math.Max(peak, Math.Abs(ch[c][i]));
                if (lookahead > 0)
                    for (int c = 0; c < ch.Length && c < delay.Length; c++)
                        foreach (var x in delay[c]) peak = Math.Max(peak, Math.Abs(x));
                double need = peak > threshold ? threshold / peak : 1;
                gain = need < gain ? need : need - (need - gain) * release;
                float g = (float)gain;
                for (int c = 0; c < ch.Length; c++)
                {
                    if (ch[c] == null) continue;
                    float x = ch[c][i];
                    if (lookahead > 0 && c < delay.Length) { float d = delay[c][dpos]; delay[c][dpos] = x; x = d; }
                    x *= g;
                    ch[c][i] = x > 1 ? 1 : x < -1 ? -1 : x;
                }
                if (lookahead > 0 && ++dpos == lookahead) dpos = 0;
            }
        }
    }

    /// <summary>Feed-forward compressor for the Night preset (linked across channels, RMS detector).</summary>
    public sealed class Compressor
    {
        public double ThresholdDb { get; set; } = -24;
        public double Ratio { get; set; } = 3;
        public double MakeupDb { get; set; } = 6;
        readonly double att, rel, rmsCoef;
        double env, gainDb;

        public Compressor(double sampleRate, double attackMs = 10, double releaseMs = 250, double rmsMs = 20)
        {
            att = Math.Exp(-1000.0 / (attackMs * sampleRate));
            rel = Math.Exp(-1000.0 / (releaseMs * sampleRate));
            rmsCoef = Math.Exp(-1000.0 / (rmsMs * sampleRate));
        }

        public double ReductionDb => -gainDb;

        public void Process(float[][] ch, int frames)
        {
            double makeup = MakeupDb;
            for (int i = 0; i < frames; i++)
            {
                double p = 0;
                foreach (var c in ch) if (c != null) p = Math.Max(p, c[i] * (double)c[i]);
                env = p + (env - p) * rmsCoef;
                double lev = 10 * Math.Log10(env + 1e-20);
                double target = lev > ThresholdDb ? (ThresholdDb - lev) * (1 - 1 / Ratio) : 0;
                gainDb = target < gainDb ? target + (gainDb - target) * att : target + (gainDb - target) * rel;
                float g = (float)Math.Pow(10, (gainDb + makeup) / 20);
                foreach (var c in ch) if (c != null) c[i] *= g;
            }
        }
    }
}
