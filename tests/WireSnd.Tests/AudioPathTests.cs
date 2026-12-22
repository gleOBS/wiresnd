using System;
using WireSnd.Core.Audio;
using WireSnd.Core.Dsp;
using WireSnd.Core.Session;
using Xunit;

namespace WireSnd.Tests
{
    public class AudioPathTests
    {
        const int F = PcmFrameBuffer.FrameSamples;
        const double NsPerSample = 1e9 / 48000;

        /// <summary>s16-exact test signal that encodes the sample index.</summary>
        internal static float Ramp(long i, int ch) => (short)(((i * 7 + ch * 3) % 20000) - 10000) / 32768f;

        [Fact]
        public void TimelineKeepsContinuousBlocksAndPlacesGaps()
        {
            var t = new SampleTimeline();
            long t0 = 1_000_000_000_000L, next = 0;
            for (int k = 0; k < 100; k++)
            {
                long host = t0 + (long)(k * 480 * NsPerSample) + (k % 3 - 1) * 200_000;   // ±0.2 ms zero-mean timestamp jitter
                long start = t.Place(480, host, false, next);
                Assert.Equal(next, start);
                next = start + 480;
            }

            // 100 ms of nothing (loopback idle), then data again
            long resume = t0 + (long)((next + 4800) * NsPerSample);
            long placed = t.Place(480, resume, false, next);
            Assert.InRange(placed, next + 4800 - 5, next + 4800 + 5);

            Assert.InRange(t.TimeOf(0) - t0, -300_000, 300_000);
        }

        [Fact]
        public void TimelineLearnsCardRate()
        {
            var t = new SampleTimeline();
            double ns = NsPerSample * (1 + 150e-6);   // capture card runs 150 ppm slow
            long next = 0;
            for (int k = 0; k < 1000; k++)
                next = t.Place(480, (long)(5e12 + next * ns), false, next) + 480;
            Assert.InRange((t.NsPerSample / NsPerSample - 1) * 1e6, 145, 155);
        }

        [Fact]
        public void BufferRoundTripAndMissing()
        {
            var b = new PcmFrameBuffer();
            var frame = new float[F * 2];
            for (int i = 0; i < F * 2; i++) frame[i] = i;
            b.WriteFloat(10, 12345, frame, false);

            var dst = new float[F * 4];
            int missing = b.CopyOut(10 * F - F, dst, 0, F * 2);
            Assert.Equal(F, missing);
            Assert.Equal(0f, dst[0]);
            Assert.Equal(frame[0], dst[F * 2]);
            Assert.Equal(frame[F * 2 - 1], dst[F * 4 - 1]);

            Assert.True(b.TryGetAnchor(out long a, out long src));
            Assert.Equal(10, a);
            Assert.Equal(12345, src);
        }

        [Fact]
        public void LatePacketsAreDropped()
        {
            var b = new PcmFrameBuffer();
            b.MarkRead(5 * F);   // frames 0..4 consumed
            b.WriteSilence(4, 0);
            b.WriteSilence(5, 0);
            Assert.Equal(1, b.Late);
            Assert.Equal(1, b.Received);
        }

        [Fact]
        public void StaleFrameCannotReplaceNewerPcmInSameSlot()
        {
            const int newest = PcmFrameBuffer.Slots + 7;
            var b = new PcmFrameBuffer();
            var samples = new float[F * 2];
            samples[0] = 0.5f;
            b.WriteFloat(newest, 123, samples, false);
            b.WriteSilence(8, 2); // still inside the ring
            b.WriteSilence(7, 1);

            Assert.True(b.TryGetAnchor(out long frame, out long time));
            Assert.Equal(newest, frame);
            Assert.Equal(123, time);
            var dst = new float[2];
            Assert.Equal(0, b.CopyOut(newest * F, dst, 0, 1));
            Assert.Equal(0.5f, dst[0]);
            Assert.Equal(2, b.Received);
            Assert.Equal(1, b.Late);
        }

        [Fact]
        public void StaleFrameCannotReplaceNewerPacketInSameSlot()
        {
            const int newest = FrameJitterBuffer.Slots + 7;
            var b = new FrameJitterBuffer(null);
            var pcm = new byte[FrameJitterBuffer.MaxPayload];
            pcm[1] = 64;
            Assert.True(b.Write(newest, 123, FrameKind.Pcm, pcm));
            Assert.True(b.Write(8, 2, FrameKind.Silence, default));
            Assert.False(b.Write(7, 1, FrameKind.Silence, default));
            Assert.False(b.Write(newest, 123, FrameKind.Pcm, pcm));

            Assert.True(b.TryGetAnchor(out long frame, out long time));
            Assert.Equal(newest, frame);
            Assert.Equal(123, time);
            var dst = new float[2];
            Assert.Equal(0, b.CopyOut(newest * F, dst, 0, 1));
            Assert.Equal(0.5f, dst[0]);
            Assert.True(b.Has(8));
            Assert.Equal(2, b.Received);
            Assert.Equal(1, b.Late);
            Assert.Equal(1, b.Duplicates);
        }

        [Fact]
        public void StaleFrameIsNotPlayedAfterStreamReset()
        {
            var b = new FrameJitterBuffer(null);
            var pcm = new byte[FrameJitterBuffer.MaxPayload];
            pcm[1] = 64;
            Assert.True(b.Write(0, 1, FrameKind.Pcm, pcm));
            Assert.True(b.TryGetAnchor(out _, out _));
            var dst = new float[2];
            Assert.Equal(0, b.CopyOut(0, dst, 0, 1));
            Assert.Equal(0.5f, dst[0]);

            b.Reset();
            Assert.True(b.Write(0, 2, FrameKind.Silence, default));
            Assert.True(b.TryGetAnchor(out _, out _));
            Assert.Equal(0, b.CopyOut(0, dst, 0, 1));
            Assert.Equal(0f, dst[0]);
            Assert.Equal(0, b.ReadFrame);
            Assert.Equal(2, b.Received);
        }

        static PcmFrameBuffer FilledBuffer(long t0, int frames)
        {
            var b = new PcmFrameBuffer();
            var f = new float[F * 2];
            for (long n = 0; n < frames; n++)
            {
                for (int i = 0; i < F; i++) { f[2 * i] = Ramp(n * F + i, 0); f[2 * i + 1] = Ramp(n * F + i, 1); }
                b.WriteFloat(n, t0 + (long)(n * F * NsPerSample), f, false);
            }
            return b;
        }

        [Fact]
        public void PlayoutHitsTheScheduledSample()
        {
            long t0 = 2_000_000_000_000L;
            var b = FilledBuffer(t0, 400);   // 2 s
            var p = new PlayoutEngine(b, IdentityClock.Instance) { DelayMs = 200 };

            // sample 9600 (200 ms into the stream) must sound at t0 + 200 ms + D
            long playNs = t0 + (long)(9600 * NsPerSample) + 200_000_000L;
            var out48 = new float[480 * 2];
            p.Render(out48, 480, playNs);

            Assert.Equal(Ramp(9600, 0), out48[0]);
            Assert.Equal(Ramp(9600 + 479, 1), out48[479 * 2 + 1]);

            // the next callback continues seamlessly
            p.Render(out48, 480, playNs + (long)(480 * NsPerSample));
            Assert.Equal(Ramp(10080, 0), out48[0]);
            Assert.Equal(0, p.Resyncs);
        }

        sealed class DelayedSource : IPlayoutSource
        {
            public long T0;
            public int DelaySamples => 120;
            public bool TryGetAnchor(out long frame, out long srcTimeNs) { frame = 400; srcTimeNs = T0 + (long)(400 * F * NsPerSample); return true; }
            public int CopyOut(long sampleIndex, float[] dst, int dstFrame, int frames)
            {
                // like a codec with look-ahead: index i holds source sample i − 120
                for (int i = 0; i < frames; i++)
                {
                    dst[2 * (dstFrame + i)] = Ramp(sampleIndex + i - 120, 0);
                    dst[2 * (dstFrame + i) + 1] = Ramp(sampleIndex + i - 120, 1);
                }
                return 0;
            }
            public void MarkRead(long nextSampleIndex) { }
        }

        [Fact]
        public void CodecLookaheadIsCompensated()
        {
            long t0 = 2_000_000_000_000L;
            var p = new PlayoutEngine(new DelayedSource { T0 = t0 }, IdentityClock.Instance) { DelayMs = 200 };
            var out48 = new float[480 * 2];
            p.Render(out48, 480, t0 + (long)(9600 * NsPerSample) + 200_000_000L);
            Assert.Equal(Ramp(9600, 0), out48[0]);   // source sample 9600 still sounds at its own time
        }

        [Fact]
        public void ChangingDelayResyncsWithCrossfade()
        {
            long t0 = 2_000_000_000_000L;
            var b = FilledBuffer(t0, 400);
            var p = new PlayoutEngine(b, IdentityClock.Instance) { DelayMs = 200 };
            long playNs = t0 + 1_000_000_000L;
            var out48 = new float[480 * 2];
            p.Render(out48, 480, playNs);

            // the jump happens once two callbacks in a row agree that the position is far off
            p.DelayMs = 300;
            playNs += (long)(480 * NsPerSample);
            p.Render(out48, 480, playNs);
            Assert.Equal(0, p.Resyncs);
            playNs += (long)(480 * NsPerSample);
            p.Render(out48, 480, playNs);
            Assert.Equal(1, p.Resyncs);

            // after the 5 ms crossfade the output is the new position exactly
            long expected = (long)Math.Round((playNs - 300_000_000L - t0) / NsPerSample);
            Assert.Equal(Ramp(expected + 300, 0), out48[300 * 2]);
        }

        [Fact]
        public void SmallTimingNoiseDoesNotResync()
        {
            long t0 = 2_000_000_000_000L;
            var b = FilledBuffer(t0, 400);
            var p = new PlayoutEngine(b, IdentityClock.Instance) { DelayMs = 200 };
            var out48 = new float[480 * 2];
            long playNs = t0 + 600_000_000L;
            var rng = new Random(1);
            for (int k = 0; k < 100; k++)
            {
                p.Render(out48, 480, playNs + rng.Next(-1_000_000, 1_000_000));   // ±1 ms GetPosition jitter
                playNs += (long)(480 * NsPerSample);
            }
            Assert.Equal(0, p.Resyncs);
        }

        [Fact]
        public void LargeDownsamplingStrideSkipsAcrossShortInputBlocks()
        {
            const int frames = 4800;
            var input = new float[frames * 2];
            for (int i = 0; i < input.Length; i++) input[i] = (float)Math.Sin(i * 0.012);
            var full = new SincResampler(384000, 8000);
            var expected = new float[full.MaxOutput(frames) * 2];
            int count = full.Process(input, frames, expected);

            var streaming = new SincResampler(384000, 8000);
            var actual = new float[expected.Length];
            var chunk = new float[17 * 2];
            var scratch = new float[streaming.MaxOutput(17) * 2];
            int total = 0;
            for (int offset = 0; offset < frames; offset += 17)
            {
                int n = Math.Min(17, frames - offset);
                Array.Copy(input, offset * 2, chunk, 0, n * 2);
                int written = streaming.Process(chunk, n, scratch);
                Array.Copy(scratch, 0, actual, total * 2, written * 2);
                total += written;
            }
            Assert.Equal(100, count);
            Assert.Equal(count, total);
            Assert.Equal(expected, actual);
        }

        [Fact]
        public void PreparedCaptureResamplerDoesNotGrowOnFullPackets()
        {
            const int packet = 9600;
            var input = new float[packet * 2];
            // A new converter each time: retry runtime noise, never a warmed-up full packet.
            long allocated = long.MaxValue;
            for (int i = 0; i < 4 && allocated != 0; i++)
            {
                var r = new SincResampler(96000, 48000, packet);
                var output = new float[r.MaxOutput(packet) * 2];
                r.Process(input, 480, output);
                long before = GC.GetAllocatedBytesForCurrentThread();
                int first = r.Process(input, packet, output);
                int second = r.Process(input, packet, output);
                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.Equal(packet, first + second);
            }
            Assert.Equal(0, allocated);
        }

        [Theory]
        [InlineData(44100, 48000)]
        [InlineData(48000, 44100)]
        [InlineData(48000, 96000)]
        public void ResamplerKeepsRate(int inRate, int outRate)
        {
            var r = new SincResampler(inRate, outRate);
            var input = new float[441 * 2];
            var output = new float[r.MaxOutput(441) * 2];
            long produced = 0;
            for (int k = 0; k < 1000; k++) produced += r.Process(input, 441, output);
            double expected = 441_000.0 * outRate / inRate;
            double latency = 16.0 * outRate / inRate;   // half the kernel is still waiting for its future samples
            Assert.InRange(produced, expected - latency - 2, expected + 2);
        }

        [Theory]
        [InlineData(44100, 48000, 1000)]
        [InlineData(44100, 48000, 15000)]
        [InlineData(48000, 44100, 1000)]
        [InlineData(48000, 44100, 15000)]
        public void ResamplerIsTransparent(int inRate, int outRate, double freq)
        {
            var r = new SincResampler(inRate, outRate);
            const int N = 4800;
            var input = new float[N * 2];
            for (int i = 0; i < N; i++) input[2 * i] = input[2 * i + 1] = (float)Math.Sin(2 * Math.PI * freq * i / inRate);
            var output = new float[r.MaxOutput(N) * 2];
            int m = r.Process(input, N, output);

            // output frame j sits at input position j × inRate / outRate
            double worst = 0;
            for (int j = 100; j < m; j++)
            {
                double want = Math.Sin(2 * Math.PI * freq * j / outRate);
                worst = Math.Max(worst, Math.Abs(output[2 * j] - want));
            }
            Assert.True(worst < 0.003, $"error {20 * Math.Log10(worst):0} dB");   // below −50 dB
        }

        /// <summary>The sink's sound card runs 200 ppm slower than the source's: the engine must follow without a single jump.</summary>
        [Theory]
        [InlineData(200)]
        [InlineData(-200)]
        public void PlayoutAbsorbsCrystalDriftWithoutResync(double ppm)
        {
            long t0 = 2_000_000_000_000L;
            var b = new PcmFrameBuffer();
            var p = new PlayoutEngine(b, IdentityClock.Instance) { DelayMs = 100 };
            var f = new float[F * 2];
            var out48 = new float[480 * 2];
            long written = 0;
            double playNs = t0 + 300_000_000L;
            float last = 0, maxStep = 0;
            bool have = false;

            for (int k = 0; k < 6000; k++)   // one minute of 10 ms callbacks
            {
                // the source keeps the buffer filled 300 ms ahead of what is being played
                long need = (long)((playNs - t0) / NsPerSample) + 14400;
                while (written * F < need)
                {
                    for (int i = 0; i < F; i++)
                        f[2 * i] = f[2 * i + 1] = (float)(0.5 * Math.Sin(2 * Math.PI * 1000 * (written * F + i) / 48000.0));
                    b.WriteFloat(written, t0 + (long)(written * F * NsPerSample), f, false);
                    written++;
                }

                p.Render(out48, 480, (long)playNs);
                playNs += 480 * NsPerSample * (1 + ppm * 1e-6);

                if (k < 100) continue;   // the first second: start-up
                for (int i = 0; i < 480; i++)
                {
                    if (have) maxStep = Math.Max(maxStep, Math.Abs(out48[2 * i] - last));
                    last = out48[2 * i];
                    have = true;
                }
            }

            Assert.Equal(0, p.Resyncs);
            Assert.Equal(0, p.MissingFrames);
            Assert.InRange(p.ErrorMs, -0.1, 0.1);
            Assert.InRange(p.RatePpm, ppm - 20, ppm + 20);
            // a 1 kHz sine at 0.5 never moves more than 0.0654 between samples; a click would
            Assert.True(maxStep < 0.068, $"largest step {maxStep}");
        }

        [Fact]
        public void PlayoutClosesASmallOffsetSmoothly()
        {
            long t0 = 2_000_000_000_000L;
            var b = FilledBuffer(t0, 900);   // 9 s
            var p = new PlayoutEngine(b, IdentityClock.Instance) { DelayMs = 200 };
            var out48 = new float[480 * 2];
            long playNs = t0 + 600_000_000L;
            p.Render(out48, 480, playNs);

            p.TrimMs = 15;   // the user nudges the room trim: under the 30 ms jump threshold
            for (int k = 0; k < 700; k++)
            {
                playNs += (long)(480 * NsPerSample);
                p.Render(out48, 480, playNs);
                Assert.InRange(Math.Abs(p.RatePpm), 0, 5001);
            }
            Assert.Equal(0, p.Resyncs);
            Assert.InRange(p.ErrorMs, -0.3, 0.3);
        }

        [Fact]
        public void Pcm16IsExactForGridValues()
        {
            var src = new float[] { Ramp(0, 0), Ramp(1, 1), -1f, 32767 / 32768f };
            var bytes = new byte[8];
            Pcm16.Encode(src, 0, 4, bytes);
            var back = new float[4];
            Pcm16.Decode(bytes, back, 0, 4);
            Assert.Equal(src, back);
        }
    }
}
