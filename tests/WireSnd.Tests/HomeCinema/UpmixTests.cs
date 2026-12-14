using System;
using System.Linq;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    public class UpmixTests
    {
        const double Fs = 48000;
        const int N = 48000;

        static float[][] Run(UpmixSettings s, float[] l, float[] r)
        {
            var u = new Upmixer(s, Fs, 512);
            var outs = Enumerable.Range(0, Upmixer.Channels).Select(_ => new float[l.Length]).ToArray();
            u.Process(l, r, outs, l.Length);
            return outs;
        }

        static double Rms(float[] b) => Hc.TailRms(b);
        static float[] Zero() => new float[N];
        static float[] Neg(float[] b) => b.Select(v => -v).ToArray();
        static float[] Noise(int seed, double amp = 0.3)
        {
            var rnd = new Random(seed);
            return Enumerable.Range(0, N).Select(_ => (float)((rnd.NextDouble() * 2 - 1) * amp)).ToArray();
        }

        static UpmixSettings S(UpmixMode m) => new UpmixSettings { Mode = m };

        [Theory]
        [InlineData(UpmixMode.MatrixLowLatency)]
        [InlineData(UpmixMode.AdaptiveCinema)]
        [InlineData(UpmixMode.VoiceSurround)]
        public void CentredSpeechGoesToTheCentre(UpmixMode mode)
        {
            var x = Hc.Sine(1000, Fs, N);
            var o = Run(new UpmixSettings { Mode = mode, DialogFocus = 1, CenterWidth = 0, Sensitivity = 0.3 }, x, x);
            Assert.True(Rms(o[Upmixer.FC]) > Rms(x));                       // equal power: +3 dB in one speaker
            Assert.True(Hc.Db(Rms(o[Upmixer.FL]) / Rms(x)) < -30);          // left the fronts
            Assert.True(Hc.Db(Rms(o[Upmixer.SL]) / Rms(x)) < -40);          // no fake ambience from mono
        }

        [Theory]
        [InlineData(UpmixMode.MatrixLowLatency)]
        [InlineData(UpmixMode.AdaptiveCinema)]
        [InlineData(UpmixMode.MusicAmbience)]
        [InlineData(UpmixMode.VoiceSurround)]
        public void HardPannedSoundStaysInItsFrontSpeaker(UpmixMode mode)
        {
            var x = Hc.Sine(800, Fs, N);
            var o = Run(S(mode), x, Zero());
            Assert.InRange(Hc.Db(Rms(o[Upmixer.FL]) / Rms(x)), -1.5, 0.5);
            Assert.True(Hc.Db(Rms(o[Upmixer.FC]) / Rms(x)) < -30);
            Assert.True(Hc.Db(Rms(o[Upmixer.FR]) / Rms(x)) < -30);
        }

        [Theory]
        [InlineData(UpmixMode.MatrixLowLatency)]
        [InlineData(UpmixMode.AdaptiveCinema)]
        public void AntiPhaseNeverVanishesAndNeverReachesTheCentre(UpmixMode mode)
        {
            var x = Hc.Sine(500, Fs, N);
            var o = Run(S(mode), x, Neg(x));
            Assert.True(Hc.Db(Rms(o[Upmixer.FC]) / Rms(x)) < -40);
            Assert.InRange(Hc.Db(Rms(o[Upmixer.FL]) / Rms(x)), -1, 0.5);   // fronts keep it
            Assert.True(Rms(o[Upmixer.SL]) > 0.1 * Rms(x));                  // and the rears get the side signal
        }

        [Fact]
        public void UncorrelatedStereoFeedsTheRearsNotTheCentre()
        {
            var o = Run(S(UpmixMode.MatrixLowLatency), Noise(1), Noise(2));
            Assert.True(Hc.Db(Rms(o[Upmixer.FC]) / Rms(Noise(1))) < -12);
            Assert.True(Rms(o[Upmixer.SL]) > 0.2 * Rms(Noise(1)));
        }

        [Fact]
        public void EveryParameterChangesTheResult()
        {
            var l = Noise(3); var r = l.Select((v, i) => v * 0.6f + Noise(4)[i] * 0.4f).ToArray();
            var baseline = Run(S(UpmixMode.AdaptiveCinema), l, r);
            void Differs(Action<UpmixSettings> change, int channel)
            {
                var s = S(UpmixMode.AdaptiveCinema); change(s);
                var o = Run(s, l, r);
                Assert.True(Math.Abs(Hc.Db(Rms(o[channel]) / Math.Max(1e-9, Rms(baseline[channel])))) > 0.2
                    || o[channel].Zip(baseline[channel], (a, b) => Math.Abs(a - b)).Max() > 1e-3);
            }
            Differs(s => s.DialogFocus = 0.1, Upmixer.FC);
            Differs(s => s.CenterGainDb = -6, Upmixer.FC);
            Differs(s => s.CenterWidth = 1, Upmixer.FL);
            Differs(s => s.PreserveFront = true, Upmixer.FL);
            Differs(s => s.FrontWidth = 1.5, Upmixer.FL);
            Differs(s => s.SurroundLevelDb = -12, Upmixer.SL);
            Differs(s => s.FrontRearBalance = 0.8, Upmixer.SL);
            Differs(s => s.Decorrelation = 0, Upmixer.SR);
            Differs(s => s.RearDelayMs = 30, Upmixer.SL);
            Differs(s => s.RearHighPassHz = 1000, Upmixer.SL);
            Differs(s => s.RearLowPassHz = 2000, Upmixer.SL);
            Differs(s => s.Sensitivity = 0.9, Upmixer.FC);
            Differs(s => s.ReleaseMs = 2000, Upmixer.FC);
            Differs(s => s.BandLowHz = 600, Upmixer.FC);
            Differs(s => s.MidBandIntensity = 0.2, Upmixer.FC);
            Differs(s => s.HighBandIntensity = 0, Upmixer.SL);
            Differs(s => s.Intensity = 0.3, Upmixer.FC);
        }

        [Fact]
        public void VoiceFillPutsMonoSpeechQuietlyOnTheRearsInPhase()
        {
            var x = Hc.Sine(1000, Fs, N);
            var o = Run(new UpmixSettings { Mode = UpmixMode.VoiceSurround, AllSpeakerFill = true, AllSpeakerFillDb = -18, SurroundLevelDb = 0, Decorrelation = 0, RearHighPassHz = 0, RearDelayMs = 0 }, x, x);
            Assert.InRange(Hc.Db(Rms(o[Upmixer.SL]) / Rms(x)), -19.5, -16.5);
            double corr = o[Upmixer.SL].Skip(N / 2).Zip(o[Upmixer.SR].Skip(N / 2), (a, b) => (double)a * b).Sum();
            Assert.True(corr > 0);
            var off = Run(new UpmixSettings { Mode = UpmixMode.VoiceSurround }, x, x);
            Assert.True(Hc.Db(Rms(off[Upmixer.SL]) / Rms(x)) < -40);
        }

        [Fact]
        public void DirectAndIntensityZeroAreTransparentAndLatencyIsZero()
        {
            var l = Noise(5); var r = Noise(6);
            var d = Run(S(UpmixMode.Direct), l, r);
            Assert.Equal(l, d[Upmixer.FL]);
            Assert.Equal(r, d[Upmixer.FR]);
            var m = Run(new UpmixSettings { Mode = UpmixMode.MatrixLowLatency, Intensity = 0 }, l, r);
            Assert.Equal(l, m[Upmixer.FL]);
            // impulse: the matrix answers in the same sample (no look-ahead)
            var imp = new float[256]; imp[0] = 1;
            var z = Run(new UpmixSettings { Mode = UpmixMode.MatrixLowLatency }, imp, new float[256]);
            Assert.NotEqual(0f, z[Upmixer.FL][0]);
            Assert.Equal(0, new Upmixer(S(UpmixMode.AdaptiveCinema), Fs).AlgorithmicLatencySamples);
        }

        [Theory]
        [InlineData(UpmixMode.AllSpeakerStereo)]
        [InlineData(UpmixMode.MatrixLowLatency)]
        [InlineData(UpmixMode.AdaptiveCinema)]
        [InlineData(UpmixMode.MusicAmbience)]
        [InlineData(UpmixMode.VoiceSurround)]
        public void OutputsStayFiniteAndBounded(UpmixMode mode)
        {
            var l = Noise(7, 1); var r = Noise(8, 1);
            for (int i = 0; i < N; i += 4800) { l[i] = 1; r[i] = -1; }   // transients
            var s = S(mode); s.CenterGainDb = 12; s.SurroundLevelDb = 12; s.FrontRearBalance = 1; s.FrontWidth = 1.5;
            foreach (var o in Run(s, l, r))
            {
                Assert.True(Hc.AllFinite(o));
                Assert.True(Hc.Peak(o) < 12, "peak " + Hc.Peak(o));
            }
            var silent = Run(S(mode), Zero(), Zero());
            Assert.All(silent, o => Assert.True(o.All(v => v == 0)));
        }

        [Fact]
        public void InvalidSettingsAreRefused()
        {
            Assert.Throws<ArgumentException>(() => new Upmixer(new UpmixSettings { Intensity = 2 }, Fs));
            Assert.Throws<ArgumentException>(() => new Upmixer(new UpmixSettings { BandLowHz = 1000, BandHighHz = 1200 }, Fs));
        }
    }
}
