using System;
using System.Collections.Generic;
using System.Linq;
using WireSnd.Core.Audio;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    public class RuntimeTests
    {
        sealed class InterleavedTest : IRenderOverride
        {
            public Action DuringFill;
            public bool Done => false;
            public void Fill(float[][] buffers, int frames)
            {
                buffers[0][0] = 0.5f;
                buffers[1][0] = 0.25f;
                DuringFill(); // simulate the secondary callback before the master publishes this block
                Assert.Equal(0.25f, buffers[1][0]);
            }
        }

        [Fact]
        public void SecondaryCannotOverwriteUnpublishedMasterSamples()
        {
            var master = new MockOutput("master", 4);
            var secondary = new MockOutput("secondary", 2);
            using var runtime = new HomeCinemaRuntime(DefaultProfiles.OwnerSetup(), new MockCapture(),
                new IMultichannelOutput[] { master, secondary });
            runtime.Start();
            runtime.Test = new InterleavedTest { DuringFill = () => secondary.Pull(480) };
            master.Pull(480);
            Assert.All(secondary.Played, sample => Assert.Equal(0, sample));
        }

        [Fact]
        public void ConcurrentChannelAdvanceAndRestartNeverPublishAnInvalidChannel()
        {
            var test = new ChannelTest(DefaultProfiles.OwnerSetup().Hardware, 48000, -30, 0.001, 0);
            var buffers = new[] { new float[960], new float[480] };
            System.Threading.Tasks.Parallel.Invoke(
                () => { for (int i = 0; i < 3000; i++) test.Fill(buffers, 240); },
                () =>
                {
                    for (int i = 0; i < 3000; i++)
                    {
                        var (d, c) = test.Current;
                        Assert.True(d == -1 && c == -1 || d == 0 && c >= 0 && c < 4 || d == 1 && c >= 0 && c < 2);
                        if (!test.Next()) test.Restart();
                    }
                });
            test.Restart();
            test.Fill(buffers, 1);
            Assert.Equal((0, 0), test.Current);
        }

        [Fact]
        public void MetersReportActualOutputAndAnAuditionNeverFallsThroughToMusic()
        {
            var p = DefaultProfiles.OwnerSetup();
            var cap = new MockCapture();
            var master = new MockOutput("master", 4);
            using var rt = new HomeCinemaRuntime(p, cap, new IMultichannelOutput[] { master, new MockOutput("b", 2) })
                { AuditionOnly = true };
            rt.Start();
            var signal = Enumerable.Repeat(0.5f, 960).ToArray();
            for (int i = 0; i < 20; i++) { cap.Push(signal, 480); master.Pull(480); }
            Assert.Equal(-6, rt.TakeSourceDb());
            Assert.Equal(-90, rt.TakeSourceDb());
            Assert.Equal(-90, rt.TakeOutputDb(0));
            rt.Test = new ChannelTest(p.Hardware, 48000, -30);
            rt.Engine.SetMute(true);
            master.Pull(480);
            Assert.Equal(-90, rt.TakeOutputDb(0));
            rt.Engine.SetMute(false);
            master.Pull(480);
            Assert.InRange(rt.TakeChannelDb(0, 0), -80, -30);
            Assert.Equal(-90, rt.TakeChannelDb(0, 0));
            Assert.Equal(-90, rt.TakeChannelDb(0, 1));
            Assert.InRange(rt.TakeOutputDb(0), -80, -30);
            Assert.Equal(-90, rt.TakeOutputDb(1));
        }

        sealed class MockCapture : IAudioCapture
        {
            public string DeviceId => "mock-capture";
            public event CaptureCallback Data;
            public event Action<Exception> Failed;
            public bool Started, Disposed;
            public bool HasListeners => Failed != null || Data != null;
            public void Start() => Started = true;
            public void Push(float[] stereo, int frames) => Data?.Invoke(stereo, frames, 0, CaptureFlags.None);
            public void Fail(Exception e) => Failed?.Invoke(e);
            public void Dispose() => Disposed = true;
        }

        sealed class MockOutput : IMultichannelOutput
        {
            public MockOutput(string id, int channels, int rate = 48000) { DeviceId = id; Channels = channels; SampleRate = rate; }
            public string DeviceId { get; }
            public int Channels { get; }
            public int SampleRate { get; }
            public uint ChannelMask => 0;
            public double ReportedLatencyMs => 10;
            public event Action<Exception> Failed;
            public IMultichannelRenderSource Source;
            public readonly List<float> Played = new List<float>();
            public bool Disposed;
            public bool RejectStart;
            public void Start(IMultichannelRenderSource source)
            {
                source.Prepare(SampleRate);
                if (RejectStart) throw new InvalidOperationException("start failed after format negotiation");
                Source = source;
            }
            public void Pull(int frames)
            {
                var b = new float[frames * Channels];
                Source.Render(b, frames, Channels, 0);
                Played.AddRange(b);
            }
            public void Dispose() => Disposed = true;
            public float[] Channel(int c) => Played.Where((v, i) => i % Channels == c).ToArray();
            public void Fail() => Failed?.Invoke(new InvalidOperationException("output failed"));
        }

        [Fact]
        public void StartFailureAfterFormatNegotiationReleasesAllDevices()
        {
            var cap = new MockCapture();
            var master = new MockOutput("master", 4) { RejectStart = true };
            var secondary = new MockOutput("secondary", 2);
            using var runtime = new HomeCinemaRuntime(DefaultProfiles.OwnerSetup(), cap, new[] { master, secondary });
            var error = Assert.Throws<InvalidOperationException>(() => runtime.Start());
            Assert.Contains("after format negotiation", error.Message);
            Assert.NotNull(secondary.Source);
            Assert.False(cap.Started);
            Assert.True(cap.Disposed && master.Disposed && secondary.Disposed);
            Assert.False(cap.HasListeners);
        }

        [Fact]
        public void StoppedRuntimeIgnoresLateDeviceFailuresAndCannotRestart()
        {
            var cap = new MockCapture();
            var master = new MockOutput("master", 4);
            var secondary = new MockOutput("secondary", 2);
            using var runtime = new HomeCinemaRuntime(DefaultProfiles.OwnerSetup(), cap, new[] { master, secondary });
            var errors = new List<Exception>();
            runtime.Failed += errors.Add;
            runtime.Start();
            runtime.Dispose();
            cap.Fail(new InvalidOperationException("late capture"));
            secondary.Fail();
            Assert.Empty(errors);
            Assert.False(cap.HasListeners);
            Assert.Throws<ObjectDisposedException>(() => runtime.Start());
        }

        [Fact]
        public void CapturedStereoReachesBothDevicesThroughTheBridges()
        {
            var profile = DefaultProfiles.OwnerSetup();   // rl (4 ch) master, tv (2 ch)
            var cap = new MockCapture();
            var rl = new MockOutput("rl", 4);
            var tv = new MockOutput("tv", 2);
            var errors = new List<Exception>();
            using (var rt = new HomeCinemaRuntime(profile, cap, new IMultichannelOutput[] { rl, tv }))
            {
                rt.Failed += errors.Add;
                rt.Start();
                Assert.True(cap.Started);
                var st = new float[960];
                // real time is not simulated here, so feed the bridges ahead and pull the same amount
                for (int b = 0; b < 300; b++)
                {
                    for (int i = 0; i < 480; i++) { float v = (float)(0.5 * Math.Sin(2 * Math.PI * 1000 * (b * 480 + i) / 48000.0)); st[2 * i] = v; st[2 * i + 1] = v; }
                    cap.Push(st, 480);
                    rl.Pull(480);
                    tv.Pull(480);
                }
                Assert.Empty(errors);
                var tv0 = tv.Channel(0);
                var rl0 = rl.Channel(0);
                Assert.True(Hc.AllFinite(tv0) && Hc.AllFinite(rl0));
                Assert.True(Hc.TailRms(tv0) > 0.05, "TV got no centre: " + Hc.TailRms(tv0));
                Assert.True(Hc.TailRms(rl0) > 0.01, "Realtek front got nothing");
            }
            Assert.True(cap.Disposed && rl.Disposed && tv.Disposed);
        }

        [Fact]
        public void DevicesAndSourcesAtOtherRatesAreConvertedAndMismatchedChannelsAreHandled()
        {
            var profile = DefaultProfiles.OwnerSetup();
            var cap = new MockSurroundCapture(ChannelLayout.Stereo, 44100);
            var rl = new MockOutput("rl", 6, 96000);       // device has more channels than the profile, and runs at 96 kHz
            var tv = new MockOutput("tv", 2, 44100);
            var errors = new List<Exception>();
            using (var rt = new HomeCinemaRuntime(profile, cap, new IMultichannelOutput[] { rl, tv }))
            {
                rt.Failed += errors.Add;
                rt.Start();
                Assert.Equal(96000, rt.ConvertedRate(0));
                Assert.Equal(44100, rt.ConvertedRate(1));
                var st = new float[441 * 2];
                // per 10 ms: 441 frames in, 960 out on the Realtek, 441 out on the TV
                for (int b = 0; b < 300; b++)
                {
                    for (int i = 0; i < 441; i++) { float v = (float)(0.5 * Math.Sin(2 * Math.PI * 1000 * (b * 441 + i) / 44100.0)); st[2 * i] = v; st[2 * i + 1] = v; }
                    cap.Push(st, 441);
                    rl.Pull(960);
                    tv.Pull(441);
                }
                Assert.Empty(errors);
                Assert.Equal(96000, rt.ConvertedRate(0));
                Assert.Equal(44100, rt.ConvertedRate(1));
                Assert.True(Hc.TailRms(tv.Channel(0)) > 0.05, "TV got no centre: " + Hc.TailRms(tv.Channel(0)));
                Assert.True(Hc.AllFinite(rl.Channel(0)) && Hc.TailRms(rl.Channel(0)) > 0.01);
                Assert.True(rl.Channel(4).All(v => v == 0) && rl.Channel(5).All(v => v == 0));
                // the TV's 1 kHz centre is still 1 kHz after two conversions: count zero crossings over the last second
                var c = tv.Channel(0).Skip(tv.Channel(0).Length - 44100).ToArray();
                int zc = 0;
                for (int i = 1; i < c.Length; i++) if (c[i - 1] < 0 && c[i] >= 0) zc++;
                Assert.InRange(zc, 990, 1010);
                tv.Fail();
                Assert.Single(errors);
            }
            Assert.Throws<ArgumentException>(() => new HomeCinemaRuntime(profile, cap, new IMultichannelOutput[] { rl }));
        }

        [Fact]
        public void CalibrationKeepsMusicSilentUntilRecordingIsReleased()
        {
            var profile = DefaultProfiles.OwnerSetup();
            var cap = new MockCapture();
            var master = new MockOutput("a", 4);
            using var rt = new HomeCinemaRuntime(profile, cap, new IMultichannelOutput[] { master, new MockOutput("b", 2) });
            rt.Start();
            var signal = Enumerable.Repeat(0.5f, 960).ToArray();
            void Feed()
            {
                master.Played.Clear();
                for (int i = 0; i < 30; i++) { cap.Push(signal, 480); master.Pull(480); }
            }

            Feed();
            Assert.True(Hc.Peak(master.Channel(0)) > 0.01);
            var cal = new LatencyCalibration(profile.Hardware, 48000, 30, -24, 0.02, 0.05, 0);
            rt.Test = cal;
            Feed(); // still waiting for the first microphone frame
            Assert.False(cal.Done);
            Assert.Equal(0, Hc.Peak(master.Channel(0)));
            cal.Record(signal, 480, 2);
            Feed();
            Assert.True(cal.Done);
            Assert.InRange(Hc.Peak(master.Channel(0)), 0.01, 0.064);
            Feed(); // microphone is still recording the room response
            Assert.Equal(0, Hc.Peak(master.Channel(0)));
            rt.Test = null;
            Feed();
            Assert.True(Hc.Peak(master.Channel(0)) > 0.01);
        }

        [Fact]
        public void DelayedProgramAudioExpiresWhileTestingAChannel()
        {
            var profile = DefaultProfiles.OwnerSetup();
            profile.Hardware.Devices[0].Trim(0).DelayMs = 100;
            var cap = new MockCapture();
            var master = new MockOutput("master", 4);
            using var runtime = new HomeCinemaRuntime(profile, cap, new IMultichannelOutput[] { master, new MockOutput("b", 2) });
            runtime.Start();
            var silence = new float[960];
            void Feed(int blocks)
            {
                for (int i = 0; i < blocks; i++) { cap.Push(silence, 480); master.Pull(480); }
            }
            Feed(20);
            cap.Push(Enumerable.Repeat(0.25f, 960).ToArray(), 480);
            master.Pull(480);
            Feed(6); // the burst is now in the alignment and trim delay lines
            Assert.Equal(0, Hc.Peak(master.Channel(0)));
            runtime.Test = new ChannelTest(profile.Hardware, 48000, -30) { AutoAdvance = false };
            Feed(100);
            Assert.True(Hc.Peak(master.Channel(0)) > 0);
            runtime.Test = null;
            master.Played.Clear();
            Feed(40);
            Assert.InRange(Hc.Peak(master.Channel(0)), 0, 0.00001);
        }

        [Fact]
        public void ChannelTestPlaysOneChannelAtATimeThenTheSourceComesBack()
        {
            var profile = DefaultProfiles.OwnerSetup();
            var cap = new MockCapture();
            var rl = new MockOutput("rl", 4);
            var tv = new MockOutput("tv", 2);
            using (var rt = new HomeCinemaRuntime(profile, cap, new IMultichannelOutput[] { rl, tv }))
            {
                rt.Start();
                var t = new ChannelTest(profile.Hardware, 48000, -20, 0.1, 0.05) { AutoAdvance = false };
                rt.Test = t;
                var st = new float[960];
                for (int i = 0; i < st.Length; i++) st[i] = 0.5f;
                for (int b = 0; b < 20; b++) { cap.Push(st, 480); rl.Pull(480); }
                var ch = Enumerable.Range(0, 4).Select(c => Hc.Peak(rl.Channel(c))).ToArray();
                Assert.True(ch[0] > 0.01 && ch[1] == 0 && ch[2] == 0 && ch[3] == 0, string.Join(" ", ch));
                rt.Test = null;
                rl.Played.Clear();
                for (int b = 0; b < 40; b++) { cap.Push(st, 480); rl.Pull(480); }
                Assert.True(Hc.Peak(rl.Channel(0)) > 0.01);
            }
        }
    
        [Theory]
        [InlineData(0, 1970, 0)]
        [InlineData(1, 0, 2030)]
        public void ValidTwoSecondDeviceLatencySurvivesBridgeCompensation(int device, int secondaryDelay, int masterDelay)
        {
            var profile = DefaultProfiles.OwnerSetup();
            foreach (var d in profile.Hardware.Devices) d.LatencyMs = 0;
            profile.Hardware.Devices[device].LatencyMs = 2000;
            var imported = ProfileJson.Read(ProfileJson.Write(profile)).Profile;
            var outs = new IMultichannelOutput[] { new MockOutput("rl", 4), new MockOutput("tv", 2) };
            using var runtime = new HomeCinemaRuntime(imported, new MockCapture(), outs, bufferMs: 30);
            Assert.Equal(masterDelay, runtime.Engine.AlignmentDelayMs(0), 3);
            Assert.Equal(secondaryDelay, runtime.Engine.AlignmentDelayMs(1), 3);
            Assert.Equal(2000, imported.Hardware.Devices[device].LatencyMs);
            imported.Hardware.Devices[device].LatencyMs = 2001;
            Assert.Throws<ArgumentException>(() => new HomeCinemaRuntime(imported, new MockCapture(), outs, bufferMs: 30));
        }

        [Fact]
        public void TheMasterIsDelayedByTheBridgeOfTheOtherDevicesAndTheProfileIsNotChanged()
        {
            var profile = DefaultProfiles.OwnerSetup();
            profile.Hardware.Devices[1].LatencyMs = 40;   // TV processing
            var outs = new IMultichannelOutput[] { new MockOutput("rl", 4), new MockOutput("tv", 2) };
            using (var rt = new HomeCinemaRuntime(profile, new MockCapture(), outs, bufferMs: 30))
            {
                Assert.Equal(70, rt.Engine.AlignmentDelayMs(0), 3);
                Assert.Equal(0, rt.Engine.AlignmentDelayMs(1), 3);
                Assert.Equal(40, profile.Hardware.Devices[1].LatencyMs);
                Assert.Equal(0, profile.Hardware.Devices[0].LatencyMs);
            }
        }
    
        sealed class MockSurroundCapture : IMultichannelCapture
        {
            public MockSurroundCapture(ChannelLayout layout, int rate = 48000) { Layout = layout; SampleRate = rate; }
            public string DeviceId => "mock-51";
            public ChannelLayout Layout { get; }
            public int SampleRate { get; }
            public event MultichannelCaptureCallback Data;
            public event Action<Exception> Failed;
            public void Start() { }
            public void Push(float[] b, int frames) => Data?.Invoke(b, frames, Layout.Count, 0, CaptureFlags.None);
            public void Dispose() { Failed?.Invoke(null); }
        }

        [Fact]
        public void ANativeCentreChannelReachesTheTvOnly()
        {
            var profile = DefaultProfiles.OwnerSetup();
            profile.Sound = FactoryPresets.Get("pure-direct");
            var cap = new MockSurroundCapture(ChannelLayout.Surround51Side);
            var rl = new MockOutput("rl", 4);
            var tv = new MockOutput("tv", 2);
            using (var rt = new HomeCinemaRuntime(profile, cap, new IMultichannelOutput[] { rl, tv }))
            {
                rt.Start();
                Assert.Equal(6, rt.SourceLayout.Count);
                int fc = ChannelLayout.Surround51Side.IndexOf(Speaker.FC);
                var b = new float[480 * 6];
                for (int blk = 0; blk < 300; blk++)
                {
                    for (int i = 0; i < 480; i++) b[i * 6 + fc] = (float)(0.5 * Math.Sin(2 * Math.PI * 1000 * (blk * 480 + i) / 48000.0));
                    cap.Push(b, 480);
                    rl.Pull(480);
                    tv.Pull(480);
                }
                Assert.True(Hc.TailRms(tv.Channel(0)) > 0.1, "TV: " + Hc.TailRms(tv.Channel(0)));
                for (int c = 0; c < 4; c++) Assert.True(Hc.TailRms(rl.Channel(c)) < 1e-3, "rl " + c + ": " + Hc.TailRms(rl.Channel(c)));
            }
        }

        [Fact]
        public void CancelledStartupNeverReachesCaptureOrOpensAnOutput()
        {
            var cap = new MockCapture();
            var a = new MockOutput("a", 4);
            var b = new MockOutput("b", 2);
            using var rt = new HomeCinemaRuntime(DefaultProfiles.OwnerSetup(), cap, new[] { a, b });
            Assert.Throws<OperationCanceledException>(() => rt.Start(new System.Threading.CancellationToken(true)));
            Assert.False(cap.Started || cap.HasListeners);
            Assert.Null(a.Source);
            Assert.Null(b.Source);
            Assert.True(a.Disposed && b.Disposed && cap.Disposed);
        }

        [Fact]
        public void ManyFailedAndSuccessfulStartsReleaseSubscriptionsAndKeepAuditionSilent()
        {
            var profile = DefaultProfiles.OwnerSetup();
            for (int i = 0; i < 50; i++)
            {
                var cap = new MockCapture();
                var master = new MockOutput("master", 4) { RejectStart = i % 2 == 0 };
                var other = new MockOutput("second", 2);
                using (var rt = new HomeCinemaRuntime(profile, cap, new[] { master, other }) { AuditionOnly = true })
                {
                    if (master.RejectStart) Assert.Throws<InvalidOperationException>(rt.Start);
                    else
                    {
                        rt.Start();
                        var signal = Enumerable.Repeat(0.3f, 960).ToArray();
                        for (int n = 0; n < 6; n++) { cap.Push(signal, 480); master.Pull(480); other.Pull(480); }
                        Assert.Equal(-90, rt.TakeOutputDb(0));
                        Assert.Equal(-90, rt.TakeOutputDb(1));
                    }
                }
                Assert.True(master.Disposed && other.Disposed && cap.Disposed);
                Assert.False(cap.HasListeners);
            }
        }

        [Theory]
        [InlineData(48000)]
        [InlineData(44100)]
        public void QueuedAudioCallbacksAfterStopAreSilentAndDoNotAdvanceTheAudition(int rate)
        {
            var profile = DefaultProfiles.OwnerSetup();
            var master = new MockOutput("master", 4, rate);
            var secondary = new MockOutput("other", 2, rate);
            using var runtime = new HomeCinemaRuntime(profile, new MockCapture(), new[] { master, secondary });
            runtime.Start();
            var test = new ChannelTest(profile.Hardware, 48000, -30, 0.01, 0);
            runtime.Test = test;
            runtime.Dispose();
            foreach (var output in new[] { master, secondary })
            {
                var data = Enumerable.Repeat(1f, 960 * output.Channels + 1).ToArray();
                output.Source.Render(data, 960, output.Channels, 0);
                Assert.DoesNotContain(data.Take(data.Length - 1), sample => sample != 0);
                Assert.Equal(1, data.Last());
            }
            Assert.Equal(0, test.Index);
        }

        [Fact]
        public void StopDuringRenderDiscardsTheInFlightBlock()
        {
            var master = new MockOutput("master", 4);
            var secondary = new MockOutput("other", 2);
            using var runtime = new HomeCinemaRuntime(DefaultProfiles.OwnerSetup(), new MockCapture(),
                new[] { master, secondary });
            runtime.Start();
            runtime.Test = new InterleavedTest { DuringFill = runtime.Dispose };
            master.Pull(480);
            secondary.Pull(480);
            Assert.DoesNotContain(master.Played, v => v != 0);
            Assert.DoesNotContain(secondary.Played, v => v != 0);
        }

        [Theory]
        [InlineData(48000, 48000, 48000)]
        [InlineData(44100, 48000, 44100)]
        [InlineData(96000, 44100, 48000)]
        public void NativeCinemaCallbacksStayAllocationFreeAcrossSampleRates(int inputRate, int masterRate, int tvRate)
        {
            var capture = new MockSurroundCapture(ChannelLayout.Surround71, inputRate);
            var master = new MockOutput("master", 4, masterRate);
            var tv = new MockOutput("tv", 2, tvRate);
            using var runtime = new HomeCinemaRuntime(DefaultProfiles.OwnerSetup(), capture, new[] { master, tv });
            var input = new float[inputRate / 100 * 8];
            for (int frame = 0; frame < inputRate / 100; frame++)
            {
                float value = (float)(0.1 * Math.Sin(2 * Math.PI * 1000 * frame / inputRate));
                input[8 * frame] = value;
                input[8 * frame + 2] = value;
            }
            var main = new float[masterRate / 100 * 4];
            var other = new float[tvRate / 100 * 2];
            runtime.Start();
            void Pump()
            {
                for (int block = 0; block < 40; block++)
                {
                    capture.Push(input, inputRate / 100);
                    master.Source.Render(main, masterRate / 100, 4, 0);
                    tv.Source.Render(other, tvRate / 100, 2, 0);
                }
            }
            Pump();
            Assert.Equal(0, Hc.AllocatedBytes(Pump));
            Assert.True(Hc.AllFinite(main) && Hc.AllFinite(other));
            Assert.True(Hc.TailRms(main) > 0.01 && Hc.TailRms(other) > 0.01);
            runtime.Test = new ChannelTest(DefaultProfiles.OwnerSetup().Hardware, 48000, -30) { AutoAdvance = false };
            Pump();
            Assert.Equal(0, Hc.AllocatedBytes(Pump));
            Assert.Equal(0, Hc.Peak(other));
        }
    }
}
