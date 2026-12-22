using System;
using System.Diagnostics;
using System.Net;
using System.Threading;
using WireSnd.Core.Audio;
using WireSnd.Core.Clock;
using WireSnd.Core.Net;
using WireSnd.Core.Protocol;
using WireSnd.Core.Session;
using Xunit;

namespace WireSnd.Tests
{
    /// <summary>The real UDP path on localhost: source node → sockets → sink node.</summary>
    [Collection("network")]   // not in parallel with the other network tests: these are sensitive to timing
    public class SourceSinkTests
    {
        const int Block = 480;

        sealed class FakeCapture : IAudioCapture
        {
            public string DeviceId => "fake";
            public event CaptureCallback Data;
            public event Action<Exception> Failed { add { } remove { } }
            public void Start() { }
            public void Push(float[] s, int frames, long hostNs) => Data?.Invoke(s, frames, hostNs, CaptureFlags.None);
            public void Idle(long throughNs) => Data?.Invoke(null, 0, throughNs, CaptureFlags.Idle);
            public bool FailOnClose;
            public void Dispose() { if (FailOnClose) throw new InvalidOperationException("capture failed to close"); }
        }

        sealed class BrokenOutput : IAudioOutput
        {
            public string DeviceId => "fake";
            public event Action<Exception> Failed { add { } remove { } }
            public void Start(IRenderSource source) { }
            public void Dispose() => throw new InvalidOperationException("output failed to close");
        }

        static NetConfig FreePorts()
        {
            int b = TestPorts.Base3();
            return new NetConfig { MediaPort = b, ClockPort = b + 1, DiscoveryPort = b + 2 };
        }

        static bool WaitFor(Func<bool> cond, int ms)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { if (cond()) return true; Thread.Sleep(10); }
            return cond();
        }

        /// <summary>Pushes 10 ms blocks in real time, each delivered after its own time like a real device.</summary>
        static void Play(FakeCapture cap, long t0, int blocks, Func<long, int, float> signal, bool stall = false)
        {
            var clock = StopwatchClock.Instance;
            var block = new float[Block * 2];
            cap.Idle(t0);
            for (int k = 0; k < blocks; k++)
            {
                long host = t0 + k * 10_000_000L;
                if (stall && k == 80) Thread.Sleep(90);
                while (clock.NowNs < host + 10_000_000L) Thread.Sleep(1);
                for (int i = 0; i < Block; i++)
                {
                    long n = (long)k * Block + i;
                    block[2 * i] = signal(n, 0);
                    block[2 * i + 1] = signal(n, 1);
                }
                cap.Push(block, Block, host);
                // Like WASAPI, report drained time only after delivering queued audio.
                // A late test thread must not let the silence filler overwrite that audio.
                cap.Idle(host + 10_000_000L);
            }
        }

        static float Sine(long n, int ch) => (float)(0.5 * Math.Sin(2 * Math.PI * (ch == 0 ? 440 : 660) * n / 48000.0));

        /// <summary>Null test: PCM must come out bit-exact, at the sample the schedule says.</summary>
        [Fact]
        public void PcmArrivesBitExactAndOnSchedule()
        {
            var net = FreePorts();
            var cap = new FakeCapture();
            using (var src = new SourceNode(cap, new SourceOptions { Name = "test", Codec = StreamCodec.Pcm }, net))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                src.Start();
                sink.Start();
                Assert.True(WaitFor(() => src.SinkCount == 1, 3000), "sink did not subscribe");
                Assert.True(WaitFor(() => sink.Clock.Valid, 3000), "clock did not sync");

                long t0 = StopwatchClock.Instance.NowNs;
                Play(cap, t0, 50, AudioPathTests.Ramp);
                Assert.True(WaitFor(() => sink.Buffer.LatestFrame > 0, 2000), "no packets arrived");
                Thread.Sleep(200);

                // where did the first pushed sample land on the source's scale? find it by content
                var probe = new float[2];
                long firstIndex = -1;
                for (long idx = 0; idx < 48000 && firstIndex < 0; idx++)
                {
                    sink.Buffer.CopyOut(idx, probe, 0, 1);
                    if (probe[0] == AudioPathTests.Ramp(0, 0) && probe[1] == AudioPathTests.Ramp(0, 1)) firstIndex = idx;
                }
                Assert.True(firstIndex >= 0, "signal not found in the sink buffer");

                // bit-exact over 400 ms
                var got = new float[19200 * 2];
                int missing = sink.Buffer.CopyOut(firstIndex, got, 0, 19200);
                Assert.Equal(0, missing);
                for (int i = 0; i < 19200; i++)
                {
                    Assert.Equal(AudioPathTests.Ramp(i, 0), got[2 * i]);
                    Assert.Equal(AudioPathTests.Ramp(i, 1), got[2 * i + 1]);
                }

                // the schedule: the first sample must be played at t0 + D (within a couple of samples)
                sink.Playout.DelayMs = 1000;   // keeps the render time in the future, inside the buffer
                var out48 = new float[480 * 2];
                sink.Playout.Render(out48, 480, t0 + 1_000_000_000L);
                int offset = int.MinValue;
                for (int j = 0; j <= 10 && offset == int.MinValue; j++)
                    if (out48[2 * j] == AudioPathTests.Ramp(0, 0)) offset = j;      // output started early by j samples
                for (int j = 1; j <= 10 && offset == int.MinValue; j++)
                    if (out48[0] == AudioPathTests.Ramp(j, 0)) offset = -j;         // output started late by j samples
                Assert.True(offset != int.MinValue, "first sample not within ±10 samples of its scheduled time");
                Assert.InRange(offset, -5, 5);
            }
        }

        [Fact]
        public void OpusStreamSurvivesBurstLossThroughRedAndNack() => CheckOpusRecovery(false);

        [Fact]
        public void QueuedOpusCaptureSurvivesAStallDuringBurstLoss() => CheckOpusRecovery(true);

        static void CheckOpusRecovery(bool stall)
        {
            var net = FreePorts();
            var cap = new FakeCapture();
            using (var src = new SourceNode(cap, new SourceOptions { Name = "test" }, net))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                // every 25th primary packet starts a burst: 1, 2 or 5 packets long; retransmissions get through
                long dropped = 0;
                sink.TestDrop = h =>
                {
                    if (h.Type == PacketType.Rtx || h.Seq < 20) return false;
                    uint phase = h.Seq % 25;
                    uint burst = (h.Seq / 25) % 3 == 0 ? 1u : (h.Seq / 25) % 3 == 1 ? 2u : 5u;
                    if (phase >= burst) return false;
                    dropped++;
                    return true;
                };
                src.Start();
                sink.Start();
                Assert.True(WaitFor(() => src.SinkCount == 1, 3000), "sink did not subscribe");
                Assert.True(WaitFor(() => sink.Clock.Valid, 3000), "clock did not sync");

                Play(cap, StopwatchClock.Instance.NowNs, 200, Sine, stall);
                // The device keeps reporting an empty queue during the silent tail.
                for (int i = 0; i < 30; i++)
                {
                    Thread.Sleep(10);
                    cap.Idle(StopwatchClock.Instance.NowNs);
                }

                long first = sink.Buffer.FirstFrame, latest = sink.Buffer.LatestFrame;
                Assert.True(latest - first > 150, $"only {latest - first} frames arrived");
                Assert.True(dropped > 10, "the loss pattern did not trigger");
                for (long f = first; f <= latest - 10; f++)
                    Assert.True(sink.Buffer.Has(f), $"frame {f} was not recovered");
                Assert.True(sink.RedRecovered > 0, "RED did not repair anything");
                Assert.True(sink.RtxRecovered > 0, "NACK did not repair anything");
                Assert.True(sink.LossPermille > 0);

                // the decoded stream is the sine that went in: same level, no dropouts
                var pcm = new float[Block * 2];
                var rms = new double[latest - 10 - first];
                for (int k = 0; k < rms.Length; k++)
                {
                    Assert.Equal(0, sink.Buffer.CopyOut((first + k) * Block, pcm, 0, Block));
                    double e = 0;
                    for (int i = 0; i < Block; i++) e += pcm[2 * i] * pcm[2 * i];
                    rms[k] = Math.Sqrt(e / Block);
                }
                Assert.Equal(0, sink.Buffer.ConcealedFrames);
                int from = Array.FindIndex(rms, v => v > 0.05), to = Array.FindLastIndex(rms, v => v > 0.05);
                Assert.True(from >= 0 && to - from >= 190, $"the signal covers frames {from}..{to}");
                for (int k = from + 3; k <= to - 2; k++)   // the edges hold partly silent frames and the codec's onset
                    Assert.InRange(rms[k], 0.30, 0.40);     // 0.5 / √2 = 0.354
            }
        }

        [Fact]
        public void SinksFollowTheDelayOfTheSource()
        {
            var net = FreePorts();
            using (var src = new SourceNode(new FakeCapture(), new SourceOptions { Name = "зал", DelayAuto = false, DelayMs = 140 }, net))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                src.Start();
                sink.Start();
                Assert.True(WaitFor(() => sink.SourceDelayMs == 140, 3000), "the sink did not learn the delay");
                Assert.Equal(140, sink.Playout.DelayMs);
                Assert.Equal("зал", sink.SourceName);
                Assert.False(sink.SourceDelayAuto);

                src.ManualDelayMs = 260;
                Assert.True(WaitFor(() => sink.Playout.DelayMs == 260, 3000), "the change did not reach the sink");
            }
        }

        [Fact]
        public void CalibrationMeasuresTheLinkAndTheSourceAdoptsTheResult()
        {
            var net = FreePorts();
            using (var src = new SourceNode(new FakeCapture(), new SourceOptions { Name = "test", DelayMs = 400 }, net))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                src.Start();
                sink.Start();
                Assert.True(WaitFor(() => sink.Clock.Valid, 3000), "clock did not sync");

                var report = sink.Calibrate(1500);
                Assert.True(report.Received > 100, $"received {report.Received}");
                Assert.InRange(report.RecommendedDelayMs, 60, 150);   // localhost: the floor plus scheduler noise
                Assert.Equal(report.RecommendedDelayMs, sink.CalibratedDelayMs);

                // auto mode: the source takes the largest value its sinks ask for
                Assert.True(WaitFor(() => src.DelayMs == report.RecommendedDelayMs, 3000), $"source stayed at {src.DelayMs}");
                Assert.True(WaitFor(() => sink.Playout.DelayMs == report.RecommendedDelayMs, 3000));
            }
        }

        [Fact]
        public void CaptureCloseFailureStillReleasesBothSourcePorts()
        {
            var net = FreePorts();
            var source = new SourceNode(new FakeCapture { FailOnClose = true }, "first", net);
            string error = null;
            source.Log += message => error = message;
            source.Dispose();
            source.Dispose();
            using (var replacement = new SourceNode(new FakeCapture(), "second", net))
                Assert.Contains("capture failed to close", error);
        }

        [Fact]
        public void OutputCloseFailureDoesNotInterruptSinkShutdown()
        {
            var sink = SinkNode.Network(new BrokenOutput(), IPAddress.Loopback, FreePorts());
            int errors = 0;
            sink.Log += message => { if (message.Contains("output failed to close")) errors++; };
            sink.Dispose();
            sink.Dispose();
            Assert.Equal(1, errors);
        }
    }
}
