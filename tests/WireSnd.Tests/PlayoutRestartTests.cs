using System;
using System.Globalization;
using WireSnd.Core.Audio;
using WireSnd.Core.Codec;
using WireSnd.Core.Session;
using Xunit;
using Xunit.Abstractions;

namespace WireSnd.Tests
{
    /// <summary>
    /// <see cref="PlayoutEngine.RequestRestart"/>: a new output device takes over (after a pause or a different
    /// clock). The first callback must land on the schedule like a normal start, without a click beyond the normal
    /// start and without a crossfaded resync, and the PI regulator must not go into saturation afterwards.
    /// </summary>
    public class PlayoutRestartTests
    {
        const int F = PcmFrameBuffer.FrameSamples;
        const double NsPerSample = 1e9 / 48000;
        const long T0 = 2_000_000_000_000L;
        const int Block = 480;

        readonly ITestOutputHelper log;
        public PlayoutRestartTests(ITestOutputHelper log) { this.log = log; }

        [Fact]
        public void StreamResetDiscardsPrefetchedSamplesEvenWhenFrameNumbersMatch()
        {
            var b = new FrameJitterBuffer(null);
            var p = new PlayoutEngine(b, IdentityClock.Instance) { DelayMs = 0 };
            var pcm = new byte[F * 4];
            for (int i = 1; i < pcm.Length; i += 2) pcm[i] = 64;
            Assert.True(b.Write(0, T0, FrameKind.Pcm, pcm));
            var dst = new float[96];
            p.Render(dst, 48, T0);
            Assert.Equal(0.5f, dst[0]);

            b.Reset();
            Assert.True(b.Write(0, T0 + 1_000_000, FrameKind.Silence, default));
            p.Render(dst, 48, T0 + 1_000_000);
            Assert.All(dst, sample => Assert.Equal(0f, sample));
            Assert.Equal(0, p.Resyncs);
            Assert.Equal(0, p.ErrorMs);
            Assert.Equal(2, p.Callbacks);
        }

        [Fact]
        public void StreamResetBetweenAnchorAndCopyDoesNotConsumeNewAudio()
        {
            var b = new FrameJitterBuffer(null);
            Assert.True(b.Write(0, T0, FrameKind.Silence, default));
            Assert.True(b.TryGetAnchor(out _, out _));
            b.Reset();
            var pcm = new byte[F * 4];
            pcm[1] = 64;
            Assert.True(b.Write(0, T0 + 1, FrameKind.Pcm, pcm));
            var dst = new float[2];
            Assert.Equal(1, b.CopyOut(0, dst, 0, 1));
            Assert.Equal(0f, dst[0]);
            Assert.Equal(-1, b.ReadFrame);
            Assert.True(b.TryGetAnchor(out _, out _));
            Assert.Equal(0, b.CopyOut(0, dst, 0, 1));
            Assert.Equal(0.5f, dst[0]);
            Assert.Equal(0, b.ReadFrame);
        }

        sealed class ResettingDecoder : IFrameDecoder
        {
            public Action DuringDecode { get; set; }
            public void Decode(ReadOnlySpan<byte> src, float[] dst, int offset)
            {
                dst[offset] = 0.5f;
                DuringDecode();
            }
            public void Conceal(float[] dst, int offset) => Array.Clear(dst, offset, F * 2);
            public void Reset() { }
        }

        [Fact]
        public void StreamResetDuringDecodeSilencesTheInterruptedBlock()
        {
            var decoder = new ResettingDecoder();
            var b = new FrameJitterBuffer(decoder);
            decoder.DuringDecode = b.Reset;
            var p = new PlayoutEngine(b, IdentityClock.Instance) { DelayMs = 0 };
            Assert.True(b.Write(0, T0, FrameKind.Opus, new byte[] { 1 }));
            var dst = new float[96];
            p.Render(dst, 48, T0);
            Assert.Equal(0f, dst[0]);
            Assert.False(p.Playing);
            Assert.Equal(-1, b.ReadFrame);
            var pcm = new byte[F * 4];
            pcm[1] = 192;
            Assert.True(b.Write(0, T0 + 1_000_000, FrameKind.Pcm, pcm));
            p.Render(dst, 48, T0 + 1_000_000);
            Assert.Equal(-0.5f, dst[0]);
            Assert.True(p.Playing);
        }

        static double Sine(long i) => 0.5 * Math.Sin(2 * Math.PI * 1000 * i / 48000.0);

        /// <summary>A source that is kept filled 300 ms ahead of the playing position, a 1 kHz sine.</summary>
        sealed class Feeder
        {
            public readonly PcmFrameBuffer Buffer = new PcmFrameBuffer();
            readonly float[] f = new float[F * 2];
            long written;

            public void FillUntil(double playNs)
            {
                long need = (long)((playNs - T0) / NsPerSample) + 14400;
                while (written * F < need)
                {
                    for (int i = 0; i < F; i++) f[2 * i] = f[2 * i + 1] = (float)Sine(written * F + i);
                    Buffer.WriteFloat(written, T0 + (long)(written * F * NsPerSample), f, false);
                    written++;
                }
            }
        }

        /// <summary>Plays <paramref name="callbacks"/> blocks of 10 ms; the card clock runs <paramref name="ppm"/> slow. Returns the end time.</summary>
        static double Play(PlayoutEngine p, Feeder src, double playNs, int callbacks, double ppm, float[] out48, Action<int> after = null)
        {
            for (int k = 0; k < callbacks; k++)
            {
                src.FillUntil(playNs);
                p.Render(out48, Block, (long)playNs);
                after?.Invoke(k);
                playNs += Block * NsPerSample * (1 + ppm * 1e-6);
            }
            return playNs;
        }

        static float MaxStep(float[] block, ref float last, ref bool have)
        {
            float m = 0;
            for (int i = 0; i < Block; i++)
            {
                if (have) m = Math.Max(m, Math.Abs(block[2 * i] - last));
                last = block[2 * i];
                have = true;
            }
            return m;
        }

        // a 1 kHz sine at 0.5 never moves more than 0.0654 between samples; a click would
        const float NoClick = 0.068f;

        /// <summary>The first callback after a restart sounds the sample that the schedule asks for, with no resync.</summary>
        [Fact]
        public void FirstRenderAfterRestartLandsOnTheSchedule_WithoutAResync()
        {
            var src = new Feeder();
            var p = new PlayoutEngine(src.Buffer, IdentityClock.Instance) { DelayMs = 100 };
            var o = new float[Block * 2];
            double t = Play(p, src, T0 + 300_000_000L, 1500, 0, o);      // 15 s of steady playing
            Assert.True(p.Playing);
            long resyncs = p.Resyncs;

            t += 1_300_000_000L;                                          // the new device takes over after 1.3 s of pause
            src.FillUntil(t);
            p.RequestRestart();
            p.Render(o, Block, (long)t);

            long wantIndex = (long)Math.Round((t - 100_000_000L - T0) / NsPerSample);
            Assert.Equal((float)Sine(wantIndex), o[0], 6);
            Assert.Equal((float)Sine(wantIndex + Block - 1), o[2 * (Block - 1)], 3);
            Assert.Equal(resyncs, p.Resyncs);                             // landed by restart, not by a crossfaded resync
            Assert.InRange(Math.Abs(p.ErrorMs), 0, 0.05);
        }

        /// <summary>Without the restart the same jump takes two callbacks and a crossfade: the restart is the cleaner start.</summary>
        [Fact]
        public void WithoutRestartTheSameJumpNeedsAResync_RestartDoesNot()
        {
            double Jump(bool restart, out long resyncs)
            {
                var src = new Feeder();
                var p = new PlayoutEngine(src.Buffer, IdentityClock.Instance) { DelayMs = 100 };
                var o = new float[Block * 2];
                double t = Play(p, src, T0 + 300_000_000L, 500, 0, o);
                t += 1_300_000_000L;
                src.FillUntil(t);
                if (restart) p.RequestRestart();
                long before = p.Resyncs;
                float last = 0; bool have = false; float step = 0;
                for (int k = 0; k < 3; k++)
                {
                    p.Render(o, Block, (long)t);
                    step = Math.Max(step, MaxStep(o, ref last, ref have));
                    t += Block * NsPerSample;
                    src.FillUntil(t);
                }
                resyncs = p.Resyncs - before;
                return step;
            }
            Jump(false, out long plain);
            Jump(true, out long restarted);
            Assert.Equal(1, plain);
            Assert.Equal(0, restarted);
        }

        /// <summary>
        /// The block after a restart has no click beyond what a normal start has: the same 1 kHz sine, the same
        /// largest step as an engine that starts fresh at that moment.
        /// </summary>
        [Fact]
        public void RestartIsAsClickFreeAsAFreshStart()
        {
            var src = new Feeder();
            var p = new PlayoutEngine(src.Buffer, IdentityClock.Instance) { DelayMs = 100 };
            var o = new float[Block * 2];
            double t = Play(p, src, T0 + 300_000_000L, 3000, 200, o);     // learn a 200 ppm crystal difference
            log.WriteLine("before restart: rate " + p.RatePpm.ToString("F1", CultureInfo.InvariantCulture) + " ppm");
            t += 800_000_000L;
            src.FillUntil(t);

            var fresh = new PlayoutEngine(src.Buffer, IdentityClock.Instance) { DelayMs = 100 };
            var of = new float[Block * 2];
            p.RequestRestart();
            float lastR = 0, lastF = 0; bool haveR = false, haveF = false;
            float stepR = 0, stepF = 0;
            double tr = t, tf = t;
            for (int k = 0; k < 20; k++)
            {
                src.FillUntil(tr);
                p.Render(o, Block, (long)tr);
                fresh.Render(of, Block, (long)tf);
                stepR = Math.Max(stepR, MaxStep(o, ref lastR, ref haveR));
                stepF = Math.Max(stepF, MaxStep(of, ref lastF, ref haveF));
                tr += Block * NsPerSample; tf += Block * NsPerSample;
            }
            log.WriteLine("largest step after restart " + stepR.ToString("F5", CultureInfo.InvariantCulture) + ", fresh engine " + stepF.ToString("F5", CultureInfo.InvariantCulture));
            Assert.True(stepR < NoClick, "click after restart: " + stepR);
            Assert.True(stepR <= stepF + 0.002f, "restart clicks more than a fresh start: " + stepR + " vs " + stepF);
            Assert.Equal(0, p.Resyncs);
        }

        /// <summary>
        /// After a restart on a device with a different crystal the regulator must settle, not saturate: the rate
        /// stays inside the ±0.5 % limit all the time and the error closes to a tenth of a millisecond.
        /// </summary>
        [Theory]
        [InlineData(200, 0)]
        [InlineData(200, -200)]
        [InlineData(-300, 300)]
        public void RegulatorSettlesAfterRestartOnAnotherClock(double oldPpm, double newPpm)
        {
            var src = new Feeder();
            var p = new PlayoutEngine(src.Buffer, IdentityClock.Instance) { DelayMs = 100 };
            var o = new float[Block * 2];
            double t = Play(p, src, T0 + 300_000_000L, 4000, oldPpm, o);
            double carried = p.RatePpm;
            t += 2_000_000_000L;
            src.FillUntil(t);
            p.RequestRestart();
            double t0Restart = t;

            double peakErr = 0, peakRate = 0, settledAt = -1;
            double firstRate = double.NaN;
            long resyncs = p.Resyncs;
            t = Play(p, src, t, 6000, newPpm, o, k =>
            {
                if (k == 0) firstRate = p.RatePpm;
                peakErr = Math.Max(peakErr, Math.Abs(p.ErrorMs));
                peakRate = Math.Max(peakRate, Math.Abs(p.RatePpm));
                if (Math.Abs(p.ErrorMs) < 0.1) { if (settledAt < 0) settledAt = k * 0.01; }
                else settledAt = -1;
            });
            log.WriteLine($"old {oldPpm} ppm (learned {carried:F0}), new {newPpm} ppm: first-block rate {firstRate:F0} ppm, " +
                          $"peak |error| {peakErr:F3} ms, peak |rate| {peakRate:F0} ppm, settled after {settledAt:F1} s, resyncs {p.Resyncs - resyncs}");
            // for the record: a brand-new engine started at the same moment on the new device
            var fresh = new PlayoutEngine(src.Buffer, IdentityClock.Instance) { DelayMs = 100 };
            double fPeak = 0, fSettled = -1;
            Play(fresh, src, t0Restart, 6000, newPpm, o, k =>
            {
                fPeak = Math.Max(fPeak, Math.Abs(fresh.ErrorMs));
                if (Math.Abs(fresh.ErrorMs) < 0.1) { if (fSettled < 0) fSettled = k * 0.01; } else fSettled = -1;
            });
            log.WriteLine($"  fresh engine on the new device: peak |error| {fPeak:F3} ms, settled after {fSettled:F1} s");
            Assert.Equal(resyncs, p.Resyncs);
            Assert.True(peakRate < 5000, "regulator saturated: " + peakRate + " ppm");
            Assert.True(settledAt >= 0, "error never closed: " + p.ErrorMs + " ms");
            Assert.InRange(p.RatePpm, newPpm - 20, newPpm + 20);
        }
    }
}
