using System;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using WireSnd.Core.Audio;

namespace WireSnd.Core.Inputs
{
    /// <summary>
    /// Runs the receivers of the network players and the one output they share. Knows nothing about WinForms or
    /// Windows audio: the application gives it the gate, a way to open an output and a log.
    ///
    /// A service RUNS if and only if: the master switch is on, the service switch is on, a factory is registered,
    /// and (mode "all except blocked", or at least one device is allowed, or the pairing window is open). Otherwise
    /// its receiver does not exist: no sockets, no announcements. Stopping order: the sound of that service is
    /// closed first, then the receiver is disposed.
    ///
    /// Concurrency: <see cref="IInputGate.Changed"/> arrives on any thread. Work is done by a single runner at a
    /// time (see <see cref="Runner"/>): a second request while it works only sets a flag and the runner goes round
    /// again. No lock is held while calling a factory, a receiver, the output or the log.
    /// </summary>
    public sealed class InputsRuntime : IDisposable
    {
        static readonly TimeSpan OutputIdle = TimeSpan.FromSeconds(10);
        static readonly TimeSpan OutputRetry = TimeSpan.FromSeconds(5);
        static readonly TimeSpan OutputLogGap = TimeSpan.FromSeconds(60);
        const int FirstRetrySeconds = 5, MaxRetrySeconds = 60;

        sealed class Slot
        {
            public InputService Service;
            public Func<string, IInputGate, IInputAudioSink, IInputReceiver> Factory;
            // written by the apply runner under `state`, read by StatusOf
            public IInputReceiver Receiver;
            public string StartedName;
            public string Error;
            public int Fails;
            public DateTime RetryAt;
            public string LoggedError;
            public Action<string> LogHandler;
        }

        readonly InputGate gate;
        readonly Func<IAudioOutput> openOutput;
        readonly Action<string> log;
        readonly Func<DateTime> utcNow;
        // The only player of this version. Per-service / per-device outputs: replace this field by a map
        // "service/device -> InputPlayer (with its own IAudioOutput)", pick the player in Start() below (it is
        // passed to the factory as the IInputAudioSink) and keep one output per player in OutputCore(); the
        // receivers see only IInputAudioSink and do not change.
        readonly InputPlayer player;
        readonly object state = new object();
        readonly List<Slot> slots = new List<Slot>();
        readonly Runner applyRunner, outputRunner;
        string speakerName = "WireSnd";
        DateTime pairingEnd;                        // under state
        volatile bool disposed;

        // output: owned by outputRunner; the flags below come from other threads (under state)
        IAudioOutput output;
        DateTime? idleSince;
        DateTime outputRetryAt;
        bool restartOutputRequested;
        IAudioOutput failedOutput;
        string failedMessage;
        string lastOutputLogged;
        DateTime lastOutputLogAt;

        /// <param name="now">UTC clock; the default is monotonic. Tests pass their own.</param>
        public InputsRuntime(InputGate gate, Func<IAudioOutput> openOutput, Action<string> log, Func<DateTime> now = null)
        {
            this.gate = gate ?? throw new ArgumentNullException(nameof(gate));
            this.openOutput = openOutput ?? throw new ArgumentNullException(nameof(openOutput));
            this.log = log ?? (_ => { });
            if (now == null)
            {
                var start = DateTime.UtcNow;
                var sw = Stopwatch.StartNew();
                now = () => start + sw.Elapsed;
            }
            utcNow = now;
            player = new InputPlayer(gate);          // subscribes to gate.Changed first: the sound stops before anything else reacts
            applyRunner = new Runner(ApplyCore, Say);
            outputRunner = new Runner(OutputCore, Say);
            gate.Changed += OnGateChanged;
            player.SessionChanged += OnSessionChanged;
        }

        /// <summary>Services with a registered factory, in registration order.</summary>
        public IReadOnlyList<InputService> RegisteredServices
        {
            get
            {
                lock (state)
                {
                    var l = new List<InputService>();
                    foreach (var s in slots) l.Add(s.Service);
                    return l;
                }
            }
        }

        /// <summary>
        /// A new service is one registration: the factory gets the speaker name, the gate and the sink and returns
        /// a stopped receiver. Registering again replaces the factory for the next start.
        /// </summary>
        public void Register(InputService service, Func<string, IInputGate, IInputAudioSink, IInputReceiver> factory)
        {
            if (factory == null) throw new ArgumentNullException(nameof(factory));
            lock (state)
            {
                var slot = slots.Find(x => x.Service == service);
                if (slot == null) slots.Add(new Slot { Service = service, Factory = factory });
                else slot.Factory = factory;
            }
            applyRunner.Kick();
        }

        /// <summary>The name phones show. A change restarts the running receivers (the name is in the announcements).</summary>
        public string SpeakerName
        {
            get { lock (state) return speakerName; }
            set
            {
                value = (value ?? "").Trim();
                if (value.Length == 0) return;
                lock (state)
                {
                    if (value == speakerName) return;
                    speakerName = value;
                }
                applyRunner.Kick();
            }
        }

        public InputNowPlaying NowPlaying => player.NowPlaying;

        // ---- pairing window ----

        /// <summary>
        /// Opens the "add a device" window: receivers run and announce themselves even though nobody is allowed
        /// yet. The gate still refuses everyone not allowed — a device only shows up in the list of seen devices.
        /// A zero or negative duration closes the window.
        /// </summary>
        public void StartPairing(TimeSpan duration)
        {
            if (duration > TimeSpan.FromHours(1)) duration = TimeSpan.FromHours(1);
            lock (state) pairingEnd = duration <= TimeSpan.Zero ? default(DateTime) : utcNow() + duration;
            applyRunner.Kick();
        }

        public bool PairingActive { get { lock (state) return utcNow() < pairingEnd; } }

        public DateTime PairingEndsUtc { get { lock (state) return pairingEnd; } }

        /// <summary>Time left of the pairing window on the runtime's own clock; zero when closed.</summary>
        public TimeSpan PairingLeft
        {
            get
            {
                lock (state)
                {
                    var left = pairingEnd - utcNow();
                    return left > TimeSpan.Zero ? left : TimeSpan.Zero;
                }
            }
        }

        // ---- status ----

        public string StatusOf(InputService service)
        {
            Slot slot;
            lock (state) slot = slots.Find(x => x.Service == service);
            if (slot == null) return L.T("in.unsupported");
            if (!gate.IsServiceEnabled(service)) return L.T("in.off");
            IInputReceiver running;
            lock (state)
            {
                running = slot.Receiver;
                if (running == null && slot.Error != null) return L.T("in.error", slot.Error);
            }
            if (running != null)
            {
                // an optional detail from the receiver ("подключено 1"), asked outside the lock; a failing one adds nothing
                string detail = "";
                if (running is IInputReceiverStatus rs)
                {
                    try { detail = (rs.Status ?? "").Trim(); } catch (Exception) { detail = ""; }
                }
                return detail.Length > 0 ? L.T("in.runningDetail", detail) : L.T("in.running");
            }
            return ShouldRun(service) ? L.T("in.starting") : L.T("in.noAllowed");
        }

        // ---- triggers ----

        /// <summary>Brings the state in line with the rules. Idempotent; safe from any thread.</summary>
        public void Apply()
        {
            applyRunner.Kick();
            outputRunner.Kick();
        }

        /// <summary>Once a second from the application: retries, the end of the pairing window, the idle output.</summary>
        public void Tick() => Apply();

        /// <summary>The output device changed: only the output restarts, the receivers stay.</summary>
        public void RestartOutput()
        {
            lock (state) restartOutputRequested = true;
            outputRunner.Kick();
        }

        void OnGateChanged() => applyRunner.Kick();

        void OnSessionChanged() => outputRunner.Kick();

        // ---- receivers ----

        bool ShouldRun(InputService service)
        {
            if (disposed) return false;
            bool registered;
            lock (state) registered = slots.Exists(x => x.Service == service);
            if (!registered || !gate.IsServiceEnabled(service)) return false;
            return gate.Mode == InputAccessMode.AllExceptBlocked || gate.HasAllowedDevices || PairingActive;
        }

        void ApplyCore()
        {
            // Nothing below may abort the pass half way: every slot is handled on its own, and anything that
            // cannot be decided (a throwing gate or clock) means "do not run" — fail closed. A pass that went wrong
            // is simply repeated by the next Apply / Tick (every request runs the whole pass again).
            DateTime? now;      // null: the clock failed — receivers may still be stopped, none is started
            try { now = utcNow(); }
            catch (Exception ex) { now = null; Say(L.T("in.clockFail", ex.Message)); }
            bool master;
            try { master = gate.Enabled; }
            catch (Exception) { master = false; }
            Slot[] all;
            string name;
            lock (state)
            {
                all = slots.ToArray();
                name = speakerName;
                if (disposed || !master) pairingEnd = default(DateTime);   // a window does not outlive the switch
            }
            foreach (var slot in all)
            {
                try { ApplySlot(slot, name, now); }
                catch (Exception ex) { Say(L.T("in.svcInternal", InputServiceNames.Of(slot.Service), ex.Message)); }
            }
        }

        void ApplySlot(Slot slot, string name, DateTime? now)
        {
            bool want;
            try { want = ShouldRun(slot.Service); }
            catch (Exception) { want = false; }
            IInputReceiver running;
            string startedName;
            lock (state) { running = slot.Receiver; startedName = slot.StartedName; }
            if (running != null && (!want || startedName != name)) { Stop(slot); running = null; }
            if (!want)
            {
                lock (state) { slot.Error = null; slot.Fails = 0; slot.LoggedError = null; slot.RetryAt = default(DateTime); }
                return;
            }
            if (running == null && now.HasValue)
            {
                bool due;
                lock (state) due = now.Value >= slot.RetryAt;
                if (due) Start(slot, name, now.Value);
            }
        }

        void Start(Slot slot, string name, DateTime now)
        {
            Func<string, IInputGate, IInputAudioSink, IInputReceiver> factory;
            lock (state) factory = slot.Factory;
            IInputReceiver r = null;
            Action<string> handler = null;
            string svc = InputServiceNames.Of(slot.Service);
            try
            {
                r = factory(name, gate, player);
                if (r == null) throw new InvalidOperationException(L.T("in.noReceiver"));
                handler = m => Say(L.T("in.svcMsg", svc, m));
                r.Log += handler;
                r.Start();
                bool late;
                lock (state)
                {
                    late = disposed;     // disposed while the receiver was starting: it is not kept
                    if (!late)
                    {
                        slot.Receiver = r;
                        slot.StartedName = name;
                        slot.LogHandler = handler;
                        slot.Error = null;
                        slot.Fails = 0;
                        slot.LoggedError = null;
                    }
                }
                if (late)
                {
                    try { player.CloseService(slot.Service); } catch (Exception) { }
                    try { r.Log -= handler; } catch (Exception) { }
                    try { r.Dispose(); } catch (Exception) { }
                    return;
                }
                Say(L.T("in.svcStarted", svc, name));
            }
            catch (Exception ex)
            {
                if (r != null)
                {
                    if (handler != null) { try { r.Log -= handler; } catch (Exception) { } }
                    try { r.Dispose(); } catch (Exception) { }   // a failed start leaves no socket behind
                }
                string msg = string.IsNullOrEmpty(ex.Message) ? ex.GetType().Name : ex.Message;
                bool announce;
                lock (state)
                {
                    slot.Fails++;
                    slot.Error = msg;
                    int secs = (int)Math.Min(MaxRetrySeconds, FirstRetrySeconds * Math.Pow(2, Math.Min(slot.Fails - 1, 10)));
                    slot.RetryAt = now + TimeSpan.FromSeconds(secs);
                    announce = slot.LoggedError != msg;
                    slot.LoggedError = msg;
                }
                if (announce) Say(L.T("in.svcStartErr", svc, msg));
            }
        }

        /// <summary>The sound first, then the receiver: after the receiver is gone nothing of this service plays.</summary>
        void Stop(Slot slot)
        {
            // The receiver is claimed under the lock: whoever gets here first (the runner or Dispose) stops it, the
            // other finds nothing. Whatever throws on the way, the receiver is still disposed.
            IInputReceiver r;
            Action<string> handler;
            lock (state)
            {
                r = slot.Receiver; handler = slot.LogHandler;
                slot.Receiver = null; slot.LogHandler = null; slot.StartedName = null;
            }
            if (r == null) return;
            string svc = InputServiceNames.Of(slot.Service);
            try { player.CloseService(slot.Service); }
            catch (Exception ex) { Say(L.T("in.svcCloseAudioErr", svc, ex.Message)); }
            try
            {
                try { if (handler != null) r.Log -= handler; } catch (Exception) { }
                try { r.Dispose(); }
                catch (Exception ex) { Say(L.T("in.svcStopErr", svc, ex.Message)); }
            }
            finally
            {
                // a session that slipped in while the receiver was shutting down
                try { player.CloseService(slot.Service); }
                catch (Exception ex) { Say(L.T("in.svcCloseAudioErr", svc, ex.Message)); }
            }
            Say(L.T("in.svcStopped", svc));
        }

        // ---- output ----

        void OutputCore()
        {
            DateTime now = utcNow();
            IAudioOutput failed; string failMsg; bool restart;
            lock (state)
            {
                failed = failedOutput; failMsg = failedMessage; failedOutput = null; failedMessage = null;
                restart = restartOutputRequested; restartOutputRequested = false;
            }
            if (disposed) { CloseOutput(); return; }

            if (failed != null && ReferenceEquals(failed, output))
            {
                CloseOutput();
                outputRetryAt = now + OutputRetry;
                LogOutputError(now, failMsg);
            }
            if (restart)
            {
                CloseOutput();
                outputRetryAt = default(DateTime);
            }

            if (player.HasSession)
            {
                idleSince = null;
                if (output == null && now >= outputRetryAt) OpenOutput(now);
            }
            else if (output != null)
            {
                if (idleSince == null) idleSince = now;
                else if (now - idleSince.Value >= OutputIdle) CloseOutput();
            }
        }

        void OpenOutput(DateTime now)
        {
            IAudioOutput o = null;
            try
            {
                o = openOutput();
                if (o == null) throw new InvalidOperationException(L.T("in.outNotOpen"));
                var mine = o;
                // raised on the audio thread: only note it, the runner reacts on the next Tick
                o.Failed += ex =>
                {
                    lock (state)
                    {
                        if (!ReferenceEquals(mine, output) || disposed) return;
                        failedOutput = mine;
                        failedMessage = ex == null ? L.T("in.outFail") : ex.Message;
                    }
                };
                // Publish before Start, which may report a failure synchronously.
                lock (state) output = o;
                o.Start(player);
            }
            catch (Exception ex)
            {
                lock (state) output = null;
                if (o != null) { try { o.Dispose(); } catch (Exception) { } }
                outputRetryAt = now + OutputRetry;
                LogOutputError(now, ex.Message);
            }
        }

        void CloseOutput()
        {
            IAudioOutput o;
            lock (state) { o = output; output = null; }
            idleSince = null;
            if (o == null) return;
            try { o.Dispose(); } catch (Exception ex) { Say(L.T("in.outCloseErr", ex.Message)); }
        }

        /// <summary>One line per distinct error, and the same one again only after a minute.</summary>
        void LogOutputError(DateTime now, string msg)
        {
            if (msg == lastOutputLogged && now - lastOutputLogAt < OutputLogGap) return;
            lastOutputLogged = msg;
            lastOutputLogAt = now;
            Say(L.T("in.outDeviceFail", msg));
        }

        void Say(string m)
        {
            try { log(m); } catch (Exception) { }
        }

        // ---- end ----

        /// <summary>Stops the sound, disposes every receiver, closes the output. After it no socket of the inputs is left.</summary>
        public void Dispose()
        {
            lock (state)
            {
                if (disposed) return;
                disposed = true;
            }
            try
            {
                try { gate.Changed -= OnGateChanged; } catch (Exception) { }
                try { player.SessionChanged -= OnSessionChanged; } catch (Exception) { }
                try { player.CloseAll(); }                  // sound first
                catch (Exception ex) { Say(L.T("in.closeAudioErr", ex.Message)); }
                try { applyRunner.Kick(); applyRunner.Drain(); }
                catch (Exception ex) { Say(L.T("in.stopErr", ex.Message)); }
                try { outputRunner.Kick(); outputRunner.Drain(); }
                catch (Exception ex) { Say(L.T("in.stopOutErr", ex.Message)); }
                // Not only the background runner: it may have been busy elsewhere (or be this very thread), and one
                // failing receiver must not leave the others alive. Every slot is stopped here, each on its own.
                Slot[] all;
                lock (state) all = slots.ToArray();
                foreach (var slot in all)
                {
                    try { Stop(slot); }
                    catch (Exception ex) { Say(L.T("in.svcStopErr", InputServiceNames.Of(slot.Service), ex.Message)); }
                }
            }
            finally
            {
                try { player.Dispose(); } catch (Exception) { }
            }
        }

        /// <summary>
        /// Runs <c>work</c> on one thread at a time. A request made while it runs only marks "again" and returns;
        /// the running thread repeats. The same thread asking again (a callback during the work) never waits.
        /// </summary>
        sealed class Runner
        {
            readonly object l = new object();
            readonly Action work;
            readonly Action<string> say;
            bool running, dirty;
            int owner;

            public Runner(Action work, Action<string> say) { this.work = work; this.say = say; }

            public void Kick()
            {
                lock (l)
                {
                    dirty = true;
                    if (running) return;
                    running = true;
                    owner = Environment.CurrentManagedThreadId;
                }
                for (; ; )
                {
                    lock (l)
                    {
                        if (!dirty) { running = false; owner = 0; Monitor.PulseAll(l); return; }
                        dirty = false;
                    }
                    try { work(); } catch (Exception ex) { say(L.T("in.internalErr", ex.Message)); }
                }
            }

            /// <summary>Waits until the runner that is working (if any, and not this thread) is done.</summary>
            public void Drain()
            {
                lock (l)
                    while (running && owner != Environment.CurrentManagedThreadId) Monitor.Wait(l);
            }
        }
    }
}
