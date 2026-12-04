#if NETFRAMEWORK
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Windows.Foundation.Metadata;
using Windows.Media.Audio;
using WireSnd.Core.Inputs;

namespace WireSnd.Platform.Windows
{
    /// <summary>
    /// ALL WinRT calls of the Bluetooth receiver live here (and nowhere else). The class is created only after the
    /// OS version has been checked (BluetoothAudioReceiver.CreateBackend, NoInlining), so on Windows 7/8 the JIT never
    /// sees a WinRT type. Thin: it carries out Open/Close and reports events; who may connect is decided elsewhere.
    /// A connection is created ONLY in <see cref="Open"/>, which the receiver calls only for a device the gate allows.
    /// State is under <c>l</c>; the host and WinRT objects are never called under it; no exception leaves a handler.
    /// </summary>
    sealed class WinRtBluetoothBackend : IBluetoothBackend
    {
        const string AddressProperty = "System.Devices.Aep.DeviceAddress";

        sealed class Entry
        {
            public long Attempt;
            public AudioPlaybackConnection Conn;
            public bool Cancelled;      // under l
            public bool WasOpened;      // under l
        }

        readonly IBluetoothHost host;
        readonly BluetoothAttemptLedger ledger = new BluetoothAttemptLedger();
        readonly object l = new object();
        readonly Dictionary<string, string> deviceIdOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // key -> DeviceInformation.Id
        readonly Dictionary<string, string> keyOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);        // DeviceInformation.Id -> key
        readonly Dictionary<string, Entry> conns = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        DeviceWatcher watcher;
        bool disposed, started, radioBusy;
        int ticks;

        public WinRtBluetoothBackend(IBluetoothHost host)
        {
            this.host = host ?? throw new ArgumentNullException(nameof(host));
        }

        /// <summary>"" when AudioPlaybackConnection exists on this system, else the reason. May throw TypeLoadException and the like — the caller handles them.</summary>
        public static string ProbeApi()
        {
            if (!ApiInformation.IsTypePresent("Windows.Media.Audio.AudioPlaybackConnection"))
                return "нужна Windows 10 версии 2004 или новее";
            return "";
        }

        public void Start()
        {
            lock (l) { if (disposed || started) return; started = true; }
            StartWatcher();
            CheckAdapter();
        }

        // ---- watcher ----

        void StartWatcher()
        {
            DeviceWatcher w = null;
            try
            {
                w = DeviceInformation.CreateWatcher(AudioPlaybackConnection.GetDeviceSelector(), new[] { AddressProperty });
                w.Added += OnAdded;
                w.Removed += OnRemoved;
                w.EnumerationCompleted += OnEnumerated;
                lock (l)
                {
                    if (disposed) { Detach(w); return; }
                    watcher = w;
                }
                w.Start();
                bool stale;
                lock (l) stale = disposed;        // Dispose may have come between the check above and Start: stop it again
                if (stale) Detach(w);
            }
            catch (Exception ex)
            {
                host.Say("не удалось запустить поиск устройств: " + ex.Message);
                lock (l) { if (watcher == w) watcher = null; }
                if (w != null) Detach(w);
            }
        }

        void Detach(DeviceWatcher w)
        {
            try { w.Added -= OnAdded; w.Removed -= OnRemoved; w.EnumerationCompleted -= OnEnumerated; } catch (Exception) { }
            try
            {
                var s = w.Status;
                if (s == DeviceWatcherStatus.Started || s == DeviceWatcherStatus.EnumerationCompleted) w.Stop();
            }
            catch (Exception) { }
        }

        void OnAdded(DeviceWatcher sender, DeviceInformation info)
        {
            try
            {
                string addr = null;
                try { if (info.Properties != null && info.Properties.TryGetValue(AddressProperty, out object o)) addr = o as string; }
                catch (Exception) { }
                string key = BluetoothIds.KeyOf(info.Id, addr);
                lock (l)
                {
                    if (disposed) return;
                    deviceIdOf[key] = info.Id;
                    keyOf[info.Id] = key;
                }
                host.Appeared(key, info.Name);
            }
            catch (Exception ex) { SaySafe("ошибка при чтении устройства: " + ex.Message); }
        }

        void OnRemoved(DeviceWatcher sender, DeviceInformationUpdate update)
        {
            try
            {
                string key;
                lock (l)
                {
                    if (disposed || !keyOf.TryGetValue(update.Id, out key)) return;
                    keyOf.Remove(update.Id);
                    deviceIdOf.Remove(key);
                }
                host.Gone(key);               // the set answers with a Close carrying the right attempt
            }
            catch (Exception ex) { SaySafe("ошибка при удалении устройства: " + ex.Message); }
        }

        void OnEnumerated(DeviceWatcher sender, object args)
        {
            try { host.Enumerated(); }
            catch (Exception) { }
        }

        public void Tick()
        {
            try
            {
                DeviceWatcher dead = null;
                bool restart;
                lock (l)
                {
                    if (disposed || !started) return;
                    ticks++;
                    var w = watcher;
                    if (w != null)
                    {
                        var s = w.Status;
                        if (s == DeviceWatcherStatus.Stopped || s == DeviceWatcherStatus.Aborted) { dead = w; watcher = null; }
                    }
                    restart = watcher == null && ticks % 5 == 0;     // a stopped watcher (adapter switched off, service restarted) is recreated every 5 s
                }
                if (dead != null) Detach(dead);
                if (restart) StartWatcher();
                if (ticks % 20 == 0) CheckAdapter();
            }
            catch (Exception ex) { SaySafe("ошибка опроса: " + ex.Message); }
        }

        // ---- adapter ----

        void CheckAdapter()
        {
            lock (l) { if (disposed || radioBusy) return; radioBusy = true; }
            Task.Run(async () =>
            {
                try
                {
                    var radios = await Radio.GetRadiosAsync();
                    bool any = false, on = false;
                    foreach (var r in radios)
                    {
                        if (r.Kind != RadioKind.Bluetooth) continue;
                        any = true;
                        if (r.State == RadioState.On) on = true;
                    }
                    host.Adapter(!any ? "нет Bluetooth-адаптера" : !on ? "Bluetooth выключен" : "");
                }
                catch (Exception) { /* unknown: keep what was reported before */ }
                finally { lock (l) radioBusy = false; }
            });
        }

        // ---- connections ----

        public void Open(string key, long attempt)
        {
            string deviceId; Entry e; List<Entry> replaced = null;
            if (!ledger.TryBegin(key, attempt, out _)) return;     // closed already (tombstone) or a newer attempt exists
            lock (l)
            {
                if (disposed) { ledger.End(key, attempt); return; }
                if (!deviceIdOf.TryGetValue(key, out deviceId)) deviceId = null;
                if (conns.TryGetValue(key, out var old))
                {
                    if (old.Attempt >= attempt) return;          // a newer connection is already there
                    old.Cancelled = true;
                    (replaced = new List<Entry>()).Add(old);
                    conns.Remove(key);
                }
                e = new Entry { Attempt = attempt };
                if (deviceId != null) conns[key] = e;
            }
            if (replaced != null) foreach (var r in replaced) Release(r);
            if (deviceId == null) { host.Lost(key, attempt, "устройство недоступно"); return; }
            Task.Run(() => OpenAsync(key, e, deviceId));
        }

        async Task OpenAsync(string key, Entry e, string deviceId)
        {
            try
            {
                // the last check before a connection exists: still wanted by the policy, not closed meanwhile
                if (!ledger.IsActive(key, e.Attempt) || !host.IsCurrent(key, e.Attempt) || IsCancelled(e)) { Cancel(key, e); return; }
                var c = AudioPlaybackConnection.TryCreateFromId(deviceId);
                if (c == null) { Fail(key, e, "устройство недоступно"); return; }
                bool cancelled;
                lock (l) { cancelled = e.Cancelled || disposed; if (!cancelled) e.Conn = c; }
                if (cancelled) { DisposeQuietly(c); return; }
                c.StateChanged += (s, a) => OnState(key, e, s);

                await c.StartAsync();
                if (IsCancelled(e)) return;
                var result = await c.OpenAsync();
                if (IsCancelled(e)) return;

                var status = result.Status;
                if (status != AudioPlaybackConnectionOpenResultStatus.Success)
                {
                    Fail(key, e, status == AudioPlaybackConnectionOpenResultStatus.RequestTimedOut ? null
                        : status == AudioPlaybackConnectionOpenResultStatus.DeniedBySystem ? "отклонено системой"
                        : "не удалось открыть (0x" + result.ExtendedError.HResult.ToString("X8") + ")");
                    return;
                }
                lock (l) { if (e.Cancelled || disposed) return; e.WasOpened = true; }
                if (!host.Opened(key, e.Attempt)) { Cancel(key, e); return; }
                // closed between the success and the check above: the state event was ignored (WasOpened was false then)
                if (c.State == AudioPlaybackConnectionState.Closed) OnState(key, e, c);
            }
            catch (Exception ex)
            {
                Fail(key, e, string.IsNullOrEmpty(ex.Message) ? ex.GetType().Name : ex.Message);
            }
        }

        bool IsCancelled(Entry e) { lock (l) return e.Cancelled || disposed; }

        void OnState(string key, Entry e, AudioPlaybackConnection c)
        {
            try
            {
                if (c.State != AudioPlaybackConnectionState.Closed) return;
                lock (l)
                {
                    if (e.Cancelled || disposed || !e.WasOpened) return;     // our own close, or not open yet
                    e.Cancelled = true;
                    if (conns.TryGetValue(key, out var cur) && ReferenceEquals(cur, e)) conns.Remove(key);
                }
                Release(e);
                ledger.End(key, e.Attempt);
                host.Lost(key, e.Attempt, null);
            }
            catch (Exception ex) { SaySafe("ошибка состояния соединения: " + ex.Message); }
        }

        void Fail(string key, Entry e, string reason)
        {
            bool report;
            lock (l)
            {
                report = !e.Cancelled && !disposed;
                e.Cancelled = true;
                if (conns.TryGetValue(key, out var cur) && ReferenceEquals(cur, e)) conns.Remove(key);
            }
            Release(e);
            ledger.End(key, e.Attempt);
            if (report) { try { host.Lost(key, e.Attempt, reason); } catch (Exception) { } }
        }

        /// <summary>Closes this connection without a report (the caller already knows).</summary>
        void Cancel(string key, Entry e)
        {
            lock (l)
            {
                e.Cancelled = true;
                if (conns.TryGetValue(key, out var cur) && ReferenceEquals(cur, e)) conns.Remove(key);
            }
            Release(e);
            ledger.End(key, e.Attempt);
        }

        public void Close(string key, long upToAttempt)
        {
            Entry e;
            ledger.Close(key, upToAttempt);                          // also a tombstone for an Open that has not arrived yet
            lock (l)
            {
                if (!conns.TryGetValue(key, out e) || e.Attempt > upToAttempt) return;
                conns.Remove(key);
                e.Cancelled = true;
            }
            Release(e);
        }

        /// <summary>Disposes the WinRT connection of an entry, once; the connection stops playing.</summary>
        void Release(Entry e)
        {
            AudioPlaybackConnection c;
            lock (l) { c = e.Conn; e.Conn = null; }
            if (c != null) DisposeQuietly(c);
        }

        static void DisposeQuietly(AudioPlaybackConnection c)
        {
            try { c.Dispose(); } catch (Exception) { }
        }

        void SaySafe(string m)
        {
            try { host.Say(m); } catch (Exception) { }
        }

        public void Dispose()
        {
            List<Entry> all; DeviceWatcher w;
            lock (l)
            {
                if (disposed) return;
                disposed = true;
                all = new List<Entry>(conns.Values);
                conns.Clear();
                foreach (var e in all) e.Cancelled = true;
                w = watcher; watcher = null;
            }
            if (w != null) Detach(w);
            foreach (var e in all) Release(e);
        }
    }
}
#endif
