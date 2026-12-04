using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using WireSnd.Core.Inputs;
using Xunit;

namespace WireSnd.Tests
{
    /// <summary>This PC as one device, readable and steady device names, user titles stored with the rules.</summary>
    public class InputDeviceIdentityTests
    {
        static InputDevice Dev(string id, string name = "") => new InputDevice { Id = id, Name = name };

        static InputGate Open()
        {
            var g = new InputGate { Enabled = true, Mode = InputAccessMode.AllExceptBlocked };
            g.SetService(InputService.Dlna, true);
            return g;
        }

        // ---- this PC ----------------------------------------------------------------------------------------

        static LocalHost Host() => new LocalHost(() => new[] { IPAddress.Parse("192.168.1.20"), IPAddress.Parse("172.20.80.1"), IPAddress.Parse("fe80::1%12") }, 15000);

        [Fact]
        public void Every_own_address_is_one_device_with_a_stable_id_and_name()
        {
            var h = Host();
            foreach (var a in new[] { "192.168.1.20", "172.20.80.1", "127.0.0.1", "127.0.0.2", "::1", "::ffff:192.168.1.20", "fe80::1" })
            {
                var d = InputDevice.FromAddress(IPAddress.Parse(a), "FDSSDP", h);
                Assert.Equal("local:this-pc", d.Id);
                Assert.Equal("Этот ПК (Windows)", d.Name);
                Assert.True(d.IsLocal);
            }
        }

        [Fact]
        public void A_neighbour_is_not_this_pc()
        {
            var d = InputDevice.FromAddress(IPAddress.Parse("203.0.113.7"), "Phone", Host());
            Assert.False(d.IsLocal);
            Assert.NotEqual("local:this-pc", d.Id);
            Assert.Equal("Phone", d.Name);
        }

        [Fact]
        public void Unreadable_interface_list_means_not_local_but_loopback_still_is()
        {
            var h = new LocalHost(() => throw new InvalidOperationException("no adapters"), 1);
            Assert.False(h.IsLocal(IPAddress.Parse("192.168.1.20")));
            Assert.True(h.IsLocal(IPAddress.Loopback));
        }

        [Fact]
        public void The_real_interfaces_are_recognised()
        {
            var own = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(u => u.Address)
                .FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
            if (own == null) return;   // no network on this machine
            Assert.True(LocalHost.ForRealInterfaces().IsLocal(own));
        }

        [Fact]
        public void This_pc_follows_the_ordinary_rules_it_is_not_let_in_by_default()
        {
            var g = new InputGate { Enabled = true };   // strict mode
            g.SetService(InputService.Dlna, true);
            var pc = InputDevice.FromAddress(IPAddress.Parse("192.168.1.20"), "", Host());
            Assert.False(g.IsAllowed(InputService.Dlna, pc));
            g.SetRule(pc.Id, DeviceRule.Allowed);
            Assert.True(g.IsAllowed(InputService.Dlna, pc));
            // a request from the other adapter is the same device
            Assert.True(g.IsAllowed(InputService.Dlna, InputDevice.FromAddress(IPAddress.Parse("172.20.80.1"), "FDSSDP", Host())));
            g.SetRule(pc.Id, DeviceRule.Blocked);
            Assert.False(g.IsAllowed(InputService.Dlna, pc));
            Assert.Single(g.GetDevices());
        }

        // ---- names ------------------------------------------------------------------------------------------

        [Theory]
        [InlineData("Android/11 UPnP/1.0 BubbleUPnP/3.8.2", "Android 11 · BubbleUPnP")]
        [InlineData("Microsoft-Windows/10.0 UPnP/1.0 Windows-Media-Player/12.0.19041.1", "Windows · Проигрыватель")]
        [InlineData("Microsoft-Windows/10.0 UPnP/1.0", "Windows")]
        [InlineData("FDSSDP", "")]
        [InlineData("", "")]
        [InlineData("UPnP/1.0", "")]
        [InlineData("Linux/4.14 UPnP/1.0 Foobar2000/1.6", "Linux · Foobar2000")]
        [InlineData("VLC/3.0.20 LibVLC/3.0.20", "VLC")]
        public void The_user_agent_becomes_a_readable_name(string ua, string expected) => Assert.Equal(expected, DeviceNames.FromUserAgent(ua));

        [Fact]
        public void A_long_odd_user_agent_is_cut()
        {
            Assert.True(DeviceNames.FromUserAgent(new string('x', 500)).Length <= 60);
        }

        [Fact]
        public void The_first_name_stays_and_a_service_signature_never_replaces_a_good_name()
        {
            var g = Open();
            g.IsAllowed(InputService.Dlna, Dev("mac:AA", "Android 11 · BubbleUPnP"));
            g.IsAllowed(InputService.Dlna, Dev("mac:AA", "FDSSDP"));
            g.IsAllowed(InputService.Dlna, Dev("mac:AA", "Microsoft-Windows/10.0 UPnP/1.0"));
            g.IsAllowed(InputService.Dlna, Dev("mac:AA", ""));
            Assert.Equal("Android 11 · BubbleUPnP", g.GetDevices().Single().Name);
            // a different but equally good name does not make it jump either
            g.IsAllowed(InputService.Dlna, Dev("mac:AA", "Foobar2000"));
            Assert.Equal("Android 11 · BubbleUPnP", g.GetDevices().Single().Name);
        }

        [Fact]
        public void A_better_name_replaces_a_signature()
        {
            var g = Open();
            g.IsAllowed(InputService.Dlna, Dev("mac:BB", "FDSSDP"));
            Assert.Equal("FDSSDP", g.GetDevices().Single().Name);   // better than nothing
            g.IsAllowed(InputService.Dlna, Dev("mac:BB", "Windows"));
            g.IsAllowed(InputService.Dlna, Dev("mac:BB", "Windows · Проигрыватель"));
            Assert.Equal("Windows · Проигрыватель", g.GetDevices().Single().Name);
        }

        [Theory]
        [InlineData("", 0)]
        [InlineData("FDSSDP", 1)]
        [InlineData("Microsoft-Windows/10.0 UPnP/1.0", 1)]
        [InlineData("UPnP/1.0", 1)]
        [InlineData("Android 11", 1)]
        [InlineData("Android 11 · BubbleUPnP", 2)]
        [InlineData("iPhone Ани", 2)]
        public void Name_rank(string name, int rank) => Assert.Equal(rank, DeviceNames.Rank(name));

        // ---- titles -----------------------------------------------------------------------------------------

        [Fact]
        public void Alias_is_shown_instead_of_the_name_and_sorted_by_it()
        {
            var g = Open();
            g.IsAllowed(InputService.Dlna, Dev("mac:AA", "Zzz phone"));
            g.IsAllowed(InputService.Dlna, Dev("mac:BB", "Bbb"));
            g.SetAlias("mac:AA", "Аня");
            var l = g.GetDevices();
            Assert.Equal("Аня", l.First(d => d.Id == "mac:AA").DisplayName);
            Assert.Equal("Zzz phone", l.First(d => d.Id == "mac:AA").Name);
            g.SetAlias("mac:AA", "");
            Assert.Equal("Zzz phone", g.GetDevices().First(d => d.Id == "mac:AA").DisplayName);
        }

        [Fact]
        public void Alias_is_cleaned_and_does_not_touch_access()
        {
            var g = Open();
            int changed = 0;
            g.Changed += () => changed++;
            g.SetAlias("mac:AA", "  a|b\r\nc  ");
            Assert.Equal("a b c", g.GetDevices().Single().Alias);
            Assert.Equal(0, changed);
            g.SetAlias("bad|id", "x");   // a separator in the identifier: still refused
            Assert.Single(g.GetDevices());
            g.SetAlias("mac:ZZ", new string('я', 200));
            Assert.Equal(60, g.GetDevices().First(d => d.Id == "mac:ZZ").Alias.Length);
        }

        [Fact]
        public void Alias_and_rule_survive_a_round_trip_and_an_alias_without_a_rule_is_kept()
        {
            var g = Open();
            g.IsAllowed(InputService.Dlna, Dev("mac:AA", "Phone"));
            g.SetRule("mac:AA", DeviceRule.Allowed, "Phone");
            g.SetAlias("mac:AA", "Аня");
            g.SetAlias("ip:10.0.0.9", "Телевизор");
            g.SetRule("mac:CC", DeviceRule.Blocked, "Evil");
            var lines = g.SaveRules();
            Assert.Equal(3, lines.Count);
            Assert.Contains("A|mac:AA|Phone|Аня", lines);
            Assert.Contains("N|ip:10.0.0.9||Телевизор", lines);
            Assert.Contains("B|mac:CC|Evil", lines);   // no title: the old three-field shape

            var g2 = Open();
            g2.LoadRules(lines);
            var l = g2.GetDevices();
            Assert.Equal(DeviceRule.Allowed, l.Single(d => d.Id == "mac:AA").Rule);
            Assert.Equal("Аня", l.Single(d => d.Id == "mac:AA").Alias);
            Assert.Equal("Phone", l.Single(d => d.Id == "mac:AA").Name);
            Assert.Equal(DeviceRule.None, l.Single(d => d.Id == "ip:10.0.0.9").Rule);
            Assert.Equal("Телевизор", l.Single(d => d.Id == "ip:10.0.0.9").Alias);
            Assert.Equal(DeviceRule.Blocked, l.Single(d => d.Id == "mac:CC").Rule);
            // a title alone grants nothing
            Assert.False(g2.IsAllowed(InputService.Dlna, Dev("ip:10.0.0.9")) && g2.Mode == InputAccessMode.OnlyAllowed);
        }

        [Fact]
        public void Old_three_field_lines_are_still_read()
        {
            var g = new InputGate();
            g.LoadRules(new[] { "A|mac:AA|Old phone", "B|mac:BB|", "A|mac:CC" });
            var l = g.GetDevices();
            Assert.Equal(3, l.Count);
            Assert.Equal("Old phone", l.Single(d => d.Id == "mac:AA").Name);
            Assert.Equal("", l.Single(d => d.Id == "mac:AA").Alias);
            Assert.Equal(DeviceRule.Blocked, l.Single(d => d.Id == "mac:BB").Rule);
            // and they are written back in the same shape
            Assert.Contains("A|mac:AA|Old phone", g.SaveRules());
        }

        [Fact]
        public void A_title_line_does_not_lift_a_block_and_does_not_replace_a_rule()
        {
            var g = new InputGate();
            g.LoadRules(new[] { "B|mac:AA|x", "N|mac:AA|x|Title", "A|mac:AA|x" });
            var d = g.GetDevices().Single();
            Assert.Equal(DeviceRule.Blocked, d.Rule);
            Assert.Equal("Title", d.Alias);
        }

        [Fact]
        public void A_device_with_a_title_is_not_forgotten_or_pushed_out()
        {
            var g = Open();
            g.SetAlias("mac:AA", "Мой");
            g.Forget("mac:AA");
            Assert.Single(g.GetDevices());
            for (int i = 0; i < 600; i++) g.IsAllowed(InputService.Dlna, Dev("ip:10.1." + (i / 250) + "." + (i % 250), "n"));
            Assert.Contains(g.GetDevices(), d => d.Id == "mac:AA");
        }
    }
}
