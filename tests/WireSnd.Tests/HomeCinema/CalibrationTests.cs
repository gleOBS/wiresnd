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
