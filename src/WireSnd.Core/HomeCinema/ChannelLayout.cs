using System;
using System.Collections.Generic;
using System.Globalization;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>
    /// Speaker positions. The numeric value is the bit index in the WAVEFORMATEXTENSIBLE dwChannelMask
    /// (SPEAKER_FRONT_LEFT = 1 &lt;&lt; 0 ... SPEAKER_SIDE_RIGHT = 1 &lt;&lt; 10).
    /// </summary>
    public enum Speaker
    {
        FL = 0, FR = 1, FC = 2, LFE = 3, BL = 4, BR = 5, FLC = 6, FRC = 7, BC = 8, SL = 9, SR = 10,
    }

    /// <summary>
    /// An ordered set of speakers. Interleaved channel order is ascending bit order of the mask, as WAVEFORMATEXTENSIBLE
    /// defines it. <see cref="MaskReported"/> is false when the layout was guessed from a bare channel count: the UI must
    /// then say that the format is not confirmed (§7: honest format detection).
    /// </summary>
    public sealed class ChannelLayout : IEquatable<ChannelLayout>
    {
        public const uint KnownBits = 0x7FF;

        public uint Mask { get; }
        public string Name { get; }
        public bool MaskReported { get; }
        public IReadOnlyList<Speaker> Speakers => speakers;
        public int Count => speakers.Length;

        readonly Speaker[] speakers;

        ChannelLayout(uint mask, string name, bool reported)
        {
            Mask = mask;
            MaskReported = reported;
            var list = new List<Speaker>();
            for (int b = 0; b <= 10; b++)
                if ((mask & (1u << b)) != 0) list.Add((Speaker)b);
            speakers = list.ToArray();
            Name = name ?? Describe(mask);
        }

        public static readonly ChannelLayout Mono = new ChannelLayout(0x4, "Mono", true);
        public static readonly ChannelLayout Stereo = new ChannelLayout(0x3, "Stereo", true);
        public static readonly ChannelLayout Quad = new ChannelLayout(0x33, "Quad", true);
        public static readonly ChannelLayout Surround51Back = new ChannelLayout(0x3F, "5.1 (back)", true);
        public static readonly ChannelLayout Surround51Side = new ChannelLayout(0x60F, "5.1 (side)", true);
        public static readonly ChannelLayout Surround71 = new ChannelLayout(0x63F, "7.1", true);

        /// <summary>A layout from a reported channel mask. Bits this code does not know (top speakers) are rejected.</summary>
        public static ChannelLayout FromMask(uint mask, int channelCount)
        {
            if (mask == 0) return FromChannelCount(channelCount);
            if ((mask & ~KnownBits) != 0)
                throw new NotSupportedException("channel mask 0x" + mask.ToString("X", CultureInfo.InvariantCulture) + " has speakers this build does not route");
            var l = new ChannelLayout(mask, null, true);
            if (l.Count != channelCount)
                throw new ArgumentException("channel mask has " + l.Count + " speakers but the format has " + channelCount + " channels");
            foreach (var k in new[] { Mono, Stereo, Quad, Surround51Back, Surround51Side, Surround71 })
                if (k.Mask == mask) return k;
            return l;
        }

        /// <summary>The usual layout for a channel count when no mask was reported (MaskReported = false).</summary>
        public static ChannelLayout FromChannelCount(int channels)
        {
            switch (channels)
            {
                case 1: return new ChannelLayout(Mono.Mask, Mono.Name, false);
                case 2: return new ChannelLayout(Stereo.Mask, Stereo.Name, false);
                case 4: return new ChannelLayout(Quad.Mask, Quad.Name, false);
                case 6: return new ChannelLayout(Surround51Back.Mask, Surround51Back.Name, false);
                case 8: return new ChannelLayout(Surround71.Mask, Surround71.Name, false);
                default: throw new NotSupportedException(channels + " channels without a channel mask");
            }
        }

        public bool Has(Speaker s) => (Mask & (1u << (int)s)) != 0;

        public int IndexOf(Speaker s)
        {
            for (int i = 0; i < speakers.Length; i++) if (speakers[i] == s) return i;
            return -1;
        }

        public static string Describe(uint mask)
        {
            var parts = new List<string>();
            for (int b = 0; b <= 10; b++) if ((mask & (1u << b)) != 0) parts.Add(((Speaker)b).ToString());
            return string.Join(" ", parts);
        }

        public bool Equals(ChannelLayout other) => other != null && other.Mask == Mask;
        public override bool Equals(object obj) => Equals(obj as ChannelLayout);
        public override int GetHashCode() => (int)Mask;
        public override string ToString() => Name + (MaskReported ? "" : " (guessed)");
    }

    public enum LfeDownmix { Drop, MixToFronts }

    public sealed class DownmixOptions
    {
        /// <summary>Gain of a speaker folded into a neighbour pair (center into L/R, surround into front). ITU uses −3 dB.</summary>
        public double FoldGainDb { get; set; } = -3.0103;
        public LfeDownmix Lfe { get; set; } = LfeDownmix.Drop;
        public double LfeGainDb { get; set; }
        /// <summary>Scale the whole matrix so that no output can exceed full scale when every input is at full scale.</summary>
        public bool Normalize { get; set; } = true;
    }

    /// <summary>
    /// Downmix / remap matrices between layouts. matrix[o, i] is the gain from input channel i to output channel o
    /// (both in interleaved order). Speakers present in both layouts pass 1:1 (native isolation), back and side surrounds
    /// stand in for each other, a missing center folds into L/R, missing surrounds fold into the front pair.
    /// </summary>
    public static class Downmix
    {
        public static float[,] Matrix(ChannelLayout from, ChannelLayout to, DownmixOptions options = null)
        {
            if (from == null) throw new ArgumentNullException(nameof(from));
            if (to == null) throw new ArgumentNullException(nameof(to));
            options = options ?? new DownmixOptions();
            double fold = Math.Pow(10, options.FoldGainDb / 20);
            var m = new double[to.Count, from.Count];

            for (int i = 0; i < from.Count; i++)
            {
                var s = from.Speakers[i];
                foreach (var (target, gain) in Targets(s, from, to, fold, options))
                    m[to.IndexOf(target), i] += gain;
            }

            if (options.Normalize)
            {
                double worst = 0;
                for (int o = 0; o < to.Count; o++)
                {
                    double sum = 0;
                    for (int i = 0; i < from.Count; i++) sum += Math.Abs(m[o, i]);
                    worst = Math.Max(worst, sum);
                }
                if (worst > 1)
                    for (int o = 0; o < to.Count; o++)
                        for (int i = 0; i < from.Count; i++) m[o, i] /= worst;
            }

            var r = new float[to.Count, from.Count];
            for (int o = 0; o < to.Count; o++)
                for (int i = 0; i < from.Count; i++) r[o, i] = (float)m[o, i];
            return r;
        }

        static IEnumerable<(Speaker, double)> Targets(Speaker s, ChannelLayout from, ChannelLayout to, double fold, DownmixOptions o)
        {
            if (to.Has(s))
            {
                // 7.1 -> 5.1: both surrounds of a side land on one speaker, each at the fold gain
                var tw = Twin(s);
                yield return (s, tw.HasValue && from.Has(tw.Value) && !to.Has(tw.Value) ? fold : 1);
                yield break;
            }
            switch (s)
            {
                case Speaker.FL: case Speaker.FR:
                    if (to.Has(Speaker.FC)) yield return (Speaker.FC, fold);   // mono target
                    yield break;
                case Speaker.FC:
                    if (to.Has(Speaker.FL) && to.Has(Speaker.FR)) { yield return (Speaker.FL, fold); yield return (Speaker.FR, fold); }
                    yield break;
                case Speaker.LFE:
                    if (o.Lfe == LfeDownmix.MixToFronts)
                    {
                        double g = Math.Pow(10, o.LfeGainDb / 20);
                        if (to.Has(Speaker.FL) && to.Has(Speaker.FR)) { yield return (Speaker.FL, g * fold); yield return (Speaker.FR, g * fold); }
                        else if (to.Has(Speaker.FC)) yield return (Speaker.FC, g);
                    }
                    yield break;
                case Speaker.FLC: foreach (var t in Side(Speaker.FL, to, fold)) yield return t; yield break;
                case Speaker.FRC: foreach (var t in Side(Speaker.FR, to, fold)) yield return t; yield break;
                case Speaker.BC:
                    if (to.Has(Speaker.BL) && to.Has(Speaker.BR)) { yield return (Speaker.BL, fold); yield return (Speaker.BR, fold); }
                    else if (to.Has(Speaker.SL) && to.Has(Speaker.SR)) { yield return (Speaker.SL, fold); yield return (Speaker.SR, fold); }
                    else if (to.Has(Speaker.FL) && to.Has(Speaker.FR)) { yield return (Speaker.FL, fold * fold); yield return (Speaker.FR, fold * fold); }
                    yield break;
                case Speaker.BL: case Speaker.SL:
                    {
                        var twin = s == Speaker.BL ? Speaker.SL : Speaker.BL;
                        if (to.Has(twin)) { yield return (twin, from.Has(twin) ? fold : 1); yield break; }
                        foreach (var t in Side(Speaker.FL, to, fold)) yield return t;
                        yield break;
                    }
                case Speaker.BR: case Speaker.SR:
                    {
                        var twin = s == Speaker.BR ? Speaker.SR : Speaker.BR;
                        if (to.Has(twin)) { yield return (twin, from.Has(twin) ? fold : 1); yield break; }
                        foreach (var t in Side(Speaker.FR, to, fold)) yield return t;
                        yield break;
                    }
            }
        }

        static Speaker? Twin(Speaker s)
        {
            switch (s)
            {
                case Speaker.BL: return Speaker.SL;
                case Speaker.SL: return Speaker.BL;
                case Speaker.BR: return Speaker.SR;
                case Speaker.SR: return Speaker.BR;
                default: return null;
            }
        }

        static IEnumerable<(Speaker, double)> Side(Speaker front, ChannelLayout to, double fold)
        {
            if (to.Has(front)) yield return (front, fold);
            else if (to.Has(Speaker.FC)) yield return (Speaker.FC, fold * fold);
        }

        /// <summary>Apply a matrix to interleaved float audio.</summary>
        public static void Apply(float[,] matrix, float[] input, int inChannels, float[] output, int outChannels, int frames)
        {
            for (int f = 0; f < frames; f++)
            {
                int ib = f * inChannels, ob = f * outChannels;
                for (int o = 0; o < outChannels; o++)
                {
                    float acc = 0;
                    for (int i = 0; i < inChannels; i++) acc += matrix[o, i] * input[ib + i];
                    output[ob + o] = acc;
                }
            }
        }
    }
}
