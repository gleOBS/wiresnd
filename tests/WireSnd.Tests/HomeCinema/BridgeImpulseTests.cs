using System;
using System.Diagnostics;
using System.Linq;
using WireSnd.Core.Clock;
using WireSnd.Core.HomeCinema;
using Xunit;
using Xunit.Abstractions;

namespace WireSnd.Tests.HomeCinema
{
    // Simulated frame times, never wall time, determine the reported signal delays.
    public class BridgeImpulseTests
    {
        const int Fs = 48000, Pulses = 21;
        const double MasterMs = 10, SecondaryMs = 45;
        readonly ITestOutputHelper log;

        public BridgeImpulseTests(ITestOutputHelper log) { this.log = log; }

        sealed class Clock : IMonotonicClock
        {
            public long NowNs { get; set; }
        }

        static HomeCinemaProfile Profile(bool pair)
        {
            var p = new HomeCinemaProfile { Bass = null };
            p.Sound.Upmix.Mode = UpmixMode.Direct;
            p.Routing.AddNode("FL", NodeKind.Input);
            void Add(string key, double delay)
            {
                var d = new OutputDevice { Key = key, Channels = 1, LatencyMs = delay };
                p.Hardware.Devices.Add(d);
                p.Routing.AddNode(d.OutputId(0), NodeKind.Output);
                p.Routing.Send("FL", d.OutputId(0));
            }
            Add("master", MasterMs);
            if (pair) Add("secondary", SecondaryMs);
            return p;
        }

        // Callbacks jitter around a fixed stream timeline, without changing the crystal's rate.
        // The sine step keeps consecutive events ordered even for the shortest period.
        sealed class Schedule(int block, double rate, double phaseMs, int jitterMs, double seed)
        {
            public int Frame { get; private set; }
            public long DueNs => (long)Math.Round(1e9 * Frame / rate + 1e6 *
                (phaseMs + jitterMs * Math.Sin(seed + 0.51 * (Frame / block))));
            public void Advance() => Frame += block;
        }

        // One early impulse at 20 ms, then 20 at intervals of 200 ms from second one.
        static int InputFrame(int i, int rate) => i == 0 ? rate / 50 : rate + (i - 1) * (rate / 5);

        sealed class Trace
        {
            public double[] First { get; } = new double[Pulses];
            public double[] Peak { get; } = new double[Pulses];
            public float[] Level { get; } = new float[Pulses];

            public void Analyze(float[] signal, double rate, double offsetMs, double[] sent)
            {
                Assert.True(Hc.AllFinite(signal));
                for (int i = 0; i < Pulses; i++)
                {
                    double start = sent[i] - offsetMs;
                    int lo = Math.Max(0, (int)(start * rate / 1000));
                    int hi = (int)((start + 175) * rate / 1000);
                    for (int k = lo; k < hi; k++)
                    {
                        float a = Math.Abs(signal[k]);
                        if (a < 0.001f || a <= Level[i]) continue;
                        double ms = k * 1000.0 / rate - start;
                        if (Level[i] == 0) First[i] = ms;
                        Peak[i] = ms;
                        Level[i] = a;
                    }
                    Assert.InRange(Level[i], 0.02f, 0.55f);
                }
            }

            public void Report(ITestOutputHelper output, string name)
            {
                var first = First.Skip(1).Order().ToArray();
                var peak = Peak.Skip(1).Order().ToArray();
                output.WriteLine(FormattableString.Invariant(
                    $"{name} cold first/peak {First[0]:F3}/{Peak[0]:F3} ms, warm first median/p95 {(first[9] + first[10]) / 2:F3}/{first[18]:F3} ms, peak median/p95 {(peak[9] + peak[10]) / 2:F3}/{peak[18]:F3} ms, min level {Level.Min():F4}"));
            }
        }

        [Theory]
        // Capture rate, master and capture block, secondary rate (0 = absent), secondary block, drift, jitter, phase.
        [InlineData(48000, 480, 0, 0, 0, 0, 0)]
        [InlineData(48000, 480, 48000, 480, 0, 0, 0)]
        [InlineData(48000, 480, 48000, 480, 200, 2, 0)]
        [InlineData(48000, 480, 48000, 480, -300, 2, 1)]
        [InlineData(44100, 240, 96000, 480, 200, 1, 1)]
        [InlineData(96000, 128, 44100, 240, -300, 2, 2)]
        [InlineData(44100, 480, 44100, 480, 200, 2, 1)]
        public void CompareBridgeTargets(int inputRate, int block, int outputRate, int secondaryBlock,
            int ppm, int jitterMs, int phaseMs)
        {
            var baseline = Measure(30);
            var trial = Measure(25);
            double gain = baseline.Peak[1] - trial.Peak[1];
            if (ppm == 0) Assert.Equal(outputRate == 0 ? 5.0 : 10.0, gain, 4);

            Trace Measure(int targetMs)
            {
                bool pair = outputRate > 0;
                int target = targetMs * 48;
                var clock = new Clock();
                var input = new DeviceClockBridge(2, Fs, target, clock: clock);
                var secondary = pair ? new DeviceClockBridge(1, Fs, target, clock: clock) : null;
                var engine = new HomeCinemaEngine(Profile(pair), Fs, ChannelLayout.Stereo, block, targetMs);
                Assert.Equal(pair ? SecondaryMs + targetMs - MasterMs : 0, engine.AlignmentDelayMs(0));
                if (pair) Assert.Equal(0, engine.AlignmentDelaySamples(1));

                double captureHz = inputRate * (1 + ppm * 1e-6), deviceHz = outputRate * (1 - ppm * 1e-6);
                var capture = new Schedule(block, captureHz, jitterMs, jitterMs, 0);
                var master = new Schedule(block, Fs, 0, jitterMs, 1);
                var other = pair ? new Schedule(secondaryBlock, deviceHz, phaseMs, jitterMs, 3) : null;
                capture.Advance(); // the first packet is delivered once a block has been collected
                var incoming = inputRate == Fs ? null : new RateConverter(2, inputRate, Fs, 1024);
                var outgoing = !pair || outputRate == Fs ? null : new RateConverter(1, Fs, outputRate, 1024);
                Action<float[], int> pull = pair ? secondary.Read : null;
                var source = new float[2 * block];
                var converted = new float[2 * 1024];
                var src = new float[2 * block];
                var dev = pair ? new[] { new float[block], new float[block] } : new[] { new float[block] };
                var tmp = new float[secondaryBlock];
                var mainSignal = new float[6 * Fs];
                var otherSignal = new float[6 * outputRate];
                var sent = new double[Pulses];
                int pulse = 0;
                long ticks = 0, calls = 0, bestBytes = long.MaxValue;
                for (int second = 1; second <= 5; second++)
                {
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    while (true)
                    {
                        long now = Math.Min(capture.DueNs, Math.Min(master.DueNs, other?.DueNs ?? long.MaxValue));
                        if (now >= second * 1000000000L) break;
                        clock.NowNs = now;
                        if (now == capture.DueNs)
                        {
                            Array.Clear(source);
                            if (pulse < Pulses && InputFrame(pulse, inputRate) < capture.Frame)
                            {
                                int k = InputFrame(pulse, inputRate);
                                source[2 * (k - capture.Frame + block)] = 0.5f;
                                sent[pulse++] = k * 1000.0 / captureHz;
                            }
                            long start = Stopwatch.GetTimestamp();
                            if (incoming == null) input.Write(source, block);
                            else
                            {
                                incoming.Write(source, block);
                                input.Write(converted, incoming.Read(converted, 1024));
                            }
                            ticks += Stopwatch.GetTimestamp() - start;
                            capture.Advance();
                        }
                        else if (now == master.DueNs)
                        {
                            long start = Stopwatch.GetTimestamp();
                            input.Read(src, block);
                            engine.Process(src, block, dev);
                            if (pair) secondary.Write(dev[1], block);
                            ticks += Stopwatch.GetTimestamp() - start;
                            Array.Copy(dev[0], 0, mainSignal, master.Frame, block);
                            master.Advance();
                        }
                        else
                        {
                            long start = Stopwatch.GetTimestamp();
                            if (outgoing == null) pull(tmp, secondaryBlock);
                            else outgoing.Pull(tmp, secondaryBlock, pull);
                            ticks += Stopwatch.GetTimestamp() - start;
                            Array.Copy(tmp, 0, otherSignal, other.Frame, secondaryBlock);
                            other.Advance();
                        }
                        calls++;
                    }
                    // As in Hc.AllocatedBytes, allow one-off tiered JIT promotion outside the best warm window.
                    if (second > 1) bestBytes = Math.Min(bestBytes, GC.GetAllocatedBytesForCurrentThread() - before);
                }

                log.WriteLine(FormattableString.Invariant(
                    $"Target {targetMs} ms, capture/master/secondary {inputRate}/{Fs}/{outputRate} Hz, blocks {block}/{secondaryBlock}, capture {ppm} ppm, secondary {-ppm} ppm, jitter +/-{jitterMs} ms, phase {phaseMs} ms"));
                var a = new Trace();
                a.Analyze(mainSignal, Fs, MasterMs, sent);
                if (ppm == 0)
                {
                    double expected = block * 1000.0 / Fs + targetMs + (pair ? SecondaryMs + targetMs : MasterMs);
                    Assert.All(a.Peak, ms => Assert.Equal(expected, ms, 4));
                    // At cold start the gain ramp has processed the peak frame itself.
                    double elapsed = sent[0] + expected - MasterMs + 1000.0 / Fs;
                    double cold = 0.5 * (1 - Math.Exp(-elapsed / HomeCinemaEngine.FadeTimeMs));
                    Assert.Equal(cold, a.Level[0], 5);
                    Assert.All(a.Level.Skip(1), level => Assert.Equal(0.5f, level, 4));
                }
                a.Report(log, "Master");
                double skew = 0;
                if (pair)
                {
                    var b = new Trace();
                    b.Analyze(otherSignal, deviceHz, SecondaryMs + phaseMs, sent);
                    b.Report(log, "Secondary");
                    skew = a.Peak.Zip(b.Peak, (x, y) => Math.Abs(x - y)).Max();
                }
                long under = input.Underruns + (secondary?.Underruns ?? 0);
                long over = input.Overruns + (secondary?.Overruns ?? 0);
                log.WriteLine(FormattableString.Invariant(
                    $"Target {targetMs} ms, max skew {skew:F3} ms, under/over {under}/{over}, best warm second {bestBytes} B, processing {ticks * 1e6 / Stopwatch.Frequency / calls:F2} us/callback"));
                Assert.Equal(Pulses, pulse);
                Assert.Equal(0, under);
                Assert.Equal(0, over);
                Assert.Equal(0, bestBytes);
                Assert.InRange(skew, 0, ppm == 0 ? 0.05 : 6);
                return a;
            }
        }

        [Theory]
        [InlineData(30, 0)]
        [InlineData(25, 1)]
        public void InterruptedWriterShowsHeadroomForVariableReads(int targetMs, int expectedUnderruns)
        {
            var clock = new Clock();
            var bridge = new DeviceClockBridge(2, Fs, targetMs * 48, clock: clock);
            var source = new float[960];
            var result = new float[960];
            Array.Fill(source, 0.25f);
            for (int i = 0; i < 20; i++)
            {
                bridge.Write(source, 480);
                bridge.Read(result, 480);
                clock.NowNs += 10000000;
            }
            Assert.Equal(0, bridge.Underruns);
            // No more writes. Read 27.5 ms from the available reserve in three callbacks.
            bridge.Read(result, 480);
            clock.NowNs += 10000000;
            bridge.Read(result, 480);
            clock.NowNs += 10000000;
            bridge.Read(result, 360);
            Assert.Equal(expectedUnderruns, bridge.Underruns);
            Assert.Equal(expectedUnderruns == 0 ? 0.25f : 0f, result[719], 4);
        }

        [Theory]
        [InlineData(2, 0)]
        [InlineData(2, 128)]
        [InlineData(8, 127)]
        [InlineData(8, 965)]
        public void OversizedWriteRetainsInterleavedOrderAcrossWrap(int channels, int offset)
        {
            const int target = 960, capacity = 2048;
            var bridge = new DeviceClockBridge(channels, Fs, target, capacity, new Clock());
            int frames = capacity + offset;
            var source = new float[frames * channels];
            for (int i = 0; i < source.Length; i++) source[i] = i / 32768f;
            bridge.Write(source, frames);
            var result = new float[480 * channels];
            bridge.Read(result, 480);
            for (int i = 0; i < result.Length; i++)
                Assert.Equal(source[(frames - target) * channels + i], result[i], 6);
            Assert.Equal(0, bridge.Underruns);
            Assert.Equal(1, bridge.Overruns);
        }

        [Theory]
        [InlineData(2, 128)]
        [InlineData(2, 480)]
        [InlineData(8, 480)]
        public void MeasureWriterCostAcrossWraps(int channels, int frames)
        {
            var bridge = new DeviceClockBridge(channels, Fs, 1440, clock: new Clock());
            var source = new float[channels * frames];
            for (int i = 0; i < 2000; i++) bridge.Write(source, frames);
            // Writer only. Force wraps, exclude scheduling and resampling, never gate on CPU speed.
            const int batch = 5000;
            var samples = new double[7];
            for (int n = 0; n < samples.Length; n++)
            {
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < batch; i++) bridge.Write(source, frames);
                samples[n] = (Stopwatch.GetTimestamp() - start) * 1e6 / Stopwatch.Frequency / batch;
            }
            // Keep the entire 35,000-write window, but isolate it from timing and one-off
            // tiered compilation as in the engine and converter allocation tests.
            long allocated = Hc.AllocatedBytes(() =>
            {
                for (int i = 0; i < samples.Length * batch; i++) bridge.Write(source, frames);
            });
            Array.Sort(samples);
            log.WriteLine(FormattableString.Invariant($"Writer {channels}x{frames} median {samples[3]:F3} us, {allocated} B"));
            Assert.Equal(0, allocated);
            Assert.True(bridge.Overruns > 0);
        }

        [Theory]
        [InlineData(30)]
        [InlineData(25)]
        public void CalibrationRemovesOnlyTheSecondaryBridge(int targetMs)
        {
            const int block = 240;
            var clock = new Clock();
            var bridge = new DeviceClockBridge(1, Fs, targetMs * 48, clock: clock);
            var hw = Profile(true).Hardware;
            var cal = new LatencyCalibration(hw, Fs, targetMs, sweepSeconds: 0.1, spacingSeconds: 0.35, leadSeconds: 0.1);
            var dev = new[] { new float[block], new float[block] };
            var rendered = new float[block];
            var mic = new float[cal.TotalFrames + Fs];
            // Calibration overrides the engine. Only the secondary sweep crosses a bridge.
            for (int pos = 0; pos < cal.TotalFrames + Fs / 5; pos += block)
            {
                cal.Fill(dev, block);
                bridge.Write(dev[1], block);
                bridge.Read(rendered, block);
                for (int i = 0; i < block; i++)
                {
                    mic[pos + i + (int)MasterMs * 48] += dev[0][i];
                    mic[pos + i + (int)SecondaryMs * 48] += rendered[i];
                }
                clock.NowNs += 5000000;
            }
            cal.Record(mic, mic.Length, 1);
            var results = cal.Analyze();
            Assert.True(cal.Apply(hw, results));
            Assert.Equal(0, hw.Devices[0].LatencyMs);
            Assert.Equal(SecondaryMs - MasterMs, hw.Devices[1].LatencyMs, 1);
            Assert.Equal(0, bridge.Underruns);
            Assert.Equal(0, bridge.Overruns);
        }

        [Theory]
        [InlineData(30)]
        [InlineData(25)]
        public void PauseAndOverflowRecoverWithoutReplayingDiscardedFrames(int targetMs)
        {
            const int block = 240;
            int target = targetMs * 48;
            var clock = new Clock();
            var bridge = new DeviceClockBridge(1, Fs, target, clock: clock);
            var source = new float[block];
            var result = new float[block];
            void Tick(bool write)
            {
                if (write) bridge.Write(source, block);
                bridge.Read(result, block);
                clock.NowNs += 5000000;
            }

            Array.Fill(source, -0.25f);
            for (int i = 0; i < 12; i++) Tick(true);
            Assert.Equal(-0.25f, result[120], 4);
            for (int i = 0; i < 12; i++) Tick(false);
            Assert.True(bridge.Underruns > 0);
            Assert.Equal(0f, Hc.Peak(result));
            Array.Fill(source, 0.25f);
            for (int i = 0; i < 12; i++) Tick(true);
            Assert.All(result, x => Assert.Equal(0.25f, x, 4));
            Assert.Equal(0, bridge.Overruns);

            var burst = new float[bridge.CapacityFrames + block];
            Array.Fill(burst, -0.5f);
            Array.Fill(burst, 0.125f, burst.Length - target, target);
            bridge.Write(burst, burst.Length);
            Tick(false);
            Assert.True(bridge.Overruns > 0);
            Assert.All(result.Skip(24), x => Assert.Equal(0.125f, x, 4));
        }
    }
}
