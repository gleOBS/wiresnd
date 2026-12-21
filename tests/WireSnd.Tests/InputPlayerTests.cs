using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using WireSnd.Core.Inputs;
using Xunit;

namespace WireSnd.Tests
{
    /// <summary>The queue, the resampler, the pacing and above all the re-check of the access rules.</summary>
    public class InputPlayerTests
    {
        const int Rate = 48000;
        const int Target = Rate / 4;   // the level a real-time stream is held at (12000 frames)

        static InputDevice Dev(string id = "mac:AA", string name = "Phone") => new InputDevice { Id = id, Name = name };

        /// <summary>A gate that lets "mac:AA" and "mac:BB" in.</summary>
        static InputGate OpenGate()
        {
            var g = new InputGate();
            g.Enabled = true;
            g.SetService(InputService.AirPlay, true);
            g.SetService(InputService.Dlna, true);
            g.SetRule("mac:AA", DeviceRule.Allowed);
            g.SetRule("mac:BB", DeviceRule.Allowed);
            return g;
        }

        static float[] Ramp(int frames, float scale = 0.9f)
        {
            var a = new float[frames * 2];
            for (int i = 0; i < frames; i++)
            {
                a[2 * i] = (float)Math.Sin(i * 0.0137) * scale;
                a[2 * i + 1] = (float)Math.Cos(i * 0.0071) * scale;
            }
            return a;
        }

        static float[] Const(int frames, float v)
        {
            var a = new float[frames * 2];
            for (int i = 0; i < a.Length; i++) a[i] = v;
            return a;
        }

        static float[] Render(InputPlayer p, int frames)
        {
            var b = new float[frames * 2];
            for (int i = 0; i < b.Length; i++) b[i] = 123f;   // proves that Render writes every sample
            p.Render(b, frames, 0);
            return b;
        }

        static bool AllZero(float[] a) { foreach (var x in a) if (x != 0f) return false; return true; }

        // ---- queue ----

        [Fact]
        public void What_is_written_is_read_back_bit_for_bit_at_48k()
        {
            var gate = OpenGate();
            using (var p = new InputPlayer(gate))
            {
                var s = p.Open(InputService.AirPlay, Dev());
                Assert.NotNull(s);
                var src = Ramp(Target);
                Assert.True(s.Write(src, Target, Rate));
                var got = Render(p, Target);
                Assert.Equal(src, got);
            }
        }

        [Fact]
        public void Chunked_writes_and_reads_keep_the_samples_exactly()
        {
            var gate = OpenGate();
            using (var p = new InputPlayer(gate))
            {
                var s = p.Open(InputService.AirPlay, Dev());
                var src = Ramp(Target);
                // three writes of different sizes: 5000 + 4000 + 3000 frames
                var chunk1 = new float[5000 * 2]; Array.Copy(src, 0, chunk1, 0, chunk1.Length);
                var chunk2 = new float[4000 * 2]; Array.Copy(src, 5000 * 2, chunk2, 0, chunk2.Length);
                var chunk3 = new float[3000 * 2]; Array.Copy(src, 9000 * 2, chunk3, 0, chunk3.Length);
                Assert.True(s.Write(chunk1, 5000, Rate));
                Assert.True(s.Write(chunk2, 4000, Rate));
                Assert.True(s.Write(chunk3, 3000, Rate));
                // while the queue is near its target level the rate correction stays below its threshold
                var got = new List<float>();
                for (int k = 0; k < 6; k++) got.AddRange(Render(p, 480));
                var expected = new float[got.Count];
                Array.Copy(src, expected, expected.Length);
                Assert.Equal(expected, got.ToArray());
            }
        }

        [Fact]
        public void An_empty_queue_gives_silence()
        {
            using (var p = new InputPlayer(OpenGate()))
            {
                Assert.True(AllZero(Render(p, 480)));             // no session at all
                var s = p.Open(InputService.AirPlay, Dev());
                Assert.True(AllZero(Render(p, 480)));             // session, nothing queued
                s.Write(Ramp(100), 100, Rate);                    // less than the pre-buffer: still silence
                Assert.True(AllZero(Render(p, 480)));
            }
        }

        // ---- resampling ----

        static int PositiveCrossings(float[] interleaved, int from, int to)
        {
            int n = 0;
            for (int i = from + 1; i < to; i++)
                if (interleaved[2 * (i - 1)] < 0 && interleaved[2 * i] >= 0) n++;
            return n;
        }

        [Fact]
        public void Rate_correction_does_not_allocate_when_the_render_block_grows()
        {
            var input = Const(Rate, 0.25f);
            var buffer = new float[8192 * 2];
            // As in HcTestKit, allow for one-off tiered JIT work. A fresh player on every
            // attempt ensures we still catch even a single allocation on the first large block.
            long allocated = long.MaxValue;
            for (int i = 0; i < 4 && allocated != 0; i++)
            {
                using var player = new InputPlayer(OpenGate());
                using var session = player.Open(InputService.AirPlay, Dev());
                Assert.True(session.Write(input, Rate, Rate));
                Array.Clear(buffer);
                player.Render(buffer, 480, 0);
                long before = GC.GetAllocatedBytesForCurrentThread();
                player.Render(buffer, 8192, 0);
                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.Equal(0.25f, buffer[buffer.Length - 1], 4);
            }
            Assert.Equal(0, allocated);
        }

        [Fact]
        public void Native_rate_audio_breaks_the_previous_resampler_history()
        {
            using var player = new InputPlayer(OpenGate());
            using var session = player.Open(InputService.Dlna, Dev());
            // The filter has not emitted the first block yet. It must not reappear after the native segment.
            Assert.True(session.Write(Const(16, 0.5f), 16, 44100));
            Assert.True(session.Write(Const(Target, 0), Target, Rate));
            Assert.True(session.Write(Const(240, 0), 240, 44100));
            Assert.True(AllZero(Render(player, Target + 100)));
        }

        [Fact]
        public void Rate_44100_is_resampled_to_48000_with_the_same_pitch_and_length()
        {
            using (var p = new InputPlayer(OpenGate()))
            {
                var s = p.Open(InputService.AirPlay, Dev());
                const int inRate = 44100;
                var tone = new float[inRate * 2];                  // one second of 1 kHz, both channels
                for (int i = 0; i < inRate; i++)
                    tone[2 * i] = tone[2 * i + 1] = (float)(0.5 * Math.Sin(2 * Math.PI * 1000.0 * i / inRate));
                for (int off = 0; off < inRate; off += 441)
                {
                    var c = new float[441 * 2];
                    Array.Copy(tone, off * 2, c, 0, c.Length);
                    Assert.True(s.Write(c, 441, inRate));
                }

                var got = Render(p, 60000);
                int last = 0;
                for (int i = got.Length / 2 - 1; i >= 0; i--)
                    if (Math.Abs(got[2 * i]) > 0.05f) { last = i; break; }
                Assert.InRange(last, 48000 - 400, 48000 + 100);    // one second at the new rate (the rate correction is ≤ 0.1 %)

                // pitch: positive-going zero crossings of the steady part, 1 kHz = one per 48 frames
                int from = 3000, to = 40000;
                int cycles = PositiveCrossings(got, from, to);
                double expected = (to - from) / 48.0;
                Assert.InRange(cycles, expected - 4, expected + 4);
                // same tone on the other channel
                Assert.Equal(got[2 * 20000], got[2 * 20000 + 1], 4);
                // level kept
                float peak = 0; for (int i = from; i < to; i++) peak = Math.Max(peak, Math.Abs(got[2 * i]));
                Assert.InRange(peak, 0.45f, 0.55f);
            }
        }

        // ---- the sender's clock: the correction stays within 0.1 % ----

        [Theory]
        [InlineData(0.0007)]
        [InlineData(-0.0007)]
        [InlineData(0.0)]
        public void A_sender_whose_clock_is_off_by_less_than_a_tenth_of_a_percent_never_runs_dry(double drift)
        {
            // virtual time, one thread: the reader takes 480 frames per step, the writer delivers 480·(1+drift)
            var gate = OpenGate();
            int dry = 0, steps = 0;
            long minQueueGuard = 0;
            var worker = new Thread(() =>
            {
                using (var p = new InputPlayer(gate))
                {
                    var s = p.Open(InputService.AirPlay, Dev());
                    s.Write(Const(Target, 0.3f), Target, Rate);
                    double credit = 0;
                    var block = Const(520, 0.3f);
                    for (steps = 0; steps < 120 * Rate / 480; steps++)   // two virtual minutes
                    {
                        credit += 480 * (1 + drift);
                        int n = (int)credit;
                        credit -= n;
                        if (n > 0) s.Write(block, n, Rate);
                        var got = Render(p, 480);
                        bool broken = false;
                        for (int i = 0; i < got.Length; i++) if (Math.Abs(got[i] - 0.3f) > 0.01f) { broken = true; break; }
                        if (broken) dry++;
                    }
                    minQueueGuard = 1;
                }
            });
            worker.IsBackground = true;
            worker.Start();
            Assert.True(worker.Join(60000), "the simulation hung (the writer was blocked on a full queue?)");
            Assert.Equal(1, minQueueGuard);
            Assert.Equal(0, dry);
        }

        // ---- pacing ----

        [Fact]
        public void A_writer_that_runs_ahead_is_held_back_until_the_reader_catches_up()
        {
            using (var p = new InputPlayer(OpenGate()))
            {
                var s = p.Open(InputService.AirPlay, Dev());
                const int frames = Rate * 4;   // more than the queue (three seconds) can take
                var big = Const(frames, 0.2f);
                var writer = Bg.Run(() => s.Write(big, frames, Rate));

                Assert.False(writer.Wait(300), "Write must block while the queue is full");

                var sw = Stopwatch.StartNew();
                while (!writer.IsCompleted && sw.ElapsedMilliseconds < 15000)
                {
                    Render(p, 480);
                    Thread.Sleep(0);
                }
                Assert.True(writer.IsCompleted);
                Assert.True(writer.Result);
            }
        }

        [Fact]
        public void A_blocked_writer_gets_false_when_the_session_is_closed()
        {
            using (var p = new InputPlayer(OpenGate()))
            {
                var s = p.Open(InputService.AirPlay, Dev());
                const int frames = Rate * 4;
                var big = Const(frames, 0.2f);
                var writer = Bg.Run(() => s.Write(big, frames, Rate));
                Assert.False(writer.Wait(300));
                s.Dispose();
                Assert.True(writer.Wait(3000), "Close must release a blocked writer");
                Assert.False(writer.Result);
                Assert.True(s.Closed);
                Assert.False(s.Write(Const(10, 0), 10, Rate));
            }
        }

        // ---- flush, volume ----

        [Theory]
        [InlineData(InputService.AirPlay, 44100)]
        [InlineData(InputService.Dlna, 48000)]
        public void A_packet_still_decoding_at_flush_cannot_enter_the_next_segment(InputService service, int rate)
        {
            using var player = new InputPlayer(OpenGate());
            using var session = player.Open(service, Dev());
            var stale = new InputSegment(session);
            session.Flush();
            var current = new InputSegment(session);
            Assert.True(stale.Write(Const(Target, 0.5f), Target, rate));
            Assert.True(current.Write(Const(Target, 0.25f), Target, Rate));
            var output = Render(player, 480);
            Assert.Equal(0.25f, output[200], 4);
            session.Dispose();
            Assert.False(stale.Write(Const(1, 1), 1, rate));
        }

        [Fact]
        public void Flush_discards_the_remainder_of_a_blocked_write_without_closing_the_session()
        {
            using var player = new InputPlayer(OpenGate());
            using var session = player.Open(InputService.AirPlay, Dev());
            var old = Const(Rate * 4, 0.5f);
            bool accepted = false;
            var writer = new Thread(() => accepted = session.Write(old, old.Length / 2, Rate)) { IsBackground = true };
            writer.Start();
            Assert.True(SpinWait.SpinUntil(() => (writer.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, 3000));
            session.Flush();
            Assert.True(writer.Join(3000));
            Assert.True(accepted);
            Assert.True(session.Write(Const(Target, 0.25f), Target, Rate));
            Assert.Equal(0.25f, Render(player, 480)[0], 3);
        }

        [Fact]
        public void Flush_drops_what_is_queued()
        {
            using (var p = new InputPlayer(OpenGate()))
            {
                var s = p.Open(InputService.AirPlay, Dev());
                s.Write(Const(Target, 0.5f), Target, Rate);
                Assert.False(AllZero(Render(p, 100)));            // playing
                s.Flush();
                Assert.True(AllZero(Render(p, 480)));
                // and the stream goes on afterwards
                s.Write(Const(Target, 0.25f), Target, Rate);
                var after = Render(p, 480);
                Assert.Equal(0.25f, after[0], 3);
                Assert.Equal(0.25f, after[after.Length - 1], 3);
            }
        }

        [Fact]
        public void Volume_changes_smoothly_and_is_clamped()
        {
            using (var p = new InputPlayer(OpenGate()))
            {
                var s = p.Open(InputService.AirPlay, Dev());
                s.Write(Const(Target, 1f), Target, Rate);
                s.SetVolume(0.5f);
                var got = Render(p, 2400);
                Assert.InRange(got[0], 0.99f, 1f);                    // starts where it was
                for (int i = 1; i < 2400; i++)
                {
                    Assert.True(got[2 * i] <= got[2 * (i - 1)] + 1e-6f, "monotonic ramp");
                    Assert.True(got[2 * (i - 1)] - got[2 * i] < 0.002f, "no jump");   // 1/1200 per frame
                }
                Assert.Equal(0.5f, got[2 * 2399], 3);

                s.SetVolume(float.NaN);                                // ignored
                s.SetVolume(7f);                                       // clamped to 1
                var up = Render(p, 2400);
                Assert.Equal(1f, up[2 * 2399], 3);
                s.SetVolume(-3f);                                      // clamped to 0
                var down = Render(p, 2400);
                Assert.Equal(0f, down[2 * 2399], 3);
            }
        }

        // ---- sessions ----

        [Fact]
        public void A_newer_session_replaces_the_older_one()
        {
            using (var p = new InputPlayer(OpenGate()))
            {
                int changes = 0;
                p.SessionChanged += () => Interlocked.Increment(ref changes);
                var a = p.Open(InputService.AirPlay, Dev("mac:AA", "A"));
                Assert.NotNull(a);
                Assert.True(a.Write(Const(1000, 0.4f), 1000, Rate));
                var b = p.Open(InputService.Dlna, Dev("mac:BB", "B"));
                Assert.NotNull(b);

                Assert.True(a.Closed);
                Assert.False(a.Write(Const(10, 0), 10, Rate));
                Assert.False(b.Closed);
                Assert.True(b.Write(Const(10, 0), 10, Rate));
                Assert.True(p.HasSession);
                var np = p.NowPlaying;
                Assert.Equal(InputService.Dlna, np.Service);
                Assert.Equal("mac:BB", np.Device.Id);
                Assert.True(np.Active);
                b.SetTitle("  Song  ");
                Assert.Equal("Song", p.NowPlaying.Title);

                a.Dispose();   // the old one going away must not drop the new one
                Assert.True(p.HasSession);
                Assert.False(b.Closed);
                Assert.True(changes >= 2);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void RevocationUsesTheIdentityAtOpenEvenIfDeviceDetailsChange(bool editNowPlaying)
        {
            var gate = OpenGate();
            using var player = new InputPlayer(gate);
            var sender = Dev();
            string original = sender.Id;
            using var session = player.Open(InputService.AirPlay, sender);
            Assert.NotNull(session);
            Assert.True(session.Write(Const(Target, 0.25f), Target, Rate));

            var editable = editNowPlaying ? player.NowPlaying.Device : sender;
            editable.Id = "mac:BB"; // another allowed sender
            gate.SetRule(original, DeviceRule.Blocked);

            Assert.True(session.Closed);
            Assert.False(session.Write(Const(1, 0.25f), 1, Rate));
            Assert.Null(player.NowPlaying);
            Assert.True(AllZero(Render(player, 480)));
        }

        [Fact]
        public void Open_is_refused_when_the_gate_says_no()
        {
            var gate = OpenGate();
            using (var p = new InputPlayer(gate))
            {
                Assert.Null(p.Open(InputService.AirPlay, Dev("mac:STRANGER")));    // OnlyAllowed, no rule
                Assert.Null(p.Open(InputService.Bluetooth, Dev("mac:AA")));        // service off
                Assert.Null(p.Open(InputService.AirPlay, null));
                Assert.Null(p.Open(InputService.AirPlay, new InputDevice { Id = "" }));
                gate.SetRule("mac:AA", DeviceRule.Blocked);
                Assert.Null(p.Open(InputService.AirPlay, Dev("mac:AA")));
                gate.SetRule("mac:AA", DeviceRule.Allowed);
                gate.Enabled = false;
                Assert.Null(p.Open(InputService.AirPlay, Dev("mac:AA")));
                Assert.False(p.HasSession);
                Assert.Null(p.NowPlaying);
            }
        }

        [Fact]
        public void Open_treats_a_throwing_gate_as_a_refusal()
        {
            using (var p = new InputPlayer(new ThrowingGate()))
                Assert.Null(p.Open(InputService.AirPlay, Dev()));
        }

        sealed class ThrowingGate : IInputGate
        {
            public bool IsAllowed(InputService service, InputDevice device) => throw new InvalidOperationException("boom");
            public event Action Changed { add { } remove { } }
        }

        // ---- the third line of defence: the rules changed during play ----

        public static IEnumerable<object[]> Revocations()
        {
            yield return new object[] { "block", (Action<InputGate>)(g => g.SetRule("mac:AA", DeviceRule.Blocked)) };
            yield return new object[] { "reset rule (only-allowed mode)", (Action<InputGate>)(g => g.SetRule("mac:AA", DeviceRule.None)) };
            yield return new object[] { "master off", (Action<InputGate>)(g => g.Enabled = false) };
            yield return new object[] { "service off", (Action<InputGate>)(g => g.SetService(InputService.AirPlay, false)) };
        }

        [Theory]
        [MemberData(nameof(Revocations))]
        public void A_revoked_session_goes_silent_at_once_and_its_Write_fails(string why, Action<InputGate> revoke)
        {
            var gate = OpenGate();
            using (var p = new InputPlayer(gate))
            {
                var s = p.Open(InputService.AirPlay, Dev());
                Assert.True(s.Write(Const(Target, 0.5f), Target, Rate));
                Assert.False(AllZero(Render(p, 100)));        // playing

                revoke(gate);

                Assert.True(s.Closed, why);
                Assert.True(AllZero(Render(p, 480)), why);      // not one more sample
                Assert.False(s.Write(Const(100, 0.5f), 100, Rate), why);
                Assert.False(p.HasSession, why);
            }
        }

        [Fact]
        public void A_change_that_keeps_the_device_allowed_keeps_the_session()
        {
            var gate = OpenGate();
            using (var p = new InputPlayer(gate))
            {
                var s = p.Open(InputService.AirPlay, Dev());
                gate.SetRule("mac:ZZ", DeviceRule.Blocked);
                gate.SetService(InputService.Bluetooth, true);
                Assert.False(s.Closed);
                Assert.True(s.Write(Const(10, 0.1f), 10, Rate));
            }
        }

        [Fact]
        public void CloseAll_and_CloseService_stop_the_right_sessions()
        {
            using (var p = new InputPlayer(OpenGate()))
            {
                var s = p.Open(InputService.AirPlay, Dev());
                p.CloseService(InputService.Dlna);
                Assert.False(s.Closed);
                p.CloseService(InputService.AirPlay);
                Assert.True(s.Closed);
                var t = p.Open(InputService.AirPlay, Dev());
                p.CloseAll();
                Assert.True(t.Closed);
                Assert.False(p.HasSession);
            }
        }

        // ---- arguments ----

        [Fact]
        public void Write_with_bad_arguments_is_a_failure_not_a_success()
        {
            using (var p = new InputPlayer(OpenGate()))
            {
                var s = p.Open(InputService.AirPlay, Dev());
                var ok = Const(100, 0.1f);
                Assert.False(s.Write(null, 10, Rate));
                Assert.False(s.Write(ok, -1, Rate));
                Assert.False(s.Write(ok, 101, Rate));                // more frames than the array holds
                Assert.False(s.Write(ok, int.MaxValue, Rate));       // would overflow frames * 2
                Assert.False(s.Write(ok, 10, 0));
                Assert.False(s.Write(ok, 10, 7999));
                Assert.False(s.Write(ok, 10, 384001));
                Assert.True(s.Write(ok, 0, Rate));                   // nothing to write is not an error
                Assert.True(s.Write(ok, 100, Rate));
                Assert.False(s.Closed);                              // bad arguments do not close by themselves
            }
        }

        // ---- Dispose ----

        [Fact]
        public void Dispose_closes_the_session_and_Open_returns_null_afterwards()
        {
            var gate = OpenGate();
            var p = new InputPlayer(gate);
            var s = p.Open(InputService.AirPlay, Dev());
            p.Dispose();
            Assert.True(s.Closed);
            Assert.Null(p.Open(InputService.AirPlay, Dev()));
            Assert.True(AllZero(Render(p, 480)));
            p.Dispose();   // twice is fine
            gate.SetRule("mac:AA", DeviceRule.Blocked);   // no longer subscribed, must not throw
        }

        [Fact]
        public void A_session_that_races_with_Dispose_never_survives_it()
        {
            for (int round = 0; round < 200; round++)
            {
                var gate = OpenGate();
                var p = new InputPlayer(gate);
                IInputSession got = null;
                var opener = Bg.Run(() => { for (int i = 0; i < 50; i++) { var x = p.Open(InputService.AirPlay, Dev()); if (x != null) got = x; } });
                Thread.Yield();
                p.Dispose();
                Assert.True(opener.Wait(10000));
                // whatever Open returned before or during Dispose is closed now; later Opens return null
                if (got != null) Assert.True(got.Closed);
                Assert.Null(p.Open(InputService.AirPlay, Dev()));
                Assert.False(p.HasSession);
            }
        }
    }
}
