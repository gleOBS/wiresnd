using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using WireSnd.Core.Inputs;
using Xunit;

namespace WireSnd.Tests
{
    /// <summary>
    /// Who gets a Bluetooth connection (BluetoothPeerSet): nobody unless the gate says yes right now, a revocation
    /// closes at once, a drop is retried with growing pauses, Dispose closes everything. No WinRT here.
    /// </summary>
    public class BluetoothTests
    {
        const string A = "bt:AABBCCDDEEFF", B = "bt:112233445566";

        sealed class Rig
        {
            public readonly InputGate Gate = new InputGate();
            public DateTime Now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            public readonly BluetoothPeerSet Set;
            public readonly List<BluetoothCommand> Opened = new List<BluetoothCommand>();   // every Open ever returned
            public Func<InputDevice, bool> Override;

            public Rig(InputAccessMode mode = InputAccessMode.OnlyAllowed)
            {
                Gate.Mode = mode;
                Gate.SetService(InputService.Bluetooth, true);
                Gate.Enabled = true;
                Set = new BluetoothPeerSet(d => Override != null ? Override(d) : Gate.IsAllowed(InputService.Bluetooth, d), () => Now);
            }

            public List<BluetoothCommand> Track(IReadOnlyList<BluetoothCommand> cmds)
            {
                var l = cmds.ToList();
                Opened.AddRange(l.Where(c => c.Kind == BluetoothCommandKind.Open));
                return l;
            }

            public List<BluetoothCommand> Appear(string id, string name = "Phone") => Track(Set.PeerAppeared(id, name));
            public List<BluetoothCommand> Rules() => Track(Set.RulesChanged());
            public List<BluetoothCommand> Tick() => Track(Set.Tick());
            public List<BluetoothCommand> Lost(string id, long attempt, string reason = null) => Track(Set.ConnectionLost(id, attempt, reason));
            public void Advance(double s) => Now = Now.AddSeconds(s);
            public string StateOf(string id) => Set.Snapshot().First(p => p.Id == id).State;
        }

        static BluetoothCommand Only(List<BluetoothCommand> l, BluetoothCommandKind kind)
        {
            var m = l.Where(c => c.Kind == kind).ToList();
            Assert.Single(m);
            return m[0];
        }

        // ---- who gets a connection ----

        [Fact]
        public void A_device_that_is_not_allowed_gets_no_connection_and_shows_up_as_seen()
        {
            var rig = new Rig();
            var cmds = rig.Appear(A, "Pixel");
            Assert.Empty(cmds);
            Assert.Equal("заблокировано", rig.StateOf(A));
            // the gate has registered it: this is how the user finds it in the list and allows it
            var known = rig.Gate.GetDevices().Single(d => d.Id == A);
            Assert.Equal("Pixel", known.Name);
            Assert.False(known.LastAllowed);
            Assert.Equal(InputService.Bluetooth, known.LastService);
            // and it stays closed on every later pass
            rig.Advance(120);
            Assert.Empty(rig.Tick());
            Assert.Empty(rig.Rules());
            Assert.Empty(rig.Opened);
        }

        [Fact]
        public void An_allowed_device_is_opened_once()
        {
            var rig = new Rig();
            rig.Gate.SetRule(A, DeviceRule.Allowed);
            var cmds = rig.Appear(A);
            var open = Only(cmds, BluetoothCommandKind.Open);
            Assert.Equal(A, open.Id);
            Assert.Equal("ожидает", rig.StateOf(A));
            Assert.Empty(rig.Appear(A, "Phone renamed"));      // a second notice does not open a second connection
            Assert.Empty(rig.Rules());
            Assert.True(rig.Set.ConnectionOpened(A, open.Attempt));
            Assert.Equal("подключено", rig.StateOf(A));
            Assert.Equal(1, rig.Set.ConnectedCount);
        }

        [Fact]
        public void Everything_is_off_when_the_master_switch_or_the_service_is_off()
        {
            var rig = new Rig(InputAccessMode.AllExceptBlocked);
            rig.Gate.Enabled = false;
            Assert.Empty(rig.Appear(A));
            rig.Gate.Enabled = true;
            rig.Gate.SetService(InputService.Bluetooth, false);
            Assert.Empty(rig.Rules());
            rig.Gate.SetService(InputService.Bluetooth, true);
            Assert.Single(rig.Rules());                         // now it opens: the mode lets everyone in
        }

        [Fact]
        public void A_blocked_device_is_never_opened_even_in_the_open_mode()
        {
            var rig = new Rig(InputAccessMode.AllExceptBlocked);
            rig.Gate.SetRule(A, DeviceRule.Blocked);
            Assert.Empty(rig.Appear(A));
            Assert.Single(rig.Appear(B));
            Assert.Equal("заблокировано", rig.StateOf(A));
        }

        [Fact]
        public void Allowing_a_device_later_opens_it_at_once()
        {
            var rig = new Rig();
            Assert.Empty(rig.Appear(A));
            rig.Gate.SetRule(A, DeviceRule.Allowed);
            var open = Only(rig.Rules(), BluetoothCommandKind.Open);
            Assert.Equal(A, open.Id);
            Assert.Equal("ожидает", rig.StateOf(A));
        }

        [Fact]
        public void Revoking_closes_the_connection_immediately_and_it_stays_closed()
        {
            var rig = new Rig();
            rig.Gate.SetRule(A, DeviceRule.Allowed);
            rig.Gate.SetRule(B, DeviceRule.Allowed);
            var a = Only(rig.Appear(A), BluetoothCommandKind.Open);
            var b = Only(rig.Appear(B), BluetoothCommandKind.Open);
            Assert.True(rig.Set.ConnectionOpened(A, a.Attempt));
            Assert.True(rig.Set.ConnectionOpened(B, b.Attempt));

            rig.Gate.SetRule(A, DeviceRule.Blocked);
            var close = Only(rig.Rules(), BluetoothCommandKind.Close);   // only A; B is untouched
            Assert.Equal(A, close.Id);
            Assert.Equal(a.Attempt, close.Attempt);
            Assert.Equal("заблокировано", rig.StateOf(A));
            Assert.Equal("подключено", rig.StateOf(B));

            rig.Advance(600);
            Assert.DoesNotContain(rig.Tick(), c => c.Id == A);
            // the drop that follows the close is stale and must not schedule a retry
            Assert.Empty(rig.Lost(A, a.Attempt));
            rig.Advance(600);
            Assert.Empty(rig.Tick());
        }

        [Fact]
        public void Revoking_while_the_connection_is_still_opening_closes_it_and_the_late_result_is_refused()
        {
            var rig = new Rig();
            rig.Gate.SetRule(A, DeviceRule.Allowed);
            var open = Only(rig.Appear(A), BluetoothCommandKind.Open);
            rig.Gate.SetRule(A, DeviceRule.None);                // OnlyAllowed: no longer allowed
            var close = Only(rig.Rules(), BluetoothCommandKind.Close);
            Assert.Equal(open.Attempt, close.Attempt);
            Assert.False(rig.Set.ConnectionOpened(A, open.Attempt), "a revoked connection that finished opening must be closed by the caller");
            Assert.Equal(0, rig.Set.ConnectedCount);
        }

        [Fact]
        public void Switching_the_service_off_closes_everyone()
        {
            var rig = new Rig(InputAccessMode.AllExceptBlocked);
            var a = Only(rig.Appear(A), BluetoothCommandKind.Open);
            var b = Only(rig.Appear(B), BluetoothCommandKind.Open);
            rig.Set.ConnectionOpened(A, a.Attempt);
            rig.Gate.SetService(InputService.Bluetooth, false);
            var cmds = rig.Rules();
            Assert.Equal(2, cmds.Count(c => c.Kind == BluetoothCommandKind.Close));
            Assert.Equal(0, rig.Set.ConnectedCount);
            Assert.All(rig.Set.Snapshot(), p => Assert.Equal("заблокировано", p.State));
        }

        [Fact]
        public void A_device_that_is_unpaired_is_closed_and_forgotten()
        {
            var rig = new Rig();
            rig.Gate.SetRule(A, DeviceRule.Allowed);
            var open = Only(rig.Appear(A), BluetoothCommandKind.Open);
            rig.Set.ConnectionOpened(A, open.Attempt);
            var close = Only(Collect(rig.Set.PeerGone(A)), BluetoothCommandKind.Close);
            Assert.Equal(A, close.Id);
            Assert.Empty(rig.Set.Snapshot());
            Assert.Empty(Collect(rig.Set.PeerGone(A)));
        }

        static List<BluetoothCommand> Collect(IReadOnlyList<BluetoothCommand> c) => c.ToList();

        // ---- fail-closed ----

        [Fact]
        public void A_gate_that_throws_means_no()
        {
            var rig = new Rig();
            rig.Override = d => throw new InvalidOperationException("gate broke");
            Assert.Empty(rig.Appear(A));
            Assert.Equal("заблокировано", rig.StateOf(A));
            Assert.Empty(rig.Rules());
            Assert.Empty(rig.Opened);
        }

        [Fact]
        public void A_gate_that_starts_throwing_closes_what_is_open()
        {
            var rig = new Rig();
            rig.Gate.SetRule(A, DeviceRule.Allowed);
            var open = Only(rig.Appear(A), BluetoothCommandKind.Open);
            rig.Set.ConnectionOpened(A, open.Attempt);
            rig.Override = d => throw new InvalidOperationException("gate broke");
            var close = Only(rig.Rules(), BluetoothCommandKind.Close);
            Assert.Equal(A, close.Id);
            Assert.Equal("заблокировано", rig.StateOf(A));
        }

        [Fact]
        public void The_gate_is_asked_again_before_every_retry()
        {
            var rig = new Rig();
            rig.Gate.SetRule(A, DeviceRule.Allowed);
            var open = Only(rig.Appear(A), BluetoothCommandKind.Open);
            rig.Lost(A, open.Attempt, "обрыв");
            rig.Override = d => false;                         // revoked while waiting for the retry (without a Changed event)
            rig.Advance(5);
            Assert.Empty(rig.Tick());
            Assert.Equal("заблокировано", rig.StateOf(A));
        }

        [Fact]
        public void An_answer_made_with_old_rules_never_overwrites_a_revocation()
        {
            // The gate says "yes" on one thread, but before that thread applies the answer, the rules change and
            // another thread revokes. The first thread must notice and ask again — the end state is "closed".
            var rig = new Rig();
            rig.Gate.SetRule(A, DeviceRule.Allowed);
            bool allowedNow = true;
            var asking = new ManualResetEventSlim();
            var proceed = new ManualResetEventSlim();
            int calls = 0;
            rig.Override = d =>
            {
                bool answer = allowedNow;
                if (Interlocked.Increment(ref calls) == 1) { asking.Set(); proceed.Wait(5000); }   // the first answer is delivered late
                return answer;
            };
            var first = Bg.Run(() => rig.Appear(A));
            Assert.True(asking.Wait(5000));
            allowedNow = false;                                 // the rules change …
            rig.Rules();                                        // … and the revocation is processed while the first answer ("yes") is on its way
            proceed.Set();
            Assert.True(first.Wait(5000));
            Assert.Equal("заблокировано", rig.StateOf(A));
            Assert.Equal(0, rig.Set.ConnectedCount);
            Assert.DoesNotContain(rig.Set.Snapshot(), p => p.State == "ожидает");
            // whatever was opened in between was also closed
            var all = first.Result;
            Assert.True(all.Count(c => c.Kind == BluetoothCommandKind.Open) == 0, "the stale yes opened a connection");
        }

        // ---- retries ----

        [Fact]
        public void A_dropped_connection_is_reopened_after_growing_pauses()
        {
            var rig = new Rig();
            rig.Gate.SetRule(A, DeviceRule.Allowed);
            var open = Only(rig.Appear(A), BluetoothCommandKind.Open);
            Assert.True(rig.Set.ConnectionOpened(A, open.Attempt));
            long attempt = open.Attempt;

            var expectedPauses = new[] { 1.0, 2.0, 4.0, 8.0, 16.0, 32.0, 60.0, 60.0 };
            foreach (double pause in expectedPauses)
            {
                var lost = rig.Lost(A, attempt, "обрыв");
                Assert.Contains(lost, c => c.Kind == BluetoothCommandKind.Close);   // release what is left of the old one
                Assert.Equal("ошибка: обрыв", rig.StateOf(A));

                rig.Advance(pause - 0.5);
                Assert.Empty(rig.Tick());                          // not yet
                rig.Advance(0.5);
                var again = Only(rig.Tick(), BluetoothCommandKind.Open);
                Assert.True(again.Attempt > attempt);
                attempt = again.Attempt;
                Assert.Empty(rig.Tick());                          // opening: no second Open
                Assert.Equal("ошибка: обрыв", rig.StateOf(A));     // the last error stays visible until a connection succeeds
            }
        }

        [Fact]
        public void An_ordinary_disconnect_waits_and_is_not_an_error()
        {
            var rig = new Rig();
            rig.Gate.SetRule(A, DeviceRule.Allowed);
            var open = Only(rig.Appear(A), BluetoothCommandKind.Open);
            rig.Set.ConnectionOpened(A, open.Attempt);
            rig.Lost(A, open.Attempt, null);
            Assert.Equal("ожидает", rig.StateOf(A));
            rig.Advance(1);
            Assert.Single(rig.Tick());
        }

        [Fact]
        public void A_connection_that_held_for_a_while_starts_the_pauses_over()
        {
            var rig = new Rig();
            rig.Gate.SetRule(A, DeviceRule.Allowed);
            var open = Only(rig.Appear(A), BluetoothCommandKind.Open);
            // three quick failures: 1, 2, 4 s
            long attempt = open.Attempt;
            foreach (double pause in new[] { 1.0, 2.0, 4.0 })
            {
                rig.Lost(A, attempt);
                rig.Advance(pause);
                attempt = Only(rig.Tick(), BluetoothCommandKind.Open).Attempt;
            }
            Assert.True(rig.Set.ConnectionOpened(A, attempt));
            rig.Advance(BluetoothPeerSet.StableAfter.TotalSeconds + 1);
            rig.Lost(A, attempt);
            rig.Advance(1);                                    // the first pause again, not 8 s
            Assert.Single(rig.Tick());
        }

        [Fact]
        public void A_connection_that_flaps_keeps_its_long_pause()
        {
            var rig = new Rig();
            rig.Gate.SetRule(A, DeviceRule.Allowed);
            long attempt = Only(rig.Appear(A), BluetoothCommandKind.Open).Attempt;
            double[] pauses = { 1, 2, 4 };
            foreach (double pause in pauses)
            {
                Assert.True(rig.Set.ConnectionOpened(A, attempt));
                rig.Advance(2);                                // opened and dropped within seconds: not stable
                rig.Lost(A, attempt);
                rig.Advance(pause);
                attempt = Only(rig.Tick(), BluetoothCommandKind.Open).Attempt;
            }
            Assert.True(rig.Set.ConnectionOpened(A, attempt));
            rig.Advance(2);
            rig.Lost(A, attempt);
            rig.Advance(7.5);
            Assert.Empty(rig.Tick());                          // now 8 s
            rig.Advance(0.5);
            Assert.Single(rig.Tick());
        }

        [Fact]
        public void A_stale_report_changes_nothing()
        {
            var rig = new Rig();
            rig.Gate.SetRule(A, DeviceRule.Allowed);
            var first = Only(rig.Appear(A), BluetoothCommandKind.Open);
            rig.Lost(A, first.Attempt, "обрыв");
            rig.Advance(1);
            var second = Only(rig.Tick(), BluetoothCommandKind.Open);
            Assert.Empty(rig.Lost(A, first.Attempt, "старое"));       // a late report of the first connection
            Assert.False(rig.Set.ConnectionOpened(A, first.Attempt));
            Assert.True(rig.Set.ConnectionOpened(A, second.Attempt));
            Assert.Equal("подключено", rig.StateOf(A));
            Assert.Empty(rig.Lost("bt:UNKNOWN", 1));
        }

        [Fact]
        public void A_device_that_became_allowed_again_is_opened_without_waiting()
        {
            var rig = new Rig();
            rig.Gate.SetRule(A, DeviceRule.Allowed);
            var open = Only(rig.Appear(A), BluetoothCommandKind.Open);
            rig.Lost(A, open.Attempt, "обрыв");
            rig.Lost(A, open.Attempt);                          // (stale, ignored)
            rig.Gate.SetRule(A, DeviceRule.Blocked);
            rig.Rules();
            rig.Gate.SetRule(A, DeviceRule.Allowed);
            Assert.Single(rig.Rules(), c => c.Kind == BluetoothCommandKind.Open);
        }

        // ---- order of execution ----

        /// <summary>Behaves like the WinRT backend: the ledger and the policy are asked before a "connection" is made.</summary>
        sealed class FakeTarget : IBluetoothTarget
        {
            public readonly BluetoothAttemptLedger Ledger = new BluetoothAttemptLedger();
            public BluetoothPeerSet Set;
            public readonly Dictionary<string, long> Live = new Dictionary<string, long>();
            public readonly List<string> Executed = new List<string>();
            public bool Created;
            public int Jitter;

            public void Open(string key, long attempt)
            {
                lock (Executed) Executed.Add("open " + key + "#" + attempt);
                if (!Ledger.TryBegin(key, attempt, out _)) return;
                if (Jitter > 0) Thread.SpinWait(Jitter);
                if (!Ledger.IsActive(key, attempt) || !Set.IsCurrent(key, attempt)) return;
                lock (Live) { Live[key] = attempt; Created = true; }
            }

            public void Close(string key, long upTo)
            {
                lock (Executed) Executed.Add("close " + key + "#" + upTo);
                Ledger.Close(key, upTo);
                lock (Live) if (Live.TryGetValue(key, out long a) && a <= upTo) Live.Remove(key);
            }

            public int LiveCount { get { lock (Live) return Live.Count; } }
        }

        [Fact]
        public void A_Close_that_runs_before_the_Open_of_the_same_attempt_leaves_a_tombstone()
        {
            var t = new FakeTarget();
            t.Close(A, 7);        // forced swap: the Close first …
            t.Open(A, 7);         // … then the late Open of the same attempt
            Assert.Equal(0, t.LiveCount);
            Assert.False(t.Created);
        }

        [Fact]
        public void An_Open_that_is_no_longer_wanted_is_not_passed_to_the_target()
        {
            var t = new FakeTarget();
            bool allowed = true;
            var d = new BluetoothDriver(x => allowed, () => DateTime.UtcNow, null);
            t.Set = d.Set;
            d.Set.PeerAppeared(A, "P");          // Open is queued, not yet executed
            allowed = false;
            d.Set.RulesChanged();                // revoked before the pump runs
            d.Target = t;
            d.Pump();
            Assert.False(t.Created);
            Assert.Equal(0, t.LiveCount);
            Assert.DoesNotContain(t.Executed, x => x.StartsWith("open", StringComparison.Ordinal));
        }

        [Fact]
        public void Commands_run_in_the_order_they_were_decided()
        {
            var t = new FakeTarget();
            bool allowed = true;
            var d = new BluetoothDriver(x => allowed, () => DateTime.UtcNow, null);
            t.Set = d.Set; d.Target = t;
            d.Set.PeerAppeared(A, "P");
            allowed = false; d.Set.RulesChanged();
            allowed = true; d.Set.RulesChanged();
            d.Pump();
            // open#1 is stale by now and is not executed; close#1 then open#2 stay in this order
            Assert.Equal(new[] { "close " + A + "#1", "open " + A + "#2" }, t.Executed);
            Assert.Equal(1, t.LiveCount);
        }

        [Fact]
        public void Parallel_events_never_leave_a_connection_to_a_refused_device()
        {
            for (int round = 0; round < 300; round++)
            {
                var t = new FakeTarget { Jitter = round % 7 * 50 };
                bool allowed = false;
                var d = new BluetoothDriver(x => Volatile.Read(ref allowed), () => DateTime.UtcNow, null);
                t.Set = d.Set; d.Target = t;
                var go = new ManualResetEventSlim();
                var a = Bg.Run(() => { go.Wait(); for (int i = 0; i < 20; i++) { d.Set.PeerAppeared(A, "P"); d.Pump(); } });
                var b = Bg.Run(() => { go.Wait(); for (int i = 0; i < 20; i++) { Volatile.Write(ref allowed, i % 2 == 0); d.Set.RulesChanged(); d.Pump(); } });
                var c = Bg.Run(() => { go.Wait(); for (int i = 0; i < 20; i++) { d.Set.PeerAppeared(A, "P2"); d.Set.Tick(); d.Pump(); } });
                go.Set();
                Assert.True(Bg.WaitAll(new[] { a, b, c }, 20000));
                Volatile.Write(ref allowed, false);                       // final rule: refused
                d.Set.RulesChanged(); d.Pump();
                Assert.Equal(0, t.LiveCount);
                Assert.Equal(0, d.Set.ConnectedCount);
                lock (t.Executed)
                {
                    // never an Open after the Close of the same attempt
                    var closed = new HashSet<string>();
                    foreach (var x in t.Executed)
                    {
                        string[] p = x.Split(' ');
                        if (p[0] == "close") closed.Add(p[1]);
                        else Assert.DoesNotContain(p[1], closed);
                    }
                }
            }
        }

        // ---- Dispose ----

        [Fact]
        public void Dispose_closes_everything_and_nothing_is_opened_afterwards()
        {
            var rig = new Rig(InputAccessMode.AllExceptBlocked);
            var a = Only(rig.Appear(A), BluetoothCommandKind.Open);
            var b = Only(rig.Appear(B), BluetoothCommandKind.Open);
            rig.Set.ConnectionOpened(A, a.Attempt);                       // A open, B still opening

            var cmds = Collect(rig.Set.Dispose());
            Assert.Equal(new[] { A, B }.OrderBy(x => x), cmds.Where(c => c.Kind == BluetoothCommandKind.Close).Select(c => c.Id).OrderBy(x => x));
            Assert.DoesNotContain(cmds, c => c.Kind == BluetoothCommandKind.Open);
            Assert.Empty(Collect(rig.Set.Dispose()));                      // twice is fine

            Assert.Empty(rig.Appear("bt:000000000001"));
            Assert.Empty(rig.Rules());
            rig.Advance(600);
            Assert.Empty(rig.Tick());
            Assert.Empty(rig.Lost(A, a.Attempt, "x"));
            Assert.False(rig.Set.ConnectionOpened(B, b.Attempt));
            Assert.Equal(0, rig.Set.ConnectedCount);
        }

        [Fact]
        public void The_gate_is_not_called_while_the_state_lock_is_held()
        {
            // the gate answers by calling back into the set (a Snapshot) from another thread: with a lock held
            // around the gate this would deadlock
            var rig = new Rig();
            rig.Override = d =>
            {
                var t = Bg.Run(() => rig.Set.Snapshot().Count);
                if (!t.Wait(3000)) throw new TimeoutException("state lock held during the gate call");
                return true;
            };
            var cmds = Bg.Run(() => rig.Appear(A));
            Assert.True(cmds.Wait(10000));
            Assert.Null(cmds.Error);
            Assert.Single(cmds.Result);
        }

        // ---- identity ----

        [Theory]
        [InlineData("Bluetooth#Bluetooth00:1a:7d:da:71:13-aa:bb:cc:dd:ee:ff", null, "bt:AABBCCDDEEFF")]   // the LAST address is the remote device
        [InlineData("anything", "aabbccddeeff", "bt:AABBCCDDEEFF")]
        [InlineData("anything", "AA:BB:CC:DD:EE:FF", "bt:AABBCCDDEEFF")]
        [InlineData("x", " aa-bb-cc-dd-ee-ff ", "bt:AABBCCDDEEFF")]
        [InlineData("Bluetooth#Bluetooth00:1a:7d:da:71:13-aa:bb:cc:dd:ee:ff", "garbage", "bt:AABBCCDDEEFF")]   // a bad property falls back to the id
        public void Address_comes_from_the_property_or_the_device_id(string deviceId, string prop, string expected)
        {
            Assert.Equal(expected, BluetoothIds.KeyOf(deviceId, prop));
        }

        [Fact]
        public void Without_an_address_the_key_is_a_stable_hash_of_the_id()
        {
            string k1 = BluetoothIds.KeyOf("SWD\\something\\no-address", null);
            string k2 = BluetoothIds.KeyOf("SWD\\something\\no-address", "");
            string other = BluetoothIds.KeyOf("SWD\\something\\other", null);
            Assert.Equal(k1, k2);
            Assert.NotEqual(k1, other);
            Assert.Matches("^bt:[0-9A-F]{12}$", k1);
            Assert.Matches("^bt:[0-9A-F]{12}$", BluetoothIds.KeyOf(null, null));
            // valid as a gate id (no separator or control characters)
            Assert.True(new InputGate().IsAllowed(InputService.Bluetooth, new InputDevice { Id = k1 }) == false);
        }

        // ---- the status line ----

        [Fact]
        public void Snapshot_is_sorted_and_reports_the_states()
        {
            var rig = new Rig();
            rig.Gate.SetRule(B, DeviceRule.Allowed);
            rig.Appear(A, "Zed");
            var b = Only(rig.Appear(B, "Alpha"), BluetoothCommandKind.Open);
            var s = rig.Set.Snapshot();
            Assert.Equal(new[] { "Alpha", "Zed" }, s.Select(p => p.Name));
            Assert.Equal(new[] { "ожидает", "заблокировано" }, s.Select(p => p.State));
            Assert.Equal(2, rig.Set.PeerCount);
        }
    }
}
