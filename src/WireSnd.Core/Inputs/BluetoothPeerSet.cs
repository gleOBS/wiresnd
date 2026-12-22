using System;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace WireSnd.Core.Inputs
{
    /// <summary>A paired Bluetooth device as the UI shows it.</summary>
    public sealed class BluetoothPeer
    {
        /// <summary>"bt:AABBCCDDEEFF".</summary>
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        /// <summary>"ожидает", "подключено", "заблокировано" or "ошибка: …".</summary>
        public string State { get; set; } = "";

        public override string ToString() => (Name.Length > 0 ? Name : Id) + " — " + State;
    }

    public enum BluetoothCommandKind { Open, Close }

    /// <summary>What the platform layer must do. <see cref="Attempt"/> identifies the connection the command is about.</summary>
    public struct BluetoothCommand
    {
        public BluetoothCommandKind Kind { get; set; }
        public string Id { get; set; }
        public long Attempt { get; set; }
        public override string ToString() => Kind + " " + Id + "#" + Attempt;
    }

    /// <summary>Identity of a Bluetooth device: "bt:" + the 12 hex digits of its address.</summary>
    public static class BluetoothIds
    {
        /// <summary>
        /// The address from the AEP property (any "AA:BB:…", "AA-BB-…" or plain hex form), else the LAST address in the
        /// device id (the id of a Bluetooth endpoint reads "…Bluetooth#Bluetooth{local}-{remote}"), else a stable
        /// 48-bit hash of the id. Never null, never throws.
        /// </summary>
        public static string KeyOf(string deviceId, string addressProperty)
        {
            try
            {
                string hex = HexOf(addressProperty);
                if (hex != null) return "bt:" + hex;
                hex = LastAddressIn(deviceId ?? "");
                if (hex != null) return "bt:" + hex;
            }
            catch (Exception) { }
            return "bt:" + Hash(deviceId ?? "");
        }

        static string HexOf(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var sb = new StringBuilder(12);
            foreach (char c in s.Trim())
            {
                if (c == ':' || c == '-' || c == ' ') continue;
                if (Uri.IsHexDigit(c)) sb.Append(char.ToUpperInvariant(c));
                else return null;
            }
            return sb.Length == 12 ? sb.ToString() : null;
        }

        /// <summary>The last "AA:BB:CC:DD:EE:FF" (or "AA-BB-…") in the text.</summary>
        static string LastAddressIn(string s)
        {
            for (int i = s.Length - 17; i >= 0; i--)
            {
                char sep = s[i + 2];
                if (sep != ':' && sep != '-') continue;
                bool ok = true;
                for (int k = 0; k < 6 && ok; k++)
                {
                    int p = i + k * 3;
                    ok = Uri.IsHexDigit(s[p]) && Uri.IsHexDigit(s[p + 1]) && (k == 5 || s[p + 2] == sep);
                }
                if (!ok) continue;
                if (i > 0 && Uri.IsHexDigit(s[i - 1])) continue;   // the tail of a longer hex run, not an address
                return HexOf(s.Substring(i, 17));
            }
            return null;
        }

        /// <summary>FNV-1a, 64 bit, the low 48 bits as 12 hex digits.</summary>
        static string Hash(string s)
        {
            ulong h = 14695981039346656037UL;
            unchecked { foreach (char c in s) { h ^= c; h *= 1099511628211UL; } }
            return (h & 0xFFFFFFFFFFFFUL).ToString("X12", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Who gets a connection and who loses it, for Bluetooth (A2DP sink). No platform types: the platform layer
    /// reports what happened (a device appeared / went, the rules changed, a connection opened / dropped) and
    /// carries out the returned commands. Fail-closed: a connection is only ever opened for a device the gate allows
    /// right now; a gate that throws means "no"; after <see cref="Dispose"/> nothing is opened any more.
    ///
    /// Thread-safe. State lives under one lock; the gate is asked outside it and the answer is only applied if the
    /// rules did not change meanwhile (otherwise it asks again), so a revocation is never overwritten by an older
    /// "yes". Neither the gate nor the caller's actions run under the lock.
    /// </summary>
    public sealed class BluetoothPeerSet
    {
        enum Phase { Blocked, Idle, Opening, Connected }

        sealed class Peer
        {
            public string Id, Name = "";
            public Phase Phase = Phase.Blocked;
            public long Attempt;              // of the connection that is opening / open
            public int Fails;
            public string Error;              // text of the last failure while waiting for a retry
            public DateTime RetryAt;
            public DateTime OpenedAt;
        }

        public static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(1);
        public static readonly TimeSpan MaxRetry = TimeSpan.FromSeconds(60);
        /// <summary>A connection that lasted at least this long was healthy: the next drop starts the pauses over.</summary>
        public static readonly TimeSpan StableAfter = TimeSpan.FromSeconds(30);

        readonly object l = new object();
        readonly Dictionary<string, Peer> peers = new Dictionary<string, Peer>(StringComparer.OrdinalIgnoreCase);
        readonly Func<InputDevice, bool> isAllowed;
        readonly Func<DateTime> now;
        readonly Action<BluetoothCommand> emit;
        long attempts;
        long rulesEpoch;
        bool disposed;

        /// <param name="isAllowed">Normally <c>d =&gt; gate.IsAllowed(InputService.Bluetooth, d)</c>; an exception means "no".</param>
        /// <param name="utcNow">Clock for the pauses before a retry; tests pass their own.</param>
        /// <param name="onCommand">
        /// Called for every command at the moment it is decided, UNDER the state lock, so the order of calls is exactly
        /// the order of decisions. It must only enqueue (see <see cref="BluetoothDriver"/>), never act.
        /// </param>
        public BluetoothPeerSet(Func<InputDevice, bool> isAllowed, Func<DateTime> utcNow = null, Action<BluetoothCommand> onCommand = null)
        {
            emit = onCommand;
            this.isAllowed = isAllowed ?? throw new ArgumentNullException(nameof(isAllowed));
            now = utcNow ?? (() => DateTime.UtcNow);
        }

        // ---- events from the platform layer ----

        /// <summary>A paired device was found or its name changed.</summary>
        public IReadOnlyList<BluetoothCommand> PeerAppeared(string id, string name)
        {
            var cmds = new List<BluetoothCommand>();
            if (string.IsNullOrEmpty(id)) return cmds;
            lock (l)
            {
                if (disposed) return cmds;
                if (!peers.TryGetValue(id, out var p)) { p = new Peer { Id = id }; peers[id] = p; }
                if (!string.IsNullOrWhiteSpace(name)) p.Name = name.Trim();
            }
            Decide(new[] { id }, cmds);
            return cmds;
        }

        /// <summary>The device is no longer paired.</summary>
        public IReadOnlyList<BluetoothCommand> PeerGone(string id)
        {
            var cmds = new List<BluetoothCommand>();
            lock (l)
            {
                if (disposed || id == null || !peers.TryGetValue(id, out var p)) return cmds;
                peers.Remove(id);
                CloseIfOpen(p, cmds);
            }
            return cmds;
        }

        /// <summary>The gate's rules, mode or switches changed: everybody is asked again.</summary>
        public IReadOnlyList<BluetoothCommand> RulesChanged()
        {
            var cmds = new List<BluetoothCommand>();
            List<string> ids;
            lock (l)
            {
                if (disposed) return cmds;
                rulesEpoch++;
                ids = new List<string>(peers.Keys);
            }
            Decide(ids, cmds);
            return cmds;
        }

        /// <summary>The connection of this attempt is open. False: it is stale (revoked, replaced, disposed) — close it yourself.</summary>
        public bool ConnectionOpened(string id, long attempt)
        {
            lock (l)
            {
                if (disposed || id == null || !peers.TryGetValue(id, out var p) || p.Phase != Phase.Opening || p.Attempt != attempt) return false;
                p.Phase = Phase.Connected;
                p.OpenedAt = now();
                p.Error = null;
                return true;
            }
        }

        /// <summary>
        /// The connection of this attempt failed to open or dropped. <paramref name="reason"/> null is an ordinary
        /// disconnect (the phone went away), else a failure shown as "ошибка: …". A retry follows after a pause
        /// that grows 1, 2, 4 … 60 s. Stale attempts are ignored.
        /// </summary>
        public IReadOnlyList<BluetoothCommand> ConnectionLost(string id, long attempt, string reason)
        {
            var cmds = new List<BluetoothCommand>();
            lock (l)
            {
                if (disposed || id == null || !peers.TryGetValue(id, out var p) || p.Attempt != attempt) return cmds;
                if (p.Phase != Phase.Opening && p.Phase != Phase.Connected) return cmds;
                var t = now();
                if (p.Phase == Phase.Connected && t - p.OpenedAt >= StableAfter) p.Fails = 0;
                p.Phase = Phase.Idle;
                p.Error = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
                double secs = Math.Min(MaxRetry.TotalSeconds, FirstRetry.TotalSeconds * Math.Pow(2, Math.Min(p.Fails, 10)));
                p.Fails++;
                p.RetryAt = t + TimeSpan.FromSeconds(secs);
                Add(cmds, new BluetoothCommand { Kind = BluetoothCommandKind.Close, Id = id, Attempt = attempt });   // release what is left of it
            }
            return cmds;
        }

        /// <summary>Call about once a second: opens the devices whose pause is over — if they are still allowed.</summary>
        public IReadOnlyList<BluetoothCommand> Tick()
        {
            var cmds = new List<BluetoothCommand>();
            List<string> due = null;
            lock (l)
            {
                if (disposed) return cmds;
                var t = now();
                foreach (var p in peers.Values)
                    if (p.Phase == Phase.Idle && t >= p.RetryAt) (due ?? (due = new List<string>())).Add(p.Id);
            }
            if (due != null) Decide(due, cmds);   // the gate is asked again before every retry
            return cmds;
        }

        /// <summary>Closes everything; nothing is opened afterwards.</summary>
        public IReadOnlyList<BluetoothCommand> Dispose()
        {
            var cmds = new List<BluetoothCommand>();
            lock (l)
            {
                if (disposed) return cmds;
                disposed = true;
                foreach (var p in peers.Values) { CloseIfOpen(p, cmds); p.Phase = Phase.Blocked; }
            }
            return cmds;
        }

        // ---- views ----

        public IReadOnlyList<BluetoothPeer> Snapshot()
        {
            var list = new List<BluetoothPeer>();
            lock (l)
            {
                foreach (var p in peers.Values)
                    list.Add(new BluetoothPeer { Id = p.Id, Name = p.Name, State = StateText(p) });
            }
            var byName = StringComparer.CurrentCultureIgnoreCase;
            list.Sort((a, b) =>
            {
                int c = byName.Compare(a.Name, b.Name);
                return c != 0 ? c : string.CompareOrdinal(a.Id, b.Id);
            });
            return list;
        }

        public int ConnectedCount
        {
            get
            {
                lock (l)
                {
                    int n = 0;
                    foreach (var p in peers.Values) if (p.Phase == Phase.Connected) n++;
                    return n;
                }
            }
        }

        /// <summary>This attempt is still the one wanted: the device is in the state "opening" with exactly this attempt.</summary>
        public bool IsCurrent(string id, long attempt)
        {
            lock (l)
                return !disposed && id != null && peers.TryGetValue(id, out var p) && p.Phase == Phase.Opening && p.Attempt == attempt;
        }

        public int PeerCount { get { lock (l) return peers.Count; } }

        static string StateText(Peer p)
        {
            switch (p.Phase)
            {
                case Phase.Connected: return L.T("bt.state.connected");
                case Phase.Blocked: return L.T("bt.state.blocked");
                default: return p.Error != null ? L.T("bt.state.error", p.Error) : L.T("bt.state.waiting");
            }
        }

        // ---- decisions ----

        void Decide(IEnumerable<string> ids, List<BluetoothCommand> cmds)
        {
            foreach (string id in ids)
            {
                for (; ; )
                {
                    long epoch; string name;
                    lock (l)
                    {
                        if (disposed || !peers.TryGetValue(id, out var p)) break;
                        epoch = rulesEpoch;
                        name = p.Name;
                    }
                    bool ok = Ask(id, name);       // outside the lock
                    lock (l)
                    {
                        if (disposed || !peers.TryGetValue(id, out var p)) break;
                        if (epoch != rulesEpoch) continue;      // the rules moved while asking: ask again
                        Apply(p, ok, cmds);
                        break;
                    }
                }
            }
        }

        bool Ask(string id, string name)
        {
            try { return isAllowed(new InputDevice { Id = id, Name = name ?? "" }); }
            catch (Exception) { return false; }
        }

        /// <summary>Caller holds the lock.</summary>
        void Apply(Peer p, bool ok, List<BluetoothCommand> cmds)
        {
            if (!ok)
            {
                CloseIfOpen(p, cmds);
                p.Phase = Phase.Blocked;
                p.Error = null;
                p.Fails = 0;
                return;
            }
            if (p.Phase == Phase.Blocked)
            {
                // newly allowed: open at once
                p.Phase = Phase.Idle;
                p.Fails = 0;
                p.Error = null;
                p.RetryAt = default(DateTime);
            }
            if (p.Phase == Phase.Idle && now() >= p.RetryAt)
            {
                p.Phase = Phase.Opening;
                p.Attempt = ++attempts;
                Add(cmds, new BluetoothCommand { Kind = BluetoothCommandKind.Open, Id = p.Id, Attempt = p.Attempt });
            }
        }

        /// <summary>Caller holds the lock.</summary>
        void CloseIfOpen(Peer p, List<BluetoothCommand> cmds)
        {
            if (p.Phase == Phase.Opening || p.Phase == Phase.Connected)
                Add(cmds, new BluetoothCommand { Kind = BluetoothCommandKind.Close, Id = p.Id, Attempt = p.Attempt });
        }

        /// <summary>Caller holds the lock.</summary>
        void Add(List<BluetoothCommand> cmds, BluetoothCommand c)
        {
            cmds.Add(c);
            if (emit != null) { try { emit(c); } catch (Exception) { } }
        }
    }
}
