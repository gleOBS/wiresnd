using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using WireSnd.Core.Audio;
using WireSnd.Core.Inputs;
using Xunit;

namespace WireSnd.Tests
{
    /// <summary>
    /// The runtime with fake receivers and a fake output, and a clock the test moves by hand. A service runs if
    /// and only if the rules say so; when it stops, its sound stops first.
    /// </summary>
    public class InputsRuntimeTests
    {
        static InputDevice Dev(string id = "mac:AA", string name = "Phone") => new InputDevice { Id = id, Name = name };

        sealed class FakeReceiver : IInputReceiver, IInputReceiverStatus
        {
            public string Detail = "";
            public bool DetailThrows;
            public string Status { get { if (DetailThrows) throw new InvalidOperationException("status"); return Detail; } }
            readonly Rig rig;
            public readonly string Name;
            public readonly IInputAudioSink Sink;
            public bool Started, Disposed;
            public bool SessionClosedAtDispose;
            public Exception FailOnStart;
            public Exception FailOnDispose;
            public IInputSession Session;
            public InputService Service { get; }
            public event Action<string> Log;

            public FakeReceiver(Rig rig, InputService service, string name, IInputAudioSink sink)
            {
                this.rig = rig; Service = service; Name = name; Sink = sink;
            }

            public void Say(string m) => Log?.Invoke(m);

            public void Start()
            {
                rig.Note("start:" + Service);
                if (FailOnStart != null) throw FailOnStart;
                Started = true;
                Interlocked.Increment(ref rig.Live[(int)Service]);
                int now = rig.Live[(int)Service];
                lock (rig.Order) rig.MaxLive[(int)Service] = Math.Max(rig.MaxLive[(int)Service], now);
            }

            public void Dispose()
            {
                if (Disposed) return;
                Disposed = true;
                SessionClosedAtDispose = Session != null && Session.Closed;
                rig.Note("dispose:" + Service + (Session != null && Session.Closed ? ":sound-closed" : ""));
                if (Started) Interlocked.Decrement(ref rig.Live[(int)Service]);
                if (FailOnDispose != null) throw FailOnDispose;
            }
        }

        sealed class FakeOutput : IAudioOutput
        {
            public string DeviceId => "fake";
            public bool Started, Disposed;
            public IRenderSource Source;
            public event Action<Exception> Failed;
            public void Start(IRenderSource source) { Started = true; Source = source; }
            public void Dispose() { Disposed = true; }
            public void Fail(Exception ex) => Failed?.Invoke(ex);
        }

        sealed class Rig : IDisposable
        {
            public readonly InputGate Gate = new InputGate();
            public readonly List<string> Order = new List<string>();
            public readonly List<string> Logs = new List<string>();
            public readonly List<FakeReceiver> Created = new List<FakeReceiver>();
            public readonly List<FakeOutput> Outputs = new List<FakeOutput>();
            public readonly int[] Live = new int[3];
            public readonly int[] MaxLive = new int[3];
            public readonly Dictionary<InputService, Exception> StartFailures = new Dictionary<InputService, Exception>();
            public readonly Dictionary<InputService, Exception> DisposeFailures = new Dictionary<InputService, Exception>();
            public Exception OpenFailure;
            public volatile bool ClockFails;
            public Action<string> OnLog;
            public DateTime Now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            public readonly InputsRuntime Rt;

            public Rig()
            {
                Rt = new InputsRuntime(Gate, OpenOutput, m => { lock (Logs) Logs.Add(m); OnLog?.Invoke(m); },
                    () => { if (ClockFails) throw new InvalidOperationException("clock"); lock (Order) return Now; });
            }

            IAudioOutput OpenOutput()
            {
                if (OpenFailure != null) throw OpenFailure;
                var o = new FakeOutput();
                lock (Outputs) Outputs.Add(o);
                return o;
            }

            public void Register(params InputService[] services)
            {
                foreach (var s in services)
                {
                    var service = s;
                    Rt.Register(service, (name, gate, sink) =>
                    {
                        var r = new FakeReceiver(this, service, name, sink);
                        StartFailures.TryGetValue(service, out r.FailOnStart);
                        DisposeFailures.TryGetValue(service, out r.FailOnDispose);
                        lock (Created) Created.Add(r);
                        return r;
                    });
                }
            }

            public void Note(string m) { lock (Order) Order.Add(m); }

            public void Advance(double seconds) { lock (Order) Now = Now.AddSeconds(seconds); }

            public List<FakeReceiver> Of(InputService s) { lock (Created) return Created.Where(r => r.Service == s).ToList(); }

            public FakeReceiver Live1(InputService s) => Of(s).LastOrDefault(r => r.Started && !r.Disposed);

            /// <summary>Master on, the given services on, the given mode.</summary>
            public void TurnOn(InputAccessMode mode, params InputService[] services)
            {
                Gate.Mode = mode;
                foreach (var s in services) Gate.SetService(s, true);
                Gate.Enabled = true;
            }

            public void Dispose() => Rt.Dispose();
        }

        // ---- who runs ----

        [Fact]
        public void A_service_that_is_switched_off_has_no_receiver()
        {
            using (var rig = new Rig())
            {
                rig.Register(InputService.AirPlay);
                rig.Gate.Mode = InputAccessMode.AllExceptBlocked;
                rig.Gate.Enabled = true;                          // master on, AirPlay still off
                rig.Rt.Apply();
                Assert.Empty(rig.Created);                        // not even created
                Assert.Equal("выключено", rig.Rt.StatusOf(InputService.AirPlay));

                rig.Gate.SetService(InputService.AirPlay, true);
                var r = rig.Live1(InputService.AirPlay);
                Assert.NotNull(r);
                Assert.Equal("работает", rig.Rt.StatusOf(InputService.AirPlay));

                rig.Gate.SetService(InputService.AirPlay, false);
                Assert.True(r.Disposed);
                Assert.Equal("выключено", rig.Rt.StatusOf(InputService.AirPlay));
                rig.Rt.Tick(); rig.Rt.Tick();
                Assert.Single(rig.Created);                       // not created again
            }
        }

        [Fact]
        public void Master_switch_off_stops_everything_and_closes_the_sound_before_the_receivers_go()
        {
            using (var rig = new Rig())
            {
                rig.Register(InputService.AirPlay, InputService.Dlna);
                rig.TurnOn(InputAccessMode.AllExceptBlocked, InputService.AirPlay, InputService.Dlna);
                var air = rig.Live1(InputService.AirPlay);
                var dlna = rig.Live1(InputService.Dlna);
                Assert.NotNull(air); Assert.NotNull(dlna);

                air.Session = air.Sink.Open(InputService.AirPlay, Dev("mac:AA", "iPhone"));
                Assert.NotNull(air.Session);
                Assert.True(air.Session.Write(new float[960], 480, 48000));

                rig.Gate.Enabled = false;

                Assert.True(air.Disposed);
                Assert.True(dlna.Disposed);
                Assert.True(air.SessionClosedAtDispose, "the sound must be closed before the receiver is disposed");
                Assert.True(air.Session.Closed);
                Assert.False(air.Session.Write(new float[960], 480, 48000));
                Assert.Null(rig.Rt.NowPlaying);
                Assert.Equal("выключено", rig.Rt.StatusOf(InputService.AirPlay));
                Assert.Contains("dispose:AirPlay:sound-closed", rig.Order);
            }
        }

        [Fact]
        public void Stopping_one_service_does_not_cut_the_sound_of_another()
        {
            using (var rig = new Rig())
            {
                rig.Register(InputService.AirPlay, InputService.Dlna);
                rig.TurnOn(InputAccessMode.AllExceptBlocked, InputService.AirPlay, InputService.Dlna);
                var dlna = rig.Live1(InputService.Dlna);
                var s = dlna.Sink.Open(InputService.Dlna, Dev());
                rig.Gate.SetService(InputService.AirPlay, false);
                Assert.False(s.Closed);
                Assert.Equal(InputService.Dlna, rig.Rt.NowPlaying.Service);
            }
        }

        [Fact]
        public void Only_allowed_mode_without_allowed_devices_starts_nothing()
        {
            using (var rig = new Rig())
            {
                rig.Register(InputService.AirPlay);
                rig.TurnOn(InputAccessMode.OnlyAllowed, InputService.AirPlay);
                rig.Rt.Apply();
                Assert.Empty(rig.Created);
                Assert.Equal("нет разрешённых устройств", rig.Rt.StatusOf(InputService.AirPlay));
                Assert.False(rig.Rt.PairingActive);

                rig.Gate.SetRule("mac:AA", DeviceRule.Allowed);           // the first allowed device starts it
                Assert.NotNull(rig.Live1(InputService.AirPlay));
                rig.Gate.SetRule("mac:AA", DeviceRule.None);              // the last one removed stops it
                Assert.Null(rig.Live1(InputService.AirPlay));
                Assert.Equal("нет разрешённых устройств", rig.Rt.StatusOf(InputService.AirPlay));
            }
        }

        [Fact]
        public void A_blocked_device_alone_does_not_start_the_receivers_in_the_strict_mode()
        {
            using (var rig = new Rig())
            {
                rig.Register(InputService.AirPlay);
                rig.TurnOn(InputAccessMode.OnlyAllowed, InputService.AirPlay);
                rig.Gate.SetRule("mac:AA", DeviceRule.Blocked);
                Assert.Empty(rig.Created);
            }
        }

        [Fact]
        public void Mode_switch_to_all_except_blocked_starts_and_back_stops()
        {
            using (var rig = new Rig())
            {
                rig.Register(InputService.AirPlay);
                rig.TurnOn(InputAccessMode.OnlyAllowed, InputService.AirPlay);
                Assert.Empty(rig.Created);
                rig.Gate.Mode = InputAccessMode.AllExceptBlocked;
                var r = rig.Live1(InputService.AirPlay);
                Assert.NotNull(r);
                var s = r.Sink.Open(InputService.AirPlay, Dev());
                rig.Gate.Mode = InputAccessMode.OnlyAllowed;
                Assert.True(s.Closed);
                Assert.True(r.Disposed);
            }
        }

        [Fact]
        public void A_service_without_a_factory_is_not_supported_and_listens_to_nothing()
        {
            using (var rig = new Rig())
            {
                rig.Register(InputService.AirPlay);
                rig.TurnOn(InputAccessMode.AllExceptBlocked, InputService.AirPlay, InputService.Bluetooth);
                Assert.Equal("не поддерживается", rig.Rt.StatusOf(InputService.Bluetooth));
                Assert.Equal(new[] { InputService.AirPlay }, rig.Rt.RegisteredServices.ToArray());
            }
        }

        // ---- the "add a device" window ----

        [Fact]
        public void In_the_pairing_window_the_receivers_run_but_nobody_unallowed_gets_in()
        {
            using (var rig = new Rig())
            {
                rig.Register(InputService.AirPlay);
                rig.TurnOn(InputAccessMode.OnlyAllowed, InputService.AirPlay);
                Assert.Empty(rig.Created);

                rig.Rt.StartPairing(TimeSpan.FromMinutes(2));
                Assert.True(rig.Rt.PairingActive);
                Assert.Equal(rig.Now.AddMinutes(2), rig.Rt.PairingEndsUtc);
                var r = rig.Live1(InputService.AirPlay);
                Assert.NotNull(r);                                                   // announced
                Assert.Equal("работает", rig.Rt.StatusOf(InputService.AirPlay));

                var session = r.Sink.Open(InputService.AirPlay, Dev("mac:NEW", "Galaxy"));
                Assert.Null(session);                                                // still refused
                Assert.False(rig.Gate.IsAllowed(InputService.AirPlay, Dev("mac:NEW", "Galaxy")));
                var seen = rig.Gate.GetDevices().Single(d => d.Id == "mac:NEW");     // but it is in the list
                Assert.Equal("Galaxy", seen.Name);
                Assert.False(seen.LastAllowed);
                Assert.Null(rig.Rt.NowPlaying);
            }
        }

        [Fact]
        public void Allowing_the_seen_device_keeps_the_receivers_running_after_the_window_closes()
        {
            using (var rig = new Rig())
            {
                rig.Register(InputService.AirPlay);
                rig.TurnOn(InputAccessMode.OnlyAllowed, InputService.AirPlay);
                rig.Rt.StartPairing(TimeSpan.FromMinutes(2));
                var r = rig.Live1(InputService.AirPlay);
                Assert.Null(r.Sink.Open(InputService.AirPlay, Dev("mac:NEW")));

                rig.Gate.SetRule("mac:NEW", DeviceRule.Allowed);                    // "Разрешить"
                rig.Advance(3 * 60);
                rig.Rt.Tick();
                Assert.False(rig.Rt.PairingActive);
                Assert.False(r.Disposed);
                Assert.Same(r, rig.Live1(InputService.AirPlay));
                Assert.Single(rig.Created);
                Assert.NotNull(r.Sink.Open(InputService.AirPlay, Dev("mac:NEW")));
            }
        }

        [Fact]
        public void The_window_ending_without_an_allowed_device_stops_the_receivers_again()
        {
            using (var rig = new Rig())
            {
                rig.Register(InputService.AirPlay);
                rig.TurnOn(InputAccessMode.OnlyAllowed, InputService.AirPlay);
                rig.Rt.StartPairing(TimeSpan.FromMinutes(2));
                var r = rig.Live1(InputService.AirPlay);
                rig.Advance(119);
                rig.Rt.Tick();
                Assert.False(r.Disposed);
                Assert.True(rig.Rt.PairingActive);
                rig.Advance(2);
                rig.Rt.Tick();
                Assert.True(r.Disposed);
                Assert.False(rig.Rt.PairingActive);
                Assert.Equal("нет разрешённых устройств", rig.Rt.StatusOf(InputService.AirPlay));
            }
        }

        [Fact]
        public void Closing_the_window_by_hand_and_switching_the_master_off_end_it()
        {
            using (var rig = new Rig())
            {
                rig.Register(InputService.AirPlay);
                rig.TurnOn(InputAccessMode.OnlyAllowed, InputService.AirPlay);
                rig.Rt.StartPairing(TimeSpan.FromMinutes(2));
                var r = rig.Live1(InputService.AirPlay);
                rig.Rt.StartPairing(TimeSpan.Zero);
                Assert.True(r.Disposed);

                rig.Rt.StartPairing(TimeSpan.FromMinutes(2));
                Assert.NotNull(rig.Live1(InputService.AirPlay));
                rig.Gate.Enabled = false;
                Assert.Null(rig.Live1(InputService.AirPlay));
                rig.Gate.Enabled = true;                           // the window did not survive the switch
                Assert.False(rig.Rt.PairingActive);
                Assert.Null(rig.Live1(InputService.AirPlay));
            }
        }

        [Fact]
        public void The_pairing_window_does_not_start_a_service_that_is_switched_off()
        {
            using (var rig = new Rig())
            {
                rig.Register(InputService.AirPlay, InputService.Dlna);
                rig.TurnOn(InputAccessMode.OnlyAllowed, InputService.AirPlay);   // Dlna off
                rig.Rt.StartPairing(TimeSpan.FromMinutes(2));
                Assert.NotNull(rig.Live1(InputService.AirPlay));
                Assert.Empty(rig.Of(InputService.Dlna));
            }
        }

        // ---- start errors ----

        [Fact]
        public void A_failing_start_shows_the_error_is_retried_with_growing_pauses_and_leaves_others_alone()
        {
            using (var rig = new Rig())
            {
                rig.StartFailures[InputService.AirPlay] = new IOException("порт 7000 занят");
                rig.Register(InputService.AirPlay, InputService.Dlna);
                rig.TurnOn(InputAccessMode.AllExceptBlocked, InputService.AirPlay, InputService.Dlna);

                Assert.Equal("ошибка: порт 7000 занят", rig.Rt.StatusOf(InputService.AirPlay));
                Assert.Single(rig.Of(InputService.AirPlay));
                Assert.True(rig.Of(InputService.AirPlay)[0].Disposed, "a receiver that failed to start is disposed: no sockets");
                Assert.Equal("работает", rig.Rt.StatusOf(InputService.Dlna));
                Assert.NotNull(rig.Live1(InputService.Dlna));

                rig.Advance(4); rig.Rt.Tick();
                Assert.Single(rig.Of(InputService.AirPlay));                 // too early: 5 s
                rig.Advance(1.1); rig.Rt.Tick();
                Assert.Equal(2, rig.Of(InputService.AirPlay).Count);         // second attempt, also fails
                rig.Advance(9); rig.Rt.Tick();
                Assert.Equal(2, rig.Of(InputService.AirPlay).Count);         // pause grew to 10 s
                rig.Advance(1.1); rig.Rt.Tick();
                Assert.Equal(3, rig.Of(InputService.AirPlay).Count);
                Assert.All(rig.Of(InputService.AirPlay), r => Assert.True(r.Disposed));

                // one line per distinct error, not one per attempt
                Assert.Equal(1, rig.Logs.Count(l => l.Contains("ошибка запуска")));

                // the port is free again: the next attempt works and the status turns to "работает"
                rig.StartFailures.Remove(InputService.AirPlay);
                rig.Advance(25); rig.Rt.Tick();
                Assert.Equal("работает", rig.Rt.StatusOf(InputService.AirPlay));
                Assert.NotNull(rig.Live1(InputService.AirPlay));
            }
        }

        [Fact]
        public void The_retry_pause_stops_growing_at_a_minute()
        {
            using (var rig = new Rig())
            {
                rig.StartFailures[InputService.Dlna] = new IOException("нет адаптера");
                rig.Register(InputService.Dlna);
                rig.TurnOn(InputAccessMode.AllExceptBlocked, InputService.Dlna);
                for (int i = 0; i < 8; i++) { rig.Advance(61); rig.Rt.Tick(); }   // always long enough: eight more attempts
                int attempts = rig.Of(InputService.Dlna).Count;
                Assert.Equal(9, attempts);
                rig.Advance(59); rig.Rt.Tick();
                Assert.Equal(attempts, rig.Of(InputService.Dlna).Count);          // 60 s is the longest wait
                rig.Advance(2); rig.Rt.Tick();
                Assert.Equal(attempts + 1, rig.Of(InputService.Dlna).Count);
            }
        }

        [Fact]
        public void A_factory_that_throws_is_an_error_too()
        {
            using (var rig = new Rig())
            {
                rig.Rt.Register(InputService.AirPlay, (n, g, s) => throw new InvalidOperationException("нет библиотеки"));
                rig.TurnOn(InputAccessMode.AllExceptBlocked, InputService.AirPlay);
                Assert.Equal("ошибка: нет библиотеки", rig.Rt.StatusOf(InputService.AirPlay));
                rig.Gate.SetService(InputService.AirPlay, false);          // switching off clears the error
                Assert.Equal("выключено", rig.Rt.StatusOf(InputService.AirPlay));
            }
        }

        // ---- the name ----

        [Fact]
        public void Changing_the_name_restarts_the_running_receivers_with_the_new_name()
        {
            using (var rig = new Rig())
            {
                rig.Rt.SpeakerName = "WireSnd PC";
                rig.Register(InputService.AirPlay, InputService.Dlna);
                rig.TurnOn(InputAccessMode.AllExceptBlocked, InputService.AirPlay);   // Dlna off
                var first = rig.Live1(InputService.AirPlay);
                Assert.Equal("WireSnd PC", first.Name);

                rig.Rt.SpeakerName = "Кухня";
                Assert.True(first.Disposed);
                var second = rig.Live1(InputService.AirPlay);
                Assert.NotNull(second);
                Assert.NotSame(first, second);
                Assert.Equal("Кухня", second.Name);
                Assert.Equal("Кухня", rig.Rt.SpeakerName);

                rig.Rt.SpeakerName = "Кухня";                  // same: nothing happens
                rig.Rt.SpeakerName = "   ";                    // empty: ignored
                Assert.Same(second, rig.Live1(InputService.AirPlay));
                Assert.Equal(2, rig.Of(InputService.AirPlay).Count);
                Assert.Empty(rig.Of(InputService.Dlna));
            }
        }

        [Fact]
        public void A_restart_for_the_name_closes_the_sound_of_that_service_first()
        {
            using (var rig = new Rig())
            {
                rig.Register(InputService.AirPlay);
                rig.TurnOn(InputAccessMode.AllExceptBlocked, InputService.AirPlay);
                var r = rig.Live1(InputService.AirPlay);
                r.Session = r.Sink.Open(InputService.AirPlay, Dev());
                rig.Rt.SpeakerName = "Новое имя";
                Assert.True(r.SessionClosedAtDispose);
            }
        }

        [Fact]
        public void Receiver_log_lines_reach_the_log()
        {
            using (var rig = new Rig())
            {
                rig.Register(InputService.AirPlay);
                rig.TurnOn(InputAccessMode.AllExceptBlocked, InputService.AirPlay);
                rig.Live1(InputService.AirPlay).Say("клиент подключился");
                Assert.Contains(rig.Logs, l => l.Contains("AirPlay") && l.Contains("клиент подключился"));
            }
        }

        // ---- the output ----

        [Fact]
        public void The_output_opens_with_the_first_session_and_closes_after_ten_seconds_of_silence()
        {
            using (var rig = new Rig())
            {
                rig.Register(InputService.AirPlay);
                rig.TurnOn(InputAccessMode.AllExceptBlocked, InputService.AirPlay);
                rig.Rt.Tick();
                Assert.Empty(rig.Outputs);                                  // nothing plays: no output yet

                var r = rig.Live1(InputService.AirPlay);
                var s = r.Sink.Open(InputService.AirPlay, Dev("mac:AA", "iPhone"));
                s.SetTitle("Song");
                Assert.Single(rig.Outputs);
                Assert.True(rig.Outputs[0].Started);
                Assert.NotNull(rig.Outputs[0].Source);

                // what the receiver writes comes out of the output's source
                var tone = new float[12000 * 2];
                for (int i = 0; i < tone.Length; i++) tone[i] = 0.5f;
                Assert.True(s.Write(tone, 12000, 48000));
                var got = new float[480 * 2];
                rig.Outputs[0].Source.Render(got, 480, 0);
                Assert.Equal(0.5f, got[0], 3);

                s.Dispose();
                rig.Advance(9); rig.Rt.Tick();
                Assert.False(rig.Outputs[0].Disposed);
                rig.Advance(2); rig.Rt.Tick();
                Assert.True(rig.Outputs[0].Disposed);

                var s2 = r.Sink.Open(InputService.AirPlay, Dev());          // the next song opens a new output
                Assert.Equal(2, rig.Outputs.Count);
                Assert.True(rig.Outputs[1].Started);
                Assert.NotNull(s2);
            }
        }

        [Fact]
        public void A_session_in_between_keeps_the_output_open()
        {
            using (var rig = new Rig())
            {
                rig.Register(InputService.AirPlay);
                rig.TurnOn(InputAccessMode.AllExceptBlocked, InputService.AirPlay);
                var r = rig.Live1(InputService.AirPlay);
                r.Sink.Open(InputService.AirPlay, Dev()).Dispose();
                rig.Advance(8); rig.Rt.Tick();
                var s = r.Sink.Open(InputService.AirPlay, Dev());
                rig.Advance(8); rig.Rt.Tick();
                s.Dispose();
                rig.Advance(8); rig.Rt.Tick();
                Assert.Single(rig.Outputs);
                Assert.False(rig.Outputs[0].Disposed);                         // the idle count started over
            }
        }

        [Fact]
        public void An_output_failure_closes_it_and_retries_after_a_few_seconds_with_one_log_line()
        {
            using (var rig = new Rig())
            {
                rig.Register(InputService.AirPlay);
                rig.TurnOn(InputAccessMode.AllExceptBlocked, InputService.AirPlay);
                var r = rig.Live1(InputService.AirPlay);
                var s = r.Sink.Open(InputService.AirPlay, Dev());
                var o1 = rig.Outputs[0];

                o1.Fail(new IOException("устройство отключено"));
                rig.Rt.Tick();
                Assert.True(o1.Disposed);
                Assert.Single(rig.Outputs);                                    // not at once
                rig.Advance(3); rig.Rt.Tick();
                Assert.Single(rig.Outputs);
                rig.Advance(2.5); rig.Rt.Tick();
                Assert.Equal(2, rig.Outputs.Count);                            // after five seconds
                Assert.False(s.Closed);                                        // the session itself is fine

                rig.Outputs[1].Fail(new IOException("устройство отключено"));  // the same failure again, soon
                rig.Rt.Tick();
                rig.Advance(6); rig.Rt.Tick();
                Assert.Equal(3, rig.Outputs.Count);
                Assert.Equal(1, rig.Logs.Count(l => l.Contains("устройство отключено")));
            }
        }

        [Fact]
        public void An_output_that_cannot_be_opened_is_retried_and_logged_once()
        {
            using (var rig = new Rig())
            {
                rig.OpenFailure = new InvalidOperationException("нет устройства вывода");
                rig.Register(InputService.AirPlay);
                rig.TurnOn(InputAccessMode.AllExceptBlocked, InputService.AirPlay);
                var r = rig.Live1(InputService.AirPlay);
                var s = r.Sink.Open(InputService.AirPlay, Dev());
                Assert.NotNull(s);
                for (int i = 0; i < 5; i++) { rig.Advance(6); rig.Rt.Tick(); }
                Assert.Equal(1, rig.Logs.Count(l => l.Contains("нет устройства вывода")));
                rig.OpenFailure = null;
                rig.Advance(6); rig.Rt.Tick();
                Assert.Single(rig.Outputs);
            }
        }

        [Fact]
        public void RestartOutput_replaces_only_the_output()
        {
            using (var rig = new Rig())
            {
                rig.Register(InputService.AirPlay);
                rig.TurnOn(InputAccessMode.AllExceptBlocked, InputService.AirPlay);
                var r = rig.Live1(InputService.AirPlay);
                var s = r.Sink.Open(InputService.AirPlay, Dev());
                var o1 = rig.Outputs[0];

                rig.Rt.RestartOutput();
                Assert.True(o1.Disposed);
                Assert.Equal(2, rig.Outputs.Count);
                Assert.False(r.Disposed);
                Assert.False(s.Closed);
                Assert.Single(rig.Created);
            }
        }

        // ---- the end ----

        [Fact]
        public void Dispose_closes_the_sound_then_every_receiver_then_the_output()
        {
            var rig = new Rig();
            rig.Register(InputService.AirPlay, InputService.Dlna);
            rig.TurnOn(InputAccessMode.AllExceptBlocked, InputService.AirPlay, InputService.Dlna);
            var air = rig.Live1(InputService.AirPlay);
            var dlna = rig.Live1(InputService.Dlna);
            air.Session = air.Sink.Open(InputService.AirPlay, Dev());
            var o = rig.Outputs.Single();

            rig.Rt.Dispose();

            Assert.True(air.Disposed); Assert.True(dlna.Disposed);
            Assert.True(air.SessionClosedAtDispose);
            Assert.True(o.Disposed);
            Assert.Equal(0, rig.Live[(int)InputService.AirPlay] + rig.Live[(int)InputService.Dlna]);

            rig.Rt.Tick(); rig.Rt.Apply();                             // nothing comes back to life
            rig.Gate.SetService(InputService.Bluetooth, true);
            rig.Gate.Mode = InputAccessMode.AllExceptBlocked;
            Assert.Equal(2, rig.Created.Count);
            Assert.Single(rig.Outputs);
            Assert.Null(air.Sink.Open(InputService.AirPlay, Dev()));
            rig.Rt.Dispose();                                          // twice is fine
        }

        [Fact]
        public void Dispose_with_a_start_pending_error_leaves_nothing()
        {
            var rig = new Rig();
            rig.StartFailures[InputService.AirPlay] = new IOException("занят");
            rig.Register(InputService.AirPlay);
            rig.TurnOn(InputAccessMode.AllExceptBlocked, InputService.AirPlay);
            rig.Rt.Dispose();
            rig.Advance(100);
            rig.Rt.Tick();
            Assert.Single(rig.Created);
        }

        // ---- threads ----

        [Fact]
        public void Changes_from_many_threads_end_in_the_state_the_rules_ask_for_and_never_run_two_receivers_of_one_service()
        {
            var rig = new Rig();
            try
            {
                rig.Register(InputService.AirPlay, InputService.Dlna);
                var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
                var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(700));
                var tasks = new List<Bg<bool>>();
                for (int t = 0; t < 4; t++)
                {
                    int seed = t;
                    tasks.Add(Bg.Run(() =>
                    {
                        try
                        {
                            var rnd = new Random(seed);
                            while (!stop.IsCancellationRequested)
                            {
                                switch (rnd.Next(7))
                                {
                                    case 0: rig.Gate.Enabled = rnd.Next(2) == 0; break;
                                    case 1: rig.Gate.SetService((InputService)rnd.Next(0, 2), rnd.Next(2) == 0); break;
                                    case 2: rig.Gate.Mode = (InputAccessMode)rnd.Next(0, 2); break;
                                    case 3: rig.Gate.SetRule("mac:" + rnd.Next(0, 3), (DeviceRule)rnd.Next(0, 3)); break;
                                    case 4: rig.Rt.SpeakerName = "n" + rnd.Next(0, 3); break;
                                    case 5: rig.Rt.Tick(); break;
                                    default:
                                        {
                                            var r = rig.Live1((InputService)rnd.Next(0, 2));
                                            r?.Sink.Open(r.Service, Dev("mac:" + rnd.Next(0, 3)))?.Dispose();
                                            break;
                                        }
                                }
                            }
                        }
                        catch (Exception e) { errors.Enqueue(e); }
                    }));
                }
                Assert.True(Bg.WaitAll(tasks, 30000));
                Assert.Empty(errors);

                // settle on a known state and check it
                rig.Gate.Enabled = true;
                rig.Gate.Mode = InputAccessMode.AllExceptBlocked;
                rig.Gate.SetService(InputService.AirPlay, true);
                rig.Gate.SetService(InputService.Dlna, false);
                rig.Rt.Apply();
                Assert.NotNull(rig.Live1(InputService.AirPlay));
                Assert.Null(rig.Live1(InputService.Dlna));
                Assert.Equal(1, rig.Live[(int)InputService.AirPlay]);
                Assert.Equal(0, rig.Live[(int)InputService.Dlna]);
                Assert.True(rig.MaxLive[(int)InputService.AirPlay] <= 1);
                Assert.True(rig.MaxLive[(int)InputService.Dlna] <= 1);
            }
            finally { rig.Dispose(); }
            Assert.Equal(0, rig.Live[(int)InputService.AirPlay]);
        }

        // ---- Dispose and a failing pass must not leave anything alive ----

        [Fact]
        public void Dispose_stops_every_receiver_closes_the_sound_first_and_survives_a_receiver_that_throws()
        {
            var rig = new Rig();
            rig.DisposeFailures[InputService.AirPlay] = new InvalidOperationException("boom in AirPlay Dispose");
            rig.Register(InputService.AirPlay, InputService.Dlna);
            rig.TurnOn(InputAccessMode.AllExceptBlocked, InputService.AirPlay, InputService.Dlna);
            var air = rig.Live1(InputService.AirPlay);
            var dlna = rig.Live1(InputService.Dlna);
            air.Session = air.Sink.Open(InputService.AirPlay, Dev("mac:AA", "iPhone"));
            Assert.NotNull(air.Session);

            rig.Rt.Dispose();                                  // must not throw

            Assert.True(air.Disposed);                         // it was tried …
            Assert.True(dlna.Disposed);                        // … and the next one was stopped all the same
            Assert.True(air.SessionClosedAtDispose, "the sound is closed before the receiver is disposed");
            Assert.True(air.Session.Closed);
            Assert.Equal(0, rig.Live[(int)InputService.Dlna]);
            lock (rig.Logs) Assert.Contains(rig.Logs, l => l.Contains("boom in AirPlay Dispose"));
        }

        [Fact]
        public void Dispose_called_from_the_runner_thread_returns_with_everything_stopped()
        {
            // Dispose from a log callback while the runner itself is busy (it cannot wait for itself): the sweep
            // over the slots must stop the other receivers before Dispose returns, not when the pass unwinds.
            var rig = new Rig();
            rig.Register(InputService.AirPlay, InputService.Dlna);
            rig.TurnOn(InputAccessMode.AllExceptBlocked, InputService.AirPlay, InputService.Dlna);
            var air = rig.Live1(InputService.AirPlay);
            var dlna = rig.Live1(InputService.Dlna);
            dlna.Session = dlna.Sink.Open(InputService.Dlna, Dev("mac:BB", "Tablet"));
            bool done = false, dlnaStoppedWhenDisposeReturned = false, soundClosedWhenDisposeReturned = false;
            rig.OnLog = m =>
            {
                if (done || !m.Contains("остановлен") || !m.Contains("AirPlay")) return;
                done = true;
                rig.Rt.Dispose();
                dlnaStoppedWhenDisposeReturned = dlna.Disposed;
                soundClosedWhenDisposeReturned = dlna.Session.Closed;
            };

            rig.Rt.SpeakerName = "Another name";               // restarts AirPlay: its "stopped" line triggers the callback

            Assert.True(done);
            Assert.True(dlnaStoppedWhenDisposeReturned, "Dispose returned while another receiver was still alive");
            Assert.True(soundClosedWhenDisposeReturned);
            Assert.True(air.Disposed);
            Assert.Equal(0, rig.Live[(int)InputService.AirPlay]);
            Assert.Equal(0, rig.Live[(int)InputService.Dlna]);
        }

        [Fact]
        public void A_failing_pass_does_not_keep_a_receiver_running_and_the_next_Tick_repeats_it()
        {
            using (var rig = new Rig())
            {
                rig.Register(InputService.AirPlay);
                rig.TurnOn(InputAccessMode.AllExceptBlocked, InputService.AirPlay);
                var first = rig.Live1(InputService.AirPlay);
                Assert.NotNull(first);

                rig.ClockFails = true;                         // the pass cannot even read the time
                rig.Gate.Enabled = false;
                Assert.True(first.Disposed, "master off must stop the receiver although the pass has trouble");

                rig.Gate.Enabled = true;                       // wanted again, but nothing may start without a clock …
                Assert.Null(rig.Live1(InputService.AirPlay));
                rig.Rt.Tick();
                Assert.Null(rig.Live1(InputService.AirPlay));

                rig.ClockFails = false;                        // … and the very next Tick applies what was left undone
                rig.Rt.Tick();
                Assert.NotNull(rig.Live1(InputService.AirPlay));
                Assert.Equal("работает", rig.Rt.StatusOf(InputService.AirPlay));
            }
        }

        [Fact]
        public void Status_shows_the_optional_detail_of_the_receiver_and_survives_a_failing_one()
        {
            using (var rig = new Rig())
            {
                rig.Register(InputService.AirPlay);
                rig.TurnOn(InputAccessMode.AllExceptBlocked, InputService.AirPlay);
                var r = rig.Live1(InputService.AirPlay);
                Assert.Equal("работает", rig.Rt.StatusOf(InputService.AirPlay));          // no detail: unchanged

                r.Detail = "подключено 1";
                Assert.Equal("работает · подключено 1", rig.Rt.StatusOf(InputService.AirPlay));

                r.DetailThrows = true;                                                   // never an exception to the UI
                Assert.Equal("работает", rig.Rt.StatusOf(InputService.AirPlay));

                rig.Gate.SetService(InputService.AirPlay, false);                        // the detail is only for a running service
                Assert.Equal("выключено", rig.Rt.StatusOf(InputService.AirPlay));
            }
        }

        [Fact]
        public void LateFailureFromRetiredOutputCannotMaskCurrentFailure()
        {
            using (var rig = new Rig())
            {
                rig.Register(InputService.AirPlay);
                rig.TurnOn(InputAccessMode.AllExceptBlocked, InputService.AirPlay);
                var session = rig.Live1(InputService.AirPlay).Sink.Open(InputService.AirPlay, Dev());
                var retired = rig.Outputs.Single();
                rig.Rt.RestartOutput();
                var current = rig.Outputs.Last();
                current.Fail(new IOException("current failure"));
                retired.Fail(new IOException("late failure"));
                rig.Rt.Tick();
                Assert.True(current.Disposed);
                Assert.Contains(rig.Logs, l => l.Contains("current failure"));
                Assert.DoesNotContain(rig.Logs, l => l.Contains("late failure"));
                rig.Advance(6);
                rig.Rt.Tick();
                Assert.Equal(3, rig.Outputs.Count);
                Assert.False(session.Closed);
            }
        }
    }
}
