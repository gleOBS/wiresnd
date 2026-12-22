using System;
using System.Linq;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    public class FilterTests
    {
        [Theory]
        [InlineData(44100)]
        [InlineData(48000)]
        [InlineData(96000)]
        [InlineData(192000)]
        public void LinkwitzRileyIsMinus6dBAtTheCrossoverAndStopsTheOtherSide(double fs)
        {
            foreach (int order in new[] { 2, 4, 8 })
            {
                var lp = FilterDesign.Design(FilterSpec.LowPass(120, FilterFamily.LinkwitzRiley, order), fs);
                var hp = FilterDesign.Design(FilterSpec.HighPass(120, FilterFamily.LinkwitzRiley, order), fs);
                Assert.InRange(FilterDesign.Db(FilterDesign.Response(lp, 120, fs)), -6.1, -5.9);
                Assert.InRange(FilterDesign.Db(FilterDesign.Response(hp, 120, fs)), -6.1, -5.9);
                // one octave away the slope is order * 6 dB/oct asymptotically; at one octave at least (order*6 - 6) dB down
                Assert.True(FilterDesign.Db(FilterDesign.Response(lp, 480, fs)) < -(order * 6 * 2 - 8));
                Assert.True(FilterDesign.Db(FilterDesign.Response(hp, 30, fs)) < -(order * 6 * 2 - 8));
                // pass band: LR2 (two first-order poles) is still −0.24 dB at fc/6; higher orders are flat there
                double tol = order == 2 ? 0.25 : 0.01;
                Assert.InRange(FilterDesign.Db(FilterDesign.Response(lp, 20, fs)), -tol, 0.01);
                Assert.InRange(FilterDesign.Db(FilterDesign.Response(hp, 5000, fs)), -0.05, 0.01);
            }
        }

        [Theory]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public void ButterworthAndBesselAreMinus3dBAtCutoff(int order)
        {
            foreach (var fam in new[] { FilterFamily.Butterworth, FilterFamily.Bessel })
            {
                var lp = FilterDesign.Design(FilterSpec.LowPass(1000, fam, order), 48000);
                var hp = FilterDesign.Design(FilterSpec.HighPass(1000, fam, order), 48000);
                Assert.InRange(FilterDesign.Db(FilterDesign.Response(lp, 1000, 48000)), -3.2, -2.8);
                Assert.InRange(FilterDesign.Db(FilterDesign.Response(hp, 1000, 48000)), -3.2, -2.8);
            }
        }

        [Fact]
        public void SineThroughAFilterMatchesTheComputedResponse()
        {
            double fs = 48000;
            var spec = FilterSpec.HighPass(150, FilterFamily.LinkwitzRiley, 4);
            var sections = FilterDesign.Design(spec, fs);
            foreach (var hz in new[] { 50.0, 100, 200, 1000, 5000, 10000 })
            {
                var x = Hc.Sine(hz, fs, 48000);
                var y = (float[])x.Clone();
                new BiquadCascade(sections).Process(y, 0, y.Length);
                double measured = Hc.Db(Hc.TailRms(y) / Hc.TailRms(x));
                double expected = FilterDesign.Db(FilterDesign.Response(sections, hz, fs));
                Assert.InRange(measured, expected - 0.1, expected + 0.1);
            }
        }

        [Fact]
        public void PeakAndShelvesHitTheirGain()
        {
            double fs = 48000;
            Assert.InRange(FilterDesign.Db(FilterDesign.PeakEq(fs, 3000, 2, -6).Response(3000, fs)), -6.01, -5.99);
            Assert.InRange(FilterDesign.Db(FilterDesign.LowShelf(fs, 100, 0.707, 4).Response(20, fs)), 3.8, 4.01);
            Assert.InRange(FilterDesign.Db(FilterDesign.HighShelf(fs, 8000, 0.707, -5).Response(20000, fs)), -5.01, -4.6);
            Assert.InRange(FilterDesign.AllPass2(fs, 500, 0.7).Response(777, fs).Magnitude, 0.9999, 1.0001);
            Assert.InRange(FilterDesign.AllPass1(fs, 500).Response(77, fs).Magnitude, 0.9999, 1.0001);
        }

        [Fact]
        public void ValidationRejectsNonsense()
        {
            Assert.NotEmpty(FilterSpec.LowPass(30000, FilterFamily.LinkwitzRiley, 4).Validate(48000));   // above 0.45 fs
            Assert.NotEmpty(FilterSpec.LowPass(1, FilterFamily.LinkwitzRiley, 4).Validate(48000));
            Assert.NotEmpty(FilterSpec.LowPass(100, FilterFamily.LinkwitzRiley, 3).Validate(48000));    // odd LR
            Assert.NotEmpty(FilterSpec.LowPass(100, FilterFamily.Bessel, 6).Validate(48000));
            Assert.NotEmpty(FilterSpec.Peak(100, 40, 1).Validate(48000));
            Assert.NotEmpty(FilterSpec.Peak(100, 3, 0.01).Validate(48000));
            Assert.NotEmpty(FilterSpec.Band(4000, 2000).Validate(48000));
            Assert.NotEmpty(new FilterSpec { Type = FilterType.LowPass, Frequency = double.NaN }.Validate(48000));
            Assert.Empty(FilterSpec.LowPass(30000, FilterFamily.LinkwitzRiley, 4).Validate(96000));
            Assert.Throws<ArgumentException>(() => FilterDesign.Design(FilterSpec.LowPass(1, FilterFamily.Butterworth, 2), 48000));
        }

        [Fact]
        public void LowFrequencyFilterAt192kIsStableAndQuiet()
        {
            var sections = FilterDesign.Design(FilterSpec.LowPass(20, FilterFamily.LinkwitzRiley, 8), 192000);
            var c = new BiquadCascade(sections);
            var x = new float[192000];
            x[0] = 1;   // impulse
            c.Process(x, 0, x.Length);
            Assert.True(Hc.AllFinite(x));
            Assert.True(x.Skip(150000).All(v => Math.Abs(v) < 1e-6));
        }

        [Fact]
        public void SilenceLeavesNoSubnormalFilterState()
        {
            var c = new BiquadCascade(FilterDesign.Design(FilterSpec.LowPass(80, FilterFamily.LinkwitzRiley, 4), 48000));
            c.Process(1.0);
            double last = 1;
            for (int i = 0; i < 48000 * 10; i++) last = c.Process(0.0);
            Assert.Equal(0.0, last);
        }

        [Theory]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public void BesselWorksUpToTheHighestAllowedFrequency(int order)
        {
            foreach (var hz in new[] { 10000.0, 16000, FilterSpec.MaxFrequency(48000) })
            {
                var lp = FilterDesign.Design(FilterSpec.LowPass(hz, FilterFamily.Bessel, order), 48000);
                var hp = FilterDesign.Design(FilterSpec.HighPass(hz, FilterFamily.Bessel, order), 48000);
                Assert.InRange(FilterDesign.Db(FilterDesign.Response(lp, hz, 48000)), -3.2, -2.8);
                Assert.InRange(FilterDesign.Db(FilterDesign.Response(hp, hz, 48000)), -3.2, -2.8);
            }
        }

        [Fact]
        public void FlatFilterGainIsLimitedLikeAnyOtherGain()
        {
            var loud = new FilterSpec { Type = FilterType.FullRange, GainDb = 200 };
            Assert.NotEmpty(loud.Validate(48000));
            Assert.Throws<ArgumentException>(() => FilterDesign.Design(loud, 48000));

            var profile = DefaultProfiles.OwnerSetup();
            profile.Routing.Links[0].Filters.Add(loud);
            var imported = ProfileJson.Read(ProfileJson.Write(profile));
            Assert.Throws<ArgumentException>(() => new HomeCinemaEngine(imported.Profile, 48000, ChannelLayout.Stereo));

            Assert.Empty(new FilterSpec { Type = FilterType.FullRange, GainDb = -6 }.Validate(48000));
        }
    }

    public class CrossoverTests
    {
        [Theory]
        [InlineData(48000, new[] { 120.0 }, 2)]
        [InlineData(48000, new[] { 120.0 }, 4)]
        [InlineData(48000, new[] { 120.0 }, 8)]
        [InlineData(44100, new[] { 80.0, 2000 }, 4)]
        [InlineData(96000, new[] { 60.0, 250, 4000 }, 4)]
        [InlineData(48000, new[] { 150.0, 3000 }, 2)]
        public void LinkwitzRileyBandsSumToAnAllPass(double fs, double[] splits, int order)
        {
            var x = new Crossover(fs, splits, FilterFamily.LinkwitzRiley, order);
            Assert.True(x.ExactSum);
            Assert.True(x.MaxSumDeviationDb() < 0.01, "sum deviates " + x.MaxSumDeviationDb() + " dB");
        }

        [Fact]
        public void ButterworthSecondOrderSumIsNotFlatAndSaysSo()
        {
            var x = new Crossover(48000, [120.0], FilterFamily.Butterworth, 2);
            Assert.False(x.ExactSum);
            Assert.True(x.MaxSumDeviationDb() > 2.5);
        }

        [Fact]
        public void SplitterOutputsSumBackToTheInputSpectrum()
        {
            double fs = 48000;
            var x = new Crossover(fs, new[] { 150.0, 2500 }, FilterFamily.LinkwitzRiley, 4);
            var sp = x.CreateSplitter();
            foreach (var hz in new[] { 50.0, 150, 1000, 2500, 10000 })
            {
                var input = Hc.Sine(hz, fs, 24000);
                var bands = Enumerable.Range(0, 3).Select(_ => new float[input.Length]).ToArray();
                sp.Reset();
                sp.Process(input, input.Length, bands);
                var sum = new float[input.Length];
                for (int k = 0; k < 3; k++) for (int i = 0; i < sum.Length; i++) sum[i] += bands[k][i];
                Assert.InRange(Hc.Db(Hc.TailRms(sum) / Hc.TailRms(input)), -0.05, 0.05);
            }
            Assert.Throws<ArgumentException>(() => new Crossover(fs, new[] { 1000.0, 900 }));
        }
    }
}
