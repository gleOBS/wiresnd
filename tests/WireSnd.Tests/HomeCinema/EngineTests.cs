using System;
using System.Collections.Generic;
using System.Linq;
using WireSnd.Core.Clock;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    public class EngineTests
    {
        const double Fs = 48000;
        const int Block = 480;   // 10 ms callbacks
        const int Rl = 0, Tv = 1;

        // ---------------------------------------------------------------- helpers

        /// <summary>Runs the engine over a whole interleaved source in 10 ms blocks; returns [device][channel][frame].</summary>
        static float[][][] Run(HomeCinemaEngine e, float[] src, int frames, Action<HomeCinemaEngine, int> beforeBlock = null)
        {
            int sc = e.SourceLayout.Count;
            var outs = e.Devices.Select(d => Enumerable.Range(0, d.Channels).Select(_ => new float[frames]).ToArray()).ToArray();
            var srcBlock = new float[Block * sc];
            var dev = e.Devices.Select(d => new float[Block * d.Channels]).ToArray();
            for (int done = 0; done < frames; done += Block)
            {
                int n = Math.Min(Block, frames - done);
                beforeBlock?.Invoke(e, done);
                Array.Copy(src, done * sc, srcBlock, 0, n * sc);
                e.Process(srcBlock, n, dev);
                for (int d = 0; d < dev.Length; d++)
                {
                    int ch = e.Devices[d].Channels;
                    for (int c = 0; c < ch; c++)
                        for (int k = 0; k < n; k++) outs[d][c][done + k] = dev[d][k * ch + c];
                }
            }
            return outs;
        }

        static float[] Interleave(params float[][] ch)
        {
            int n = ch[0].Length, c = ch.Length;
            var r = new float[n * c];
            for (int i = 0; i < n; i++) for (int k = 0; k < c; k++) r[i * c + k] = ch[k][i];
            return r;
        }

        static float[] Add(float[] a, float[] b) => a.Select((x, i) => x + b[i]).ToArray();

        /// <summary>Amplitude of an (integer-Hz) sine over the last second.</summary>
        static double Amp(float[] x, double hz)
        {
            int n = (int)Fs, s = x.Length - n;
            double re = 0, im = 0, w = 2 * Math.PI * hz / Fs;
            for (int i = 0; i < n; i++) { re += x[s + i] * Math.Cos(w * (s + i)); im -= x[s + i] * Math.Sin(w * (s + i)); }
            return 2 * Math.Sqrt(re * re + im * im) / n;
        }

        static int ArgMax(float[] x)
        {
            int m = 0;
            for (int i = 1; i < x.Length; i++) if (Math.Abs(x[i]) > Math.Abs(x[m])) m = i;
            return m;
        }

        static double MaxStep(float[] x, int from = 1)
        {
            double m = 0;
            for (int i = Math.Max(1, from); i < x.Length; i++) m = Math.Max(m, Math.Abs(x[i] - x[i - 1]));
            return m;
        }

        // ---------------------------------------------------------------- source mapping and routing

        [Fact]
        public void Native51ReachesTheRightSpeakers()
        {
            var p = DefaultProfiles.OwnerSetup();
            var layout = ChannelLayout.Surround51Side;   // FL FR FC LFE SL SR
            var e = new HomeCinemaEngine(p, Fs, layout);
            Assert.False(e.Upmixing);
            int n = 2 * (int)Fs;
            const double a = 0.25;
            var src = Interleave(
                Hc.Sine(300, Fs, n, a), Hc.Sine(500, Fs, n, a), Hc.Sine(700, Fs, n, a),
                Add(Hc.Sine(40, Fs, n, 0.2), Hc.Sine(2000, Fs, n, 0.2)),
                Hc.Sine(900, Fs, n, a), Hc.Sine(1100, Fs, n, a));
            var o = Run(e, src, n);
            foreach (var x in o.SelectMany(d => d)) Assert.True(Hc.AllFinite(x));

            // FC on both TV channels at −3 dB
            Assert.InRange(Hc.Db(Amp(o[Tv][0], 700) / a), -3.5, -2.5);
            Assert.InRange(Hc.Db(Amp(o[Tv][1], 700) / a), -3.5, -2.5);
            // FL on rl:0, FR on rl:1, SL on rl:2, SR on rl:3
            Assert.InRange(Hc.Db(Amp(o[Rl][0], 300) / a), -0.5, 0.5);
            Assert.InRange(Hc.Db(Amp(o[Rl][1], 500) / a), -0.5, 0.5);
            Assert.InRange(Hc.Db(Amp(o[Rl][2], 900) / a), -0.5, 0.5);
            Assert.InRange(Hc.Db(Amp(o[Rl][3], 1100) / a), -0.5, 0.5);
            // no FL in the TV, no SL on the front pair
            Assert.True(Hc.Db(Amp(o[Tv][0], 300) / a) < -60);
            Assert.True(Hc.Db(Amp(o[Tv][1], 300) / a) < -60);
            Assert.True(Hc.Db(Amp(o[Rl][0], 900) / a) < -60);
            // LFE: bass reaches both Logitech fronts at −6 dB, low-passed (2 kHz part removed)
            Assert.InRange(Hc.Db(Amp(o[Rl][0], 40) / 0.2), -7, -5);
            Assert.InRange(Hc.Db(Amp(o[Rl][1], 40) / 0.2), -7, -5);
            Assert.True(Hc.Db(Amp(o[Rl][0], 2000) / 0.2) < -50);
            Assert.True(Hc.Db(Amp(o[Tv][0], 40) / 0.2) < -60);
            Assert.Contains(e.Warnings, w => w.Contains("shared hardware subwoofer"));
        }

        [Fact]
        public void StereoCinemaSendsCentredSpeechToTheTv()
        {
            var p = DefaultProfiles.OwnerSetup();
            var e = new HomeCinemaEngine(p, Fs, ChannelLayout.Stereo);
            Assert.True(e.Upmixing);
            int n = 2 * (int)Fs;
            var s = Hc.Sine(1000, Fs, n, 0.3);
            var o = Run(e, Interleave(s, s), n);
            Assert.True(Hc.Db(Amp(o[Tv][0], 1000) / 0.3) > -10);
            Assert.True(Hc.Db(Amp(o[Tv][1], 1000) / 0.3) > -10);
            Assert.Equal(0, e.AlgorithmicLatencySamples);
        }

        /// <summary>A browser playing music into a device set to 5.1: FL/FR only. It must reach the centre and the rears too,
        /// as from a stereo source, and real 5.1 must take over as soon as another channel has sound, without a click.</summary>
        [Fact]
        public void StereoInsideA51SourceIsUpmixedUntilAnotherChannelPlays()
        {
            var p = DefaultProfiles.OwnerSetup();
            var e = new HomeCinemaEngine(p, Fs, ChannelLayout.Surround51Side);
            int n = 4 * (int)Fs;
            var s = Hc.Sine(1000, Fs, n, 0.3);
            var none = new float[n];
            var stereo = Run(e, Interleave(s, s, none, none, none, none), n);
            Assert.True(e.StereoInNativeSource);

            var reference = new HomeCinemaEngine(p, Fs, ChannelLayout.Stereo);
            var expected = Run(reference, Interleave(s, s), n);
            for (int d = 0; d < stereo.Length; d++)
                for (int c = 0; c < stereo[d].Length; c++)
                    Assert.InRange(Amp(stereo[d][c], 1000), Amp(expected[d][c], 1000) - 0.002, Amp(expected[d][c], 1000) + 0.002);
            Assert.True(Hc.Db(Amp(stereo[Tv][0], 1000) / 0.3) > -10);
            Assert.True(MaxStep(stereo[Tv][0]) < 0.06, "click at the crossfade");

            // silence keeps the state; a rear channel brings the native channels back
            Run(e, new float[(int)Fs * 6], (int)Fs);
            Assert.True(e.StereoInNativeSource);
            var native = Run(e, Interleave(s, s, none, none, Hc.Sine(900, Fs, n, 0.2), none), n);
            Assert.False(e.StereoInNativeSource);
            Assert.True(Hc.Db(Amp(native[Tv][0], 1000) / 0.3) < -60);
            Assert.InRange(Hc.Db(Amp(native[Rl][2], 900) / 0.2), -0.5, 0.5);
        }

        /// <summary>Surround plays stereo on the fronts and the TV exactly as "stereo on all speakers" does, which the owner
        /// heard as clean (2026-12-23), and only what differs between the channels behind.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SurroundKeepsStereoCleanOnTheFrontsAndTheTv(bool source51)
        {
            int n = 3 * (int)Fs;
            float[] l = Hc.Sine(1000, Fs, n, 0.3), r = Hc.Sine(1500, Fs, n, 0.2), z = new float[n];
            float[][][] Play(string preset, float[] a, float[] b)
            {
                var p = DefaultProfiles.OwnerSetup();
                p.Sound = FactoryPresets.Get(preset);
                var e = new HomeCinemaEngine(p, Fs, source51 ? ChannelLayout.Surround51Side : ChannelLayout.Stereo);
                return Run(e, source51 ? Interleave(a, b, z, z, z, z) : Interleave(a, b), n);
            }
            var all = Play(FactoryPresets.StereoAll, l, r);
            var surround = Play(FactoryPresets.Surround, l, r);
            foreach (var (d, c) in new[] { (Rl, 0), (Rl, 1), (Tv, 0), (Tv, 1) })
                for (int i = 2 * (int)Fs; i < n; i++) Assert.Equal(all[d][c][i], surround[d][c][i], 1e-4f);
            Assert.InRange(Hc.Db(Amp(surround[Rl][2], 1000) / 0.3), -20, -5);

            var voice = Play(FactoryPresets.Surround, l, l);
            Assert.True(Hc.Db(Amp(voice[Rl][2], 1000) / 0.3) < -60, "a voice behind the listener");
            for (int i = 2 * (int)Fs; i < n; i++) Assert.Equal(voice[Rl][0][i], voice[Tv][0][i], 1e-4f);
        }

        [Fact]
        public void SurroundLeavesRealMultichannelSoundAlone()
        {
            int n = 2 * (int)Fs;
            float[] f = Hc.Sine(1000, Fs, n, 0.3), c = Hc.Sine(1500, Fs, n, 0.2), s = Hc.Sine(700, Fs, n, 0.2), z = new float[n];
            var src = Interleave(f, f, c, z, s, s);
            var outs = new[] { FactoryPresets.Universal, FactoryPresets.Surround }.Select(id =>
            {
                var p = DefaultProfiles.OwnerSetup();
                p.Sound = FactoryPresets.Get(id);
                return Run(new HomeCinemaEngine(p, Fs, ChannelLayout.Surround51Side), src, n);
            }).ToArray();
            for (int d = 0; d < 2; d++)
                for (int k = 0; k < outs[0][d].Length; k++) Assert.Equal(outs[0][d][k], outs[1][d][k]);
        }

        /// <summary>The default preset must use every speaker for any stereo content: centred speech and wide music alike.</summary>
        [Theory]
        [InlineData(1, 1)]      // mono speech
        [InlineData(1, 0)]      // one side only
        [InlineData(1, 0.5)]    // ordinary music
        public void UniversalUsesTheFrontsAndTheRearsForAnyStereo(double left, double right)
        {
            var p = DefaultProfiles.OwnerSetup();
            Assert.Equal(FactoryPresets.Universal, p.Sound.Id);
            var e = new HomeCinemaEngine(p, Fs, ChannelLayout.Stereo);
            int n = 2 * (int)Fs;
            var o = Run(e, Interleave(Hc.Sine(1000, Fs, n, 0.3 * left), Hc.Sine(1000, Fs, n, 0.3 * right)), n);
            double front = Math.Max(Amp(o[Rl][0], 1000), Amp(o[Rl][1], 1000));
            double rear = Math.Max(Amp(o[Rl][2], 1000), Amp(o[Rl][3], 1000));
            Assert.True(Hc.Db(front / 0.3) > -12, "front " + Hc.Db(front / 0.3));
            Assert.InRange(Hc.Db(rear / 0.3), -30, -5);
            Assert.True(rear < front, "the rears must not be louder than the fronts");
            foreach (var x in o.SelectMany(d => d)) Assert.True(Hc.Peak(x) <= 1);
        }

        /// <summary>Left on every left speaker and right on every right one, the TV included, from a stereo or a 5.1 source.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void StereoOnAllSpeakersKeepsLeftAndRightEverywhere(bool source51)
        {
            var p = DefaultProfiles.OwnerSetup();
            p.Sound = FactoryPresets.Get(FactoryPresets.StereoAll);
            var e = new HomeCinemaEngine(p, Fs, source51 ? ChannelLayout.Surround51Side : ChannelLayout.Stereo);
            int n = 2 * (int)Fs;
            const double a = 0.3;
            float[] l = Hc.Sine(1000, Fs, n, a), r = Hc.Sine(1500, Fs, n, a), z = new float[n];
            var src = source51 ? Interleave(l, r, z, z, z, z) : Interleave(l, r);
            var o = Run(e, src, n);
            foreach (var pair in new[] { (o[Rl][0], o[Rl][1]), (o[Rl][2], o[Rl][3]), (o[Tv][0], o[Tv][1]) })
            {
                Assert.InRange(Hc.Db(Amp(pair.Item1, 1000) / a), -0.5, 0.5);
                Assert.InRange(Hc.Db(Amp(pair.Item2, 1500) / a), -0.5, 0.5);
                Assert.True(Hc.Db(Amp(pair.Item1, 1500) / a) < -60, "right leaks into left");
                Assert.True(Hc.Db(Amp(pair.Item2, 1000) / a) < -60, "left leaks into right");
            }
            e.UpdateRouting(p.Routing);   // Apply in the router keeps the mode
            o = Run(e, src, n);
            Assert.InRange(Hc.Db(Amp(o[Tv][1], 1500) / a), -0.5, 0.5);
        }

        [Fact]
        public void PureDirectPlaysOnlyTheLogitechFronts()
        {
            var p = DefaultProfiles.OwnerSetup();
            p.Sound = FactoryPresets.Get("pure-direct");
            var e = new HomeCinemaEngine(p, Fs, ChannelLayout.Stereo);
            int n = (int)Fs + 4800;
            var l = Add(Hc.Sine(1000, Fs, n, 0.3), Hc.Sine(300, Fs, n, 0.2));
            var r = Add(Hc.Sine(1000, Fs, n, 0.3), Hc.Sine(500, Fs, n, 0.2));
            var o = Run(e, Interleave(l, r), n);
            Assert.InRange(Hc.Db(Amp(o[Rl][0], 1000) / 0.3), -0.5, 0.5);
            Assert.InRange(Hc.Db(Amp(o[Rl][1], 1000) / 0.3), -0.5, 0.5);
            Assert.True(Hc.Peak(o[Rl][2]) < 1e-4);
            Assert.True(Hc.Peak(o[Rl][3]) < 1e-4);
            Assert.True(Hc.Peak(o[Tv][0]) < 1e-4);
            Assert.True(Hc.Peak(o[Tv][1]) < 1e-4);
        }

        [Fact]
        public void MonoAndDownmixedSourcesAreUpmixed()
        {
            var p = DefaultProfiles.OwnerSetup();
            var mono = new HomeCinemaEngine(p, Fs, ChannelLayout.Mono);
            int n = (int)Fs + 4800;
            var o = Run(mono, Hc.Sine(1000, Fs, n, 0.3), n);
            Assert.True(Hc.Db(Amp(o[Tv][0], 1000) / 0.3) > -10);   // mono = perfectly centred

            p.Sound.Native = NativeSurroundPolicy.DownmixToStereoAndUpmix;
            var dm = new HomeCinemaEngine(p, Fs, ChannelLayout.Surround51Side);
            Assert.True(dm.Upmixing);
            var z = new float[n];
            var o2 = Run(dm, Interleave(Hc.Sine(300, Fs, n, 0.3), z, z, z, z, z), n);   // FL only
            Assert.True(Hc.Db(Amp(o2[Rl][0], 300) / 0.3) > -12);
            Assert.True(o2.SelectMany(d => d).All(Hc.AllFinite));
        }

        [Fact]
        public void InvalidSettingsThrowWithEveryError()
        {
            var p = DefaultProfiles.OwnerSetup();
            p.LimiterThresholdDbfs = 3;
            p.Hardware.Devices[1].LatencyMs = -5;
            p.Sound.Upmix.Intensity = 2;
            var ex = Assert.Throws<ArgumentException>(() => new HomeCinemaEngine(p, Fs, ChannelLayout.Stereo));
            Assert.Contains("limiter", ex.Message);
            Assert.Contains("latency", ex.Message);
            Assert.Contains("intensity", ex.Message);

            var q = DefaultProfiles.OwnerSetup();
            q.Routing.Send("FL", "nowhere");
            Assert.Throws<ArgumentException>(() => new HomeCinemaEngine(q, Fs, ChannelLayout.Stereo));
        }

        // ---------------------------------------------------------------- devices and output stage

        [Fact]
        public void DevicesAreAlignedToTheSlowestOne()
        {
            var p = DefaultProfiles.OwnerSetup();
            p.Hardware.Devices[Rl].LatencyMs = 10;
            p.Hardware.Devices[Tv].LatencyMs = 40;
            var e = new HomeCinemaEngine(p, Fs, ChannelLayout.Surround51Side);
            Assert.Equal(30, e.AlignmentDelayMs(Rl), 6);
            Assert.Equal(0, e.AlignmentDelayMs(Tv), 6);

            int n = (int)(0.3 * Fs), at = 4800;
            var z = new float[n];
            var o = Run(e, Interleave(TestSignals.Impulse(n, 0.5, at), z, TestSignals.Impulse(n, 0.5, at), z, z, z), n);
            Assert.Equal(at + 1440, ArgMax(o[Rl][0]));
            Assert.Equal(at, ArgMax(o[Tv][0]));
            Assert.Equal(at, ArgMax(o[Tv][1]));
        }

        [Fact]
        public void StartFadesInAndMuteRampsToSilence()
        {
            var p = DefaultProfiles.OwnerSetup();
            var e = new HomeCinemaEngine(p, Fs, ChannelLayout.Surround51Side);
            int n = (int)(0.4 * Fs), muteAt = (int)(0.2 * Fs);
            var z = new float[n];
            var dc = Enumerable.Repeat(0.5f, n).ToArray();
            var o = Run(e, Interleave(dc, z, z, z, z, z), n, (eng, frame) => { if (frame == muteAt) eng.SetMute(true); });
            var fl = o[Rl][0];
            Assert.True(Math.Abs(fl[0]) < 0.005);
            Assert.True(fl.Take(10).All(x => Math.Abs(x) < 0.01));
            Assert.InRange(fl[(int)(0.1 * Fs)], 0.49f, 0.501f);   // fade-in done well within 100 ms
            Assert.True(MaxStep(fl) < 0.01);                       // neither the fade-in nor the mute jumps
            Assert.True(Hc.Peak(fl.Skip(n - (int)(0.1 * Fs)).ToArray()) < 1e-3);
            Assert.True(e.Muted);

            e.SetMute(false);
            e.SetVolumeDb(-6);
            Assert.Equal(-6, e.VolumeDb);
            var o2 = Run(e, Interleave(dc, z, z, z, z, z), (int)(0.2 * Fs));
            Assert.InRange(o2[Rl][0].Last(), 0.5f * 0.49f, 0.5f * 0.51f);
        }

        [Fact]
        public void LimiterKeepsEveryDeviceUnderTheThreshold()
        {
            var p = DefaultProfiles.OwnerSetup();
            p.Sound.NightMode = true;   // night makeup gain must not get past the limiter either
            var e = new HomeCinemaEngine(p, Fs, ChannelLayout.Surround51Side);
            int n = (int)Fs;
            var src = Interleave(Hc.Sine(300, Fs, n, 1), Hc.Sine(500, Fs, n, 1), Hc.Sine(700, Fs, n, 1),
                Hc.Sine(50, Fs, n, 1), Hc.Sine(900, Fs, n, 1), Hc.Sine(1100, Fs, n, 1));
            var o = Run(e, src, n);
            float thr = (float)Math.Pow(10, p.LimiterThresholdDbfs / 20);
            foreach (var ch in o.SelectMany(d => d)) Assert.True(Hc.Peak(ch) <= thr + 1e-6, "peak " + Hc.Peak(ch));
            Assert.True(e.LimiterReductionDb(Rl) > 0);
        }

        [Fact]
        public void UpdateRoutingWhileRunningIsClickFree()
        {
            var p = DefaultProfiles.OwnerSetup();
            var e = new HomeCinemaEngine(p, Fs, ChannelLayout.Stereo);
            var g2 = p.Routing.Clone();
            g2.Links.First(l => l.From == "FL" && l.To == "rl:0").GainDb = -12;
            g2.Links.First(l => l.From == "FC" && l.To == "tv:0").Mute = true;
            int n = (int)Fs, at = (int)(0.5 * Fs);
            var s = Hc.Sine(1000, Fs, n, 0.5);
            var o = Run(e, Interleave(s, s), n, (eng, frame) => { if (frame == at) eng.UpdateRouting(g2); });

            double w = 2 * Math.PI * 1000 / Fs;
            foreach (var ch in o.SelectMany(d => d))
            {
                Assert.True(Hc.AllFinite(ch));
                Assert.True(MaxStep(ch) <= Hc.Peak(ch) * w * 1.25 + 1e-4, "step " + MaxStep(ch) + " peak " + Hc.Peak(ch));
            }
            // the change took effect
            Assert.True(Hc.Peak(o[Tv][0].Skip(n - 4800).ToArray()) < 1e-4);
            Assert.True(Hc.Peak(o[Tv][1].Skip(n - 4800).ToArray()) > 0.05);
            Assert.Throws<ArgumentException>(() => { var g3 = p.Routing.Clone(); g3.AddNode("X", NodeKind.Input); e.UpdateRouting(g3); });
        }

        [Fact]
        public void ProcessDoesNotAllocate()
        {
            foreach (var layout in new[] { ChannelLayout.Stereo, ChannelLayout.Surround51Side, ChannelLayout.Mono })
            {
                var p = DefaultProfiles.OwnerSetup();
                p.Sound.NightMode = true;
                p.Hardware.Devices[Tv].LatencyMs = 25;
                var e = new HomeCinemaEngine(p, Fs, layout, 256);
                int frames = 700;   // larger than the block size: exercises chunking
                var src = TestSignals.WhiteNoise(frames * layout.Count, 0.5, 3);
                var dev = e.Devices.Select(d => new float[frames * d.Channels]).ToArray();
                for (int i = 0; i < 20; i++) e.Process(src, frames, dev);

                Assert.Equal(0, Hc.AllocatedBytes(() => { for (int i = 0; i < 200; i++) e.Process(src, frames, dev); }));

                // a first crossfade warms up (JIT) the swap path; the second one is measured
                var g2 = p.Routing.Clone();
                g2.Links.First(l => l.From == "FL").GainDb = -3;
                e.UpdateRouting(g2);
                for (int i = 0; i < 50; i++) e.Process(src, frames, dev);
                g2.Links.First(l => l.From == "FL").GainDb = -6;
                e.UpdateRouting(g2);   // compiling allocates, the crossfade must not
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 50; i++) e.Process(src, frames, dev);
                long during = GC.GetAllocatedBytesForCurrentThread() - before;
                // the crossfade itself is measured once (it cannot be repeated); allow only a JIT promotion's worth
                Assert.True(during == 0 || Hc.AllocatedBytes(() => { for (int i = 0; i < 50; i++) e.Process(src, frames, dev); }) == 0 && during < 16384,
                    "crossfade allocated " + during);
            }
        }

        // ---------------------------------------------------------------- clock bridge

        sealed class SimClock : IMonotonicClock { public long NowNs { get; set; } }

        [Theory]
        [InlineData(200)]
        [InlineData(-300)]
        public void ClockBridgeTracksDriftAndStaysClean(double ppm)
        {
            double drift = ppm * 1e-6;
            var clk = new SimClock();
            var br = new DeviceClockBridge(2, Fs, 960, 4096, clk);
            const double seconds = 70;
            int outFrames = (int)(seconds * Fs * (1 + drift)) + Block;
            var y = new float[outFrames];
            var wbuf = new float[Block * 2];
            var rbuf = new float[Block * 2];
            double hzPerFrame = 2 * Math.PI * 1000 / Fs;
            long wk = 0, rk = 0, settleUnder = -1, settleOver = -1;
            var ratios = new List<double>();
            while (true)
            {
                double tw = wk * Block / Fs, tr = rk * Block / (Fs * (1 + drift));
                if (tr >= seconds) break;
                if (tw <= tr)
                {
                    clk.NowNs = (long)(tw * 1e9);
                    for (int i = 0; i < Block; i++)
                    {
                        float v = (float)(0.5 * Math.Sin(hzPerFrame * (wk * Block + i)));
                        wbuf[2 * i] = v;
                        wbuf[2 * i + 1] = -v;
                    }
                    br.Write(wbuf, Block);
                    wk++;
                }
                else
                {
                    clk.NowNs = (long)(tr * 1e9);
                    br.Read(rbuf, Block);
                    for (int i = 0; i < Block; i++)
                    {
                        y[rk * Block + i] = rbuf[2 * i];
                        Assert.Equal(-rbuf[2 * i], rbuf[2 * i + 1]);
                    }
                    rk++;
                    if (tr >= 20 && settleUnder < 0) { settleUnder = br.Underruns; settleOver = br.Overruns; }
                    if (tr >= 40) ratios.Add(br.Ratio);
                }
            }
            Assert.Equal(0, br.Overruns);
            Assert.Equal(settleUnder, br.Underruns);
            Assert.Equal(settleOver, br.Overruns);
            Assert.Equal(0, br.Underruns);

            // reader at fs·(1+drift) consumes fs → ratio = 1 / (1 + drift)
            double expect = 1 / (1 + drift);
            Assert.InRange(ratios.Average(), expect - 5e-6, expect + 5e-6);
            Assert.True(ratios.Max() - ratios.Min() < 2e-5);
            Assert.InRange(br.FillFrames, 960 - 30, 960 + 30);

            // a clean 1 kHz sine at the reader's rate: fit per 100 ms window over the last 20 s
            int total = (int)(rk * Block);
            double wr = hzPerFrame / (1 + drift);
            double worst = double.NegativeInfinity;
            for (int s = total - 20 * (int)Fs; s + 4800 <= total; s += 4800)
            {
                double cc = 0, ss = 0, cs = 0, yc = 0, ys = 0, yy = 0;
                for (int i = s; i < s + 4800; i++)
                {
                    double c = Math.Cos(wr * i), sn = Math.Sin(wr * i);
                    cc += c * c; ss += sn * sn; cs += c * sn; yc += y[i] * c; ys += y[i] * sn; yy += y[i] * (double)y[i];
                }
                double det = cc * ss - cs * cs;
                double a = (yc * ss - ys * cs) / det, b = (ys * cc - yc * cs) / det;
                double err = 0;
                for (int i = s; i < s + 4800; i++) { double d = y[i] - a * Math.Cos(wr * i) - b * Math.Sin(wr * i); err += d * d; }
                Assert.InRange(Math.Sqrt(a * a + b * b), 0.49, 0.51);
                worst = Math.Max(worst, 10 * Math.Log10(err / yy));
            }
            Assert.True(worst < -40, "residual " + worst + " dB");
        }

        sealed class InterleavedClock : IMonotonicClock
        {
            public Action OnRead;
            public long NowNs
            {
                get
                {
                    var action = OnRead;
                    OnRead = null;
                    action?.Invoke();
                    return 0;
                }
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ClockBridgeDoesNotPlayOverwrittenFramesDuringAnOverlap(bool readerFirst)
        {
            var clock = new InterleavedClock();
            var bridge = new DeviceClockBridge(1, Fs, 960, 2048, clock);
            var block = Enumerable.Repeat(0.125f, 480).ToArray();
            for (int i = 0; i < 4; i++) bridge.Write(block, block.Length);
            var burst = Enumerable.Repeat(0.5f, 3072).ToArray();
            var output = new float[480];
            void WriteBurst() => bridge.Write(burst, burst.Length);
            void Render() => bridge.Read(output, output.Length);
            // Force a wrap after the reader snapshots the end, or before the writer publishes it.
            if (readerFirst) { clock.OnRead = WriteBurst; Render(); }
            else { clock.OnRead = Render; WriteBurst(); }
            Assert.True(output.All(sample => sample == 0f));
            Render();
            Assert.All(output, sample => Assert.Equal(0.5f, sample, 4));
        }

        [Fact]
        public void ClockBridgeRejectsUnrepresentableRingSizes()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new DeviceClockBridge(1, Fs, 960, int.MaxValue));
            Assert.Throws<ArgumentOutOfRangeException>(() => new DeviceClockBridge(2, Fs, int.MaxValue));
            Assert.Throws<ArgumentOutOfRangeException>(() => new DeviceClockBridge(8, Fs, 960, 1 << 29));
        }

        [Fact]
        public void ClockBridgeRejectsOverflowBeforeReservingAnyRingSpace()
        {
            var clock = new SimClock();
            var bridge = new DeviceClockBridge(2, Fs, 960, 2048, clock);
            var block = Enumerable.Repeat(0.25f, 960).ToArray();
            for (int i = 0; i < 4; i++) bridge.Write(block, 480);
            Assert.ThrowsAny<ArgumentException>(() => bridge.Write(block, int.MaxValue));
            Assert.Equal(0, bridge.Overruns);
            var output = new float[960];
            bridge.Read(output, 480);
            Assert.Equal(0.25f, output[120], 4);
            Assert.ThrowsAny<ArgumentException>(() => bridge.Read(output, int.MaxValue));
        }

        [Fact]
        public void ClockBridgeResumesFromTheRetainedTailAfterAnOversizedWrite()
        {
            var clock = new SimClock();
            var bridge = new DeviceClockBridge(1, Fs, 960, 2048, clock);
            // A long capture packet arrives in one callback. Its beginning no longer exists in the ring.
            var packet = new float[3072];
            for (int i = 0; i < packet.Length; i++) packet[i] = i < packet.Length - 960 ? -0.25f : 0.25f;
            bridge.Write(packet, packet.Length);
            var output = new float[480];
            bridge.Read(output, output.Length);
            Assert.True(bridge.Overruns > 0);
            Assert.Equal(0, bridge.Underruns);
            Assert.All(output.Skip(24), sample => Assert.Equal(0.25f, sample, 4));
        }

        [Fact]
        public void ClockBridgeCountsUnderrunsAndOverruns()
        {
            var clk = new SimClock();
            var br = new DeviceClockBridge(1, Fs, 960, 2048, clk);
            var buf = new float[Block];
            br.Read(buf, Block);                    // priming: silence, not an underrun
            Assert.Equal(0, br.Underruns);
            for (int i = 0; i < 3; i++) { clk.NowNs += 10_000_000; br.Write(TestSignals.Sine(1000, Fs, Block, 0.5), Block); }
            clk.NowNs += 5_000_000;
            br.Read(buf, Block);
            br.Read(buf, Block);
            br.Read(buf, Block);                    // the writer stopped: the reader runs dry
            Assert.True(br.Underruns >= 1);
            Assert.True(Hc.AllFinite(buf));
            for (int i = 0; i < 10; i++) br.Write(TestSignals.Sine(1000, Fs, Block, 0.5), Block);   // reader stalled
            Assert.True(br.Overruns >= 1);
            br.Read(buf, Block);
            Assert.True(Hc.AllFinite(buf));
        }

        // ---------------------------------------------------------------- channel test and test signals

        [Fact]
        public void ChannelTestVisitsEveryChannelOneAtATime()
        {
            var hw = DefaultProfiles.OwnerSetup().Hardware;
            var t = new ChannelTest(hw, Fs);
            Assert.Equal(6, t.Count);
            Assert.Equal((0, 0), t.Current);
            var dev = hw.Devices.Select(d => new float[Block * d.Channels]).ToArray();
            var visited = new List<(int, int)>();
            float peak = 0;
            for (int b = 0; b < 1000 && !t.Done; b++)
            {
                t.Fill(dev, Block);
                for (int k = 0; k < Block; k++)
                {
                    int loud = 0;
                    for (int d = 0; d < dev.Length; d++)
                        for (int c = 0; c < hw.Devices[d].Channels; c++)
                        {
                            float x = dev[d][k * hw.Devices[d].Channels + c];
                            peak = Math.Max(peak, Math.Abs(x));
                            if (x == 0) continue;
                            loud++;
                            if (visited.Count == 0 || visited[visited.Count - 1] != (d, c)) visited.Add((d, c));
                        }
                    Assert.True(loud <= 1);
                }
            }
            Assert.True(t.Done);
            Assert.Equal(new[] { (0, 0), (0, 1), (0, 2), (0, 3), (1, 0), (1, 1) }, visited);
            Assert.True(peak <= (float)Math.Pow(10, -20 / 20.0) + 1e-7);
            Assert.True(peak > 0.09f);
            Assert.Equal((-1, -1), t.Current);

            var manual = new ChannelTest(hw, Fs) { AutoAdvance = false };
            manual.Fill(dev, Block);
            Assert.True(manual.Next());
            Assert.Equal((0, 1), manual.Current);
        }

        [Fact]
        public void TestSignalsRespectTheirAmplitude()
        {
            int n = 48000;
            Assert.InRange(Hc.Peak(TestSignals.Sine(1000, Fs, n, 0.5)), 0.499f, 0.5f);
            Assert.InRange(Hc.Peak(TestSignals.LogSweep(20, 20000, Fs, n, 0.5)), 0.49f, 0.5f);
            Assert.True(Hc.Peak(TestSignals.WhiteNoise(n, 0.5, 7)) <= 0.5f);
            var pink = TestSignals.PinkNoise(n, 0.25, 7);
            Assert.InRange(Hc.Peak(pink), 0.2499f, 0.25f);
            Assert.Equal(pink, TestSignals.PinkNoise(n, 0.25, 7));
            Assert.NotEqual(pink, TestSignals.PinkNoise(n, 0.25, 8));
            var imp = TestSignals.Impulse(100, 0.7, 10);
            Assert.Equal(0.7f, imp[10]);
            Assert.Equal(0.7f, Hc.Peak(imp));
        }
    }
}
