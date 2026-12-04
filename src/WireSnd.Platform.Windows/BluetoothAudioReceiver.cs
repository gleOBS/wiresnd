using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using WireSnd.Core.Inputs;

namespace WireSnd.Platform.Windows
{
    /// <summary>
    /// The PC as a Bluetooth speaker (A2DP sink) for paired phones, through the Windows 10 (2004+) API
    /// AudioPlaybackConnection. Windows plays the sound on its default output device itself; WireSnd captures that
    /// output, so this receiver has no audio sink. What it does: for every paired device the gate allows, it keeps a
    /// connection ready (and reopens it after a drop); for every other device it creates none, and takes a
    /// connection away the moment the rules stop allowing it. The decisions are <see cref="BluetoothPeerSet"/>
    /// (no WinRT, tested); this class is the plumbing, the WinRT calls are in a separate class created only on a
    /// supported Windows version.
    /// </summary>
    public sealed class BluetoothAudioReceiver : IInputReceiver, IInputReceiverStatus
    {
        // ---- is it available here ----

        static readonly object probeLock = new object();
        static bool probed, supported;
        static string unsupportedReason = "";

        /// <summary>Windows 10 build 19041 (2004) or newer, and the API is there. Never throws. A missing adapter does not count: it can be switched on later.</summary>
        public static bool IsSupported { get { Probe(); return supported; } }

        /// <summary>"" when supported, else "нужна Windows 10 версии 2004 или новее" and the like.</summary>
        public static string UnsupportedReason { get { Probe(); return unsupportedReason; } }

        static void Probe()
        {
            lock (probeLock)
            {
                if (probed) return;
                bool ok = false;
                string reason;
                try { ok = ProbeCore(out reason); }
                catch (Exception ex) { reason = "Bluetooth недоступен: " + ex.GetType().Name; }
                supported = ok;
                unsupportedReason = ok ? "" : reason;
                probed = true;
            }
        }

        static bool ProbeCore(out string reason)
        {
            reason = "";
#if NETFRAMEWORK
            if (!WindowsAtLeast(10, 0, 19041)) { reason = "нужна Windows 10 версии 2004 или новее"; return false; }
            try
            {
                // the first place where WinRT types are touched, and only on a new enough Windows
                string problem = ProbeApi();
                if (problem.Length > 0) { reason = problem; return false; }
                return true;
            }
            catch (TypeLoadException) { reason = "нужна Windows 10 версии 2004 или новее"; }
            catch (FileNotFoundException) { reason = "нужна Windows 10 версии 2004 или новее"; }
            catch (PlatformNotSupportedException) { reason = "нужна Windows 10 версии 2004 или новее"; }
            catch (COMException) { reason = "Bluetooth недоступен в этой системе"; }
            catch (Exception ex) { reason = "Bluetooth недоступен: " + ex.GetType().Name; }
            return false;
#else
            reason = "Bluetooth поддерживается только в сборке для .NET Framework";
            return false;
#endif
        }

#if NETFRAMEWORK
        // NoInlining: the JIT must not pull the WinRT class into the caller, which also runs on Windows 7.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static string ProbeApi() => WinRtBluetoothBackend.ProbeApi();

        [MethodImpl(MethodImplOptions.NoInlining)]
        static IBluetoothBackend CreateBackend(IBluetoothHost host) => new WinRtBluetoothBackend(host);
#else
        static IBluetoothBackend CreateBackend(IBluetoothHost host) => throw new PlatformNotSupportedException(unsupportedReason);
#endif

        static bool WindowsAtLeast(int major, int minor, int build)
        {
            try
            {
                var v = new OsVersionInfo { Size = Marshal.SizeOf(typeof(OsVersionInfo)) };
                if (RtlGetVersion(ref v) == 0)
                    return v.Major > major || (v.Major == major && (v.Minor > minor || (v.Minor == minor && v.Build >= build)));
            }
            catch (Exception) { }
            var o = Environment.OSVersion.Version;    // honest only with a manifest, so only the fallback
            return o.Major > major || (o.Major == major && (o.Minor > minor || (o.Minor == minor && o.Build >= build)));
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct OsVersionInfo
        {
            public int Size, Major, Minor, Build, Platform;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Csd;
        }

        [DllImport("ntdll.dll")]
        static extern int RtlGetVersion(ref OsVersionInfo info);

        // ---- the receiver ----

        sealed class Host : IBluetoothHost
        {
            readonly BluetoothAudioReceiver r;
            public Host(BluetoothAudioReceiver r) { this.r = r; }
            public void Appeared(string key, string name) => r.OnAppeared(key, name);
            public void Gone(string key) => r.OnGone(key);
            public bool Opened(string key, long attempt) => r.OnOpened(key, attempt);
            public void Lost(string key, long attempt, string reason) => r.OnLost(key, attempt, reason);
            public void Adapter(string problem) => r.OnAdapter(problem);
            public void Enumerated() => r.OnEnumerated();
            public bool IsCurrent(string key, long attempt) => r.driver.Set.IsCurrent(key, attempt);
            public void Say(string message) => r.Say(message);
        }

        readonly IInputGate gate;
        readonly BluetoothDriver driver;
        BluetoothPeerSet set => driver.Set;
        readonly object sync = new object();
        readonly object tickLock = new object();
        readonly Dictionary<string, string> loggedState = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        IBluetoothBackend backend;
        Timer timer;
        string adapterProblem = "";
        bool adapterKnown, started, disposed;

        public InputService Service => InputService.Bluetooth;
        public event Action<string> Log;

        public BluetoothAudioReceiver(IInputGate gate)
        {
            this.gate = gate ?? throw new ArgumentNullException(nameof(gate));
            // a gate that throws means "no" (the set also guards it)
            driver = new BluetoothDriver(d => this.gate.IsAllowed(InputService.Bluetooth, d), null, m => Say("ошибка: " + m));
        }

        /// <summary>Throws only when this Windows cannot do it at all. No adapter / no paired devices is not an error: it waits.</summary>
        public void Start()
        {
            lock (sync)
            {
                if (disposed) throw new ObjectDisposedException(nameof(BluetoothAudioReceiver));
                if (started) return;
                started = true;
            }
            if (!IsSupported) throw new InvalidOperationException(unsupportedReason);
            IBluetoothBackend b;
            try { b = CreateBackend(new Host(this)); }
            catch (Exception ex) { throw new InvalidOperationException("Bluetooth недоступен: " + ex.GetType().Name, ex); }
                        lock (sync)
            {
                if (disposed) { SafeDispose(b); return; }
                backend = b;
                driver.Target = b;
                gate.Changed += OnGateChanged;      // before the first device is looked at: a change is never missed; under the lock, so never after Dispose
            }
            try { b.Start(); }
            catch (Exception ex) { Say("не удалось начать поиск устройств: " + ex.Message); }
            lock (sync) { if (!disposed) timer = new Timer(OnTick, null, 1000, 1000); }
            Say("ожидаю телефоны: этот ПК виден как Bluetooth-колонка для сопряжённых разрешённых устройств");
        }

        public void Dispose()
        {
            IBluetoothBackend b; Timer t;
            lock (sync)
            {
                if (disposed) return;
                disposed = true;
                b = backend; t = timer; backend = null; timer = null;
            }
            try { gate.Changed -= OnGateChanged; } catch (Exception) { }
            if (t != null) { try { t.Dispose(); } catch (Exception) { } }
            // Close what the set knows about first, then the backend (which closes every connection and stops the
            // watcher whatever the set says: nothing may stay open after Dispose).
            try { driver.Shutdown(); } catch (Exception) { }
            if (b != null) SafeDispose(b);
            driver.Target = null;
        }

        static void SafeDispose(IDisposable d) { try { d.Dispose(); } catch (Exception) { } }

        /// <summary>Paired devices with their state: "ожидает", "подключено", "заблокировано" or "ошибка: …".</summary>
        public IReadOnlyList<BluetoothPeer> GetPeers()
        {
            try { return set.Snapshot(); }
            catch (Exception) { return new BluetoothPeer[0]; }
        }

        /// <summary>For the status line: "подключено 1", "нет Bluetooth-адаптера", "нет сопряжённых устройств" …</summary>
        public string Status
        {
            get
            {
                try
                {
                    string problem; lock (sync) problem = adapterProblem;
                    if (problem.Length > 0) return problem;
                    int n = set.ConnectedCount;
                    if (n > 0) return "подключено " + n;
                    var peers = set.Snapshot();
                    if (peers.Count == 0) return "нет сопряжённых устройств";
                    foreach (var p in peers) if (p.State != "заблокировано") return "ожидаю телефон";
                    return "устройства не разрешены";
                }
                catch (Exception) { return ""; }
            }
        }

        // ---- events ----

        void OnGateChanged() => Safe(() => Execute(set.RulesChanged()));

        void OnTick(object _)
        {
            if (disposed || !Monitor.TryEnter(tickLock)) return;
            try
            {
                Execute(set.Tick());
                IBluetoothBackend b; lock (sync) b = backend;
                b?.Tick();
            }
            catch (Exception ex) { Say("внутренняя ошибка: " + ex.Message); }
            finally { Monitor.Exit(tickLock); }
        }

        void OnAppeared(string key, string name)
        {
            Safe(() =>
            {
                Execute(set.PeerAppeared(key, name));
                LogState(key);
            });
        }

        void OnGone(string key)
        {
            Safe(() =>
            {
                Execute(set.PeerGone(key));
                lock (sync) loggedState.Remove(key);
                Say("устройство удалено из сопряжённых: " + key);
            });
        }

        bool OnOpened(string key, long attempt)
        {
            try
            {
                bool ok = set.ConnectionOpened(key, attempt);
                if (ok) LogState(key);
                return ok;
            }
            catch (Exception) { return false; }
        }

        void OnLost(string key, long attempt, string reason)
        {
            Safe(() =>
            {
                Execute(set.ConnectionLost(key, attempt, reason));
                LogState(key);
            });
        }

        void OnAdapter(string problem)
        {
            problem = problem ?? "";
            bool changed;
            lock (sync)
            {
                changed = !adapterKnown || adapterProblem != problem;
                adapterProblem = problem;
                adapterKnown = true;
            }
            if (!changed) return;
            Say(problem.Length > 0 ? problem + " — жду, пока его включат" : "Bluetooth-адаптер доступен");
        }

        void OnEnumerated()
        {
            if (set.PeerCount == 0) Say("сопряжённых устройств нет: сопрягите телефон в параметрах Windows (Bluetooth и устройства)");
        }

        // ---- plumbing ----

        /// <summary>
        /// The commands are already queued in the order they were decided (BluetoothDriver); this runs the queue, one
        /// command at a time, outside any lock. The list itself is not needed.
        /// </summary>
        void Execute(IReadOnlyList<BluetoothCommand> cmds) => driver.Pump();

        /// <summary>One line per change of a device's state, not one per event.</summary>
        void LogState(string key)
        {
            string state = null, name = "";
            foreach (var p in set.Snapshot())
                if (string.Equals(p.Id, key, StringComparison.OrdinalIgnoreCase)) { state = p.State; name = p.Name; break; }
            if (state == null) return;
            lock (sync)
            {
                if (loggedState.TryGetValue(key, out var last) && last == state) return;
                loggedState[key] = state;
            }
            string who = "«" + (name.Length > 0 ? name : key) + "» [" + key + "]";
            if (state == "заблокировано") Say(who + ": не разрешено — соединение не создаётся (разрешите устройство в списке)");
            else if (state == "подключено") Say(who + ": подключено");
            else Say(who + ": " + state);
        }

        void Safe(Action a)
        {
            if (disposed) return;
            try { a(); }
            catch (Exception ex) { Say("внутренняя ошибка: " + ex.Message); }
        }

        void Say(string message)
        {
            try { Log?.Invoke(message); } catch (Exception) { }
        }
    }
}
