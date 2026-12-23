using System;
using System.Collections.Generic;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>Stereo → surround methods (§14). None of them reconstructs discrete channels: each is an estimate.</summary>
    public enum UpmixMode
    {
        /// <summary>L/R to the front pair only.</summary>
        Direct,
        /// <summary>The same stereo on every pair (fill the room); not surround. HomeCinemaEngine does it in the routing
        /// (<see cref="RouteEditing.StereoEverywhere"/>), so that a stereo TV gets left and right instead of a mono centre.</summary>
        AllSpeakerStereo,
        /// <summary>One-band Mid/Side matrix with correlation steering; zero look-ahead, for games.</summary>
        MatrixLowLatency,
        /// <summary>Three bands with independent steering: centre for dialogue, ambience to the rear.</summary>
        AdaptiveCinema,
        /// <summary>Fronts keep the original stereo; rears get decorrelated ambience; little or no centre.</summary>
        MusicAmbience,
        /// <summary>Centre extraction only in the voice band; optional quiet fill of all speakers for mono speech.</summary>
        VoiceSurround,
        /// <summary>Adaptive Cinema whose centre, width and rears follow the content (<see cref="ContentDetector"/>): speech goes
        /// to the centre, music keeps a wide front, everything else gets more of the rears. The band edges, the filters and the
        /// rear delay come from the settings; the levels are its own.</summary>
        Auto,
    }

    /// <summary>
    /// Upmix parameters. Every parameter has a real effect (documented on the property); 0…1 values are linear amounts.
    /// </summary>
    public sealed class UpmixSettings
    {
        public UpmixMode Mode { get; set; } = UpmixMode.MatrixLowLatency;
        /// <summary>Dry/wet: 0 = Direct, 1 = full effect. The dry path is phase-aligned with the wet one.</summary>
        public double Intensity { get; set; } = 1;
        /// <summary>How much of the centred (equal and correlated L/R) content moves to the centre speaker.</summary>
        public double DialogFocus { get; set; } = 0.7;
        public double CenterGainDb { get; set; }
        /// <summary>0 = extracted centre leaves the fronts completely; 1 = fronts keep it too (wide, phantom + real centre).</summary>
        public double CenterWidth { get; set; } = 0.3;
        /// <summary>Fronts keep the original L/R untouched (centre is added, not taken out).</summary>
        public bool PreserveFront { get; set; }
        /// <summary>Side (L−R) scaling of the front pair: 1 = unchanged, &lt;1 narrower, &gt;1 wider (max 1.5).</summary>
        public double FrontWidth { get; set; } = 1;
        /// <summary>Level of the rear (ambience) channels.</summary>
        public double SurroundLevelDb { get; set; } = -3;
        /// <summary>−1 = everything to the front, +1 = rears up to +6 dB, fronts down to −6 dB.</summary>
        public double FrontRearBalance { get; set; }
        /// <summary>0 = rears are plain ±S (anti-phase), 1 = fully through different all-pass chains (wider, less "phasey").</summary>
        public double Decorrelation { get; set; } = 0.5;
        public double RearDelayMs { get; set; } = 10;
        public double RearHighPassHz { get; set; } = 100;
        /// <summary>0 = none.</summary>
        public double RearLowPassHz { get; set; }
        /// <summary>Centeredness (0…1) below which nothing is steered to the centre. Higher = only clearly centred sound.</summary>
        public double Sensitivity { get; set; } = 0.3;
        public double AttackMs { get; set; } = 15;
        public double ReleaseMs { get; set; } = 200;
        /// <summary>Band edges for Adaptive Cinema; voice band for Voice Surround.</summary>
        public double BandLowHz { get; set; } = 200;
        public double BandHighHz { get; set; } = 4000;
        /// <summary>Per-band strength of steering and ambience (low, mid, high) for the three-band modes.</summary>
        public double LowBandIntensity { get; set; }
        public double MidBandIntensity { get; set; } = 1;
        public double HighBandIntensity { get; set; } = 0.6;
        /// <summary>Voice Surround and Adaptive Cinema: quiet copy of the mid signal on the rears so mono sound uses every speaker.</summary>
        public bool AllSpeakerFill { get; set; }
        public double AllSpeakerFillDb { get; set; } = -18;
        /// <summary>Auto only: how far music goes to plain stereo on every speaker (0 = the quiet ambience only, 1 = the rears
        /// play left and right as loud as the fronts). Only for sound that is clearly music.</summary>
        public double AllSpeakerMusic { get; set; }
        /// <summary>Auto only: whatever is not music leaves the fronts as they are, with nothing of the middle in the centre or
        /// the rears. A voice that comes from several places at once sounds hollow, because the small differences in the
        /// arrival time cancel some of its frequencies.</summary>
        public bool VoiceInFront { get; set; }

        /// <summary>For stereo the centre speakers play the same left and right as the fronts (a one-speaker centre plays both),
        /// instead of a middle that is taken out of the sound and changes with it. The same signal at the same time adds up
        /// cleanly. Real multichannel sound keeps its own centre. HomeCinemaEngine does it in the routing.</summary>
        public bool CenterPair { get; set; }

        public UpmixSettings Clone() => (UpmixSettings)MemberwiseClone();

        public List<string> Validate()
        {
            var e = new List<string>();
            void R(string n, double v, double lo, double hi) { if (double.IsNaN(v) || v < lo || v > hi) e.Add(n + " must be within " + lo + "…" + hi); }
            R("intensity", Intensity, 0, 1); R("dialog focus", DialogFocus, 0, 1); R("centre gain", CenterGainDb, -24, 12);
            R("centre width", CenterWidth, 0, 1); R("front width", FrontWidth, 0, 1.5); R("surround level", SurroundLevelDb, -60, 12);
            R("front/rear balance", FrontRearBalance, -1, 1); R("decorrelation", Decorrelation, 0, 1); R("rear delay", RearDelayMs, 0, 50);
            R("rear high-pass", RearHighPassHz, 0, 2000); R("rear low-pass", RearLowPassHz, 0, 20000); R("sensitivity", Sensitivity, 0, 0.95);
            R("attack", AttackMs, 1, 500); R("release", ReleaseMs, 5, 5000); R("band low", BandLowHz, 40, 2000); R("band high", BandHighHz, 500, 16000);
            if (BandHighHz <= BandLowHz * 1.5) e.Add("band high must be at least 1.5 × band low");
            R("low band", LowBandIntensity, 0, 1); R("mid band", MidBandIntensity, 0, 1); R("high band", HighBandIntensity, 0, 1);
            R("fill", AllSpeakerFillDb, -60, 0); R("music on all speakers", AllSpeakerMusic, 0, 1);
            return e;
        }
    }

    /// <summary>
    /// Stereo → 7.1 logical channels (FL FR FC LFE SL SR BL BR; LFE is always silent here, bass management makes the bass).
    /// Time-domain only, no look-ahead: algorithmic latency 0 for every mode; the rear delay is an intentional effect.
    /// Steering uses "centeredness" c = 2·E[LR] / (E[LL] + E[RR]): 1 only for equal correlated L/R (centred), 0 for
    /// one-sided or uncorrelated sound, −1 for anti-phase. So hard-panned and anti-phase content never vanishes into
    /// the centre.
    /// </summary>
    public sealed class Upmixer
    {
        public const int FL = 0, FR = 1, FC = 2, LFE = 3, SL = 4, SR = 5, BL = 6, BR = 7, Channels = 8;
        public static readonly string[] ChannelIds = { "FL", "FR", "FC", "LFE", "SL", "SR", "BL", "BR" };

        public double SampleRate { get; }
        public int MaxBlock { get; }
        public UpmixSettings Settings { get; }
        public int AlgorithmicLatencySamples => 0;
        public int RearDelaySamples => rearDelayL?.Samples ?? 0;

        sealed class Band
        {
            public double ELL, ELR, ERR, W;
            public double Focus, Ambience;
        }

        // Auto: the levels for mixed content (films, games), speech and music
        static readonly double[] AutoFocus = { 0.7, 1, 0.35 }, AutoKeep = { 0.4, 0.15, 0.8 };
        static readonly double[] AutoRear = { Gain(-2), Gain(-9), Gain(-4) }, AutoFill = { Gain(-14), Gain(-20), Gain(-10) };
        const double MusicFrom = 0.5, MusicTo = 0.9;   // the weight of music at which all speakers start to play and all play fully
        static double Gain(double db) => Math.Pow(10, db / 20);

        readonly ContentDetector content;
        int contentKind;
        double lastCopy;    // Auto: where the last block left the stereo on every speaker
        /// <summary>What Auto takes the sound for; Mixed in the other modes. Any thread.</summary>
        public StereoContent Content => (StereoContent)System.Threading.Volatile.Read(ref contentKind);

        readonly Band[] bands;
        readonly Crossover.Splitter splitL, splitR;
        readonly float[][] bandL, bandR;
        readonly float[] dryL, dryR, s, f, sl, sr;
        readonly float[][] oneL, oneR;
        readonly BiquadCascade decoL, decoR, rearFilterL, rearFilterR;
        readonly DelayLine rearDelayL, rearDelayR;
        readonly double winCoef, attCoef, relCoef;

        public Upmixer(UpmixSettings settings, double sampleRate, int maxBlock = 1024)
        {
            var err = settings.Validate();
            if (err.Count > 0) throw new ArgumentException(string.Join("; ", err));
            Settings = settings.Clone();
            SampleRate = sampleRate;
            MaxBlock = maxBlock;
            winCoef = Math.Exp(-1000.0 / (30 * sampleRate));   // 30 ms correlation window
            attCoef = Math.Exp(-1000.0 / (Settings.AttackMs * sampleRate));
            relCoef = Math.Exp(-1000.0 / (Settings.ReleaseMs * sampleRate));

            var u = Settings;
            bool three = u.Mode == UpmixMode.AdaptiveCinema || u.Mode == UpmixMode.VoiceSurround || u.Mode == UpmixMode.Auto;
            if (u.Mode == UpmixMode.Auto) content = new ContentDetector(sampleRate);
            if (three)
            {
                var x = new Crossover(sampleRate, new[] { u.BandLowHz, u.BandHighHz }, FilterFamily.LinkwitzRiley, 4);
                splitL = x.CreateSplitter();
                splitR = x.CreateSplitter();
                bandL = new[] { new float[maxBlock], new float[maxBlock], new float[maxBlock] };
                bandR = new[] { new float[maxBlock], new float[maxBlock], new float[maxBlock] };
                bands = new Band[3];
                double[] focus = u.Mode == UpmixMode.VoiceSurround
                    ? new[] { 0.0, u.DialogFocus, 0.0 }
                    : new[] { u.DialogFocus * u.LowBandIntensity, u.DialogFocus * u.MidBandIntensity, u.DialogFocus * u.HighBandIntensity };
                if (content != null) focus = new[] { u.LowBandIntensity, u.MidBandIntensity, u.HighBandIntensity };
                double[] amb = u.Mode == UpmixMode.VoiceSurround ? new[] { 0.0, 1.0, 1.0 } : new[] { u.LowBandIntensity, u.MidBandIntensity, u.HighBandIntensity };
                for (int k = 0; k < 3; k++) bands[k] = new Band { Focus = focus[k], Ambience = amb[k] };
            }
            else
            {
                double focus = u.Mode == UpmixMode.Direct ? 0 : u.DialogFocus;
                bands = new[] { new Band { Focus = focus, Ambience = 1 } };
            }
            dryL = new float[maxBlock]; dryR = new float[maxBlock];
            s = new float[maxBlock]; f = new float[maxBlock]; sl = new float[maxBlock]; sr = new float[maxBlock];
            oneL = new[] { dryL }; oneR = new[] { dryR };

            if (u.Decorrelation > 0)
            {
                decoL = new BiquadCascade(new[] { FilterDesign.AllPass2(sampleRate, 420, 0.6), FilterDesign.AllPass2(sampleRate, 1700, 0.6), FilterDesign.AllPass2(sampleRate, 5300, 0.6) });
                decoR = new BiquadCascade(new[] { FilterDesign.AllPass2(sampleRate, 690, 0.6), FilterDesign.AllPass2(sampleRate, 2600, 0.6), FilterDesign.AllPass2(sampleRate, 8100, 0.6) });
            }
            var rf = new List<BiquadCoefficients>();
            if (u.RearHighPassHz > 0) rf.AddRange(FilterDesign.Design(FilterSpec.HighPass(u.RearHighPassHz, FilterFamily.Butterworth, 2), sampleRate));
            if (u.RearLowPassHz > 0 && u.RearLowPassHz < FilterSpec.MaxFrequency(sampleRate)) rf.AddRange(FilterDesign.Design(FilterSpec.LowPass(u.RearLowPassHz, FilterFamily.Butterworth, 2), sampleRate));
            if (rf.Count > 0) { rearFilterL = new BiquadCascade(rf.ToArray()); rearFilterR = new BiquadCascade(rf.ToArray()); }
            int d = RouteGraph.DelaySamples(u.RearDelayMs, sampleRate);
            if (d > 0) { rearDelayL = new DelayLine(d); rearDelayR = new DelayLine(d); }
        }

        /// <summary>outs: 8 planar buffers (see <see cref="ChannelIds"/>), each at least <paramref name="frames"/> long.</summary>
        public void Process(float[] left, float[] right, float[][] outs, int frames)
        {
            for (int done = 0; done < frames;)
            {
                int n = Math.Min(MaxBlock, frames - done);
                Block(left, right, outs, done, n);
                done += n;
            }
        }

        void Block(float[] left, float[] right, float[][] outs, int off, int n)
        {
            var u = Settings;
            for (int c = 0; c < Channels; c++) Array.Clear(outs[c], off, n);

            if (u.Mode == UpmixMode.Direct)
            {
                Array.Copy(left, off, outs[FL], off, n);
                Array.Copy(right, off, outs[FR], off, n);
                return;
            }

            double cg = Math.Pow(10, u.CenterGainDb / 20) * Math.Sqrt(2);   // equal power: one centre speaker for two coherent fronts
            double rearDb = u.SurroundLevelDb + 6 * Math.Max(0, u.FrontRearBalance) + 60 * Math.Min(0, u.FrontRearBalance);
            double rg = u.FrontRearBalance <= -1 ? 0 : Math.Pow(10, rearDb / 20);
            double fg = Math.Pow(10, -6 * Math.Max(0, u.FrontRearBalance) / 20);
            double keep = u.PreserveFront ? 1 : u.CenterWidth;
            double wet = u.Intensity, dry = 1 - u.Intensity;
            double fill = (u.Mode == UpmixMode.VoiceSurround || u.Mode == UpmixMode.AdaptiveCinema) && u.AllSpeakerFill ? Math.Pow(10, u.AllSpeakerFillDb / 20) : 0;

            if (u.Mode == UpmixMode.AllSpeakerStereo)
            {
                for (int i = 0; i < n; i++)
                {
                    float l = left[off + i], r = right[off + i];
                    outs[FL][off + i] = (float)(l * fg);
                    outs[FR][off + i] = (float)(r * fg);
                    sl[i] = (float)(l * rg * wet);
                    sr[i] = (float)(r * rg * wet);
                    outs[FC][off + i] = (float)(0.5 * (l + r) * u.DialogFocus * cg * 0.5 * wet);
                }
                RearChain(outs, off, n, false);
                return;
            }

            // split into bands (or one band = the input itself)
            float[][] bl, br;
            if (splitL != null)
            {
                Array.Copy(left, off, dryL, 0, n); Array.Copy(right, off, dryR, 0, n);
                splitL.Process(dryL, n, bandL); splitR.Process(dryR, n, bandR);
                bl = bandL; br = bandR;
                // dry path = sum of bands (same all-pass phase as the wet path)
                for (int i = 0; i < n; i++) { dryL[i] = bl[0][i] + bl[1][i] + bl[2][i]; dryR[i] = br[0][i] + br[1][i] + br[2][i]; }
            }
            else
            {
                Array.Copy(left, off, dryL, 0, n); Array.Copy(right, off, dryR, 0, n);
                bl = oneL; br = oneR;
            }

            double focus = 1;   // the strength of Focus, which the other modes have in the band already
            double copy = 0;    // Auto: the share of plain stereo on every speaker
            if (content != null)
            {
                for (int i = 0; i < n; i++) content.Add(bl[1][i], br[1][i]);
                double speech = content.Speech, music = content.Music, mixed = 1 - speech - music;
                double Blend(double[] v) => v[0] * mixed + v[1] * speech + v[2] * music;
                focus = Blend(AutoFocus);
                keep = Blend(AutoKeep);
                rg = Blend(AutoRear);
                fill = Blend(AutoFill);
                // the glide of the detector makes this a slow crossfade between the two pictures
                copy = u.AllSpeakerMusic * Math.Min(1, Math.Max(0, (music - MusicFrom) / (MusicTo - MusicFrom)));
                if (u.VoiceInFront) { focus = 0; fill = 0; }
                focus *= 1 - copy;
                rg *= 1 - copy;
                System.Threading.Volatile.Write(ref contentKind,
                    (int)(speech > 0.6 ? StereoContent.Speech : music > 0.6 ? StereoContent.Music : StereoContent.Mixed));
            }

            Array.Clear(s, 0, n);
            Array.Clear(f, 0, n);
            for (int k = 0; k < bands.Length; k++)
            {
                var b = bands[k];
                float[] L = bl[k], R = br[k];
                for (int i = 0; i < n; i++)
                {
                    double l = L[i], r = R[i];
                    b.ELL = l * l + (b.ELL - l * l) * winCoef;
                    b.ERR = r * r + (b.ERR - r * r) * winCoef;
                    b.ELR = l * r + (b.ELR - l * r) * winCoef;
                    double e = b.ELL + b.ERR;
                    double c = e > 1e-12 ? 2 * b.ELR / e : 0;
                    double target = c <= u.Sensitivity ? 0 : (c - u.Sensitivity) / (1 - u.Sensitivity) * b.Focus * focus;
                    b.W = target > b.W ? target + (b.W - target) * attCoef : target + (b.W - target) * relCoef;

                    double m = 0.5 * (l + r), side = 0.5 * (l - r);
                    double center = b.W * m;
                    double fl = l - center * (1 - keep), fr = r - center * (1 - keep);
                    double fm = 0.5 * (fl + fr), fs = 0.5 * (fl - fr) * u.FrontWidth;
                    int o = off + i;
                    outs[FL][o] += (float)((fm + fs) * fg * wet);
                    outs[FR][o] += (float)((fm - fs) * fg * wet);
                    outs[FC][o] += (float)(center * cg * wet);
                    // ambience: the side signal, minus nothing (centred content has no side), plus optional mono fill
                    s[i] += (float)(side * b.Ambience * rg * wet);
                    f[i] += (float)(m * fill * rg * wet);
                }
            }
            if (dry > 0)
                for (int i = 0; i < n; i++) { outs[FL][off + i] += (float)(dryL[i] * dry); outs[FR][off + i] += (float)(dryR[i] * dry); }

            // ambience goes out in anti-phase (it is L−R); the mono fill in phase, so it never cancels between the rears
            for (int i = 0; i < n; i++) { sl[i] = s[i] + f[i]; sr[i] = -s[i] + f[i]; }
            RearChain(outs, off, n, true);
            if (copy > 0 || lastCopy > 0) AddStereo(outs, off, n, copy, wet, cg);
        }

        // Plain stereo for the rears, neither delayed nor decorrelated, so that it adds up with the fronts. The centre gets
        // the middle without the low band: bass management would send that to the speakers that have it already.
        void AddStereo(float[][] outs, int off, int n, double copy, double wet, double cg)
        {
            double step = (copy - lastCopy) / n;
            for (int i = 0; i < n; i++)
            {
                int o = off + i;
                double rear = (lastCopy + step * (i + 1)) * wet, centre = rear * cg;
                outs[SL][o] += (float)(dryL[i] * rear);
                outs[SR][o] += (float)(dryR[i] * rear);
                outs[FC][o] += (float)(0.5 * (bandL[1][i] + bandL[2][i] + bandR[1][i] + bandR[2][i]) * centre);
            }
            lastCopy = copy;
        }

        void RearChain(float[][] outs, int off, int n, bool decorrelate)
        {
            var u = Settings;
            if (decorrelate && decoL != null)
            {
                double d = u.Decorrelation;
                for (int i = 0; i < n; i++)
                {
                    double a = decoL.Process((double)sl[i]), b = decoR.Process((double)sr[i]);
                    sl[i] = (float)(sl[i] * (1 - d) + a * d);
                    sr[i] = (float)(sr[i] * (1 - d) + b * d);
                }
            }
            rearFilterL?.Process(sl, 0, n);
            rearFilterR?.Process(sr, 0, n);
            rearDelayL?.Process(sl, n);
            rearDelayR?.Process(sr, n);
            Array.Copy(sl, 0, outs[SL], off, n);
            Array.Copy(sr, 0, outs[SR], off, n);
            // BL/BR stay silent: routing decides whether 7.1 back speakers copy the side pair
        }
    }
}
