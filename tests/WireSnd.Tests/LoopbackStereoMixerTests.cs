using System;
using System.Linq;
using WireSnd.Core.Audio;
using Xunit;

namespace WireSnd.Tests
{
    public class LoopbackStereoMixerTests
    {
        const uint Mask51 = 0x3F, Mask71 = 0x63F;

        static float[] Mix(LoopbackStereoMixer m, float[] input, int channels)
        {
            var o = new float[input.Length / channels * 2];
            m.Process(input, input.Length / channels, o);
            return o;
        }

        [Fact]
        public void CentreAloneGoesEquallyToBothSidesAtMinus3Db()
        {
            var o = Mix(LoopbackStereoMixer.TryCreate(Mask51, 6, 48000), new[] { 0, 0, 0.5f, 0, 0, 0 }, 6);
            Assert.Equal(o[0], o[1]);
            Assert.Equal(0.5 * Math.Sqrt(0.5), o[0], 4);
        }

        [Fact]
        public void FrontPairAlonePassesBitForBit()
        {
            var rnd = new Random(1);
            var input = new float[6 * 1000];
            for (int f = 0; f < 1000; f++)
            {
                input[6 * f] = (float)(rnd.NextDouble() * 2 - 1);
                input[6 * f + 1] = f == 0 ? 1f : (float)(rnd.NextDouble() * 2 - 1);
            }
            var o = Mix(LoopbackStereoMixer.TryCreate(Mask51, 6, 48000), input, 6);
            for (int f = 0; f < 1000; f++)
            {
                Assert.Equal(BitConverter.SingleToInt32Bits(input[6 * f]), BitConverter.SingleToInt32Bits(o[2 * f]));
                Assert.Equal(BitConverter.SingleToInt32Bits(input[6 * f + 1]), BitConverter.SingleToInt32Bits(o[2 * f + 1]));
            }
        }

        [Theory]
        [InlineData(Mask51, 6)]
        [InlineData(Mask71, 8)]
        public void FullScaleEverywhereNeverExceedsFullScaleAndTheGainComesBack(uint mask, int channels)
        {
            var m = LoopbackStereoMixer.TryCreate(mask, channels, 48000);
            var loud = Enumerable.Range(0, channels * 4800).Select(i => (i / channels) % 100 < 50 ? 1f : -1f).ToArray();
            var o = Mix(m, loud, channels);
            Assert.All(o, v => Assert.InRange(v, -1f, 1f));
            Assert.InRange(Math.Abs(o[0]), 0.999f, 1f);
            Assert.True(m.Gain < 0.6f);
            Mix(m, new float[channels * 48000], channels);
            Assert.Equal(1f, m.Gain);
        }

        [Fact]
        public void UnsupportedLayoutsAndStereoAreLeftToTheCaller()
        {
            Assert.Null(LoopbackStereoMixer.TryCreate(0x3, 2, 48000));
            Assert.Null(LoopbackStereoMixer.TryCreate(0x4, 1, 48000));
            Assert.Null(LoopbackStereoMixer.TryCreate(0x3003F, 8, 48000));     // top speakers
            Assert.Null(LoopbackStereoMixer.TryCreate(Mask51, 8, 48000));      // count mismatch
            Assert.Null(LoopbackStereoMixer.TryCreate(0, 3, 48000));
        }

        [Fact]
        public void ProcessAllocatesNothing()
        {
            var m = LoopbackStereoMixer.TryCreate(Mask51, 6, 48000);
            var input = new float[6 * 480];
            var o = new float[2 * 480];
            m.Process(input, 480, o);
            // The runtime itself may allocate here while it recompiles the loop, so take the best of several rounds:
            // an allocation of Process would show in every one of them.
            long best = long.MaxValue;
            for (int round = 0; round < 5 && best != 0; round++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 100; i++) m.Process(input, 480, o);
                best = Math.Min(best, GC.GetAllocatedBytesForCurrentThread() - before);
            }
            Assert.Equal(0, best);
        }
    }
}
