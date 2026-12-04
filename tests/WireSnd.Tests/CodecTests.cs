using System;
using WireSnd.Core.Audio;
using WireSnd.Core.Codec;
using WireSnd.Core.Protocol;
using Xunit;

namespace WireSnd.Tests
{
    public class CodecTests
    {
        const int F = PcmFrameBuffer.FrameSamples;

        static void Sine(float[] f, long frame, double amp = 0.5)
        {
            for (int i = 0; i < F; i++)
                f[2 * i] = f[2 * i + 1] = (float)(amp * Math.Sin(2 * Math.PI * 440 * (frame * F + i) / 48000.0));
        }

        static double Rms(float[] f, int frames)
        {
            double e = 0;
            for (int i = 0; i < frames; i++) e += f[2 * i] * f[2 * i];
            return Math.Sqrt(e / frames);
        }

        [Fact]
        public void OpusFrameIsSmallAndDecodesToTheSameLevel()
        {
            var enc = new OpusFrameEncoder(160_000);
            var jb = new FrameJitterBuffer(new OpusFrameDecoder());
            var pcm = new float[F * 2];
            var payload = new byte[FrameJitterBuffer.MaxPayload];
            int total = 0;
            for (long n = 0; n < 100; n++)
            {
                Sine(pcm, n);
                int len = enc.Encode(pcm, payload);
                Assert.InRange(len, 1, 600);
                total += len;
                Assert.True(jb.Write(n, n * 10_000_000L, n == 0 ? FrameKind.Opus | FrameKind.Restart : FrameKind.Opus, payload.AsSpan(0, len)));
            }
            Assert.InRange(total * 8 / 1.0, 80_000, 200_000);   // 1 s at 160 kbit/s VBR

            var got = new float[F * 2];
            for (long n = 0; n < 100; n++)
            {
                Assert.Equal(0, jb.CopyOut(n * F, got, 0, F));
                if (n >= 2) Assert.InRange(Rms(got, F), 0.33, 0.37);
            }
            Assert.Equal(99, jb.ReadFrame);
        }

        /// <summary>The codec's look-ahead shifts the decoded audio; the playout engine has to know by how much.</summary>
        [Fact]
        public void OpusDelayMatchesTheDeclaredLookahead()
        {
            var enc = new OpusFrameEncoder(160_000);
            var dec = new OpusFrameDecoder();
            const int Frames = 60;
            var input = new float[Frames * F];
            var output = new float[Frames * F];
            var rng = new Random(5);
            double lp = 0;
            for (int i = 0; i < input.Length; i++)
            {
                lp += (rng.NextDouble() - 0.5 - lp) * 0.2;   // low-passed noise: a sharp correlation peak
                input[i] = (float)(lp * 2);
            }
            var pcm = new float[F * 2];
            var payload = new byte[FrameJitterBuffer.MaxPayload];
            for (int n = 0; n < Frames; n++)
            {
                for (int i = 0; i < F; i++) pcm[2 * i] = pcm[2 * i + 1] = input[n * F + i];
                int len = enc.Encode(pcm, payload);
                dec.Decode(payload.AsSpan(0, len), pcm, 0);
                for (int i = 0; i < F; i++) output[n * F + i] = pcm[2 * i];
            }

            int best = 0;
            double bestCorr = double.MinValue;
            for (int lag = 0; lag <= 600; lag++)
            {
                double c = 0;
                for (int i = 5 * F; i < (Frames - 5) * F; i++) c += input[i] * output[i + lag];
                if (c > bestCorr) { bestCorr = c; best = lag; }
            }
            Assert.Equal(OpusFrameEncoder.LookaheadSamples, best);
        }

        [Fact]
        public void LostFramesAreConcealedNotSilenced()
        {
            var enc = new OpusFrameEncoder(128_000);
            var jb = new FrameJitterBuffer(new OpusFrameDecoder());
            var pcm = new float[F * 2];
            var payload = new byte[FrameJitterBuffer.MaxPayload];
            for (long n = 0; n < 60; n++)
            {
                Sine(pcm, n);
                int len = enc.Encode(pcm, payload);
                if (n == 30 || n == 31) continue;   // two packets in a row are gone
                jb.Write(n, 0, FrameKind.Opus, payload.AsSpan(0, len));
            }

            var got = new float[F * 2];
            for (long n = 0; n < 60; n++)
            {
                int missing = jb.CopyOut(n * F, got, 0, F);
                Assert.Equal(n == 30 || n == 31 ? F : 0, missing);
                if (n == 30) Assert.True(Rms(got, F) > 0.1, "PLC should continue the tone, not drop to silence");
            }
            Assert.Equal(2, jb.ConcealedFrames);

            // the retransmission of frame 30 arrives after its playout time
            Assert.False(jb.Write(30, 0, FrameKind.Opus, payload.AsSpan(0, 10)));
            Assert.Equal(1, jb.Late);
        }

        [Fact]
        public void LongOutageFadesToSilenceAndStreamResetIsNotLate()
        {
            var enc = new OpusFrameEncoder(128_000);
            var jb = new FrameJitterBuffer(new OpusFrameDecoder());
            var pcm = new float[F * 2];
            var payload = new byte[FrameJitterBuffer.MaxPayload];
            for (long n = 1000; n < 1010; n++)
            {
                Sine(pcm, n);
                jb.Write(n, 0, FrameKind.Opus, payload.AsSpan(0, enc.Encode(pcm, payload)));
            }
            var got = new float[F * 2];
            for (long n = 1000; n < 1040; n++) jb.CopyOut(n * F, got, 0, F);
            Assert.Equal(0, Rms(got, F));

            // the source restarts from frame 0: the old read position must not make the new stream "late"
            jb.Reset();
            Assert.Equal(-1, jb.ReadFrame);
            Assert.True(jb.Write(0, 0, FrameKind.Silence, ReadOnlySpan<byte>.Empty));
            Assert.Equal(0, jb.Late);
        }

        [Fact]
        public void SilenceAndPcmFramesBypassTheCodec()
        {
            var jb = new FrameJitterBuffer(new OpusFrameDecoder());
            var pcm = new float[F * 2];
            for (int i = 0; i < pcm.Length; i++) pcm[i] = AudioPathTests.Ramp(i, 0);
            var bytes = new byte[F * 4];
            Pcm16.Encode(pcm, 0, F * 2, bytes);

            Assert.True(jb.Write(5, 0, FrameKind.Pcm, bytes));
            Assert.False(jb.Write(5, 0, FrameKind.Pcm, bytes));             // duplicate (RED copy or retransmission)
            Assert.False(jb.Write(6, 0, FrameKind.Pcm, bytes.AsSpan(0, 100)));   // malformed
            Assert.True(jb.Write(6, 0, FrameKind.Silence, ReadOnlySpan<byte>.Empty));
            Assert.Equal(1, jb.Duplicates);

            var got = new float[F * 4];
            Assert.Equal(0, jb.CopyOut(5 * F, got, 0, F * 2));
            for (int i = 0; i < F * 2; i++) Assert.Equal(pcm[i], got[i]);
            for (int i = F * 2; i < F * 4; i++) Assert.Equal(0f, got[i]);
        }

        [Fact]
        public void RedCopiesCarryRestartAndSilence()
        {
            var buf = new byte[1400];
            var w = new MediaPacketWriter(buf, new PacketHeader { Type = PacketType.Media, FrameSamples = F });
            w.Primary(new byte[] { 1, 2, 3 });
            w.Red(1, new byte[] { 9, 8 }, restart: true);
            w.Red(2, ReadOnlySpan<byte>.Empty);
            w.Red(4, new byte[] { 7 });
            int len = w.Finish();

            Assert.True(MediaPacket.TryParse(buf.AsSpan(0, len), out var h, out var primary, out var red));
            Assert.Equal(3, h.RedCount);
            Assert.Equal(3, primary.Length);

            Assert.True(MediaPacket.TryGetRed(red, 0, out byte back, out var frame, out bool restart));
            Assert.Equal(1, back); Assert.Equal(new byte[] { 9, 8 }, frame.ToArray()); Assert.True(restart);
            Assert.True(MediaPacket.TryGetRed(red, 1, out back, out frame, out restart));
            Assert.Equal(2, back); Assert.Equal(0, frame.Length); Assert.False(restart);
            Assert.True(MediaPacket.TryGetRed(red, 2, out back, out frame, out restart));
            Assert.Equal(4, back); Assert.Equal(new byte[] { 7 }, frame.ToArray()); Assert.False(restart);
            Assert.False(MediaPacket.TryGetRed(red, 3, out _, out _, out _));
        }

        [Fact]
        public void BeaconAndSubscribeRoundTrip()
        {
            var buf = new byte[BeaconPacket.MaxSize];
            int len = new BeaconPacket { StreamId = 77, DelayMs = 180, Flags = BeaconPacket.FlagDelayAuto, Name = "Гостиная" }.Write(buf);
            Assert.True(BeaconPacket.TryRead(buf, len, out var b));
            Assert.Equal(77u, b.StreamId);
            Assert.Equal(180, b.DelayMs);
            Assert.Equal(BeaconPacket.FlagDelayAuto, b.Flags);
            Assert.Equal("Гостиная", b.Name);
            Assert.False(BeaconPacket.TryRead(buf, PacketHeader.Size + 2, out _));

            var sb = new byte[SubscribePacket.Size];
            new SubscribePacket { LossPermille = 12, MaxBurst = 4, WantDelayMs = 220 }.Write(sb);
            Assert.True(SubscribePacket.TryRead(sb, out var s));
            Assert.Equal(12, s.LossPermille);
            Assert.Equal(4, s.MaxBurst);
            Assert.Equal(220, s.WantDelayMs);
        }
    }
}
