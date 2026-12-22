using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    public class RateConverterTests
    {
        [Fact]
        public void LargeDownsamplingStepCanSkipEntireInputBlocks()
        {
            var x = Hc.Sine(440, 768000, 9600);
            var expected = Convert(x, 768000, 8000, 480);
            Assert.Equal(100, expected.Length);
            Assert.Equal(expected, Convert(x, 768000, 8000, 32));
        }

        static float[] Convert(float[] mono, int inRate, int outRate, int block)
        {
            var rc = new RateConverter(1, inRate, outRate, block);
            var outp = new List<float>();
            var o = new float[block * 8];
            for (int i = 0; i < mono.Length; i += block)
            {
                int n = Math.Min(block, mono.Length - i);
                var b = new float[n];
                Array.Copy(mono, i, b, 0, n);
                rc.Write(b, n);
                int m = rc.Read(o, o.Length);
                outp.AddRange(o.Take(m));
            }
            return outp.ToArray();
        }

        [Theory]
        [InlineData(44100, 48000)]
        [InlineData(48000, 44100)]
        [InlineData(96000, 48000)]
        [InlineData(48000, 192000)]
        public void ASineKeepsItsFrequencyAndLevel(int inRate, int outRate)
        {
            var x = Hc.Sine(1000, inRate, inRate);   // 1 s, amplitude as Hc makes it
            var y = Convert(x, inRate, outRate, 480);
            Assert.InRange(y.Length, outRate - 200, outRate + 10);
            // the converter keeps the signal's own time: output frame i is input time i / outRate
            double delay = 0;
            double err = 0, sig = 0;
            double amp = x.Max();
            for (int i = 2000; i < y.Length - 2000; i++)
            {
                double ideal = amp * Math.Sin(2 * Math.PI * 1000 * (i - delay) / outRate);
                err += (y[i] - ideal) * (y[i] - ideal);
                sig += ideal * ideal;
            }
            double snrDb = 10 * Math.Log10(sig / err);
            Assert.True(snrDb > 60, "SNR " + snrDb.ToString("0.0", CultureInfo.InvariantCulture) + " dB");
        }

        [Fact]
        public void DownsamplingRemovesWhatTheNewRateCannotCarry()
        {
            var x = Hc.Sine(30000, 96000, 96000);   // above 24 kHz: must not fold back into the 48 kHz output
            var y = Convert(x, 96000, 48000, 960);
            Assert.True(Hc.TailRms(y) < 0.01 * Hc.TailRms(x), "leak " + Hc.TailRms(y));
        }

        [Fact]
        public void PullDeliversExactlyWhatIsAskedAndKeepsChannelsApart()
        {
            var rc = new RateConverter(2, 48000, 44100, 512);
            long produced = 0;
            var o = new float[441 * 2];
            for (int b = 0; b < 200; b++)
            {
                rc.Pull(o, 441, (buf, n) =>
                {
                    for (int i = 0; i < n; i++, produced++) { buf[2 * i] = 0.5f; buf[2 * i + 1] = -0.25f; }
                });
            }
            Assert.InRange(o[2 * 400], 0.499f, 0.501f);
            Assert.InRange(o[2 * 400 + 1], -0.2505f, -0.2495f);
            Assert.InRange(produced, 200 * 480, 200 * 480 + 600);   // input taken ≈ output × 48000/44100
            Assert.Equal(0, Hc.AllocatedBytes(() => { for (int b = 0; b < 50; b++) rc.Pull(o, 441, (buf, n) => Array.Clear(buf, 0, n * 2)); }));
        }
    }
}
