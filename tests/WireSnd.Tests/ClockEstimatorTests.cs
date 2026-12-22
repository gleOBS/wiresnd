using System;
using WireSnd.Core.Clock;
using WireSnd.Core.Simulation;
using Xunit;

namespace WireSnd.Tests
{
    public class ClockEstimatorTests
    {
        const double Offset0Ns = 3_600_123_456_789.0;   // remote booted an hour earlier
        const long ProcessingNs = 50_000;

        /// <summary>Feeds exchanges over two independent Wi-Fi-like directions; returns true remote−local offset at the reference time.</summary>
        static double Run(ClockEstimator est, double skewPpm, int count, long intervalNs, int seed)
        {
            var up = new LinkSimulator(LinkProfile.Wr740nWds(), seed);
            var down = new LinkSimulator(LinkProfile.Wr740nWds(), seed + 1000);
            long Remote(long local) => (long)(local + Offset0Ns + skewPpm * 1e-6 * local);

            long t = 1_000_000_000_000L;
            for (int i = 0; i < count; i++)
            {
                long t1 = t;
                long atRemote = t1 + (long)(up.DelayMs() * 1e6);
                long t2 = Remote(atRemote);
                long t3 = t2 + ProcessingNs;
                long t4 = atRemote + ProcessingNs + (long)(down.DelayMs() * 1e6);
                est.Add(new ClockSample(t1, t2, t3, t4));
                t += intervalNs;
            }
            var e = est.Current;
            return Offset0Ns + skewPpm * 1e-6 * e.RefLocalNs;
        }

        [Theory]
        [InlineData(200, 1)]
        [InlineData(-200, 2)]
        [InlineData(0, 3)]
        [InlineData(37.5, 4)]
        public void ConvergesWithin500usAndTracksSkew(double skewPpm, int seed)
        {
            var est = new ClockEstimator();
            double truth = Run(est, skewPpm, 120 * 4, 250_000_000L, seed);   // 2 min at 4/s
            var e = est.Current;

            Assert.True(e.Converged);
            Assert.InRange(e.OffsetNs - truth, -500_000, 500_000);
            Assert.InRange(e.SkewPpm - skewPpm, -20, 20);
        }

        [Fact]
        public void StartupBurstGivesUsableOffset()
        {
            var est = new ClockEstimator();
            double truth = Run(est, 100, 60, 50_000_000L, 9);   // 3 s at 20/s
            var e = est.Current;

            Assert.True(e.Valid);
            Assert.False(e.Converged);
            Assert.InRange(e.OffsetNs - truth, -1_000_000, 1_000_000);
        }

        [Fact]
        public void PredictionErrorIsSmallForFastExchanges()
        {
            var est = new ClockEstimator();
            Run(est, 150, 240, 250_000_000L, 5);
            var e = est.Current;

            // a perfectly symmetric fresh exchange right at the reference time
            long t1 = e.RefLocalNs - 500_000;
            long trueOffset = (long)(Offset0Ns + 150e-6 * e.RefLocalNs);
            var s = new ClockSample(t1, t1 + 500_000 + trueOffset, t1 + 500_000 + trueOffset, t1 + 1_000_000);
            Assert.InRange(est.PredictionErrorNs(s), -500_000, 500_000);
        }

        [Theory]
        [InlineData(1L << 52)]
        [InlineData(-(1L << 52))]
        public void StartupResidualIsIndependentOfMachineUptime(long offset)
        {
            var est = new ClockEstimator();
            est.Add(new ClockSample(0, offset + 1_000_000, offset + 1_000_000, 4_000_000));
            est.Add(new ClockSample(100_000_000, offset + 103_000_000, offset + 103_000_000, 104_000_000));
            Assert.Equal(2, est.Current.Points);
            Assert.Equal((double)offset, est.Current.OffsetNs);
            Assert.Equal(1_000_000, est.Current.ResidualRmsNs, 3);
        }

        [Theory]
        [InlineData(1000, 15_000_000_000L)]
        [InlineData(-1000, 15_000_000_000L)]
        [InlineData(1000, 105_000_000_000L)]
        [InlineData(-1000, 105_000_000_000L)]
        public void ConversionsStayInverseAcrossTheEstimationWindow(int skew, long local)
        {
            var estimate = new ClockEstimate { Valid = true, OffsetNs = 5e9, SkewPpm = skew, RefLocalNs = 60_000_000_000 };
            Assert.InRange(estimate.ToLocal(estimate.ToRemote(local)) - local, -1, 1);
        }

        [Fact]
        public void AReversedServerIntervalIsNotANetworkDelay()
        {
            var est = new ClockEstimator();
            est.Add(new ClockSample(50, 1050, 1040, 60));
            Assert.False(est.Current.Valid);
            Assert.Equal(0, est.WindowCount);
        }

        [Fact]
        public void ConversionsAreInverse()
        {
            var e = new ClockEstimate { Valid = true, OffsetNs = 5e9, SkewPpm = 100, RefLocalNs = 1_000_000_000_000 };
            long local = 1_000_123_456_789;
            Assert.InRange(e.ToLocal(e.ToRemote(local)) - local, -2, 2);
        }
    }
}
