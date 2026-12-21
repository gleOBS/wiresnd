using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using WireSnd.Core;
using WireSnd.Core.Clock;
using WireSnd.Core.Profiling;
using WireSnd.Core.Simulation;
using Xunit;

namespace WireSnd.Tests
{
    public class ProfilerTests
    {
        [Theory]
        [InlineData(0, 50, 1200)]
        [InlineData(4294968, 50, 1200)] // would wrap to 704 ms with a 32-bit multiplication
        [InlineData(3601, 50, 1200)]
        [InlineData(30, 0, 1200)]
        [InlineData(30, 1001, 1200)]
        [InlineData(30, 50, 63)]
        [InlineData(30, 50, 1473)]
        public void RejectInvalidProbeParametersBeforeConversion(int seconds, int rate, int size)
        {
            Assert.False(ProbeParams.TryFromSeconds(seconds, rate, size, out _));
        }

        [Fact]
        public void ProbeReceiverRejectsBadDurationBeforeAllocatingOrOpeningASocket()
        {
            Assert.True(ProbeParams.TryFromSeconds(3600, 1000, 1472, out var prm));
            Assert.Equal(3_600_000, prm.DurationMs);
            prm.DurationMs = -1000;
            Assert.Throws<ArgumentOutOfRangeException>(() => new ProbeReceiver(null, prm));
        }

        [Fact]
        public void ProbeReceiverRejectsMissingOrUnsupportedDestinationsBeforeStartingWorkers()
        {
            var prm = new ProbeParams();
            Assert.Throws<ArgumentNullException>(() => new ProbeReceiver(null, prm));
            Assert.Throws<ArgumentException>(() => new ProbeReceiver(new IPEndPoint(IPAddress.IPv6Loopback, 1), prm));
            Assert.Throws<ArgumentException>(() => new ProbeReceiver(new IPEndPoint(IPAddress.Loopback, 0), prm));
        }

        [Theory]
        [InlineData("client ")]
        [InlineData("client --duration 5")]
        [InlineData("server --kee test")]
        [InlineData("server -key test")]
        [InlineData("server --key first --KEY second")]
        [InlineData("server --key --unlimited")]
        [InlineData("server --key test extra")]
        [InlineData("selftest --duratio 5")]
        public void ProbeOptionsRejectAmbiguousArgumentsBeforeOpeningAnything(string line)
        {
            Assert.Null(WireSnd.Probe.ProbeOptions.Parse(line.Split(' ')));
        }

        [Fact]
        public void ProbeOptionsPreserveDeliberateOpenAndKeyedModes()
        {
            Assert.Empty(WireSnd.Probe.ProbeOptions.Parse(new[] { "server" }));
            var keyed = WireSnd.Probe.ProbeOptions.Parse(new[] { "server", "--unlimited", "--KEY", "test value" });
            Assert.Equal("test value", keyed["key"]);
            Assert.True(keyed.ContainsKey("unlimited"));
            var client = WireSnd.Probe.ProbeOptions.Parse(new[] { "client", "host", "--duration", "10", "--key", "test" });
            Assert.Equal("10", client["duration"]);
            Assert.Equal("test", client["key"]);
        }

        sealed class Truth
        {
            public ProbeRecording Rec;
            public bool[] Lost;
        }

        static Truth Simulate(LinkProfile link, int seed, int packets = 1500, int rate = 50, double clockSkewPpm = 0)
        {
            var sim = new LinkSimulator(link, seed);
            var lost = new bool[packets];
            var arrivals = new List<(uint seq, long src, long arr)>();
            long interval = 1_000_000_000L / rate;
            const long remoteStart = 7_000_000_000_000L, localOffset = -5_555_555_555_555L;

            for (int s = 0; s < packets; s++)
            {
                long src = remoteStart + s * interval;
                if (!sim.Transmit(src, out long arrRemote)) { lost[s] = true; continue; }
                long arrLocal = arrRemote + localOffset + (long)(clockSkewPpm * 1e-6 * (arrRemote - remoteStart));
                arrivals.Add(((uint)s, src, arrLocal));
            }
            // a FIFO link can deliver several packets at the same instant; they still arrive in seq order
            arrivals = arrivals.OrderBy(a => a.arr).ThenBy(a => a.seq).ToList();

            var rec = new ProbeRecording
            {
                Count = arrivals.Count, TotalSent = packets, Rate = rate, PacketSize = 1200,
                Seq = arrivals.Select(a => a.seq).ToArray(),
                SrcTimeNs = arrivals.Select(a => a.src).ToArray(),
                ArrivalNs = arrivals.Select(a => a.arr).ToArray(),
            };
            return new Truth { Rec = rec, Lost = lost };
        }

        [Fact]
        public void DiagnosticReportsKeepIndependentDefaults()
        {
            var first = new ProfileReport();
            var other = new ProfileReport();
            first.BurstHistogram[10] = 1;
            Assert.Equal(11, other.BurstHistogram.Length);
            Assert.Equal(0, other.BurstHistogram[10]);
            Assert.True(double.IsNaN(first.OneWayMs));
            Assert.True(double.IsNaN(first.PredictionP50Ms));
            Assert.True(double.IsNaN(first.PredictionP95Ms));
        }

        [Fact]
        public void LossAndBurstsMatchGroundTruth()
        {
            var t = Simulate(LinkProfile.Wr740nWds(), 11, packets: 15000);
            var r = NetworkAnalyzer.Analyze(t.Rec, null, null, default);

            var hist = new int[11];
            int run = 0, events = 0;
            foreach (bool l in t.Lost.Append(false))
            {
                if (l) { run++; continue; }
                if (run > 0) { hist[Math.Min(run, 10)]++; events++; run = 0; }
            }

            Assert.True(events > 5, "the profile should produce some losses");
            Assert.Equal(t.Lost.Count(l => !l), r.Received);
            Assert.Equal(events, r.LossEvents);
            Assert.Equal(hist, r.BurstHistogram);
            Assert.Equal(100.0 * t.Lost.Count(l => l) / t.Lost.Length, r.LossPct, 9);
        }

        [Fact]
        public void FifoLinkHasNoReordering()
        {
            var link = LinkProfile.Wr740nWds();
            link.Fifo = true;
            var r = NetworkAnalyzer.Analyze(Simulate(link, 3).Rec, null, null, default);
            Assert.Equal(0, r.Reordered);
        }

        [Fact]
        public void ReorderingAndDuplicatesAreCounted()
        {
            var rec = new ProbeRecording
            {
                Seq = new uint[] { 0, 2, 1, 3, 3, 6, 4, 5 },
                SrcTimeNs = new long[8], ArrivalNs = Enumerable.Range(0, 8).Select(i => (long)i * 20_000_000).ToArray(),
                Count = 8, TotalSent = 7, Rate = 50, PacketSize = 100,
            };
            var r = NetworkAnalyzer.Analyze(rec, null, null, default);
            Assert.Equal(1, r.Duplicates);
            Assert.Equal(3, r.Reordered);         // 1 after 2; 4 and 5 after 6
            Assert.Equal(2, r.MaxReorderDistance);
            Assert.Equal(0, r.LossPct);
        }

        [Fact]
        public void DelayVariationIgnoresClockOffsetAndSkew()
        {
            var r = NetworkAnalyzer.Analyze(Simulate(LinkProfile.Ideal(), 1, clockSkewPpm: 200).Rec, null, null, default);
            Assert.InRange(r.VarP999Ms, 0, 0.6);   // 2.5 s floor window × 200 ppm = 0.5 ms
        }

        [Fact]
        public void DelayVariationSeesWifiTail()
        {
            var r = NetworkAnalyzer.Analyze(Simulate(LinkProfile.Wr740nWds(), 2, packets: 15000).Rec, null, null, default);
            Assert.True(r.VarP999Ms > 20, $"P99.9 = {r.VarP999Ms}");   // spikes of 20–80 ms at 1 %
            Assert.True(r.VarP50Ms < 5, $"P50 = {r.VarP50Ms}");
        }

        [Fact]
        public void RttPercentilesComeFromClockLog()
        {
            var t = Simulate(LinkProfile.Lan(), 1, packets: 100);
            long a0 = t.Rec.ArrivalNs[0];
            var log = Enumerable.Range(1, 100)
                .Select(i => new ClockSample(a0 + i * 1_000_000L, 0, 0, a0 + i * 1_000_000L + i * 100_000L))
                .ToList();
            var r = NetworkAnalyzer.Analyze(t.Rec, log, null, default);
            Assert.Equal(100, r.RttSamples);
            Assert.Equal(5.05, r.RttP50Ms, 3);
        }

        [Theory]
        [InlineData(50, 10, 130)]
        [InlineData(49.1, 10, 130)]
        [InlineData(0, 0, 60)]
        [InlineData(5000, 100, 2000)]
        public void DelayFormula(double varP999, double rttP95, int expected)
        {
            Assert.Equal(expected, DelayPolicy.RecommendDelayMs(varP999, rttP95));
        }

        [Fact]
        public void DelayFormulaFallsBackToDefault()
        {
            Assert.Equal(DelayPolicy.DefaultDelayMs, DelayPolicy.RecommendDelayMs(double.NaN, 3));
        }

        [Fact]
        public void Percentiles()
        {
            var a = new double[] { 1, 2, 3, 4, 5 };
            Assert.Equal(3, Stats.Percentile(a, 0.5));
            Assert.Equal(1, Stats.Percentile(a, 0));
            Assert.Equal(5, Stats.Percentile(a, 1));
            Assert.Equal(4.5, Stats.Percentile(a, 0.875));
        }
    }
}
