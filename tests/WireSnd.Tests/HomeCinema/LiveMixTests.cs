using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    /// <summary>Levels changed while the sound plays (<see cref="HomeCinemaEngine.UpdateMix"/>) and the shared rear bass.</summary>
    public class LiveMixTests
    {
        const double Fs = 48000;
        const int Change = 48240;   // a quarter period into a 50 Hz wave: the worst moment for a jump

        static readonly ChannelLayout Film = ChannelLayout.Surround51Side;

        static HomeCinemaProfile Owner(Action<HardwareProfile> levels = null)
        {
            var p = DefaultProfiles.OwnerSetup();
            foreach (var d in p.Hardware.Devices)
                while (d.Trims.Count < d.Channels) d.Trims.Add(new ChannelTrim());
            levels?.Invoke(p.Hardware);
            return p;
        }

        static HardwareProfile Levels(Action<HardwareProfile> levels)
        {
            var h = Owner().Hardware;
            levels(h);
            return h;
        }

        static float[] Noise(int frames) => TestSignals.WhiteNoise(frames * Film.Count, 0.1, 7);

        static float[] Tone(int frames, double hz = 50)
        {
            var src = new float[frames * Film.Count];
            for (int i = 0; i < frames; i++)
                for (int c = 0; c < Film.Count; c++)
                    src[i * Film.Count + c] = (float)(0.1 * Math.Sin(2 * Math.PI * hz * i / Fs));
            return src;
        }

        /// <summary>Runs a whole 5.1 source in blocks of the given sizes (repeated); an action runs before its frame.
        /// Returns [device][interleaved samples].</summary>
        static float[][] Run(HomeCinemaEngine e, float[] src, int[] blocks = null, params (int Frame, Action<HomeCinemaEngine> Do)[] at)
        {
            blocks = blocks ?? new[] { 480 };
            int sc = e.SourceLayout.Count, frames = src.Length / sc, next = 0;
            var outs = e.Devices.Select(d => new float[frames * d.Channels]).ToArray();
            for (int done = 0, b = 0; done < frames; b++)
            {
                while (next < at.Length && at[next].Frame <= done) at[next++].Do(e);
                int n = Math.Min(blocks[b % blocks.Length], frames - done);
                if (next < at.Length) n = Math.Min(n, at[next].Frame - done);
                var input = new float[n * sc];
                Array.Copy(src, done * sc, input, 0, n * sc);
                var dev = e.Devices.Select(d => new float[n * d.Channels]).ToArray();
                e.Process(input, n, dev);
                for (int d = 0; d < dev.Length; d++) Array.Copy(dev[d], 0, outs[d], done * e.Devices[d].Channels, dev[d].Length);
                done += n;
            }
            return outs;
        }

        static (int, Action<HomeCinemaEngine>) At(int frame, HardwareProfile levels) => (frame, e => e.UpdateMix(levels));

        static double MaxDifference(float[][] a, float[][] b, int fromFrame, int frames)
        {
            double m = 0;
            for (int d = 0; d < a.Length; d++)
                for (int i = fromFrame * (a[d].Length / frames); i < a[d].Length; i++) m = Math.Max(m, Math.Abs(a[d][i] - b[d][i]));
            return m;
        }

        static HomeCinemaEngine Engine(HomeCinemaProfile p) => new HomeCinemaEngine(p, Fs, Film);

        // ---------------------------------------------------------------- the same result as a new engine

        public static IEnumerable<object[]> Changes() => new[]
        {
            "gain", "mute", "unmute", "dialog", "surround", "bassUp", "bassBack", "bassDown", "clamp",
        }.Select(x => new object[] { x });

        static (Action<HardwareProfile> Before, Action<HardwareProfile> After) LevelChange(string name)
        {
            Action<HardwareProfile> none = h => { };
            switch (name)
            {
                case "gain": return (none, h => { h.Devices[0].Trims[0].GainDb = -10; h.Devices[1].Trims[1].GainDb = 3; });
                case "mute": return (none, h => { h.Devices[1].Trims[0].Muted = true; h.Devices[1].Trims[1].Muted = true; });
                case "unmute": return (h => h.Devices[0].Trims[2].Muted = true, none);
                case "dialog": return (none, h => h.DialogDb = 5);
                case "surround": return (none, h => h.SurroundDb = -9);
                case "bassUp": return (none, h => h.BassDb = 6);
                case "bassBack": return (h => h.BassDb = 6, none);
                case "bassDown": return (h => h.BassDb = 3, h => h.BassDb = -12);
                default: return (none, h => { h.DialogDb = 6; h.Devices[1].Trims[0].GainDb = 6; });
            }
        }

        [Theory]
        [MemberData(nameof(Changes))]
        public void AfterSettlingItSoundsLikeANewEngine(string name)
        {
            var (before, after) = LevelChange(name);
            const int frames = 3 * 48000;
            var src = Noise(frames);
            var changed = Run(Engine(Owner(before)), src, null, At(Change, Owner(after).Hardware));
            var fresh = Run(Engine(Owner(after)), src);
            var old = Run(Engine(Owner(before)), src);
            Assert.True(MaxDifference(changed, fresh, 2 * 48000, frames) < 1e-5);
            if (name != "clamp") Assert.True(MaxDifference(old, fresh, 2 * 48000, frames) > 1e-3, "the change is inaudible");
        }

        // ---------------------------------------------------------------- no clicks

        static double[] MaxSteps(float[] x, int channels, int from, int to)
        {
            var m = new double[channels];
            for (int i = from; i < to; i++)
                for (int c = 0; c < channels; c++) m[c] = Math.Max(m[c], Math.Abs(x[i * channels + c] - x[(i - 1) * channels + c]));
            return m;
        }

        [Theory]
        [InlineData("gain")]
        [InlineData("mute")]
        [InlineData("unmute")]
        [InlineData("dialog")]
        [InlineData("surround")]
        [InlineData("bassUp")]
        [InlineData("bassBack")]
        [InlineData("bassDown")]
        public void AChangeMakesNoJump(string name)
        {
            var (before, after) = LevelChange(name);
            var e = Engine(Owner(before));
            var o = Run(e, Tone(3 * 48000), null, At(Change, Owner(after).Hardware));
            for (int d = 0; d < o.Length; d++)
            {
                int ch = e.Devices[d].Channels;
                var was = MaxSteps(o[d], ch, 24000, Change);
                var now = MaxSteps(o[d], ch, 2 * 48000, 3 * 48000);
                var during = MaxSteps(o[d], ch, Change, 2 * 48000);
                for (int c = 0; c < ch; c++)
                    Assert.True(during[c] <= Math.Max(was[c], now[c]) * 1.3 + 1e-6,
                        $"device {d} channel {c}: step {during[c]} against {was[c]} before and {now[c]} after");
            }
        }

        // ---------------------------------------------------------------- independent of blocks, delays, identity

        [Fact]
        public void TheResultDoesNotDependOnTheBlockSize()
        {
            const int frames = 72000;
            var src = Noise(frames);
            var at = new[]
            {
                At(10000, Levels(h => { h.BassDb = 6; h.DialogDb = -6; })),
                At(10300, Levels(h => { h.BassDb = -6; h.Devices[0].Trims[0].Muted = true; })),   // during the warm-up
                At(10700, Levels(h => { h.BassDb = 3; h.SurroundDb = -3; })),                     // and the latest wins
            };
            var even = Run(Engine(Owner()), src, null, at);
            var odd = Run(Engine(Owner()), src, new[] { 1, 7, 333, 5000, 64, 1025 }, at);
            Assert.True(MaxDifference(even, odd, 0, frames) < 1e-6);
            var fresh = Run(Engine(Owner(h => { h.BassDb = 3; h.SurroundDb = -3; })), src);
            Assert.True(MaxDifference(even, fresh, 48000, frames) < 1e-5);
        }

        [Fact]
        public void TheSameLevelsChangeNothingAndDelaysAreNotTaken()
        {
            const int frames = 48000;
            var src = Noise(frames);
            var p = Owner(h => { h.BassDb = 4; h.DialogDb = 2; });
            var moved = p.Hardware.Clone();
            moved.Devices[0].LatencyMs += 100;
            moved.Devices[1].LatencyMs = 0;
            moved.Devices[0].Trims[1].DelayMs = 25;
            moved.CenterStereo = 100;
            moved.SurroundFill = 0;
            moved.StereoRearBass = 100;

            var e = Engine(p);
            var delays = new[] { e.AlignmentDelaySamples(0), e.AlignmentDelaySamples(1) };
            var updated = Run(e, src, null, At(4800, moved));
            Assert.Equal(delays, new[] { e.AlignmentDelaySamples(0), e.AlignmentDelaySamples(1) });
            var plain = Run(Engine(p), src);
            for (int d = 0; d < plain.Length; d++) Assert.Equal(plain[d], updated[d]);
        }

        [Fact]
        public void InvalidLevelsThrowAndLeaveTheSound()
        {
            const int frames = 24000;
            var src = Noise(frames);
            var bad = new Action<HardwareProfile>[]
            {
                h => h.Devices.RemoveAt(1),
                h => h.Devices[1].Channels = 4,
                h => h.Devices[0].Trims[0].GainDb = 7,
                h => h.Devices[0].Trims[0] = null,
                h => h.BassDb = 7,
                h => h.DialogDb = double.NaN,
            };
            var updated = Run(Engine(Owner()), src, null, (4800, e =>
            {
                foreach (var spoil in bad)
                {
                    var h = Levels(x => x.SurroundDb = -20);
                    spoil(h);
                    Assert.ThrowsAny<ArgumentException>(() => e.UpdateMix(h));
                }
            }));
            var plain = Run(Engine(Owner()), src);
            for (int d = 0; d < plain.Length; d++) Assert.Equal(plain[d], updated[d]);
        }

        // ---------------------------------------------------------------- audio thread

        [Fact]
        public void RampsAndFiltersAllocateNothing()
        {
            var e = Engine(Owner());
            const int frames = 700;
            var src = Noise(frames);
            var dev = e.Devices.Select(d => new float[frames * d.Channels]).ToArray();
            Action run = () => { for (int i = 0; i < 20; i++) e.Process(src, frames, dev); };
            run();
            e.UpdateMix(Levels(h => { h.BassDb = 6; h.DialogDb = -3; }));   // warms up (JIT) the change path
            run();
            long during = 0;
            // a change cannot be repeated; allow only a JIT promotion's worth on one of the tries
            for (int t = 0; t < 3; t++)
            {
                e.UpdateMix(Levels(h => { h.BassDb = t % 2 == 0 ? -6 : 6; h.DialogDb = t; }));
                long before = GC.GetAllocatedBytesForCurrentThread();
                run();
                during = GC.GetAllocatedBytesForCurrentThread() - before;
                if (during == 0) break;
            }
            Assert.Equal(0, during);
        }

        [Fact]
        public void UpdatesFromAnotherThreadKeepTheSoundBounded()
        {
            var e = Engine(Owner());
            const int frames = 480;
            var src = Noise(frames);
            var dev = e.Devices.Select(d => new float[frames * d.Channels]).ToArray();
            var levels = Enumerable.Range(0, 5).Select(i => Levels(h =>
            {
                h.BassDb = i * 3 - 6;
                h.SurroundDb = -i;
                h.Devices[0].Trims[i % 4].Muted = true;
            })).ToArray();
            bool stop = false;
            var writers = Enumerable.Range(0, 2).Select(w => new Thread(() =>
            {
                for (int i = w; !Volatile.Read(ref stop); i++) { e.UpdateMix(levels[i % levels.Length]); Thread.Sleep(1); }
            })).ToList();
            writers.ForEach(t => t.Start());
            try
            {
                for (int i = 0; i < 2000; i++)
                {
                    e.Process(src, frames, dev);
                    foreach (var x in dev) Assert.True(Hc.AllFinite(x) && Hc.Peak(x) <= 1);
                }
            }
            finally
            {
                Volatile.Write(ref stop, true);
                writers.ForEach(t => t.Join());
            }
        }

        // ---------------------------------------------------------------- shared rear bass

        static string Delays(HomeCinemaProfile p) => string.Join(";", p.Hardware.Devices.Select(d =>
            d.LatencyMs + ":" + string.Join(",", d.Trims.Select(t => t.DelayMs + "/" + t.GainDb + "/" + t.Muted))));

        static string UserRouting(HomeCinemaProfile p) => string.Join(";", p.Routing.Links
            .Where(l => l.Id == null || !l.Id.StartsWith(BassManagement.LinkPrefix, StringComparison.Ordinal))
            .Select(l => l.From + ">" + l.To + " " + l.GainDb + " " + l.DelayMs + " " + l.Filters.Count));

        [Fact]
        public void SharedBassGoesToTheRearsOnce()
        {
            var p = Owner(h => { h.Devices[1].LatencyMs = 137; h.Devices[0].Trims[2].DelayMs = 4; });
            p.Bass.Destinations[0].DelayMs = 1.5;
            string delays = Delays(p), routing = UserRouting(p);
            Assert.True(BassManagement.ShareBassWithRears(p));
            Assert.Equal(100, BassManagement.RearShare(p));
            Assert.Equal(100, p.Hardware.StereoRearBass);
            Assert.Equal(1.5, p.Bass.Destinations[0].DelayMs);
            Assert.Equal(delays, Delays(p));
            Assert.Equal(routing, UserRouting(p));

            string json = ProfileJson.Write(p);
            Assert.False(BassManagement.ShareBassWithRears(p));
            Assert.Equal(json, ProfileJson.Write(p));

            p.Hardware.StereoRearBass = 30;
            Assert.True(BassManagement.ShareBassWithRears(p));
            Assert.Equal(json, ProfileJson.Write(p));
        }

        [Theory]
        [InlineData("manual")]
        [InlineData("separate")]
        [InlineData("off")]
        public void OtherBassSetupsAreLeftAlone(string setup)
        {
            var p = Owner();
            if (setup == "manual") p.Routing.Links.Add(new RouteLink { Id = "mine", From = "LFE", To = p.Hardware.Devices[0].OutputId(2) });
            else if (setup == "separate") p.Bass.SharedHardwareSubwoofer = false;
            else p.Bass.Enabled = false;
            string json = ProfileJson.Write(p);
            Assert.False(BassManagement.ShareBassWithRears(p));
            Assert.Equal(json, ProfileJson.Write(p));
        }
    }
}
