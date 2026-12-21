using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using WireSnd.Core.Inputs;
using Xunit;

namespace WireSnd.Tests
{
    /// <summary>The access rules: everything is refused unless every condition holds.</summary>
    public class InputGateTests
    {
        static InputDevice Dev(string id, string name = "Phone") => new InputDevice { Id = id, Name = name };

        static InputGate Open(InputAccessMode mode = InputAccessMode.AllExceptBlocked)
        {
            var g = new InputGate();
            g.Enabled = true;
            g.SetService(InputService.AirPlay, true);
            g.Mode = mode;
            return g;
        }

        [Fact]
        public void Only_an_explicit_open_mode_with_intact_rules_allows_unknown_devices()
        {
            const string open = "InputOnlyAllowed=0";
            Assert.False(InputGate.ReadAccessSettings(new[] { open }).OnlyAllowed);
            Assert.False(InputGate.ReadAccessSettings(new[] { "inputrule1=B|blocked", open, "InputRule0=A|known" }).OnlyAllowed);
            Assert.True(InputGate.ReadAccessSettings(Array.Empty<string>()).OnlyAllowed);
            Assert.True(InputGate.ReadAccessSettings(new[] { "InputOnlyAllowed=bad" }).OnlyAllowed);
            Assert.True(InputGate.ReadAccessSettings(new[] { "InputOnlyAllowed=1", open }).OnlyAllowed);
            Assert.True(InputGate.ReadAccessSettings(new[] { open, "InputRule0=broken" }).OnlyAllowed);
        }

        [Fact]
        public void Truncating_new_settings_at_any_line_keeps_access_restricted()
        {
            var lines = new List<string>();
            InputGate.AppendAccessSettings(lines, false, new[] { "A|known", "B|phone" });
            for (int i = 0; i < lines.Count; i++)
                Assert.True(InputGate.ReadAccessSettings(lines.Take(i)).OnlyAllowed);
            var full = InputGate.ReadAccessSettings(lines);
            Assert.False(full.OnlyAllowed);
            Assert.Equal(new[] { "A|known", "B|phone" }, full.Rules);
            Assert.True(InputGate.ReadAccessSettings(lines.Where(s => !s.StartsWith("InputRule1=", StringComparison.Ordinal))).OnlyAllowed);
        }

        [Fact]
        public void A_missing_final_block_cannot_turn_a_saved_list_into_open_access()
        {
            var lines = new[] { "InputRuleCount=2", "InputOnlyAllowed=0", "InputRule0=A|known", "InputRule1=B|phone" };
            Assert.False(InputGate.ReadAccessSettings(lines).OnlyAllowed);
            var partial = InputGate.ReadAccessSettings(lines.Take(3));
            Assert.True(partial.OnlyAllowed);
            Assert.Equal("A|known", Assert.Single(partial.Rules));
            Assert.True(InputGate.ReadAccessSettings(lines.Append("InputRuleCount=2")).OnlyAllowed);
            Assert.True(InputGate.ReadAccessSettings(new[] { "InputRuleCount=bad", "InputOnlyAllowed=0" }).OnlyAllowed);
            Assert.False(InputGate.ReadAccessSettings(new[] { "InputRuleCount=0", "InputOnlyAllowed=0" }).OnlyAllowed);
        }

        [Fact]
        public void Missing_or_duplicate_rule_numbers_do_not_erase_a_block()
        {
            foreach (var index in new[] { "0", "2" })
            {
                var saved = InputGate.ReadAccessSettings(new[] { "InputOnlyAllowed=0",
                    "InputRule0=B|phone", "InputRule" + index + "=A|phone", "InputRule3=B|tablet" });
                Assert.True(saved.OnlyAllowed);
                var gate = Open();
                gate.LoadRules(saved.Rules);
                Assert.False(gate.IsAllowed(InputService.AirPlay, Dev("phone")));
                Assert.False(gate.IsAllowed(InputService.AirPlay, Dev("tablet")));
            }
        }

        [Fact]
        public void Default_refuses_everything()
        {
            var g = new InputGate();
            Assert.False(g.Enabled);
            Assert.Equal(InputAccessMode.OnlyAllowed, g.Mode);
            Assert.False(g.HasAllowedDevices);
            foreach (InputService s in Enum.GetValues(typeof(InputService)))
            {
                Assert.False(g.GetService(s));
                Assert.False(g.IsServiceEnabled(s));
                Assert.False(g.IsAllowed(s, Dev("mac:AA")));
            }
        }

        [Fact]
        public void Default_mode_is_the_strict_one_even_with_everything_on()
        {
            var g = new InputGate();
            g.Enabled = true;
            g.SetService(InputService.AirPlay, true);
            Assert.False(g.IsAllowed(InputService.AirPlay, Dev("mac:AA")));
            g.SetRule("mac:AA", DeviceRule.Allowed);
            Assert.True(g.IsAllowed(InputService.AirPlay, Dev("mac:AA")));
        }

        [Fact]
        public void Master_switch_off_refuses_even_an_allowed_device()
        {
            var g = Open();
            g.SetRule("mac:AA", DeviceRule.Allowed);
            Assert.True(g.IsAllowed(InputService.AirPlay, Dev("mac:AA")));
            g.Enabled = false;
            Assert.False(g.IsAllowed(InputService.AirPlay, Dev("mac:AA")));
            Assert.False(g.IsServiceEnabled(InputService.AirPlay));
            Assert.True(g.GetService(InputService.AirPlay));   // the per-service switch itself is kept
        }

        [Fact]
        public void Service_switch_off_refuses_that_service_only()
        {
            var g = Open();
            Assert.True(g.IsAllowed(InputService.AirPlay, Dev("mac:AA")));
            Assert.False(g.IsAllowed(InputService.Dlna, Dev("mac:AA")));
            Assert.False(g.IsAllowed(InputService.Bluetooth, Dev("mac:AA")));
            g.SetService(InputService.AirPlay, false);
            Assert.False(g.IsAllowed(InputService.AirPlay, Dev("mac:AA")));
        }

        [Theory]
        [InlineData(InputAccessMode.AllExceptBlocked)]
        [InlineData(InputAccessMode.OnlyAllowed)]
        public void Blocked_is_refused_in_every_mode(InputAccessMode mode)
        {
            var g = Open(mode);
            g.SetRule("mac:AA", DeviceRule.Blocked);
            Assert.False(g.IsAllowed(InputService.AirPlay, Dev("mac:AA")));
        }

        [Fact]
        public void Only_allowed_mode_refuses_a_device_without_the_allowed_rule()
        {
            var g = Open(InputAccessMode.OnlyAllowed);
            Assert.False(g.IsAllowed(InputService.AirPlay, Dev("mac:AA")));
            g.SetRule("mac:BB", DeviceRule.Allowed);
            Assert.False(g.IsAllowed(InputService.AirPlay, Dev("mac:AA")));
            Assert.True(g.IsAllowed(InputService.AirPlay, Dev("mac:BB")));
        }

        [Fact]
        public void All_except_blocked_lets_an_unknown_device_in()
        {
            var g = Open(InputAccessMode.AllExceptBlocked);
            Assert.True(g.IsAllowed(InputService.AirPlay, Dev("mac:NEW")));
        }

        [Fact]
        public void Reset_rule_goes_back_to_the_mode()
        {
            var g = Open(InputAccessMode.OnlyAllowed);
            g.SetRule("mac:AA", DeviceRule.Allowed);
            g.SetRule("mac:AA", DeviceRule.None);
            Assert.False(g.IsAllowed(InputService.AirPlay, Dev("mac:AA")));
        }

        [Fact]
        public void Device_without_identity_is_refused()
        {
            var g = Open();
            Assert.False(g.IsAllowed(InputService.AirPlay, null));
            Assert.False(g.IsAllowed(InputService.AirPlay, new InputDevice { Id = null }));
            Assert.False(g.IsAllowed(InputService.AirPlay, new InputDevice { Id = "" }));
            Assert.False(g.IsAllowed(InputService.AirPlay, Dev("a|b")));      // would corrupt the settings file
            Assert.False(g.IsAllowed(InputService.AirPlay, Dev("a\nb")));
            Assert.Empty(g.GetDevices());
        }

        [Theory]
        [InlineData(99)]
        [InlineData(3)]
        [InlineData(-1)]
        public void Service_out_of_range_is_refused(int value)
        {
            var g = Open(InputAccessMode.AllExceptBlocked);
            var s = (InputService)value;
            Assert.False(g.IsAllowed(s, Dev("mac:AA")));
            g.SetService(s, true);   // ignored
            Assert.False(g.GetService(s));
            Assert.False(g.IsServiceEnabled(s));
            Assert.False(g.IsAllowed(s, Dev("mac:AA")));
        }

        [Fact]
        public void Refused_device_is_remembered_so_the_user_can_allow_it()
        {
            var g = Open(InputAccessMode.OnlyAllowed);
            Assert.False(g.IsAllowed(InputService.Dlna, Dev("mac:AA", "iPhone")));
            var d = Assert.Single(g.GetDevices());
            Assert.Equal("mac:AA", d.Id);
            Assert.Equal("iPhone", d.Name);
            Assert.Equal(InputService.Dlna, d.LastService);
            Assert.False(d.LastAllowed);
            Assert.NotEqual(default(DateTime), d.LastSeenUtc);
            Assert.Equal(DeviceRule.None, d.Rule);
        }

        [Fact]
        public void Ids_are_case_insensitive_and_a_block_holds()
        {
            var g = Open();
            g.SetRule("mac:aa-bb", DeviceRule.Blocked);
            Assert.False(g.IsAllowed(InputService.AirPlay, Dev("MAC:AA-BB")));
        }

        // ---- events ----

        [Fact]
        public void Changed_fires_on_real_changes_only()
        {
            var g = new InputGate();
            int n = 0;
            g.Changed += () => Interlocked.Increment(ref n);
            g.Enabled = true; Assert.Equal(1, n);
            g.Enabled = true; Assert.Equal(1, n);
            g.SetService(InputService.Dlna, true); Assert.Equal(2, n);
            g.SetService(InputService.Dlna, true); Assert.Equal(2, n);
            g.Mode = InputAccessMode.AllExceptBlocked; Assert.Equal(3, n);
            g.Mode = InputAccessMode.AllExceptBlocked; Assert.Equal(3, n);
            g.SetRule("mac:AA", DeviceRule.Allowed); Assert.Equal(4, n);
            g.SetRule("mac:AA", DeviceRule.Allowed); Assert.Equal(4, n);
            g.IsAllowed(InputService.Dlna, Dev("mac:ZZ")); Assert.Equal(4, n);   // seeing a device is not a change
            g.LoadRules(new[] { "B|mac:QQ|x" }); Assert.Equal(5, n);
        }

        [Fact]
        public void A_throwing_Changed_listener_does_not_stop_the_others()
        {
            var g = new InputGate();
            int later = 0;
            g.Changed += () => throw new InvalidOperationException("boom");
            g.Changed += () => later++;
            g.Enabled = true;
            Assert.Equal(1, later);
            Assert.True(g.Enabled);
        }

        [Fact]
        public void Refused_fires_for_a_refusal_and_not_for_a_pass()
        {
            var g = Open(InputAccessMode.OnlyAllowed);
            g.SetRule("mac:OK", DeviceRule.Allowed);
            var seen = new List<string>();
            g.Refused += (s, d) => seen.Add(s + ":" + d.Id);
            Assert.True(g.IsAllowed(InputService.AirPlay, Dev("mac:OK")));
            Assert.Empty(seen);
            Assert.False(g.IsAllowed(InputService.AirPlay, Dev("mac:NO")));
            Assert.False(g.IsAllowed(InputService.Dlna, Dev("mac:OK")));
            Assert.Equal(new[] { "AirPlay:mac:NO", "Dlna:mac:OK" }, seen);
        }

        [Fact]
        public void A_throwing_Refused_listener_does_not_turn_a_refusal_into_an_exception()
        {
            var g = Open(InputAccessMode.OnlyAllowed);
            g.Refused += (s, d) => throw new InvalidOperationException("boom");
            Assert.False(g.IsAllowed(InputService.AirPlay, Dev("mac:NO")));
        }

        // ---- rules in the settings file ----

        [Fact]
        public void SaveRules_writes_only_devices_with_a_rule()
        {
            var g = Open();
            g.SetRule("mac:AA", DeviceRule.Allowed, "Mine");
            g.SetRule("mac:BB", DeviceRule.Blocked, "Theirs");
            g.IsAllowed(InputService.AirPlay, Dev("mac:CC"));   // seen, no rule
            var lines = g.SaveRules();
            Assert.Equal(2, lines.Count);
            Assert.Contains("A|mac:AA|Mine", lines);
            Assert.Contains("B|mac:BB|Theirs", lines);
        }

        [Fact]
        public void Rules_survive_a_round_trip_and_separators_in_names_are_neutralised()
        {
            var g = Open();
            g.SetRule("mac:AA", DeviceRule.Allowed, "a|b\r\nc");
            g.SetRule("mac:BB", DeviceRule.Blocked, "x");
            var lines = g.SaveRules();
            Assert.All(lines, l => Assert.Equal(3, l.Split('|').Length));

            var g2 = new InputGate();
            g2.LoadRules(lines);
            var d = g2.GetDevices().ToDictionary(x => x.Id);
            Assert.Equal(DeviceRule.Allowed, d["mac:AA"].Rule);
            Assert.Equal(DeviceRule.Blocked, d["mac:BB"].Rule);
            Assert.DoesNotContain('|', d["mac:AA"].Name);
            Assert.DoesNotContain('\n', d["mac:AA"].Name);
        }

        [Fact]
        public void LoadRules_ignores_garbage()
        {
            var g = new InputGate();
            g.LoadRules(new string[] { null, "", "   ", "X|id|n", "A", "A|", "A||n", "a|id|n", "B|has\tok|n", "garbage", "A|a|b|c|d" });
            // only the last line is well formed: id "a", name "b|c|d"
            var d = Assert.Single(g.GetDevices());
            Assert.Equal("a", d.Id);
            Assert.Equal(DeviceRule.Allowed, d.Rule);
            g.LoadRules(null);   // does not throw
        }

        [Fact]
        public void LoadRules_does_not_lift_a_block()
        {
            var g = new InputGate();
            g.LoadRules(new[] { "B|mac:AA|n", "A|mac:AA|n" });
            Assert.Equal(DeviceRule.Blocked, g.GetDevices().Single().Rule);
            g.LoadRules(new[] { "A|mac:aa|n" });
            Assert.Equal(DeviceRule.Blocked, g.GetDevices().Single().Rule);
        }

        [Fact]
        public void LoadRules_block_after_allow_wins()
        {
            var g = new InputGate();
            g.LoadRules(new[] { "A|mac:AA|n", "B|mac:AA|n" });
            Assert.Equal(DeviceRule.Blocked, g.GetDevices().Single().Rule);
        }

        [Fact]
        public void Allowed_loaded_from_settings_lets_the_device_in_once_enabled()
        {
            var g = new InputGate();
            g.LoadRules(new[] { "A|mac:AA|n" });
            Assert.False(g.IsAllowed(InputService.AirPlay, Dev("mac:AA")));   // nothing is on yet
            g.Enabled = true;
            g.SetService(InputService.AirPlay, true);
            Assert.True(g.IsAllowed(InputService.AirPlay, Dev("mac:AA")));
        }

        [Fact]
        public void HasAllowedDevices_counts_only_the_allowed_rule()
        {
            var g = new InputGate();
            Assert.False(g.HasAllowedDevices);
            g.SetRule("mac:AA", DeviceRule.Blocked);
            Assert.False(g.HasAllowedDevices);
            g.IsAllowed(InputService.AirPlay, Dev("mac:BB"));
            Assert.False(g.HasAllowedDevices);
            g.SetRule("mac:BB", DeviceRule.Allowed);
            Assert.True(g.HasAllowedDevices);
            g.SetRule("mac:BB", DeviceRule.None);
            Assert.False(g.HasAllowedDevices);
        }

        [Fact]
        public void Forget_removes_only_devices_without_a_rule()
        {
            var g = Open();
            g.IsAllowed(InputService.AirPlay, Dev("mac:AA"));
            g.SetRule("mac:BB", DeviceRule.Blocked);
            g.Forget("mac:AA");
            g.Forget("mac:BB");
            g.Forget(null);
            Assert.Equal("mac:BB", Assert.Single(g.GetDevices()).Id);
        }

        // ---- the table limit ----

        [Fact]
        public void A_full_table_pushes_out_the_oldest_device_without_a_rule()
        {
            var g = Open(InputAccessMode.AllExceptBlocked);
            for (int i = 0; i < 500; i++) g.IsAllowed(InputService.AirPlay, Dev("ip:10.0.0." + i));
            Assert.Equal(500, g.GetDevices().Count);
            g.IsAllowed(InputService.AirPlay, Dev("ip:10.0.0.0"));   // the first one is used again: no longer the oldest

            Assert.True(g.IsAllowed(InputService.AirPlay, Dev("ip:new")));
            var ids = g.GetDevices().Select(d => d.Id).ToList();
            Assert.Equal(500, ids.Count);
            Assert.Contains("ip:new", ids);
            Assert.Contains("ip:10.0.0.0", ids);
            Assert.DoesNotContain("ip:10.0.0.1", ids);   // the oldest went
        }

        [Fact]
        public void A_flood_of_made_up_identities_never_pushes_out_a_rule()
        {
            var g = Open(InputAccessMode.AllExceptBlocked);
            g.SetRule("mac:BLOCKED", DeviceRule.Blocked);
            g.SetRule("mac:ALLOWED", DeviceRule.Allowed);
            for (int i = 0; i < 3000; i++) g.IsAllowed(InputService.AirPlay, Dev("ip:flood" + i));
            Assert.Equal(500, g.GetDevices().Count);
            Assert.False(g.IsAllowed(InputService.AirPlay, Dev("mac:BLOCKED")));
            var rules = g.GetDevices().Where(d => d.Rule != DeviceRule.None).Select(d => d.Id).OrderBy(x => x).ToList();
            Assert.Equal(new[] { "mac:ALLOWED", "mac:BLOCKED" }, rules);
        }

        [Fact]
        public void A_table_full_of_rules_refuses_a_new_device_but_not_a_known_one()
        {
            var g = Open(InputAccessMode.AllExceptBlocked);
            for (int i = 0; i < 500; i++) g.SetRule("mac:" + i, i == 0 ? DeviceRule.Blocked : DeviceRule.Allowed);
            Assert.False(g.IsAllowed(InputService.AirPlay, Dev("ip:stranger")));   // fail-closed: no room
            Assert.True(g.IsAllowed(InputService.AirPlay, Dev("mac:7")));
            Assert.False(g.IsAllowed(InputService.AirPlay, Dev("mac:0")));
            Assert.Equal(500, g.GetDevices().Count);
        }

        // ---- threads ----

        [Fact]
        public void Parallel_checks_and_changes_do_not_throw()
        {
            var g = Open(InputAccessMode.AllExceptBlocked);
            var errors = new ConcurrentQueue<Exception>();
            int changed = 0;
            g.Changed += () => Interlocked.Increment(ref changed);
            g.Refused += (s, d) => { };
            var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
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
                            g.IsAllowed((InputService)rnd.Next(0, 4), Dev("ip:" + rnd.Next(0, 800)));
                    }
                    catch (Exception e) { errors.Enqueue(e); }
                }));
            }
            for (int t = 0; t < 3; t++)
            {
                int seed = 100 + t;
                tasks.Add(Bg.Run(() =>
                {
                    try
                    {
                        var rnd = new Random(seed);
                        while (!stop.IsCancellationRequested)
                        {
                            switch (rnd.Next(6))
                            {
                                case 0: g.SetRule("ip:" + rnd.Next(0, 800), (DeviceRule)rnd.Next(0, 3)); break;
                                case 1: g.Mode = (InputAccessMode)rnd.Next(0, 2); break;
                                case 2: g.Enabled = rnd.Next(2) == 0; break;
                                case 3: g.SetService((InputService)rnd.Next(0, 3), rnd.Next(2) == 0); break;
                                case 4: g.LoadRules(g.SaveRules()); break;
                                default: g.GetDevices(); g.HasAllowedDevices.ToString(); break;
                            }
                        }
                    }
                    catch (Exception e) { errors.Enqueue(e); }
                }));
            }
            Assert.True(Bg.WaitAll(tasks, 20000));
            Assert.Empty(errors);
        }
    }
}
