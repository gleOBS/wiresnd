using System;
using System.Linq;
using System.Numerics;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    public class RouterTests
    {
        const double Fs = 48000;

        // The owner's typical scene: center on the TV, its bass redirected to the Logitech fronts.
        static RouteGraph CenterScene(double split = 150)
        {
            var g = new RouteGraph();
            g.AddNode("FC", NodeKind.Input);
            g.AddNode("FL", NodeKind.Input);
            g.AddNode("BASS", NodeKind.Bus, "Bass");
            g.AddNode("tv:0", NodeKind.Output, "HDMI");
            g.AddNode("rl:0", NodeKind.Output, "Realtek");
            g.Send("FC", "tv:0");
            g.Redirect("FC", "BASS", 0, split);
            g.Send("BASS", "rl:0");
            g.Send("FL", "rl:0");
            return g;
        }

        static double Db(Complex c) => FilterDesign.Db(c);

        [Theory]
        [InlineData(44100)]
        [InlineData(48000)]
        [InlineData(96000)]
        public void RedirectMovesTheBandAndTheTwoPathsSumFlat(double fs)
        {
            var g = CenterScene();
            Assert.True(g.Validate(fs).Ok, g.Validate(fs).ToString());
            foreach (var hz in new[] { 20.0, 50, 100, 150, 200, 1000, 5000, 10000, 20000 })
            {
                var tv = g.Response("FC", "tv:0", hz, fs);
                var bass = g.Response("FC", "rl:0", hz, fs);
                Assert.InRange(Db(tv + bass), -0.01, 0.01);   // complex sum: no hole, no doubling
            }
            Assert.True(Db(g.Response("FC", "tv:0", 40, fs)) < -40);
            Assert.True(Db(g.Response("FC", "rl:0", 2000, fs)) < -60);
            Assert.InRange(Db(g.Response("FC", "tv:0", 2000, fs)), -0.05, 0.01);
            Assert.InRange(Db(g.Response("FC", "rl:0", 40, fs)), -0.05, 0.01);
        }

        [Fact]
        public void SendAddsACopyAndLeavesTheSourcePathAlone()
        {
            var g = new RouteGraph();
            g.AddNode("FC", NodeKind.Input);
            g.AddNode("tv:0", NodeKind.Output);
            g.AddNode("rl:0", NodeKind.Output);
            g.Send("FC", "tv:0");
            g.Send("FC", "rl:0", -15, FilterSpec.Band(2000, 5000));
            foreach (var hz in new[] { 50.0, 1000, 3000, 10000 }) Assert.InRange(Db(g.Response("FC", "tv:0", hz, Fs)), -0.001, 0.001);
            Assert.InRange(Db(g.Response("FC", "rl:0", 3200, Fs)), -17.5, -15);
            Assert.True(Db(g.Response("FC", "rl:0", 200, Fs)) < -50);
        }

        [Fact]
        public void BandRedirectInTheMiddleKeepsTheRestFlat()
        {
            var g = new RouteGraph();
            g.AddNode("MID", NodeKind.Input);
            g.AddNode("a", NodeKind.Output);
            g.AddNode("b", NodeKind.Output);
            g.Send("MID", "a");
            g.Redirect("MID", "b", 250, 4000);
            foreach (var hz in new[] { 30.0, 250, 1000, 4000, 15000 })
                Assert.InRange(Db(g.Response("MID", "a", hz, Fs) + g.Response("MID", "b", hz, Fs)), -0.01, 0.01);
            Assert.True(Db(g.Response("MID", "a", 1000, Fs)) < -25);
            Assert.True(Db(g.Response("MID", "b", 40, Fs)) < -40);
        }

        [Fact]
        public void SuppressRemovesTheBandWithoutSubtraction()
        {
            var g = new RouteGraph();
            g.AddNode("SL", NodeKind.Input);
            g.AddNode("out", NodeKind.Output);
            g.Send("SL", "out");
            g.Suppress("SL", 0, 120);
            Assert.True(Db(g.Response("SL", "out", 30, Fs)) < -40);
            Assert.InRange(Db(g.Response("SL", "out", 2000, Fs)), -0.05, 0.01);
        }

        [Fact]
        public void CompiledEngineMatchesTheModel()
        {
            var g = CenterScene();
            g.Links.First(l => l.To == "rl:0" && l.From == "BASS").GainDb = -6;
            g.Links.First(l => l.To == "tv:0").Filters.Add(FilterSpec.Peak(3000, 4, 1.5));
            var e = RouteEngine.Compile(g, Fs, 256);
            int fc = e.InputIndex("FC"), tv = e.OutputIndex("tv:0"), rl = e.OutputIndex("rl:0");
            foreach (var hz in new[] { 50.0, 100, 200, 1000, 3000, 10000 })
            {
                var x = Hc.Sine(hz, Fs, 24000);
                var ins = new float[e.InputIds.Count][];
                ins[fc] = x;
                var outs = Enumerable.Range(0, e.OutputIds.Count).Select(_ => new float[x.Length]).ToArray();
                var e2 = RouteEngine.Compile(g, Fs, 256);
                e2.Process(ins, outs, x.Length);
                foreach (var (o, id) in new[] { (tv, "tv:0"), (rl, "rl:0") })
                {
                    double model = Db(g.Response("FC", id, hz, Fs));
                    double measured = Hc.Db(Hc.TailRms(outs[o]) / Hc.TailRms(x));
                    if (model > -60) Assert.InRange(measured, model - 0.1, model + 0.1);
                    else Assert.True(measured < -55);
                    Assert.True(Hc.AllFinite(outs[o]));
                }
            }
        }

        [Fact]
        public void DelayPolarityGainMuteAndSolo()
        {
            var g = new RouteGraph();
            g.AddNode("FL", NodeKind.Input);
            g.AddNode("FR", NodeKind.Input);
            g.AddNode("o", NodeKind.Output);
            var a = g.Send("FL", "o", -6);
            a.DelayMs = 1;   // 48 samples
            a.Invert = true;
            var b = g.Send("FR", "o");
            var e = RouteEngine.Compile(g, Fs, 64);
            var imp = new float[200]; imp[0] = 1;
            var outs = new[] { new float[200] };
            e.Process(new[] { imp, null }, outs, 200);
            Assert.InRange(outs[0][48], -0.502f, -0.499f);
            Assert.DoesNotContain(outs[0].Where((v, i) => i != 48), v => v != 0);

            b.Solo = true;   // only FR sounds
            e = RouteEngine.Compile(g, Fs, 64);
            outs = new[] { new float[200] };
            e.Process(new[] { imp, imp }, outs, 200);
            Assert.Equal(1f, outs[0][0]);
            Assert.Equal(0f, outs[0][48]);

            b.Solo = false; b.Mute = true; a.Bypass = true;
            e = RouteEngine.Compile(g, Fs, 64);
            outs = new[] { new float[200] };
            e.Process(new[] { imp, imp }, outs, 200);
            Assert.True(outs[0].All(v => v == 0));
        }

        [Fact]
        public void InvalidGraphsAreRefused()
        {
            var g = new RouteGraph();
            g.AddNode("in", NodeKind.Input);
            g.AddNode("a", NodeKind.Bus);
            g.AddNode("b", NodeKind.Bus);
            g.AddNode("o", NodeKind.Output);
            g.Send("in", "a"); g.Send("a", "b"); g.Send("b", "a"); g.Send("b", "o");
            Assert.Contains(g.Validate(Fs).Errors, e => e.Contains("cycle"));
            Assert.Throws<ArgumentException>(() => RouteEngine.Compile(g, Fs));

            g = new RouteGraph();
            g.AddNode("in", NodeKind.Input);
            g.AddNode("o", NodeKind.Output);
            g.AddNode("p", NodeKind.Output);
            g.Redirect("in", "o", 0, 200);
            g.Redirect("in", "p", 150, 1000);
            Assert.Contains(g.Validate(Fs).Errors, e => e.Contains("overlap"));

            g = new RouteGraph();
            g.AddNode("in", NodeKind.Input);
            g.AddNode("o", NodeKind.Output);
            g.Send("o", "in");
            g.Send("in", "nowhere");
            g.Send("in", "o", 30);
            g.Send("in", "o", 0, FilterSpec.LowPass(30000));
            var v = g.Validate(Fs);
            Assert.Contains(v.Errors, e => e.Contains("output cannot feed"));
            Assert.Contains(v.Errors, e => e.Contains("unknown target"));
            Assert.Contains(v.Errors, e => e.Contains("gain above"));
            Assert.Contains(v.Errors, e => e.Contains("outside"));
        }

        [Fact]
        public void HeadroomWarningWhenOutputsCanClip()
        {
            var g = new RouteGraph();
            g.AddNode("FL", NodeKind.Input);
            g.AddNode("FC", NodeKind.Input);
            g.AddNode("o", NodeKind.Output);
            g.Send("FL", "o");
            g.Send("FC", "o", -3.0103);
            var v = g.Validate(Fs);
            Assert.True(v.Ok);
            Assert.Contains(v.Warnings, w => w.Contains("+4.6 dBFS"));
            var trace = g.Trace("FC", Fs);
            Assert.Single(trace);
            Assert.InRange(trace[0].PeakDb, -3.02, -3.0);
        }

        [Fact]
        public void BadInputSamplesNeverReachTheFilters()
        {
            var g = CenterScene();
            var e = RouteEngine.Compile(g, Fs, 128);
            var x = Hc.Sine(100, Fs, 1000);
            x[10] = float.NaN; x[11] = float.PositiveInfinity;
            var outs = Enumerable.Range(0, e.OutputIds.Count).Select(_ => new float[1000]).ToArray();
            var ins = new float[e.InputIds.Count][];
            ins[e.InputIndex("FC")] = x;
            e.Process(ins, outs, 1000);
            Assert.All(outs, o => Assert.True(Hc.AllFinite(o)));
        }

        [Fact]
        public void ProcessingAllocatesNothing()
        {
            var g = CenterScene();
            g.Links.First().DelayMs = 3;
            var e = RouteEngine.Compile(g, Fs, 480);
            var ins = Enumerable.Range(0, e.InputIds.Count).Select(_ => Hc.Sine(440, Fs, 480)).ToArray();
            var outs = Enumerable.Range(0, e.OutputIds.Count).Select(_ => new float[480]).ToArray();
            e.Process(ins, outs, 480);
            Assert.Equal(0, Hc.AllocatedBytes(() => { for (int i = 0; i < 100; i++) e.Process(ins, outs, 480); }));
        }

        [Fact]
        public void LargeBlockAfterCrossfadeStaysWithinScratchBuffers()
        {
            var graph = new RouteGraph();
            graph.AddNode("a", NodeKind.Input, "input");
            graph.AddNode("b", NodeKind.Output, "output");
            graph.Send("a", "b");
            var p = new RouteProcessor(RouteEngine.Compile(graph, Fs, 64), 32);
            graph.Links.First().GainDb = -6;
            p.Submit(RouteEngine.Compile(graph, Fs, 64));
            var output = new float[257];
            p.Process(new[] { Enumerable.Repeat(1f, 257).ToArray() }, new[] { output }, 257);
            Assert.Equal(1f, output[0]);
            Assert.All(output.Skip(32), v => Assert.InRange(v, 0.50f, 0.51f));
        }

        [Fact]
        public void SwappingTheGraphWhileAudioRunsIsSmooth()
        {
            var g = CenterScene();
            var p = new RouteProcessor(RouteEngine.Compile(g, Fs, 256), 480);
            var e0 = p.Current;
            int fc = e0.InputIndex("FC"), tv = e0.OutputIndex("tv:0");
            var x = Hc.Sine(1000, Fs, 256 * 188, 0.5);
            var ins = new float[e0.InputIds.Count][];
            var outs = Enumerable.Range(0, e0.OutputIds.Count).Select(_ => new float[256]).ToArray();
            var tvOut = new float[x.Length];
            ins[fc] = new float[256];
            for (int pos = 0, blk = 0; pos < x.Length; pos += 256, blk++)
            {
                if (blk == 40)
                {
                    var g2 = g.Clone();
                    g2.Links.First(l => l.To == "tv:0").GainDb = -12;
                    g2.Links.First(l => l.Action == LinkAction.Redirect).BandHighHz = 2000;   // a big filter change, too
                    p.Submit(RouteEngine.Compile(g2, Fs, 256));
                }
                Array.Copy(x, pos, ins[fc], 0, 256);
                p.Process(ins, outs, 256);
                Array.Copy(outs[tv], 0, tvOut, pos, 256);
            }
            Assert.True(Hc.AllFinite(tvOut));
            float maxStep = 0;
            for (int i = 1; i < tvOut.Length; i++) maxStep = Math.Max(maxStep, Math.Abs(tvOut[i] - tvOut[i - 1]));
            // a 1 kHz sine at 0.5 changes by at most 0.066 per sample; a click would be far above that
            Assert.True(maxStep < 0.08f, "step " + maxStep);
            Assert.False(p.Fading);
            Assert.Throws<ArgumentException>(() => p.Submit(RouteEngine.Compile(new RouteGraph(), Fs, 256)));
        }

        [Fact]
        public void BassManagementNeverRedirectsTwice()
        {
            var g = CenterScene();               // FC low band already goes to BASS through the user's own link
            g.AddNode("SL", NodeKind.Input);
            g.AddNode("LFE", NodeKind.Input);
            g.AddNode("rl:2", NodeKind.Output);
            g.Send("SL", "rl:2");
            var s = new BassManagementSettings
            {
                CrossoverHz = 100,
                SmallChannels = { "FC", "SL" },
                Destinations = { new BassDestination { OutputId = "rl:0", GainDb = -6 }, new BassDestination { OutputId = "rl:2", GainDb = -6 } },
            };
            var notes = BassManagement.Apply(g, s);
            Assert.Contains(notes, n => n.Contains("FC") && n.Contains("already"));
            Assert.Contains(notes, n => n.Contains("rl:0") && n.Contains("twice"));   // the scene's own BASS -> rl:0 link
            g.Links.RemoveAll(l => l.From == "BASS" && !l.Id.StartsWith("BM.", StringComparison.Ordinal));
            notes = BassManagement.Apply(g, s);
            Assert.DoesNotContain(notes, n => n.Contains("twice"));
            Assert.True(g.Validate(Fs).Ok, g.Validate(Fs).ToString());
            Assert.Single(g.Links, l => l.From == "FC" && l.IsSplit);
            // SL: highs stay, lows go to both destinations; the complex sum over outputs is flat (−6 dB twice = coherent 0 dB)
            Assert.InRange(Db(g.Response("SL", "rl:2", 5000, Fs)), -0.05, 0.01);
            Assert.True(Db(g.Response("SL", "rl:2", 30, Fs)) < -5.5);
            // LFE: low-passed, with level
            Assert.InRange(Db(g.Response("LFE", "rl:0", 40, Fs)), -6.2, -5.8);
            Assert.True(Db(g.Response("LFE", "rl:0", 1000, Fs)) < -60);
            // idempotent
            BassManagement.Apply(g, s);
            Assert.Equal(1, g.Links.Count(l => l.Id == "BM.SL"));
        }
    }

    public class DynamicsTests
    {
        [Fact]
        public void LimiterKeepsPeaksUnderTheThreshold()
        {
            var l = new PeakLimiter(2, 48000, -1, 100);
            var a = Hc.Sine(100, 48000, 48000, 2.5);
            var b = Hc.Sine(150, 48000, 48000, 0.2);
            l.Process(new[] { a, b }, a.Length);
            Assert.True(Hc.Peak(a) <= 0.8913f + 1e-4);
            Assert.True(Hc.AllFinite(a));
            var quiet = Hc.Sine(100, 48000, 48000, 0.1);
            var l2 = new PeakLimiter(1, 48000);
            var copy = (float[])quiet.Clone();
            l2.Process(new[] { copy }, copy.Length);
            Assert.Equal(quiet, copy);   // below threshold: bit-exact
        }

        [Fact]
        public void RampFadesInWithoutAJump()
        {
            var r = new GainRamp(48000, 20, 0) { Target = 1 };
            var x = Enumerable.Repeat(1f, 4800).ToArray();
            r.Process(new[] { x }, x.Length);
            Assert.True(x[0] < 0.01f);
            Assert.True(x[4799] > 0.99f);
            for (int i = 1; i < x.Length; i++) Assert.True(x[i] >= x[i - 1]);
        }

        [Fact]
        public void NightCompressorReducesLoudPartsMoreThanQuietOnes()
        {
            var c = new Compressor(48000) { ThresholdDb = -24, Ratio = 4, MakeupDb = 0 };
            var loud = Hc.Sine(200, 48000, 48000, 0.9);
            c.Process(new[] { loud }, loud.Length);
            var c2 = new Compressor(48000) { ThresholdDb = -24, Ratio = 4, MakeupDb = 0 };
            var quiet = Hc.Sine(200, 48000, 48000, 0.02);
            c2.Process(new[] { quiet }, quiet.Length);
            Assert.True(Hc.Db(Hc.TailRms(loud) / (0.9 / Math.Sqrt(2))) < -10);
            Assert.InRange(Hc.Db(Hc.TailRms(quiet) / (0.02 / Math.Sqrt(2))), -0.1, 0.1);
        }
    }
}
