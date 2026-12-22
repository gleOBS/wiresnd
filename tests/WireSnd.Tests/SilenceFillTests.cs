using System;
using System.Diagnostics;
using System.Net;
using System.Threading;
using WireSnd.Core.Audio;
using WireSnd.Core.Clock;
using WireSnd.Core.Net;
using WireSnd.Core.Session;
using Xunit;

namespace WireSnd.Tests
{
    /// <summary>The source's silence filler must not take the place of audio that is still queued in the device.</summary>
    public class SilenceFillTests
    {
        const int Block = 480;

        sealed class IdleCapture : IAudioCapture
        {
            public string DeviceId => "fake";
            public event CaptureCallback Data;
            public event Action<Exception> Failed { add { } remove { } }
            public void Start() { }
            public void Push(float[] s, long hostNs) => Data?.Invoke(s, Block, hostNs, CaptureFlags.None);
            public void Idle(long drainedThroughNs) => Data?.Invoke(null, 0, drainedThroughNs, CaptureFlags.Idle);
            public void Dispose() { }
        }

        static bool WaitFor(Func<bool> cond, int ms)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { if (cond()) return true; Thread.Sleep(10); }
            return cond();
        }

        static void Fill(float[] block, int k)
        {
            for (int i = 0; i < Block; i++)
            {
                long n = (long)k * Block + i;
                block[2 * i] = AudioPathTests.Ramp(n, 0);
                block[2 * i + 1] = AudioPathTests.Ramp(n, 1);
            }
        }

        [Fact]
        public void StalledCaptureThreadLosesNoAudio()
        {
            int b = TestPorts.Base3();
            var net = new NetConfig { MediaPort = b, ClockPort = b + 1, DiscoveryPort = b + 2 };
            var cap = new IdleCapture();
            using (var src = new SourceNode(cap, new SourceOptions { Name = "test", Codec = StreamCodec.Pcm }, net))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                src.Start();
                sink.Start();
                Assert.True(WaitFor(() => src.SinkCount == 1, 3000), "sink did not subscribe");

                var clock = StopwatchClock.Instance;
                var block = new float[Block * 2];
                long t0 = clock.NowNs;
                const int Total = 60, StallFrom = 20, StallTo = 35;   // the capture thread sleeps through 150 ms
                for (int k = 0; k < Total; k++)
                {
                    long host = t0 + k * 10_000_000L;
                    int deliverAfter = k >= StallFrom && k < StallTo ? StallTo : k;   // stalled blocks come in one burst
                    while (clock.NowNs < t0 + (deliverAfter + 1) * 10_000_000L) Thread.Sleep(1);
                    Fill(block, k);
                    cap.Push(block, host);
                    // Only this block has drained, even when the scheduler delivered us late.
                    if (k < StallFrom || k >= StallTo - 1) cap.Idle(host + 10_000_000L);
                }

                var probe = new float[2];
                long first = -1;
                for (long idx = 0; idx < 96000 && first < 0; idx++)
                {
                    sink.Buffer.CopyOut(idx, probe, 0, 1);
                    if (probe[0] == AudioPathTests.Ramp(0, 0) && probe[1] == AudioPathTests.Ramp(0, 1)) first = idx;
                }
                Assert.True(first >= 0, "signal not found in the sink buffer");

                int n = Total * Block;
                var got = new float[n * 2];
                // Keep reporting an empty device after the final block. Its partial packet
                // needs silence to complete it, independent of the 300 ms capture stall timeout.
                Assert.True(WaitFor(() =>
                {
                    cap.Idle(clock.NowNs);
                    return sink.Buffer.CopyOut(first, got, 0, n) == 0;
                }, 2000), "incomplete signal in the sink buffer");
                for (int i = 0; i < n; i++)
                {
                    Assert.True(AudioPathTests.Ramp(i, 0) == got[2 * i], "audio replaced at sample " + i);
                    Assert.True(AudioPathTests.Ramp(i, 1) == got[2 * i + 1], "audio replaced at sample " + i);
                }
            }
        }
    }
}
