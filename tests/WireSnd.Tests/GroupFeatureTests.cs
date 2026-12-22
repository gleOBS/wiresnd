using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using WireSnd.Core.Audio;
using WireSnd.Core.Net;
using WireSnd.Core.Protocol;
using WireSnd.Core.Session;
using Xunit;

namespace WireSnd.Tests
{
    /// <summary>Hot capture swap, levels, group commands, sync-test clicks, several outputs on one PC, wide room trim.</summary>
    [Collection("network")]
    public class GroupFeatureTests
    {
        // ---- 3: the capture can be replaced without a new stream ----

        [Fact]
        public void ReplacingTheCaptureKeepsTheStreamTheSubscribersAndTheScale()
        {
            var net = Kit.Ports();
            var cap1 = new Kit.PushCapture();
            using (var src = new SourceNode(cap1, new SourceOptions { Name = "swap", Codec = StreamCodec.Pcm }, net))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            using (var local = SinkNode.Local(null))
            {
                var sinkLog = Kit.Capture(a => sink.Log += a);
                src.AttachLocal(local);
                src.Start();
                sink.Start();
                Assert.True(Kit.WaitFor(() => src.SinkCount == 1 && sink.Clock.Valid, 3000));
                uint stream = src.StreamId;

                Kit.Play(cap1, 40);
                Assert.True(Kit.WaitFor(() => sink.Buffer.LatestFrame >= 35, 2000));
                Assert.Equal(1, Kit.Count(sinkLog, "Новый поток"));

                src.SetCapture(null);                        // the device failed: silence goes on
                Assert.Equal(1, cap1.Disposed);
                Assert.False(cap1.HasListeners);
                long framesBefore = sink.Buffer.LatestFrame;
                Thread.Sleep(500);
                Assert.True(sink.Buffer.LatestFrame > framesBefore + 30, "the scale did not go on with silence");
                Assert.Equal(1, src.SinkCount);

                var cap2 = new Kit.PushCapture();
                src.SetCapture(cap2);                        // …and a new one came
                cap1.Push(new float[960], 480, 0);           // a late block of the old one is nobody's business
                const long second = 100_000;                 // another part of the signal: it is told apart from the first
                long scaleBefore = sink.Buffer.LatestFrame;
                Kit.Play(cap2, 50, second);
                Thread.Sleep(300);

                Assert.Equal(stream, src.StreamId);
                Assert.Equal(1, src.SinkCount);
                Assert.Equal(1, Kit.Count(sinkLog, "Новый поток"));     // no new stream: nothing was resynchronised
                Assert.Equal(0, sink.Playout.Resyncs);

                long start = Kit.FindStart(sink.Buffer, second, scaleBefore * 480 - 4800, (scaleBefore + 200) * 480);
                Assert.True(start >= 0, "the signal of the new capture is not in the sink");
                Kit.AssertSignal(sink.Buffer, start, second, 20000);
                long lstart = Kit.FindStart(local.LocalBuffer, second, scaleBefore * 480 - 4800, (scaleBefore + 200) * 480);
                Assert.Equal(start, lstart);                 // the local sink is on the same scale
                Kit.AssertSignal(local.LocalBuffer, lstart, second, 20000);

                var cap3 = new Kit.PushCapture();
                src.SetCapture(cap3);                        // a replacement while one is running
                Assert.Equal(1, cap2.Disposed);
                src.Dispose();
                Assert.Equal(1, cap3.Disposed);
                src.SetCapture(new Kit.PushCapture());       // after Dispose: ignored, no exception
            }
        }

        [Fact]
        public void FailedCaptureStartCanBeDetachedAndRetriedOnTheSameStream()
        {
            var original = new Kit.PushCapture();
            var failed = new Kit.PushCapture { FailOnStart = true };
            var retry = new Kit.PushCapture();
            using (var src = new SourceNode(original, "swap", Kit.Ports()))
            {
                src.Start();
                uint stream = src.StreamId;
                Assert.Throws<InvalidOperationException>(() => src.SetCapture(failed));
                Assert.False(original.HasListeners);
                Assert.Equal(1, original.Disposed);
                Assert.True(failed.HasListeners);

                // Same sequence as CaptureFailed and the next recovery tick.
                src.SetCapture(null);
                Assert.False(failed.HasListeners);
                Assert.Equal(1, failed.Disposed);
                src.SetCapture(retry);
                Assert.True(retry.HasListeners);
                Assert.Equal(stream, src.StreamId);
            }
            Assert.Equal(1, failed.Disposed);
            Assert.Equal(1, retry.Disposed);
            Assert.False(retry.HasListeners);
        }

        // ---- 4: levels ----

        [Fact]
        public void LevelsAreMeasuredAtTheOutputAndTravelToTheSourceAndTheOtherRooms()
        {
            // the meter itself: a sine at 0.5 is -6 dBFS after the gain; silence reads -90
            var buf = new PcmFrameBuffer();
            var eng = new PlayoutEngine(buf, IdentityClock.Instance) { DelayMs = 100 };
            var frame = new float[480 * 2];
            for (int i = 0; i < 480; i++) frame[2 * i] = frame[2 * i + 1] = (float)(0.5 * Math.Sin(2 * Math.PI * 1000 * i / 48000.0));
            for (int f = 0; f < 140; f++) buf.WriteFloat(f, f * 10_000_000L, frame, false);
            var outb = new float[480 * 2];
            Assert.Equal(-90, eng.LevelDb);
            for (int b = 5; b < 40; b++) eng.Render(outb, 480, b * 10_000_000L + 100_000_000L);
            Assert.InRange(eng.LevelDb, -7, -5);
            eng.VolumePermille = 500;                    // a quarter of the amplitude: -12 dB more
            for (int b = 40; b < 70; b++) eng.Render(outb, 480, b * 10_000_000L + 100_000_000L);
            Assert.InRange(eng.LevelDb, -19, -17);
            eng.Muted = true;
            for (int b = 70; b < 100; b++) eng.Render(outb, 480, b * 10_000_000L + 100_000_000L);
            Assert.Equal(-90, eng.LevelDb);

            // and on the wire: sink → source (Subscribe) → every room (RoomList)
            var net = Kit.Ports();
            var cap = new Kit.PushCapture();
            using (var src = new SourceNode(cap, new SourceOptions { Name = "lv", Codec = StreamCodec.Pcm }, net))
            using (var a = SinkNode.Network(null, IPAddress.Loopback, net))
            using (var b2 = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                a.RoomId = 1; a.Name = "A"; a.TestLevel = -20;
                b2.RoomId = 2; b2.Name = "B"; b2.TestLevel = -45;
                src.Start(); a.Start(); b2.Start();
                Assert.True(Kit.WaitFor(() => src.SinkCount == 2 && a.GetRooms().Count == 2 && b2.GetRooms().Count == 2, 4000));
                Assert.True(Kit.WaitFor(() => src.FindSink(1)?.LevelDb == -20 && src.FindSink(2)?.LevelDb == -45, 3000), "the source did not get the levels");
                Assert.True(Kit.WaitFor(() => a.GetRooms().First(r => r.RoomId == 2).LevelDb == -45 && b2.GetRooms().First(r => r.RoomId == 1).LevelDb == -20, 3000),
                    "the other rooms did not get the levels");
                Assert.Equal(-20, a.GetRooms().First(r => r.IsSelf).LevelDb);

                a.TestLevel = -8;                         // a jump is told within a moment, not at the next keep-alive
                Assert.True(Kit.WaitFor(() => b2.GetRooms().First(r => r.RoomId == 1).LevelDb == -8, 3000));
                Assert.Equal(-8, a.Snapshot().LevelDb);

                // the captured signal: 0.25 is -12 dBFS
                var block = new float[480 * 2];
                for (int i = 0; i < block.Length; i++) block[i] = i % 2 == 0 ? 0.25f : -0.2f;
                var clock = WireSnd.Core.Clock.StopwatchClock.Instance;
                for (int k = 0; k < 30; k++)
                {
                    long host = clock.NowNs;
                    cap.Push(block, 480, host);
                    Thread.Sleep(10);
                }
                Assert.InRange(src.LevelDb, -13, -11);
                Assert.Equal(src.LevelDb, src.Snapshot().LevelDb);
                Thread.Sleep(900);
                Assert.Equal(-90, src.LevelDb);           // later: only silence
            }
        }

        // ---- 5: the group delay and the sync test from any participant ----

        [Fact]
        public void AnyParticipantSetsTheSharedDelayAndTheClicksAndTheyAreRepeatedUntilConfirmed()
        {
            var net = Kit.Ports();
            using (var src = new SourceNode(new Kit.PushCapture(), new SourceOptions { Name = "g" }, net))
            using (var a = SinkNode.Network(null, IPAddress.Loopback, net))
            using (var b = SinkNode.Network(null, IPAddress.Loopback, net))
            using (var raw = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                a.RoomId = 1; b.RoomId = 2;
                var srcLog = Kit.Capture(x => src.Log += x);
                src.Start(); a.Start(); b.Start();
                Assert.True(Kit.WaitFor(() => src.SinkCount == 2 && a.GroupDelayMs > 0 && b.GroupDelayMs > 0, 4000));
                Assert.True(a.GroupDelayAuto);
                Assert.False(a.SyncTest);

                // the first two copies of every command are lost on the way: it is repeated until the beacon shows it
                int lost = 0;
                src.TestDrop = h => h.Type == PacketType.GroupCommand && Interlocked.Increment(ref lost) <= 2;
                Assert.True(a.SetGroupDelay(false, 350));
                Assert.True(a.GroupCommandPending);
                Assert.True(Kit.WaitFor(() => src.DelayMs == 350 && !src.DelayAuto, 4000));
                Assert.True(Kit.WaitFor(() => a.GroupDelayMs == 350 && b.GroupDelayMs == 350 && !b.GroupDelayAuto && !a.GroupCommandPending, 3000));
                Assert.True(lost >= 3);
                Assert.True(Kit.WaitFor(() => a.SourceDelayMs == 350 && b.SourceDelayMs == 350, 3000));   // and it took effect in the rooms

                Assert.True(b.SetSyncTest(true));
                Assert.True(Kit.WaitFor(() => src.SyncTest && a.SyncTest && b.SyncTest, 3000));
                Assert.True(a.SetSyncTest(false));
                Assert.True(Kit.WaitFor(() => !src.SyncTest && !a.SyncTest && !b.SyncTest, 3000));

                Assert.True(b.SetGroupDelay(true, 0));
                Assert.True(Kit.WaitFor(() => src.DelayAuto && a.GroupDelayAuto, 3000));

                // somebody who is not subscribed is not listened to
                var gc = new byte[GroupCommandPacket.Size];
                new GroupCommandPacket { StreamId = src.StreamId, Number = 99, HasTest = true, TestOn = true, HasDelay = true, DelayMs = 900 }.Write(gc);
                raw.SendTo(gc, new IPEndPoint(IPAddress.Loopback, net.MediaPort));
                Thread.Sleep(400);
                Assert.False(src.SyncTest);
                Assert.NotEqual(900, src.DelayMs);

                // an old number is not taken again
                Assert.True(a.SetGroupDelay(false, 400));
                Assert.True(Kit.WaitFor(() => src.DelayMs == 400, 3000));
                src.ManualDelayMs = 410;
                Thread.Sleep(300);
                Assert.Equal(410, src.DelayMs);          // the repeats of the command that was confirmed do not pull it back
            }

            // on the source PC the sink calls the source directly
            using (var src = new SourceNode(new Kit.PushCapture(), new SourceOptions { Name = "g2" }, Kit.Ports()))
            using (var local = SinkNode.Local(null))
            {
                src.AttachLocal(local);
                Assert.True(local.SetGroupDelay(false, 250));
                Assert.Equal(250, src.DelayMs);
                Assert.Equal(250, local.GroupDelayMs);
                Assert.False(local.GroupDelayAuto);
                Assert.True(local.SetSyncTest(true));
                Assert.True(src.SyncTest && local.SyncTest);
            }
        }

        // ---- 6: clicks ----

        [Fact]
        public void ClicksStandOnTheSameSamplesInEveryRoomAndGoWhenSwitchedOff()
        {
            var net = Kit.Ports();
            using (var src = new SourceNode(new Kit.PushCapture(), new SourceOptions { Name = "clk", Codec = StreamCodec.Pcm }, net))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            using (var local = SinkNode.Local(null))
            {
                src.AttachLocal(local);
                src.SyncTest = true;
                src.Start();
                sink.Start();
                Assert.True(Kit.WaitFor(() => src.SinkCount == 1, 3000));
                Assert.True(Kit.WaitFor(() => sink.Buffer.LatestFrame >= 560, 8000), "the scale did not run");   // 5.6 s

                long latest = Math.Min(sink.Buffer.LatestFrame, local.LocalBuffer.LatestFrame) - 5;
                int seconds = (int)(latest * 480 / 48000);
                Assert.True(seconds >= 4);

                var click = SourceNode.Click;
                var n = new float[SourceNode.ClickLength * 2];
                var l = new float[SourceNode.ClickLength * 2];
                var zero = new float[2000 * 2];
                float peak = click.Max(v => Math.Abs(v));
                Assert.InRange(20 * Math.Log10(peak), -12.05, -11.95);     // -12 dBFS

                for (int k = 1; k < seconds; k++)   // from the second second: the sink may have joined just after the first click
                {
                    var at = new List<long> { k * 48000L };
                    if (k % 4 == 0) at.Add(k * 48000L + SourceNode.DoubleClickOffset);   // the double click, every 4th second
                    foreach (long idx in at)
                    {
                        Assert.Equal(0, sink.Buffer.CopyOut(idx, n, 0, SourceNode.ClickLength));
                        Assert.Equal(0, local.LocalBuffer.CopyOut(idx, l, 0, SourceNode.ClickLength));
                        for (int i = 0; i < SourceNode.ClickLength; i++)
                        {
                            Assert.Equal(click[i], l[2 * i]);                               // the local sink: the float as it is
                            Assert.Equal(click[i], l[2 * i + 1]);
                            Assert.InRange(n[2 * i] - click[i], -1 / 32768f, 1 / 32768f);   // the network: PCM16
                            Assert.InRange(n[2 * i + 1] - click[i], -1 / 32768f, 1 / 32768f);
                        }
                    }
                    // between the clicks there is nothing; k % 4 != 0: no second click
                    long quiet = k * 48000L + 1000;
                    Assert.Equal(0, sink.Buffer.CopyOut(quiet, zero, 0, 2000));
                    Assert.All(zero, v => Assert.Equal(0f, v));
                    Assert.Equal(0, local.LocalBuffer.CopyOut(quiet, zero, 0, 2000));
                    Assert.All(zero, v => Assert.Equal(0f, v));
                    if (k % 4 != 0)
                    {
                        long where = k * 48000L + SourceNode.DoubleClickOffset;
                        local.LocalBuffer.CopyOut(where, l, 0, SourceNode.ClickLength);
                        Assert.All(l, v => Assert.Equal(0f, v));
                    }
                }

                // switched off: the frames made afterwards are clean
                src.SyncTest = false;
                long offFrame = src.FramesSent + 10;
                long second = (offFrame * 480) / 48000 + 2;
                long firstCleanSecond = second;
                Assert.True(Kit.WaitFor(() => sink.Buffer.LatestFrame * 480 >= (firstCleanSecond + 1) * 48000L + 3000, 8000));
                Assert.Equal(0, sink.Buffer.CopyOut(firstCleanSecond * 48000L, n, 0, SourceNode.ClickLength));
                Assert.All(n, v => Assert.Equal(0f, v));
                Assert.Equal(0, local.LocalBuffer.CopyOut(firstCleanSecond * 48000L, l, 0, SourceNode.ClickLength));
                Assert.All(l, v => Assert.Equal(0f, v));
            }
        }

        [Fact]
        public void TheClicksSwitchThemselvesOffAndTheSumIsClamped()
        {
            var net = Kit.Ports();
            var cap = new Kit.PushCapture();
            using (var src = new SourceNode(cap, new SourceOptions { Name = "auto", Codec = StreamCodec.Pcm }, net))
            using (var local = SinkNode.Local(null))
            using (var sink = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                src.SyncTestMaxNs = 400_000_000L;
                src.AttachLocal(local);
                src.Start();
                sink.Start();
                src.SyncTest = true;
                Assert.True(Kit.WaitFor(() => sink.SyncTest, 3000));
                Assert.True(Kit.WaitFor(() => !src.SyncTest, 3000), "the clicks did not switch themselves off");
                Assert.True(Kit.WaitFor(() => !sink.SyncTest, 3000), "the beacon did not tell it");
            }

            // a loud signal under the click is clamped, not wrapped
            var cap2 = new Kit.PushCapture();
            using (var src = new SourceNode(cap2, new SourceOptions { Name = "clamp", Codec = StreamCodec.Pcm }, Kit.Ports()))
            using (var local = SinkNode.Local(null))
            {
                src.AttachLocal(local);
                src.SyncTest = true;
                src.Start();
                var loud = new float[480 * 2];
                for (int i = 0; i < loud.Length; i++) loud[i] = 0.95f;
                var clock = WireSnd.Core.Clock.StopwatchClock.Instance;
                long t0 = clock.NowNs;
                for (int k = 0; k < 130; k++)   // 1.3 s: past the click at 1 s of the scale
                {
                    while (clock.NowNs < t0 + (k + 1) * 10_000_000L) Thread.Sleep(1);
                    cap2.Push(loud, 480, t0 + k * 10_000_000L);
                }
                Thread.Sleep(200);
                var got = new float[480 * 2];
                float max = 0;
                for (long f = 0; f <= local.LocalBuffer.LatestFrame; f++)
                {
                    if (local.LocalBuffer.CopyOut(f * 480, got, 0, 480) != 0) continue;
                    foreach (var v in got) { Assert.InRange(v, -1f, 1f); if (v > max) max = v; }
                }
                Assert.Equal(1f, max);   // 0.95 + 0.25 would be 1.2
            }
        }

        // ---- 7a/d: several local sinks on one source ----

        [Fact]
        public void SignalSearchIncludesAudioSentAfterSlowRoomDiscovery()
        {
            var b = new PcmFrameBuffer();
            const int frame = 260;
            var signal = new float[960];
            for (int i = 0; i < signal.Length; i++) signal[i] = Kit.Sig(i / 2, i % 2);
            b.WriteFloat(frame, 2_600_000_000L, signal, false);
            b.WriteSilence(frame + 70, 3_300_000_000L);

            Assert.Equal(frame * 480, Kit.FindStart(b));
            Assert.Equal(-1, Kit.FindStart(b, 0, 0, 96000));
            Kit.AssertSignal(b, frame * 480, 0, 480);
        }

        [Fact]
        public void SeveralLocalSinksGetTheSameSamplesAndAreControlledSeparately()
        {
            var net = Kit.Ports();
            var cap = new Kit.PushCapture();
            using (var src = new SourceNode(cap, new SourceOptions { Name = "multi", Codec = StreamCodec.Pcm }, net))
            using (var tv = SinkNode.Local(null))
            using (var jack = SinkNode.Local(null))
            using (var third = SinkNode.Local(null))
            using (var remote = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                tv.Name = "Телевизор"; tv.RoomId = 0xA1;
                jack.Name = "Колонки"; jack.RoomId = 0xB2;
                third.Name = "Третий"; third.RoomId = 0xC3;
                remote.RoomId = 0xD4; remote.Name = "Кухня";
                src.AttachLocal(tv);
                src.AttachLocal(jack);
                src.AttachLocal(tv);                         // the same one again: nothing happens
                src.AttachLocal(third);
                Assert.Equal(3, src.LocalSinks.Count);
                src.Start();
                remote.Start();
                Assert.True(Kit.WaitFor(() => src.SinkCount == 1 && remote.GetRooms().Count == 4, 4000), "four rooms expected");

                // the rooms: three local ones (the first keeps the id "local"), then the network one
                var sinks = src.GetSinks();
                Assert.Equal(4, sinks.Count);
                Assert.Equal<string>(["local", "local:000000b2", "local:000000c3"], sinks.Take(3).Select(s => s.Id).ToArray());
                Assert.All(sinks.Take(3), s => Assert.True(s.IsLocal && s.CanControl && s.CanTrim));
                Assert.Equal(new uint[] { 0xA1, 0xB2, 0xC3 }, sinks.Take(3).Select(s => s.RoomId).ToArray());
                Assert.Equal(3, remote.GetRooms().Count(r => r.IsLocal));
                Assert.Equal(4, tv.GetRooms().Count);
                Assert.True(tv.GetRooms().Single(r => r.IsSelf).RoomId == 0xA1);
                Assert.True(jack.GetRooms().Single(r => r.IsSelf).RoomId == 0xB2);

                Kit.Play(cap, 50);
                Thread.Sleep(200);
                long s1 = Kit.FindStart(tv.LocalBuffer), s2 = Kit.FindStart(jack.LocalBuffer), s3 = Kit.FindStart(third.LocalBuffer);
                Assert.True(s1 >= 0);
                Assert.Equal(s1, s2);
                Assert.Equal(s1, s3);
                Kit.AssertSignal(tv.LocalBuffer, s1, 0, 20000);
                Kit.AssertSignal(jack.LocalBuffer, s2, 0, 20000);   // the same samples, bit for bit
                Kit.AssertSignal(third.LocalBuffer, s3, 0, 20000);

                // each one is controlled alone: by id, by room id, by a sink of the group, by the other local sink
                Assert.True(src.SetSinkVolume("local:000000b2", 400, false));
                Assert.Equal(400, jack.VolumePermille);
                Assert.Equal(1000, tv.VolumePermille);
                Assert.Equal(1000, third.VolumePermille);
                Assert.True(src.SetSink(0xB2, 450, true, 120));
                Assert.True(jack.Muted && jack.TrimMs == 120 && jack.VolumePermille == 450);
                Assert.False(tv.Muted);
                Assert.Equal(0, tv.TrimMs);
                Assert.True(tv.SetRoom(0xC3, 200, false, -50));          // a local sink sets another local one
                Assert.Equal(200, third.VolumePermille);
                Assert.Equal(-50, third.TrimMs);
                Assert.Equal(450, jack.VolumePermille);
                Assert.True(remote.SetRoom(0xA1, 300, false, 200));      // …and so does a sink of another PC, through the network
                Assert.True(Kit.WaitFor(() => tv.VolumePermille == 300 && tv.TrimMs == 200, 3000));
                Assert.Equal(450, jack.VolumePermille);
                Assert.Equal(200, third.VolumePermille);
                Assert.True(Kit.WaitFor(() => remote.GetRooms().Single(r => r.RoomId == 0xA1).VolumePermille == 300, 3000));
                Assert.False(src.SetSinkVolume("local:00000999", 1, false));

                // detaching: this one gets nothing more, the others go on
                Assert.True(src.DetachLocal(jack));
                long latestJack = jack.LocalBuffer.LatestFrame;
                Assert.False(src.DetachLocal(jack));
                Assert.Equal(2, src.LocalSinks.Count);
                Assert.Equal<string>(["local", "local:000000c3"], src.GetSinks().Take(2).Select(s => s.Id).ToArray());
                Assert.False(src.SetSinkVolume("local:000000b2", 1, false));
                Assert.True(Kit.WaitFor(() => remote.GetRooms().Count == 3, 3000));
                long latestTv = tv.LocalBuffer.LatestFrame;
                // Observe at least 30 further frames on both live rooms, even on a busy runner.
                Assert.True(Kit.WaitFor(() => tv.LocalBuffer.LatestFrame >= latestTv + 30 &&
                    third.LocalBuffer.LatestFrame >= latestTv + 30, 3000));
                Assert.Equal(latestJack, jack.LocalBuffer.LatestFrame);
                src.AttachLocal(jack);                       // and it can be attached again
                Assert.Equal(3, src.LocalSinks.Count);
                Assert.Throws<ArgumentException>(() => src.AttachLocal(remote));
            }
        }

        // ---- 7b: several network sinks of one process ----

        [Fact]
        public void SeveralNetworkSinksInOneProcessAreSeparateRoomsAndShareTheCalibration()
        {
            var net = Kit.Ports();
            var cap = new Kit.PushCapture();
            var group = new SinkGroup();
            using (var src = new SourceNode(cap, new SourceOptions { Name = "pc", Codec = StreamCodec.Pcm }, net))
            using (var hdmi = SinkNode.Network(null, IPAddress.Loopback, net))
            using (var jack = SinkNode.Network(null, IPAddress.Loopback, net))
            using (var other = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                hdmi.Group = group; jack.Group = group;
                hdmi.RoomId = 11; hdmi.Name = "Телевизор";
                jack.RoomId = 22; jack.Name = "Колонки";
                other.RoomId = 33; other.Name = "Спальня";
                src.Start(); hdmi.Start(); jack.Start(); other.Start();
                Assert.True(Kit.WaitFor(() => src.SinkCount == 3 && other.GetRooms().Count == 3 && hdmi.GetRooms().Count == 3, 5000), "three rooms expected");
                Assert.True(Kit.WaitFor(() => hdmi.Clock.Valid && jack.Clock.Valid, 3000));

                Kit.Play(cap, 50);
                Thread.Sleep(200);
                Assert.True(hdmi.Packets > 20 && jack.Packets > 20 && other.Packets > 20);
                long s1 = Kit.FindStart(hdmi.Buffer), s2 = Kit.FindStart(jack.Buffer);
                Assert.True(s1 >= 0);
                Assert.Equal(s1, s2);
                Kit.AssertSignal(jack.Buffer, s2, 0, 20000);

                // separate controls from a third participant
                Assert.True(other.SetRoom(11, 500, false, 250));
                Assert.True(other.SetRoom(22, 800, true, -20));
                Assert.True(Kit.WaitFor(() => hdmi.VolumePermille == 500 && hdmi.TrimMs == 250 && jack.VolumePermille == 800 && jack.Muted && jack.TrimMs == -20, 3000));
                Assert.Equal(1000, other.VolumePermille);
                Assert.False(hdmi.Muted);

                // one calibration serves both: the second sink asks for the same delay without a test stream of its own
                var report = hdmi.Calibrate(800);
                Assert.Equal(report.RecommendedDelayMs, group.CalibratedDelayMs);
                Assert.True(Kit.WaitFor(() => src.FindSink(22)?.WantDelayMs == report.RecommendedDelayMs && src.FindSink(11)?.WantDelayMs == report.RecommendedDelayMs, 3000),
                    "the second output did not report the shared calibration");
                Assert.Equal(0, other.CalibratedDelayMs);
            }
        }

        // ---- 7c: the room trim up to ±300 ms, limited by what the delay leaves ----

        [Fact]
        public void TheTrimGoesToPlusMinus300ButNeverEarlierThanTheDelayAllows()
        {
            var net = Kit.Ports();
            using (var src = new SourceNode(new Kit.PushCapture(), new SourceOptions { Name = "trim", DelayAuto = false, DelayMs = 100 }, net))
            using (var local = SinkNode.Local(null))
            using (var remote = SinkNode.Network(null, IPAddress.Loopback, net))
            {
                var localLog = Kit.Capture(a => local.Log += a);
                var remoteLog = Kit.Capture(a => remote.Log += a);
                src.AttachLocal(local);
                src.Start();
                remote.Start();
                Assert.True(Kit.WaitFor(() => remote.SourceDelayMs == 100, 4000));

                local.TrimMs = 300;
                Assert.Equal(300, local.TrimMs);
                Assert.Equal(300, local.Playout.TrimMs);          // later is always possible
                local.TrimMs = 999;
                Assert.Equal(300, local.TrimMs);                  // the range

                // earlier than the delay lets: a sample cannot be played before it has arrived
                local.TrimMs = -300;
                Assert.Equal(-300, local.TrimMs);                 // what was asked for stays the room's value
                Assert.Equal(-70, local.Playout.TrimMs);          // 100 ms of delay minus 30 ms of headroom
                Assert.Equal(-70, local.EffectiveTrimMs);
                Assert.Equal(1, Kit.Count(localLog, "ограничена до -70"));
                local.TrimMs = -300;
                local.TrimMs = -280;
                Assert.Equal(1, Kit.Count(localLog, "ограничена до -70"));   // said once while it stays so
                local.TrimMs = -50;
                Assert.Equal(-50, local.Playout.TrimMs);          // within the margin: as asked

                // the network sink and the room list carry the whole range
                Assert.True(Kit.WaitFor(() => remote.GetRooms().Count == 2, 3000));
                Assert.True(remote.SetRoom(remote.RoomId, 1000, false, -300));
                Assert.Equal(-300, remote.TrimMs);
                Assert.Equal(-70, remote.Playout.TrimMs);
                Assert.True(Kit.WaitFor(() => src.FindSink(remote.RoomId)?.TrimMs == -300, 3000));
                Assert.True(remote.SetRoom(local.RoomId, 700, false, 300));
                Assert.True(Kit.WaitFor(() => local.TrimMs == 300, 3000));
                Assert.True(Kit.WaitFor(() => remote.GetRooms().First(r => r.RoomId == local.RoomId).TrimMs == 300, 3000));

                // a longer delay gives the room its earlier playing back
                src.ManualDelayMs = 400;
                Assert.True(Kit.WaitFor(() => remote.Playout.DelayMs == 400 && remote.Playout.TrimMs == -300, 4000), "the limit did not move with the delay");
                local.TrimMs = -300;
                Assert.True(Kit.WaitFor(() => local.Playout.DelayMs == 400 && local.Playout.TrimMs == -300, 4000));
                src.ManualDelayMs = 100;                           // and back: limited again, without a break
                Assert.True(Kit.WaitFor(() => remote.Playout.DelayMs == 100 && remote.Playout.TrimMs == -70, 4000));
                Assert.True(Kit.WaitFor(() => Kit.Count(remoteLog, "ограничена до -70") >= 1, 2000));
            }
        }
    }
}
