using System;
using System.Collections.Generic;
using System.Linq;
using WireSnd.Core.Audio;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    public class CalibrationTests
    {
        /// <summary>Plays the calibration through simulated devices and a room: each device's first channel reaches the
        /// microphone after its delay (ms) with its gain; the microphone starts earlier than playback.</summary>
        static float[] Room(LatencyCalibration cal, HardwareProfile hw, ReadOnlySpan<double> delayMs, ReadOnlySpan<double> gain, int micLead, double noise)
        {
            var dev = hw.Devices.Select(d => new float[480 * d.Channels]).ToArray();
            var played = hw.Devices.Select(_ => new List<float>()).ToArray();
            var rnd = new Random(3);
            var leadNoise = new float[micLead];
            for (int i = 0; i < micLead; i++) leadNoise[i] = (float)((rnd.NextDouble() * 2 - 1) * noise);
            cal.Record(leadNoise, micLead, 1);   // the microphone was already running when playback began
            while (!cal.Done)
            {
                cal.Fill(dev, 480);
                for (int d = 0; d < dev.Length; d++)
                    for (int i = 0; i < 480; i++) played[d].Add(dev[d][i * hw.Devices[d].Channels]);
            }
            int len = micLead + played[0].Count + 48000;
            var mic = new float[len];
            Array.Copy(leadNoise, mic, micLead);
            for (int i = micLead; i < len; i++) mic[i] = (float)((rnd.NextDouble() * 2 - 1) * noise);
            for (int d = 0; d < dev.Length; d++)
            {
                int off = micLead + (int)Math.Round(delayMs[d] * 48);
                for (int i = 0; i < played[d].Count && off + i < len; i++) mic[off + i] += (float)(gain[d] * played[d][i]);
            }
            cal.Record(mic.Skip(micLead).ToArray(), len - micLead, 1);
            return mic;
        }

        [Fact]
        public void FindsTheTvDelayRelativeToTheRealtekWithoutTheBridge()
        {
            var hw = DefaultProfiles.OwnerSetup().Hardware;
            var cal = new LatencyCalibration(hw, 48000, bridgeMs: 30);
            // Realtek: 12 ms output + 3 ms air; TV: 30 ms bridge + 47 ms processing + 3 ms air
            var mic = Room(cal, hw, [15.0, 80.0], [0.8, 0.3], 7000, 0.01);
            var r = cal.Analyze();
            Assert.All(r, x => Assert.True(x.Heard, "confidence " + x.Confidence));
            Assert.Equal(0, r[0].LatencyMs, 1);
            Assert.Equal(35, r[1].LatencyMs, 1);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void LostSilenceBetweenIntactSweepsCannotChangeSavedDelays(bool gap)
        {
            var hw = DefaultProfiles.OwnerSetup().Hardware;
            var source = new LatencyCalibration(hw, 48000, 30);
            var mic = Room(source, hw, [15.0, 80.0], [0.8, 0.3], 0, 0);
            var cal = new LatencyCalibration(hw, 48000, 30);
            const int split = 60000; // between the two sweeps
            int resume = split + (gap ? 480 : 0);
            cal.Record(mic, split, 1, CaptureFlags.Discontinuity); // normal on the first buffer
            cal.Record(mic[resume..], mic.Length - resume, 1, gap ? CaptureFlags.Discontinuity : CaptureFlags.None);
            var results = cal.Analyze();
            Assert.All(results, r => Assert.True(r.Heard));
            Assert.Equal(gap ? 25 : 35, results[1].LatencyMs, 1);
            hw.Devices[0].LatencyMs = 7;
            hw.Devices[1].LatencyMs = 43;
            Assert.Equal(!gap, cal.Apply(hw, results));
            Assert.Equal(gap ? 7 : 0, hw.Devices[0].LatencyMs);
            Assert.Equal(gap ? 43 : 35, hw.Devices[1].LatencyMs);
        }

        [Fact]
        public void ADeviceThatIsNotHeardIsReportedAndTheOthersStillMeasure()
        {
            var hw = DefaultProfiles.OwnerSetup().Hardware;
            var cal = new LatencyCalibration(hw, 48000, bridgeMs: 30);
            var mic = Room(cal, hw, [40.0, 80.0], [0.0, 0.5], 100, 0.01);
            var r = cal.Analyze();
            Assert.False(r[0].Heard);
            Assert.True(r[1].Heard);
            Assert.Equal(0, r[1].LatencyMs, 1);
        }

        /// <summary>Per-channel measurement of one four-channel card: every channel arrives directly at 5 ms with
        /// <paramref name="direct"/>, and again from a wall after its own extra delay with <paramref name="reflected"/>.</summary>
        static (LatencyCalibration Cal, HardwareProfile Hw) QuadRoom(double[] directMs, double[] wallMs, double direct, double reflected, double noise,
            int rounds = 1, Action<float[], LatencyCalibration> spoil = null)
        {
            var hw = DefaultProfiles.OwnerSetup().Hardware;
            hw.Devices.RemoveAt(1);
            var cal = new LatencyCalibration(hw, 48000, bridgeMs: 0, levelDbfs: -24, perChannel: true, rounds: rounds);
            var data = new float[cal.TotalFrames * 4];
            cal.Fill([data], cal.TotalFrames);
            var rnd = new Random(5);
            var mic = new float[cal.TotalFrames + 9600];
            for (int i = 0; i < mic.Length; i++) mic[i] = (float)((rnd.NextDouble() * 2 - 1) * noise);
            for (int c = 0; c < 4; c++)
            {
                int first = (int)Math.Round(directMs[c] * 48), wall = first + (int)Math.Round(wallMs[c] * 48);
                for (int i = 0; i < cal.TotalFrames; i++)
                {
                    float x = data[4 * i + c];
                    if (i + first < mic.Length) mic[i + first] += (float)(direct * x);
                    if (i + wall < mic.Length) mic[i + wall] += (float)(reflected * x);
                }
            }
            spoil?.Invoke(mic, cal);
            cal.Record(mic, mic.Length, 1);
            return (cal, hw);
        }

        /// <summary>Found on the owner's PC 2026-12-22: two runs gave 9.8 ms for FR, then 21.2 ms for RL and 9.6 ms for RR,
        /// because the loudest arrival was taken and a reflection can be louder than the direct sound.</summary>
        [Theory]
        [InlineData(0.4, 0.7, 0.0005)]
        [InlineData(0.4, 0.7, 0.003)]
        [InlineData(0.4, -0.7, 0.0005)]   // a reflection may also come back inverted
        [InlineData(0.7, 0.4, 0.0005)]
        public void ALouderReflectionDoesNotReplaceTheDirectSound(double direct, double reflected, double noise)
        {
            var (cal, hw) = QuadRoom([5, 5, 6.6, 6.6], [3.1, 9.8, 21.2, 9.6], direct, reflected, noise);
            var r = cal.Analyze();
            Assert.All(r, x => Assert.True(x.Heard, "confidence " + x.Confidence));
            double[] expected = [0, 0, 1.6, 1.6];
            for (int c = 0; c < 4; c++) Assert.InRange(r[c].LatencyMs, expected[c] - 0.2, expected[c] + 0.2);
            Assert.True(cal.Apply(hw, r));
        }

        [Fact]
        public void NoiseBeforeACleanSweepIsNotTakenForAnEarlierArrival()
        {
            foreach (double noise in new[] { 0.0, 0.003, 0.01, 0.02 })
            {
                var (cal, _) = QuadRoom([5, 8, 11, 5], [0, 0, 0, 0], 0.5, 0, noise);
                var r = cal.Analyze();
                double[] expected = [0, 3, 6, 0];
                for (int c = 0; c < 4; c++)
                    Assert.True(r[c].Heard && Math.Abs(r[c].LatencyMs - expected[c]) <= 0.2, "noise " + noise + ", channel " + c + ": " + r[c].LatencyMs);
            }
        }

        /// <summary>Silences sweep <paramref name="n"/> and puts a copy of it at another time.</summary>
        static void Move(float[] mic, LatencyCalibration cal, int n, double ms)
        {
            int start = cal.ScheduledFrame(n), length = 48000;
            var part = mic.AsSpan(start, length).ToArray();
            Array.Clear(mic, start, length);
            int to = start + (int)(ms * 48);
            for (int i = 0; i < length && to + i < mic.Length; i++) mic[to + i] += part[i];
        }

        [Fact]
        public void OneSpoiledRoundDoesNotChangeTheResult()
        {
            var (cal, hw) = QuadRoom([5, 5, 6.6, 6.6], [0, 0, 0, 0], 0.5, 0, 0.0005, 3, (mic, c) =>
            {
                Move(mic, c, 2, 9);                                           // round 1, RL heard late
                Array.Clear(mic, c.ScheduledFrame(4 + 1), 48000);             // round 2, FR not heard
            });
            var r = cal.Analyze();
            Assert.Equal(4, r.Count);
            Assert.All(r, x => Assert.True(x.Heard && x.Steady));
            double[] expected = [0, 0, 1.6, 1.6];
            for (int c = 0; c < 4; c++) Assert.InRange(r[c].LatencyMs, expected[c] - 0.2, expected[c] + 0.2);
            Assert.True(cal.Apply(hw, r));
        }

        [Theory]
        [InlineData(8 + 2, 9)]
        [InlineData(2, -4)]
        public void AnyOneRoundMayBeWrongEitherWay(int sweep, double ms)
        {
            var (cal, _) = QuadRoom([5, 5, 6.6, 6.6], [0, 0, 0, 0], 0.5, 0, 0.0005, 3, (mic, c) => Move(mic, c, sweep, ms));
            var r = cal.Analyze();
            double[] expected = [0, 0, 1.6, 1.6];
            for (int c = 0; c < 4; c++) Assert.InRange(r[c].LatencyMs, expected[c] - 0.2, expected[c] + 0.2);
            Assert.All(r, x => Assert.True(x.Steady));
        }

        [Theory]
        [InlineData(0.8, true)]
        [InlineData(1.4, false)]
        public void RoundsMustAgreeWithinAMillisecond(double step, bool steady)
        {
            var (cal, _) = QuadRoom([5, 5, 5, 5], [0, 0, 0, 0], 0.5, 0, 0.0005, 3, (mic, c) =>
            {
                Move(mic, c, 4 + 2, step);
                Move(mic, c, 8 + 2, 2 * step);
            });
            Assert.Equal(steady, cal.Analyze()[2].Steady);
        }

        [Fact]
        public void HeardOnlyOnceIsNotHeard()
        {
            var (cal, hw) = QuadRoom([5, 5, 5, 5], [0, 0, 0, 0], 0.5, 0, 0.0005, 3, (mic, c) =>
            {
                Array.Clear(mic, c.ScheduledFrame(1), 48000);
                Array.Clear(mic, c.ScheduledFrame(4 + 1), 48000);
            });
            var r = cal.Analyze();
            Assert.False(r[1].Heard);
            Assert.False(cal.Apply(hw, r));
        }

        [Fact]
        public void ThreeRoundsTakeTheBridgeOutToo()
        {
            var hw = DefaultProfiles.OwnerSetup().Hardware;
            var cal = new LatencyCalibration(hw, 48000, bridgeMs: 30, rounds: 3);
            Room(cal, hw, [15.0, 80.0], [0.8, 0.3], 7000, 0.01);
            var r = cal.Analyze();
            Assert.Equal(0, r[0].LatencyMs, 0.1);
            Assert.Equal(35, r[1].LatencyMs, 0.1);
            Assert.Throws<ArgumentOutOfRangeException>(() => new LatencyCalibration(hw, 48000, 30, rounds: 0));
        }

        /// <summary>Resamples what the microphone heard as if its clock were off.</summary>
        static void Drift(float[] mic, double ppm)
        {
            var original = (float[])mic.Clone();
            for (int i = 0; i < mic.Length; i++)
            {
                double at = i / (1 + ppm * 1e-6);
                int k = (int)at;
                mic[i] = k + 1 < original.Length ? (float)(original[k] + (at - k) * (original[k + 1] - original[k])) : 0;
            }
        }

        [Theory]
        [InlineData(200)]
        [InlineData(-200)]
        public void AnotherMicrophoneClockDoesNotLookLikeADisagreement(double ppm)
        {
            var (cal, hw) = QuadRoom([5, 5, 6.6, 6.6], [0, 0, 0, 0], 0.5, 0, 0.0005, 3, (mic, _) => Drift(mic, ppm));
            var r = cal.Analyze();
            Assert.All(r, x => Assert.True(x.Heard && x.Steady));
            double[] expected = [0, 0, 1.6, 1.6];
            for (int c = 0; c < 4; c++) Assert.InRange(r[c].LatencyMs, expected[c] - 0.2, expected[c] + 0.2);
            Assert.True(cal.Apply(hw, r));
        }

        /// <summary>The saved channel delays are played on top, but a sweep does not have them.</summary>
        [Fact]
        public void MeasuringOneChannelPerDeviceKeepsTheSpeakersOfBothDevicesTogether()
        {
            var hw = DefaultProfiles.OwnerSetup().Hardware;
            double[] trims = [4, 4, 0, 0];
            for (int c = 0; c < 4; c++) hw.Devices[0].Trim(c).DelayMs = trims[c];
            hw.Devices[0].LatencyMs = 4;
            hw.Devices[1].LatencyMs = 77;
            var before = hw.Clone();
            var cal = new LatencyCalibration(hw, 48000, bridgeMs: 30);
            Room(cal, hw, [15.0, 122.0], [0.8, 0.3], 7000, 0.001);   // the TV is 77 ms later than FL after the 30 ms bridge
            Assert.True(cal.Apply(hw, cal.Analyze()));
            Assert.Equal(4, hw.Devices[0].LatencyMs, 0.2);
            Assert.Equal(77, hw.Devices[1].LatencyMs, 0.2);
            Assert.Equal(trims, hw.Devices[0].Trims.Select(t => t.DelayMs));
            Assert.False(DelayChange.NeedsQuestion(before, hw, perChannel: false));
        }

        [Fact]
        public void RoundsThatDisagreeAreNotApplied()
        {
            var (cal, hw) = QuadRoom([5, 5, 5, 5], [0, 0, 0, 0], 0.5, 0, 0.0005, 3, (mic, c) =>
            {
                Move(mic, c, 2, 6);
                Move(mic, c, 4 + 2, 12);
            });
            hw.Devices[0].LatencyMs = 7;
            var r = cal.Analyze();
            Assert.Equal([true, true, false, true], r.Select(x => x.Steady));
            Assert.False(cal.Apply(hw, r));
            Assert.Equal(7, hw.Devices[0].LatencyMs);
        }

        [Theory]
        [InlineData(15, true)]
        [InlineData(21.2, false)]
        public void AnImpossibleSpreadInsideOneDeviceIsNotApplied(double rearLeft, bool applied)
        {
            var (cal, hw) = QuadRoom([5, 5, 5 + rearLeft, 5], [0, 0, 0, 0], 0.5, 0, 0.0005);
            hw.Devices[0].LatencyMs = 7;
            var r = cal.Analyze();
            Assert.All(r, x => Assert.True(x.Heard));
            Assert.Equal(!applied, cal.SpreadTooLarge(r));
            Assert.Equal(applied, cal.Apply(hw, r));
            Assert.Equal(applied ? rearLeft : 7, hw.Devices[0].LatencyMs, 0.1);
        }

        [Fact]
        public void MicrophoneRecordingIsBoundedAndDoesNotAllocate()
        {
            var cal = new LatencyCalibration(DefaultProfiles.OwnerSetup().Hardware, 48000, 30);
            var stereo = new float[960];
            cal.Record(stereo, 480, 2);
            Assert.Equal(480, cal.RecordedFrames);
            Assert.Equal(0, Hc.AllocatedBytes(() =>
            {
                for (int i = 0; i < 2000; i++) cal.Record(stereo, 480, 2);
            }));
            Assert.Equal(cal.TotalFrames + 5 * 48000, cal.RecordedFrames);
        }

        [Fact]
        public void CancelledAnalysisDoesNotConsumeOrModifyTheRecording()
        {
            var cal = new LatencyCalibration(DefaultProfiles.OwnerSetup().Hardware, 48000, 30);
            cal.Record(new float[480], 480, 1);
            var cancelled = new System.Threading.CancellationToken(true);
            Assert.Throws<OperationCanceledException>(() => cal.Analyze(cancelled));
            Assert.Equal(480, cal.RecordedFrames);
            Assert.All(cal.Analyze(), result => Assert.False(result.Heard));
        }

        [Fact]
        public void CorrelationFindsAKnownLag()
        {
            var refSig = TestSignals.WhiteNoise(1000, 0.5, 2);
            var x = new float[5000];
            Array.Copy(refSig, 0, x, 1234, refSig.Length);
            var c = LatencyCalibration.Correlate(x, refSig);
            int best = Array.IndexOf(c, c.Max());
            Assert.Equal(1234, best);
        }
    }
}
