using System;
using System.Collections.Generic;

namespace WireSnd.Core.Inputs
{
    public enum InputAccessMode
    {
        AllExceptBlocked = 0,
        OnlyAllowed = 1,
    }

    public enum DeviceRule
    {
        None = 0,
        Allowed = 1,
        Blocked = 2,
    }

    /// <summary>A device that tried to play at least once, or has a rule.</summary>
    public sealed class KnownDevice
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        /// <summary>The user's own title; shown instead of <see cref="Name"/> when set.</summary>
        public string Alias { get; set; } = "";
        public DeviceRule Rule { get; set; }
        public InputService LastService { get; set; }
        public DateTime LastSeenUtc { get; set; }      // default = never seen in this run
        public bool LastAllowed { get; set; }
        /// <summary>What the lists show: the title the user gave, else the name the device reported.</summary>
        public string DisplayName => Alias.Length > 0 ? Alias : Name;
        internal long Touch;              // order of last use, for evicting the oldest device without a rule
    }

    /// <summary>
    /// Access rules for network players. Fail-closed: everything is off until enabled, an unknown service or a
    /// device without identity is refused, and a blocked device stays blocked whatever the mode.
    /// </summary>
    public sealed class InputGate : IInputGate
    {
        static readonly char[] RuleSeparator = { '|' };
        readonly object gate = new object();
        readonly Dictionary<string, KnownDevice> devices = new Dictionary<string, KnownDevice>(StringComparer.OrdinalIgnoreCase);
        readonly bool[] services = new bool[3];
        bool enabled;
        InputAccessMode mode = InputAccessMode.OnlyAllowed;   // the strict mode unless the user chooses otherwise

        const int MaxDevices = 500;
        long touchCounter;

        public event Action Changed;
        /// <summary>A device was refused; raised on the receiver's thread.</summary>
        public event Action<InputService, InputDevice> Refused;

        /// <summary>The master switch.</summary>
        public bool Enabled
        {
            get { lock (gate) return enabled; }
            set { lock (gate) { if (enabled == value) return; enabled = value; } RaiseChanged(); }
        }

        public InputAccessMode Mode
        {
            get { lock (gate) return mode; }
            set { lock (gate) { if (mode == value) return; mode = value; } RaiseChanged(); }
        }

        public bool IsServiceEnabled(InputService s)
        {
            lock (gate) return enabled && (uint)s < (uint)services.Length && services[(int)s];
        }

        /// <summary>The per-service switch alone, without the master switch.</summary>
        public bool GetService(InputService s)
        {
            lock (gate) return (uint)s < (uint)services.Length && services[(int)s];
        }

        public void SetService(InputService s, bool on)
        {
            lock (gate)
            {
                if ((uint)s >= (uint)services.Length || services[(int)s] == on) return;
                services[(int)s] = on;
            }
            RaiseChanged();
        }

        /// <summary>At least one device has the "allowed" rule (a blocked one does not count).</summary>
        public bool HasAllowedDevices
        {
            get
            {
                lock (gate)
                {
                    foreach (var d in devices.Values) if (d.Rule == DeviceRule.Allowed) return true;
                    return false;
                }
            }
        }

        /// <summary>
        /// Every subscriber is called even when an earlier one throws: the player's re-check must not be skipped
        /// because another listener failed.
        /// </summary>
        void RaiseChanged()
        {
            var h = Changed;
            if (h == null) return;
            foreach (Action a in h.GetInvocationList())
            {
                try { a(); } catch (Exception) { }
            }
        }

        /// <summary>An id is stored in the settings file as "R|id|name": a separator or a line break would corrupt it.</summary>
        static bool ValidId(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            foreach (char c in id) if (c == '|' || c < ' ') return false;
            return true;
        }

        public bool IsAllowed(InputService service, InputDevice device)
        {
            bool ok = false;
            try
            {
                if (device == null || !ValidId(device.Id)) return false;
                lock (gate)
                {
                    if (!devices.TryGetValue(device.Id, out var d))
                    {
                        // a flood of made-up identities gets nothing, and pushes out only the oldest device without a rule
                        if (devices.Count >= MaxDevices && !EvictOldestUnruled()) return false;
                        d = new KnownDevice { Id = device.Id };
                        devices[device.Id] = d;
                    }
                    if (DeviceNames.IsBetter(device.Name, d.Name) || (d.Name.Length == 0 && !string.IsNullOrEmpty(device.Name))) d.Name = device.Name;
                    d.LastService = service;
                    d.LastSeenUtc = DateTime.UtcNow;
                    d.Touch = ++touchCounter;
                    ok = enabled && (uint)service < (uint)services.Length && services[(int)service]
                         && d.Rule != DeviceRule.Blocked
                         && (mode == InputAccessMode.AllExceptBlocked || d.Rule == DeviceRule.Allowed);
                    d.LastAllowed = ok;
                }
                return ok;
            }
            catch (Exception) { return false; }
            finally
            {
                if (!ok && device != null) { try { Refused?.Invoke(service, device); } catch (Exception) { } }
            }
        }

        /// <summary>Caller holds the lock. Devices with a rule are never evicted.</summary>
        bool EvictOldestUnruled()
        {
            KnownDevice oldest = null;
            foreach (var d in devices.Values)
                if (d.Rule == DeviceRule.None && d.Alias.Length == 0 && (oldest == null || d.Touch < oldest.Touch)) oldest = d;
            if (oldest == null) return false;
            devices.Remove(oldest.Id);
            return true;
        }

        public void SetRule(string id, DeviceRule rule, string name = null)
        {
            if (!ValidId(id)) return;
            lock (gate)
            {
                if (!devices.TryGetValue(id, out var d))
                {
                    // a rule is never refused for lack of room: make room if needed
                    if (devices.Count >= MaxDevices) EvictOldestUnruled();
                    d = new KnownDevice { Id = id, Touch = ++touchCounter };
                    devices[id] = d;
                }
                if (DeviceNames.IsBetter(name, d.Name) || (d.Name.Length == 0 && !string.IsNullOrEmpty(name))) d.Name = name;
                if (d.Rule == rule) return;
                d.Rule = rule;
            }
            RaiseChanged();
        }

        /// <summary>Forgets a device that has no rule; with a rule it stays.</summary>
        public void Forget(string id)
        {
            lock (gate)
                if (devices.TryGetValue(id ?? "", out var d) && d.Rule == DeviceRule.None && d.Alias.Length == 0) devices.Remove(id);
        }

        /// <summary>
        /// The user's own title for a device (empty removes it). Stored with the rules; it does not affect access,
        /// so <see cref="Changed"/> is not raised.
        /// </summary>
        public void SetAlias(string id, string alias)
        {
            if (!ValidId(id)) return;
            alias = DeviceNames.CleanAlias(alias);
            lock (gate)
            {
                if (!devices.TryGetValue(id, out var d))
                {
                    if (alias.Length == 0) return;
                    if (devices.Count >= MaxDevices && !EvictOldestUnruled()) return;
                    d = new KnownDevice { Id = id, Touch = ++touchCounter };
                    devices[id] = d;
                }
                d.Alias = alias;
            }
        }

        /// <summary>Copies, sorted by name then id.</summary>
        public List<KnownDevice> GetDevices()
        {
            var list = new List<KnownDevice>();
            lock (gate)
                foreach (var d in devices.Values)
                    list.Add(new KnownDevice { Id = d.Id, Name = d.Name, Alias = d.Alias, Rule = d.Rule, LastService = d.LastService, LastSeenUtc = d.LastSeenUtc, LastAllowed = d.LastAllowed });
            var byName = StringComparer.CurrentCultureIgnoreCase;
            list.Sort((a, b) =>
            {
                int c = byName.Compare(a.DisplayName, b.DisplayName);
                return c != 0 ? c : string.CompareOrdinal(a.Id, b.Id);
            });
            return list;
        }

        static string Flat(string t) => (t ?? "").Replace('|', ' ').Replace('\r', ' ').Replace('\n', ' ');

        /// <summary>
        /// Devices with a rule or a title for the settings file: "A|id|name" / "B|id|name", with a title "A|id|name|title",
        /// and "N|id|name|title" for a title without a rule. Lines of the old shape (three fields) are still read.
        /// </summary>
        public List<string> SaveRules()
        {
            var lines = new List<string>();
            foreach (var d in GetDevices())
            {
                if (d.Rule == DeviceRule.None && d.Alias.Length == 0) continue;
                string kind = d.Rule == DeviceRule.Allowed ? "A|" : d.Rule == DeviceRule.Blocked ? "B|" : "N|";
                string line = kind + d.Id + "|" + Flat(d.Name);
                if (d.Alias.Length > 0) line += "|" + Flat(d.Alias);
                lines.Add(line);
            }
            return lines;
        }

        /// <summary>Keep the mode last so a truncated file cannot opt into open access.</summary>
        public static void AppendAccessSettings(List<string> lines, bool onlyAllowed, IReadOnlyList<string> rules)
        {
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            lines.Add("InputRuleCount=" + rules.Count.ToString(culture));
            for (int i = 0; i < rules.Count; i++)
                lines.Add("InputRule" + i.ToString(culture) + "=" + rules[i]);
            lines.Add("InputOnlyAllowed=" + (onlyAllowed ? "1" : "0"));
        }

        /// <summary>Read access settings before the INI dictionary can discard duplicate rule numbers.</summary>
        public static (bool OnlyAllowed, List<string> Rules) ReadAccessSettings(IEnumerable<string> lines)
        {
            const string prefix = "InputRule";
            bool open = false, seenMode = false, invalid = false;
            var rules = new List<string>();
            var indices = new HashSet<int>();
            int highest = -1;
            int? expected = null; // legacy settings have no count
            foreach (var line in lines)
            {
                int eq = line.IndexOf('=');
                string key = (eq < 0 ? line : line.Substring(0, eq)).Trim();
                string value = eq < 0 ? "" : line.Substring(eq + 1).Trim();
                if (key.Equals("InputOnlyAllowed", StringComparison.OrdinalIgnoreCase))
                {
                    if (seenMode) invalid = true;
                    seenMode = true;
                    open = value == "0";
                }
                else if (key.Equals("InputRuleCount", StringComparison.OrdinalIgnoreCase))
                {
                    if (expected.HasValue || !int.TryParse(value, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out int count)) invalid = true;
                    else expected = count;
                }
                else if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    if (!int.TryParse(key.Substring(prefix.Length), System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out int index) || !indices.Add(index))
                        invalid = true;
                    highest = Math.Max(highest, index);
                    if (SplitRule(value) == null) invalid = true;
                    else rules.Add(value);
                }
            }
            // Missing positions may have held blocks. Keep all surviving rules, including duplicates.
            if (expected.HasValue && expected.Value != rules.Count) invalid = true;
            return (!open || invalid || highest != indices.Count - 1, rules);
        }

        static string[] SplitRule(string line)
        {
            var p = (line ?? "").Split(RuleSeparator, 4);
            return p.Length >= 2 && ValidId(p[1]) && (p[0] == "A" || p[0] == "B" || p[0] == "N") ? p : null;
        }

        public void LoadRules(IEnumerable<string> lines)
        {
            lock (gate)
            {
                foreach (var line in lines ?? Array.Empty<string>())
                {
                    var p = SplitRule(line);
                    if (p == null) continue;
                    string name = p.Length > 2 ? p[2] : "";
                    string alias = p.Length > 3 ? DeviceNames.CleanAlias(p[3]) : "";
                    devices.TryGetValue(p[1], out var had);
                    if (p[0] == "N")
                    {
                        // a title alone never touches a rule that was loaded already
                        if (had != null) { if (had.Alias.Length == 0) had.Alias = alias; continue; }
                        if (devices.Count >= MaxDevices && !EvictOldestUnruled()) continue;
                        devices[p[1]] = new KnownDevice { Id = p[1], Name = name, Alias = alias, Touch = ++touchCounter };
                        continue;
                    }
                    // a block is never lifted by another line for the same device
                    if (had != null && had.Rule == DeviceRule.Blocked) continue;
                    devices[p[1]] = new KnownDevice
                    {
                        Id = p[1],
                        Name = name,
                        Alias = alias.Length > 0 ? alias : (had?.Alias ?? ""),
                        Rule = p[0] == "A" ? DeviceRule.Allowed : DeviceRule.Blocked,
                        Touch = ++touchCounter,
                    };
                }
            }
            RaiseChanged();
        }
    }
}
