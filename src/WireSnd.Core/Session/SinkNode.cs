using System;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using WireSnd.Core.Audio;
using WireSnd.Core.Clock;
using WireSnd.Core.Codec;
using WireSnd.Core.Net;
using WireSnd.Core.Profiling;
using WireSnd.Core.Protocol;

namespace WireSnd.Core.Session
{
    /// <summary>How a sink came to know its source.</summary>
    public enum SourceOrigin
    {
        None,
        /// <summary>The address was given by the user.</summary>
        Manual,
        /// <summary>Found by the source's broadcast beacon.</summary>
        Beacon,
        /// <summary>Found by asking: the sink sent "who is the source?" to the addresses of its subnets and the source answered.</summary>
        Probe,
        /// <summary>Found by asking one of the addresses given with <see cref="SinkNode.SetSourceHints"/> (the last known source).</summary>
        Hint,
        /// <summary>Found by the beacon on the multicast group.</summary>
        Group,
    }

    /// <summary>The state of the group key as this sink sees it.</summary>
    public enum GroupKeyStatus
    {
        /// <summary>No key on this sink and nothing seen that needs one.</summary>
        Off,
        /// <summary>A key is set and nothing has been refused.</summary>
        Ok,
        /// <summary>This sink has a key; the source it found has none: not connected.</summary>
        SourceHasNoKey,
        /// <summary>This sink has a key; the source's packets do not carry the right tag (another key): not connected.</summary>
        WrongKey,
        /// <summary>This sink has no key; the source is protected by one: not connected.</summary>
        KeyRequired,
        /// <summary>A key was just set and is being derived (about a second): until it is ready the sink neither sends nor accepts anything protected.</summary>
        Deriving,
        /// <summary>The key is right, but the clocks of the two PCs differ by more than 2 minutes: packets are refused as stale.</summary>
        ClockSkew,
    }

    /// <summary>
    /// Shared by the several sinks (outputs) of one process that listen to the same source: the result of the network
    /// calibration is made once and every sink reports it as its wish for the delay (the source serves only a few
    /// calibrations a minute per address). Give the same object to every <see cref="SinkNode.Group"/>.
    /// </summary>
    public sealed class SinkGroup
    {
        volatile int calibratedDelayMs;
        /// <summary>Delay recommended by the last calibration made by any sink of the group, ms; 0 = none.</summary>
        public int CalibratedDelayMs { get => calibratedDelayMs; set => calibratedDelayMs = value; }
    }

    /// <summary>
    /// Receives a source's stream (or the local direct feed) into a jitter buffer and plays it on schedule.
    /// Network mode finds the source by beacon or by a manual IP, subscribes, syncs clocks with it, repairs
    /// losses from RED copies and by NACK, and reports the state of its link back to the source.
    /// </summary>
    public sealed class SinkNode : IDisposable
    {
        const int Frame = PcmFrameBuffer.FrameSamples;
        const long FrameNs = 1_000_000_000L * Frame / SampleTimeline.SampleRate;
        const long SourceTimeoutNs = 3_000_000_000L;
        const int NackWindow = 64;                 // frames behind the newest one worth asking for
        const int NackSlots = 256;
        const int MaxNackTries = 3;
        const int MaxFrameJump = 1000;             // 10 s, the size of the buffer: beyond it is garbage or a restart
        const long LossWindowNs = 5_000_000_000L;
        const long LivePeakHoldNs = 600_000_000_000L;
        const long MaxScheduleNs = 3_000_000_000L; // a delay change announced further ahead than this is taken as garbage: at once
        const long CommandRetryNs = 200_000_000;   // a room command is repeated this often…
        const long CommandTimeoutNs = 5_000_000_000L;   // …until the list shows its result, for 5 s at most

        /// <summary>Jitter buffer of the network mode; null for the sink on the source PC.</summary>
        public FrameJitterBuffer Buffer { get; }
        /// <summary>Direct PCM feed from the source on this PC; null in network mode.</summary>
        public PcmFrameBuffer LocalBuffer { get; }
        public PlayoutEngine Playout { get; }
        public bool IsLocal { get; }

        readonly object outputGate = new object();   // output and started: SetOutput vs Start vs Dispose
        IAudioOutput output;
        bool started;
        IMonotonicClock clock;
        readonly NetConfig net;
        readonly IPAddress manualSource;
        readonly ClockSyncClient clockClient;
        readonly Socket sock;
        readonly DelayMonitor monitor = new DelayMonitor();
        readonly long[] nackFrame = new long[NackSlots];
        readonly long[] nackAt = new long[NackSlots];
        readonly int[] nackTries = new int[NackSlots];
        readonly byte[] nackPkt = new byte[NackPacket.Size + ControlAuth.TrailerSize];
        Socket discovery;
        Thread rx, tx, disc;
        volatile IPEndPoint source;
        volatile bool disposed;
        readonly object leaveGate = new object();   // a Subscribe never follows the Unsubscribe of Dispose
        bool left;                                  // under leaveGate
        volatile int sourceDelayMs, calibratedDelayMs, liveDelayMs, lossPermille, lossBurst;
        volatile bool sourceDelayAuto, calibrating;
        long lastPacketNs;
        uint streamId;
        volatile uint knownStream;                 // stream id of the source, from its beacon or its media (for commands)
        volatile SourceOrigin sourceOrigin;
        volatile SourceNode owner;                 // the source on this PC (local sink only)
        readonly GroupAuthChannel auth;
        volatile GroupSecurity security;
        readonly object keyGate = new object();
        volatile GroupKeyStatus keyProblem;
        readonly HashSet<IPAddress> rejecters = new HashSet<IPAddress>();   // addresses that sent refused packets while we had no source
        long rejectersSinceNs;
        // keyed media: the frames taken lately (a repeated packet never reaches the buffer) and the newest one
        readonly long[] seenFrame = NewSeen();
        long keyedHigh = -1;
        const int SeenSlots = 2048;
        static long[] NewSeen() { var a = new long[SeenSlots]; for (int i = 0; i < a.Length; i++) a[i] = -1; return a; }
        volatile IPAddress[] hints = Array.Empty<IPAddress>();
        volatile bool hintsChanged;
        Thread find;
        readonly HashSet<IPAddress> queried = new HashSet<IPAddress>();
        readonly uint askerId = SecureRandom.NextId();
        uint querySeq;
        volatile int announcedDelay;
        volatile bool announcedAuto, announcedTest;
        int multicastJoined;

        /// <summary>The sinks of this process that listen to the same source share this (see <see cref="SinkGroup"/>).</summary>
        public SinkGroup Group { get; set; }

        /// <summary>Tests: silence from the source this long before the sink starts asking (default 3 s).</summary>
        internal long QuietNs = 3_000_000_000L;
        /// <summary>Tests: a scan of the subnets starts this often while the source is not found (default 12 s).</summary>
        internal long ScanCycleNs = 12_000_000_000L;
        /// <summary>Questions a second (default 100).</summary>
        internal double ProbeRate = 100;
        /// <summary>Tests: the addresses to scan instead of the subnets of this PC.</summary>
        internal Func<List<IPAddress>> TestScan;
        /// <summary>Tests: called for every "who is the source?" sent.</summary>
        internal Action<IPAddress> TestOnQuery;
        internal long QueriesSent;
        /// <summary>Interfaces on which the multicast group was joined (0 = no beacon through the group can arrive).</summary>
        internal int MulticastJoined => multicastJoined;
        internal long AuthRejected => auth.RejectedCount;
        internal Func<long> TestWallClock { set { var s = security; if (s != null) s.Control.NowMs = value; } }

        // receive-thread state
        long highest = -1, jumpCandidate = long.MinValue / 2;
        int redSpan;
        long winStartNs;
        int winExpected, winLost, winBurst, prevExpected, prevLost, prevBurst;
        long livePeakNs;
        int livePeakMs;

        /// <summary>Tests simulate a lossy link by dropping received media packets here.</summary>
        internal Func<PacketHeader, bool> TestDrop;

        volatile string sourceName;
        public string SourceName => sourceName;
        long packets, redRecovered, rtxRecovered, nacksSent;
        public long Packets => Interlocked.Read(ref packets);
        public long RedRecovered => Interlocked.Read(ref redRecovered);
        public long RtxRecovered => Interlocked.Read(ref rtxRecovered);
        public long NacksSent => Interlocked.Read(ref nacksSent);
        public event Action<string> Log;

        // The room: name, volume, mute and trim. Both the user of this sink and other devices of the group may change
        // them. The state (volume, mute, trim) carries one revision that grows with every change, whoever made it: a
        // local change takes revision + 1; the source numbers its command one above the newest revision it knows
        // of, and the command is applied only if that is above the current one. So a command that was
        // overtaken by a local change (or a repeated/reordered copy of an old one) is ignored instead of
        // pulling the value back, and the Subscribe that follows tells the source what won.
        readonly object roomGate = new object();
        string name = DefaultName();
        int volumePermille = 1000;
        bool muted;
        int trimMs;
        uint roomRevision;
        volatile uint roomId = RandomRoomId();

        /// <summary>
        /// Another device changed the volume or mute of this sink (arguments: volume ‰, muted). Raised on the
        /// receive thread — or, for the sink on the source PC, on the thread that called
        /// <see cref="SourceNode.SetSinkVolume"/> — so a UI handler must marshal to its own thread.
        /// Not raised for changes made through this object's own properties.
        /// </summary>
        public event Action<int, bool> VolumeChanged;

        /// <summary>
        /// Another device changed the volume, mute or trim of this room (arguments: volume ‰, muted, trim ms): the
        /// source, or a sink of the group through the source. Same threads and rules as <see cref="VolumeChanged"/>,
        /// which is raised as well when volume or mute changed.
        /// </summary>
        public event Action<int, bool, int> RoomChanged;

        /// <summary>
        /// Stable id of this room (non-zero, random by default). The application keeps it between runs so that the
        /// source and the other sinks recognise the room after a restart, whatever port the sink gets.
        /// Setting 0 picks a new random one.
        /// </summary>
        public uint RoomId
        {
            get => roomId;
            set
            {
                if (value == 0) value = RandomRoomId();
                if (value == roomId) return;
                roomId = value;
                SendSubscribe();
            }
        }

        static uint RandomRoomId()
        {
            var b = Guid.NewGuid().ToByteArray();
            uint v = BitConverter.ToUInt32(b, 0) ^ BitConverter.ToUInt32(b, 8);
            return v == 0 ? 1u : v;
        }

        /// <summary>Name of the room shown on the source, up to 32 characters; the computer name by default.</summary>
        public string Name
        {
            get { lock (roomGate) return name; }
            set
            {
                string n = CleanName(value);
                lock (roomGate)
                {
                    if (n == name) return;
                    name = n;
                }
                SendSubscribe();
            }
        }

        /// <summary>Volume, 0..1000 ‰; the scale is described at <see cref="PlayoutEngine.VolumePermille"/>.</summary>
        public int VolumePermille
        {
            get { lock (roomGate) return volumePermille; }
            set => Update(value, null, null);
        }

        public bool Muted
        {
            get { lock (roomGate) return muted; }
            set => Update(null, value, null);
        }

        /// <summary>Room trim, ms, -300..300: shifts this sink against the others (applied to <see cref="PlayoutEngine.TrimMs"/>).</summary>
        public int TrimMs
        {
            get { lock (roomGate) return trimMs; }
            set => Update(null, null, value);
        }

        /// <summary>Revision of the (volume, mute, trim) state: grows by one with every change, local or remote.</summary>
        public uint VolumeRevision { get { lock (roomGate) return roomRevision; } }

        /// <summary>Sets volume (0..1000 ‰) and mute in one step, as the user of this sink.</summary>
        public void SetVolume(int permille, bool mute) => Update(permille, mute, null);

        /// <summary>A local change; null = leave that part of the state as it is (it may just have been changed remotely).</summary>
        void Update(int? permille, bool? mute, int? trim)
        {
            bool changedNothing = false;
            lock (roomGate)
            {
                if (!Change(permille ?? volumePermille, mute ?? muted, trim ?? trimMs)) { changedNothing = true; }
                else roomRevision++;
            }
            FlushNotes();
            if (changedNothing) return;
            SendSubscribe();   // the source shows the new value without waiting for the keep-alive
        }

        /// <summary>Caller holds roomGate.</summary>
        bool Change(int permille, bool mute, int trim)
        {
            permille = Math.Max(0, Math.Min(1000, permille));
            trim = SubscribePacket.ClampTrim(trim);
            if (permille == volumePermille && mute == muted && trim == trimMs) return false;
            volumePermille = permille;
            muted = mute;
            trimMs = trim;
            Playout.VolumePermille = permille;
            Playout.Muted = mute;
            ApplyTrim(trim, Playout.DelayMs);
            return true;
        }

        const int MinHeadroomMs = 30;
        int clampLogged = int.MinValue;

        /// <summary>
        /// The room trim as the playout gets it: a negative trim moves playing earlier, but a sample cannot play before
        /// it has arrived, which takes about the shared delay. So it is limited to what the delay leaves, minus a
        /// 30 ms headroom, and goes up again when the delay does. The room keeps (and reports) the value that was asked for.
        /// </summary>
        // Caller holds roomGate. FlushNotes runs after releasing it.
        void ApplyTrim(int requested, int delayMs)
        {
            int eff = Math.Max(requested, MinHeadroomMs - delayMs);
            Playout.SetTiming(delayMs, eff);
            if (eff == requested) clampLogged = int.MinValue;
            else if (clampLogged != eff)
            {
                clampLogged = eff;
                lock (pendingNotes) pendingNotes.Add(L.T("sink.trimLimited", requested, eff, delayMs));
            }
        }

        readonly List<string> pendingNotes = new List<string>();

        void FlushNotes()
        {
            string[] n;
            lock (pendingNotes) { if (pendingNotes.Count == 0) return; n = pendingNotes.ToArray(); pendingNotes.Clear(); }
            foreach (var s in n) Log?.Invoke(s);
        }

        /// <summary>The trim the playout actually uses, ms (see <see cref="TrimMs"/>).</summary>
        public int EffectiveTrimMs => Playout.TrimMs;

        /// <summary>
        /// A room command of the source. <paramref name="revision"/> null = the sink on the source PC,
        /// called directly: always the newest change. <paramref name="trim"/> null = leave the trim as it is.
        /// </summary>
        internal void ApplyRemoteRoom(int permille, bool mute, int? trim, uint? revision)
        {
            bool volChanged, trimChanged, m;
            int v, t;
            lock (roomGate)
            {
                int oldV = volumePermille, oldT = trimMs;
                bool oldM = muted;
                if (revision.HasValue)
                {
                    if ((int)(revision.Value - roomRevision) <= 0) return;   // overtaken by a newer change, or a repeat
                    Change(permille, mute, trim ?? trimMs);
                    roomRevision = revision.Value;
                }
                else if (Change(permille, mute, trim ?? trimMs)) roomRevision++;
                v = volumePermille; m = muted; t = trimMs;
                volChanged = v != oldV || m != oldM;
                trimChanged = t != oldT;
            }
            FlushNotes();
            if (volChanged) VolumeChanged?.Invoke(v, m);
            if (volChanged || trimChanged) RoomChanged?.Invoke(v, m, t);
        }

        internal void ApplyRemoteVolume(int permille, bool mute, uint? revision) => ApplyRemoteRoom(permille, mute, null, revision);

        /// <summary>Name, volume and mute from one snapshot.</summary>
        internal void GetRoom(out string roomName, out int permille, out bool mute)
        {
            lock (roomGate)
            {
                roomName = name;
                permille = volumePermille;
                mute = muted;
            }
        }

        /// <summary>Name, volume, mute and trim from one snapshot.</summary>
        internal void GetRoom(out string roomName, out int permille, out bool mute, out int trim)
        {
            lock (roomGate)
            {
                roomName = name;
                permille = volumePermille;
                mute = muted;
                trim = trimMs;
            }
        }

        static string DefaultName()
        {
            try { return CleanName(Environment.MachineName); }
            catch (InvalidOperationException) { return ""; }
        }

        static string CleanName(string s)
        {
            s = (s ?? "").Trim();
            if (s.Length > SubscribePacket.MaxNameChars)
            {
                int n = SubscribePacket.MaxNameChars;
                if (char.IsHighSurrogate(s[n - 1])) n--;   // not half of a pair
                s = s.Substring(0, n);
            }
            return s;
        }

        public IPEndPoint Source => source;
        /// <summary>How the source was found: given by hand, or by its beacon. None until found.</summary>
        public SourceOrigin SourceFoundBy => sourceOrigin;
        /// <summary>Raised when a source is found (the first one, or another one): its address and how it was found. Any thread.</summary>
        public event Action<IPEndPoint, SourceOrigin> SourceFound;
        public ClockEstimate Clock => clockClient != null ? clockClient.Latest : default;
        /// <summary>Delay announced by the source and in force now, ms; 0 until the first announcement.</summary>
        public int SourceDelayMs => sourceDelayMs;
        public bool SourceDelayAuto => sourceDelayAuto;
        /// <summary>Result of the last calibration, ms; 0 = not calibrated.</summary>
        public int CalibratedDelayMs => calibratedDelayMs;
        /// <summary>Delay the live stream has needed lately, ms; 0 = not enough data.</summary>
        public int LiveDelayMs => liveDelayMs;
        /// <summary>Primary packets lost over the last ~10 s, ‰ (before RED and NACK repair).</summary>
        public int LossPermille => lossPermille;
        public long Late => Buffer != null ? Buffer.Late : LocalBuffer.Late;
        public long ConcealedFrames => Buffer != null ? Buffer.ConcealedFrames : 0;

        SinkNode(IAudioOutput output, bool local, IPAddress manualSource, NetConfig net, IMonotonicClock clock)
        {
            this.output = output;
            this.clock = clock ?? StopwatchClock.Instance;
            this.net = net ?? new NetConfig();
            this.manualSource = manualSource;
            IsLocal = local;
            auth = new GroupAuthChannel(() => security, m => Log?.Invoke(m), this.clock);
            auth.Rejected = NoteReject;
            for (int i = 0; i < NackSlots; i++) nackFrame[i] = -1;

            if (local)
            {
                LocalBuffer = new PcmFrameBuffer();
                Playout = new PlayoutEngine(LocalBuffer, IdentityClock.Instance);
                return;
            }
            Buffer = new FrameJitterBuffer(new OpusFrameDecoder());
            clockClient = new ClockSyncClient(this.clock);
            try
            {
                clockClient.Auth = auth;
                Playout = new PlayoutEngine(Buffer, new SyncedClock(clockClient));
                sock = UdpSockets.Create(0);
            }
            catch
            {
                // The clock client already owns a socket and two background threads.
                clockClient.Dispose();
                throw;
            }
        }

        /// <summary>Sink on the source PC; connect it with <see cref="SourceNode.AttachLocal"/>.</summary>
        public static SinkNode Local(IAudioOutput output) => new SinkNode(output, true, null, null, null);

        /// <param name="manualSource">null = take the first source that broadcasts a beacon</param>
        public static SinkNode Network(IAudioOutput output, IPAddress manualSource, NetConfig net = null, IMonotonicClock clock = null)
            => new SinkNode(output, false, manualSource, net, clock);

        public void Start()
        {
            if (!IsLocal)
            {
                rx = new Thread(RxLoop) { IsBackground = true, Name = "Sink.rx", Priority = ThreadPriority.AboveNormal };
                tx = new Thread(SubscribeLoop) { IsBackground = true, Name = "Sink.subscribe" };
                rx.Start();
                tx.Start();

                if (manualSource != null) SetSource(new IPEndPoint(manualSource, net.MediaPort), null, SourceOrigin.Manual);
                StartDiscovery();
                if (manualSource == null)
                {
                    find = new Thread(FindLoop) { IsBackground = true, Name = "Sink.find" };
                    find.Start();
                }
            }
            lock (outputGate)
            {
                started = true;
                output?.Start(Playout);
            }
        }

        /// <summary>Whether an audio output is attached (see <see cref="SetOutput"/>).</summary>
        public bool HasOutput { get { lock (outputGate) return output != null; } }

        /// <summary>
        /// Replaces the audio output without touching anything else: the old output is stopped and released, the new one
        /// starts at once (if the sink is started); sockets, subscription, clock model, buffers, name, volume, trim and
        /// revisions stay as they are, so the source sees nothing. null = no output: the sink keeps receiving and
        /// waits. After a pause the new output joins the schedule by itself (the playout starts afresh at its first
        /// callback). Meant for a device that failed or came back. Any thread; safe against the receive thread and the
        /// audio thread. If the new output fails to start, it is disposed, the sink stays without output and the
        /// exception is rethrown.
        /// </summary>
        public void SetOutput(IAudioOutput newOutput)
        {
            lock (outputGate)
            {
                if (disposed) { newOutput?.Dispose(); return; }
                var old = output;
                if (ReferenceEquals(old, newOutput)) return;
                output = null;
                if (old != null)
                {
                    try { old.Dispose(); }
                    catch (Exception ex) { Log?.Invoke(L.T("sink.outStopErr", ex.Message)); }   // the old device is probably broken
                }
                if (newOutput == null)
                {
                    Log?.Invoke(L.T("sink.outOff"));
                    return;
                }
                output = newOutput;
                if (!started) return;
                Playout.RequestRestart();
                try { newOutput.Start(Playout); }
                catch
                {
                    output = null;
                    try { newOutput.Dispose(); } catch (Exception) { }
                    throw;
                }
                Log?.Invoke(L.T("sink.outReplaced"));
            }
        }

        /// <summary>Marks this sink as the one on the source PC and takes the source's clock.</summary>
        internal void AttachOwner(SourceNode source, IMonotonicClock sourceClock)
        {
            owner = source;
            clock = sourceClock;
        }

        /// <summary>The source stopped feeding this sink (<see cref="SourceNode.DetachLocal"/>).</summary>
        internal void DetachOwner() => owner = null;

        // ---- the shared delay: announced by the source, in force at the moment it names ----

        readonly object delayGate = new object();
        int pendingDelayMs;
        long pendingAtNs;                 // local time
        bool pendingActive;
        volatile int delayGen;
        long lastApplyAtNs;               // newest "effective at" seen from this source (its clock)
        uint beaconStream;

        /// <summary>
        /// The delay of the source. <paramref name="applyAtRemoteNs"/> (source clock, 0 = not stated) is the moment it
        /// takes effect: if that is ahead and the clocks are in sync, the change waits for it, so that every sink switches
        /// together; otherwise it is applied at once.
        /// </summary>
        internal void ApplySourceDelay(int delayMs, bool auto, long applyAtRemoteNs = 0, bool announce = false)
        {
            if (delayMs < DelayPolicy.MinDelayMs || delayMs > DelayPolicy.MaxDelayMs) return;
            bool changed = false;
            lock (delayGate)
            {
                if (applyAtRemoteNs != 0)
                {
                    if (applyAtRemoteNs < lastApplyAtNs) return;   // an announcement overtaken by a newer one
                    lastApplyAtNs = applyAtRemoteNs;
                }
                sourceDelayAuto = auto;

                long wait = 0;
                if (applyAtRemoteNs != 0)
                {
                    long nowRemote;
                    if (IsLocal) nowRemote = clock.NowNs;
                    else
                    {
                        var c = clockClient.Latest;
                        nowRemote = c.Valid ? c.ToRemote(clock.NowNs) : long.MinValue;
                    }
                    if (nowRemote != long.MinValue) wait = applyAtRemoteNs - nowRemote;
                }

                if (wait <= 0 || wait > MaxScheduleNs)
                {
                    CancelPending();
                    changed = ApplyDelayNow(delayMs);
                }
                else if (delayMs == sourceDelayMs) CancelPending();
                else if (!(pendingActive && pendingDelayMs == delayMs))
                {
                    int gen = ++delayGen;
                    pendingActive = true;
                    pendingDelayMs = delayMs;
                    pendingAtNs = clock.NowNs + wait;
                    long at = pendingAtNs;
                    new Thread(() => RunPendingDelay(gen, delayMs, at, announce)) { IsBackground = true, Name = "Sink.delay" }.Start();
                }
            }
            FlushNotes();
            if (changed && announce) Log?.Invoke(L.T("sink.delayFromSource", delayMs));
        }

        /// <summary>Caller holds delayGate.</summary>
        void CancelPending()
        {
            if (!pendingActive) return;
            pendingActive = false;
            delayGen++;
        }

        /// <summary>Caller holds delayGate.</summary>
        bool ApplyDelayNow(int delayMs)
        {
            if (sourceDelayMs == delayMs) return false;
            lock (roomGate)
            {
                ApplyTrim(trimMs, delayMs);
                sourceDelayMs = delayMs;
            }
            return true;
        }

        void RunPendingDelay(int gen, int delayMs, long atNs, bool announce)
        {
            while (true)
            {
                if (disposed || delayGen != gen) return;
                long rem = atNs - clock.NowNs;
                if (rem <= 0) break;
                if (rem > 25_000_000) Thread.Sleep((int)(rem / 1_000_000) - 20);   // the timer is coarse: sleep short, then spin
                else Thread.SpinWait(200);
            }
            bool changed;
            lock (delayGate)
            {
                if (delayGen != gen) return;
                pendingActive = false;
                changed = ApplyDelayNow(delayMs);
            }
            FlushNotes();
            if (changed && announce) Log?.Invoke(L.T("sink.delayFromSourceSwitch", delayMs));
        }

        void StartDiscovery()
        {
            try
            {
                discovery = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                discovery.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                discovery.Bind(new IPEndPoint(IPAddress.Any, net.DiscoveryPort));
                try { discovery.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true); } catch (SocketException) { }
                JoinGroup();
            }
            catch (SocketException ex)
            {
                if (manualSource == null)
                    Log?.Invoke(L.T("sink.noDiscovery", net.DiscoveryPort, ex.Message));
                return;
            }
            disc = new Thread(DiscoveryLoop) { IsBackground = true, Name = "Sink.discovery" };
            disc.Start();
        }

        /// <summary>Joins the multicast group on every interface (best effort: an interface that refuses is skipped).</summary>
        void JoinGroup()
        {
            var g = net.MulticastGroup;
            if (g == null) return;
            foreach (var i in UdpSockets.LocalIPv4())
            {
                try
                {
                    discovery.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(g, i.Address));
                    multicastJoined++;
                }
                catch (SocketException) { }
                catch (ArgumentException) { }
            }
        }

        static string HowFound(SourceOrigin origin)
        {
            switch (origin)
            {
                case SourceOrigin.Manual: return L.T("sink.origin.manual");
                case SourceOrigin.Probe: return L.T("sink.origin.probe");
                case SourceOrigin.Hint: return L.T("sink.origin.hint");
                case SourceOrigin.Group: return L.T("sink.origin.group");
                default: return L.T("sink.origin.beacon");
            }
        }

        void SetSource(IPEndPoint ep, string name, SourceOrigin origin)
        {
            source = ep;
            sourceName = name;
            sourceOrigin = origin;
            lock (delayGate) { lastApplyAtNs = 0; beaconStream = 0; }
            ClearRooms();
            Interlocked.Exchange(ref lastPacketNs, clock.NowNs);
            clockClient.SetServer(new IPEndPoint(ep.Address, net.ClockPort));
            Log?.Invoke(L.T("sink.sourceFound", ep.Address, name != null ? " (" + name + ")" : "", HowFound(origin)));
            SourceFound?.Invoke(ep, origin);
            SendSubscribe();
        }

        void DiscoveryLoop()
        {
            var buf = new byte[1500];
            EndPoint ep = new IPEndPoint(IPAddress.Any, 0);
            while (!disposed)
            {
                int len;
                IPPacketInformation pi = default;
                SocketFlags fl = SocketFlags.None;
                try { len = discovery.ReceiveMessageFrom(buf, 0, buf.Length, ref fl, ref ep, out pi); }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { if (disposed) return; continue; }

                var g = net.MulticastGroup;
                bool viaGroup = g != null && pi.Address != null && pi.Address.Equals(g);
                var from = (IPEndPoint)ep;
                if (!OpenBeacon(buf, ref len, from)) continue;
                if (!BeaconPacket.TryRead(buf, len, out var b)) continue;

                var cur = source;
                if (cur != null && cur.Equals(from)) { ApplyBeacon(b); continue; }
                if (manualSource != null) continue;
                bool idle = clock.NowNs - Interlocked.Read(ref lastPacketNs) > SourceTimeoutNs;
                if (cur == null || idle)
                {
                    SetSource(new IPEndPoint(from.Address, from.Port), b.Name, viaGroup ? SourceOrigin.Group : SourceOrigin.Beacon);
                    ApplyBeacon(b);
                }
            }
        }

        /// <summary>Checks the group key on a control packet of the source (strips the trailer); a good one clears an earlier problem.</summary>
        bool OpenBeacon(byte[] buf, ref int len, EndPoint from)
        {
            if (!auth.OpenControl(buf, ref len, from)) return false;
            keyProblem = GroupKeyStatus.Off;
            return true;
        }

        // ---- finding the source when the broadcast does not reach: hints, then a question to every address of the subnets ----

        /// <summary>
        /// Addresses where the source was or may be (the application passes the last one that worked). While no source is
        /// found they are asked first, every second, without waiting for the quiet time. Any thread.
        /// </summary>
        public void SetSourceHints(IEnumerable<IPAddress> addresses)
        {
            var l = new List<IPAddress>();
            if (addresses != null)
                foreach (var a in addresses)
                    if (a != null && a.AddressFamily == AddressFamily.InterNetwork && l.Count < 16 && !l.Contains(a)) l.Add(a);
            hints = l.ToArray();
            hintsChanged = true;
        }

        /// <summary>The state of the group key: whether the source was refused for it (and why).</summary>
        public GroupKeyStatus GroupKeyState
        {
            get
            {
                var sc = security;
                if (sc != null && !sc.Ready) return GroupKeyStatus.Deriving;
                var p = keyProblem;
                if (p != GroupKeyStatus.Off) return p;
                return sc != null ? GroupKeyStatus.Ok : GroupKeyStatus.Off;
            }
        }

        /// <summary>
        /// Pass phrase of the group, "" = none. Without the same key as the source's this sink does not connect: beacons,
        /// room lists and commands without the right tag are ignored. Set it before <see cref="Start"/> or at any time.
        /// </summary>
        public string GroupKey
        {
            get { var s = security; return s != null ? s.Phrase : ""; }
            set
            {
                var phrase = (value ?? "").Trim();
                lock (keyGate)
                {
                    var cur = security;
                    if ((cur != null ? cur.Phrase : "") == phrase) return;
                    keyProblem = GroupKeyStatus.Off;
                    knownStream = 0;
                    if (phrase.Length == 0) security = null;
                    else if (GroupKeys.IsCached(phrase)) security = GroupSecurity.Create(phrase);
                    else
                    {
                        // Deriving takes about a second: not here. Meanwhile a key IS set (nothing is sent in the clear, nothing
                        // is accepted), with keys nobody has; the real ones replace them when they are ready.
                        var pending = GroupSecurity.CreatePending(phrase);
                        security = pending;
                        System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                        {
                            var real = GroupSecurity.Create(phrase);
                            lock (keyGate) { if (!ReferenceEquals(security, pending)) return; security = real; }
                            if (!disposed) { Log?.Invoke(L.T("grp.keyReady")); SendSubscribe(); }
                        });
                    }
                }
                Log?.Invoke(L.T(phrase.Length == 0 ? "grp.keyCleared" : "grp.keySet"));
                SendSubscribe();
            }
        }

        /// <summary>false while a key that was just set is still being derived.</summary>
        public bool GroupKeyReady { get { var s = security; return s == null || s.Ready; } }

        /// <summary>
        /// A refused packet. It changes <see cref="GroupKeyState"/> only if it came from the source we are connected to, or
        /// from an address we asked ourselves (a question or a hint), or — with no source yet — if that is the only address
        /// that has been refused lately. Any other host on the network cannot spoil the state; it only reaches the (rate-limited) Log.
        /// </summary>
        void NoteReject(AuthResult why, bool keyed, EndPoint from)
        {
            var ip = from as IPEndPoint;
            if (ip == null) return;
            var addr = ip.Address;
            var cur = source;
            bool trusted = cur != null && cur.Address.Equals(addr);
            if (!trusted) lock (queried) trusted = queried.Contains(addr);
            if (!trusted) trusted = Array.IndexOf(hints, addr) >= 0;
            if (!trusted && cur == null)
            {
                lock (rejecters)
                {
                    long now = clock.NowNs;
                    if (now - rejectersSinceNs > 60_000_000_000L) { rejecters.Clear(); rejectersSinceNs = now; }
                    rejecters.Add(addr);
                    trusted = rejecters.Count == 1;
                }
            }
            if (!trusted) return;
            if (!keyed) keyProblem = GroupKeyStatus.KeyRequired;
            else if (why == AuthResult.NoTrailer) keyProblem = GroupKeyStatus.SourceHasNoKey;
            else if (why == AuthResult.BadTag) keyProblem = GroupKeyStatus.WrongKey;
            else if (why == AuthResult.Stale) keyProblem = GroupKeyStatus.ClockSkew;
        }

        bool Searching() => source == null || clock.NowNs - Interlocked.Read(ref lastPacketNs) > SourceTimeoutNs;

        void FindLoop()
        {
            var limiter = new RateLimiter(ProbeRate, Math.Max(2, ProbeRate / 10));
            bool was = false;
            long nextHint = 0, nextCycle = 0;
            List<IPAddress> queue = null;
            int qi = 0;
            while (!disposed)
            {
                Thread.Sleep(10);
                long now = clock.NowNs;
                if (!Searching()) { was = false; queue = null; continue; }
                if (!was)
                {
                    was = true;
                    nextHint = now;
                    nextCycle = now + QuietNs;
                    queue = null;
                }
                if (hintsChanged) { hintsChanged = false; nextHint = now; }
                if (now >= nextHint)
                {
                    nextHint = now + 1_000_000_000L;
                    foreach (var h in hints) SendQuery(h);
                }
                if (queue == null && now >= nextCycle)
                {
                    nextCycle = now + ScanCycleNs;
                    try { queue = TestScan != null ? TestScan() : UdpSockets.ScanAddresses(); }
                    catch (Exception) { queue = new List<IPAddress>(); }
                    qi = 0;
                    lock (queried) queried.Clear();
                }
                while (queue != null && qi < queue.Count && limiter.TryTake(now)) SendQuery(queue[qi++]);
                if (queue != null && qi >= queue.Count) queue = null;
            }
        }

        void SendQuery(IPAddress a)
        {
            if (sock == null) return;
            lock (queried) queried.Add(a);
            var b = new byte[FindSourcePacket.Size + ControlAuth.TrailerSize];
            int len = FindSourcePacket.Write(b, askerId, ++querySeq);
            len = auth.SealControl(b, len);
            try { sock.SendTo(b, 0, len, SocketFlags.None, new IPEndPoint(a, net.MediaPort)); }
            catch (SocketException) { return; }
            catch (ObjectDisposedException) { return; }
            Interlocked.Increment(ref QueriesSent);
            TestOnQuery?.Invoke(a);
        }

        /// <summary>
        /// An addressed beacon from an address that is not our source: taken only as the answer to a question we have
        /// sent to that address, with the right key tag if there is a key, and only while we have no (live) source.
        /// </summary>
        void OnQueryReply(byte[] buf, int len, IPEndPoint from)
        {
            if (manualSource != null || !Searching()) return;
            bool asked;
            lock (queried) asked = queried.Contains(from.Address);
            bool hinted = Array.IndexOf(hints, from.Address) >= 0;
            if (!asked && !hinted) return;
            if (!OpenBeacon(buf, ref len, from)) return;
            if (!BeaconPacket.TryRead(buf, len, out var b) || (b.Flags & BeaconPacket.FlagReply) == 0) return;
            if (!Searching()) return;
            SetSource(new IPEndPoint(from.Address, from.Port), b.Name, hinted ? SourceOrigin.Hint : SourceOrigin.Probe);
            ApplyBeacon(b);
        }

        void ApplyBeacon(BeaconPacket b)
        {
            if (!string.IsNullOrEmpty(b.Name)) sourceName = b.Name;
            if (b.StreamId != 0) knownStream = b.StreamId;
            announcedDelay = b.DelayMs;
            announcedAuto = (b.Flags & BeaconPacket.FlagDelayAuto) != 0;
            announcedTest = (b.Flags & BeaconPacket.FlagSyncTest) != 0;
            ConfirmGroupCommand();
            lock (delayGate)
            {
                if (b.StreamId != beaconStream)
                {
                    // another run of the source program: its clock may be anything, forget the old "effective at"
                    beaconStream = b.StreamId;
                    lastApplyAtNs = 0;
                }
            }
            ApplySourceDelay(b.DelayMs, (b.Flags & BeaconPacket.FlagDelayAuto) != 0, b.ApplyAtNs, true);
        }

        void SubscribeLoop()
        {
            long lastNs = clock.NowNs;
            int lastLevel = PeakMeter.SilenceDb;
            while (!disposed)
            {
                Thread.Sleep(250);
                long now = clock.NowNs;
                int level = LevelDb;
                bool second = now - lastNs >= 1_000_000_000L;
                // the keep-alive is once a second; a level that moved by 3 dB is worth telling at once (4 a second at most)
                if (!second && Math.Abs(level - lastLevel) < 3) continue;
                if (second) UpdateLiveDelay();
                lastNs = now;
                lastLevel = level;
                SendSubscribe();
            }
        }

        /// <summary>What this link needs, from the delay variation of the live stream (peak held for 10 minutes).</summary>
        void UpdateLiveDelay()
        {
            var c = Clock;
            double var999 = monitor.VariationP999Ms();
            if (double.IsNaN(var999) || !c.Valid) return;
            int now = DelayPolicy.RecommendDelayMs(var999, c.RttP95Ns / 1e6);
            long t = clock.NowNs;
            if (now >= livePeakMs || t - livePeakNs > LivePeakHoldNs)
            {
                livePeakMs = now;
                livePeakNs = t;
            }
            liveDelayMs = livePeakMs;
        }

        void SendSubscribe()
        {
            var s = source;
            if (s == null || sock == null) return;
            var p = new SubscribePacket
            {
                LossPermille = (ushort)Math.Min(1000, (int)lossPermille),
                MaxBurst = (byte)Math.Min(255, (int)lossBurst),
                WantDelayMs = (ushort)Math.Max(Math.Max((int)calibratedDelayMs, (int)liveDelayMs), Group != null ? Group.CalibratedDelayMs : 0),
                HasRoom = true,
                RoomId = roomId,
                HasLevel = true,
                LevelRaw = PeakMeter.ToRaw(LevelDb),
            };
            lock (roomGate)
            {
                p.VolumePermille = (ushort)volumePermille;
                p.Muted = muted;
                p.Revision = roomRevision;
                p.Name = name;
                p.TrimMs = trimMs;
            }
            var b = new byte[SubscribePacket.MaxSize + ControlAuth.TrailerSize];
            int len = p.Write(b);
            len = auth.SealControl(b, len);
            lock (leaveGate)
            {
                if (left) return;
                try { sock.SendTo(b, 0, len, SocketFlags.None, s); } catch (SocketException) { } catch (ObjectDisposedException) { }
            }
        }

        void SendUnsubscribe()
        {
            var s = source;
            if (s == null || sock == null) return;
            var b = new byte[PacketHeader.Size + ControlAuth.TrailerSize];
            new PacketHeader { Type = PacketType.Unsubscribe }.Write(b);
            int len = auth.SealControl(b, PacketHeader.Size);
            try { sock.SendTo(b, 0, len, SocketFlags.None, s); } catch (SocketException) { } catch (ObjectDisposedException) { }
        }

        void RxLoop()
        {
            var buf = new byte[4096];
            EndPoint ep = new IPEndPoint(IPAddress.Any, 0);
            while (!disposed)
            {
                int len;
                try { len = sock.ReceiveFrom(buf, ref ep); }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { if (disposed) return; continue; }
                long now = clock.NowNs;

                if (len < PacketHeader.Size) continue;
                var s = source;
                if (s == null || !s.Equals(ep))
                {
                    // not our source: only an addressed answer to a question of ours may matter
                    if (buf[3] == (byte)PacketType.Beacon) OnQueryReply(buf, len, new IPEndPoint(((IPEndPoint)ep).Address, ((IPEndPoint)ep).Port));
                    continue;
                }
                byte ptype = buf[3];
                var sec = security;
                if (ptype == (byte)PacketType.Beacon || ptype == (byte)PacketType.SinkControl || ptype == (byte)PacketType.RoomList)
                {
                    if (!OpenBeacon(buf, ref len, ep)) continue;
                }
                else if (sec != null && (ptype == (byte)PacketType.Media || ptype == (byte)PacketType.Rtx || ptype == (byte)PacketType.Silence))
                {
                    // an untouched buffer that still parses as a media packet is a stream in the clear
                    if (!sec.Media.Open(buf, ref len))
                    {
                        auth.RejectMedia(ep, MediaPacket.TryParse(new ReadOnlySpan<byte>(buf, 0, len), out _, out _, out _));
                        continue;
                    }
                }
                else if (sec == null && keyProblem == GroupKeyStatus.KeyRequired
                    && (ptype == (byte)PacketType.Media || ptype == (byte)PacketType.Rtx || ptype == (byte)PacketType.Silence))
                {
                    continue;   // the source is protected (its beacons say so): its media is encrypted, there is nothing to play
                }
                if (buf[3] == (byte)PacketType.Beacon)
                {
                    if (BeaconPacket.TryRead(buf, len, out var b)) ApplyBeacon(b);
                    continue;
                }
                if (buf[3] == (byte)PacketType.SinkControl)
                {
                    // only from the source this sink is subscribed to: the address was checked above
                    if (!SinkControlPacket.TryRead(new ReadOnlySpan<byte>(buf, 0, len), out var ctl)) continue;
                    if (TestDrop != null && TestDrop(new PacketHeader { Type = PacketType.SinkControl, StreamId = ctl.StreamId, Seq = ctl.Revision })) continue;
                    ApplyRemoteRoom(ctl.VolumePermille, ctl.Muted, ctl.HasTrim ? ctl.TrimMs : (int?)null, ctl.Revision);
                    SendSubscribe();   // the acknowledgement, also for a command that lost to a newer local change
                    continue;
                }
                if (buf[3] == (byte)PacketType.RoomList)
                {
                    if (RoomListPacket.TryRead(new ReadOnlySpan<byte>(buf, 0, len), out var list)) OnRoomList(list);
                    continue;
                }
                if (!MediaPacket.TryParse(new ReadOnlySpan<byte>(buf, 0, len), out var h, out var primary, out var red)) continue;
                if (h.FrameSamples != Frame || h.SampleIndex % Frame != 0) continue;
                if (TestDrop != null && TestDrop(h)) continue;
                // with a key a stream is taken only if its (authenticated) beacon has named it: a recorded packet of an
                // old stream must not make the sink restart
                if (sec != null && (knownStream == 0 || h.StreamId != knownStream)) continue;

                long frameNo = (long)(h.SampleIndex / Frame);
                if (h.Seq != (uint)frameNo) continue;

                if (h.StreamId != streamId)
                {
                    // the source program restarted; if its PC rebooted, the old clock model is wrong too
                    if (streamId != 0) clockClient.SetServer(new IPEndPoint(s.Address, net.ClockPort));
                    streamId = h.StreamId;
                    knownStream = h.StreamId;
                    ResetStream(now);
                    Log?.Invoke(L.T("sink.newStream"));
                }
                else if (sec != null && keyedHigh >= 0)
                {
                    // with a key a packet is authentic but may be an old one replayed: far behind the newest frame it is dropped,
                    // never a reason to restart (a new stream is announced by the authenticated beacon); a jump is taken
                    // only forward and only when the next packet confirms it
                    if (frameNo < keyedHigh - MaxFrameJump) continue;
                    if (frameNo - keyedHigh > MaxFrameJump)
                    {
                        bool ok = jumpCandidate > keyedHigh && Math.Abs(frameNo - jumpCandidate) <= 4;
                        jumpCandidate = frameNo;
                        if (!ok || h.Type == PacketType.Rtx) continue;
                        ResetStream(now);
                    }
                }
                else if (sec == null && highest >= 0 && Math.Abs(frameNo - highest) > MaxFrameJump)
                {
                    // a corrupt index must not become the anchor; a real jump (the source PC slept) is confirmed by the next packet
                    bool confirmed = Math.Abs(frameNo - jumpCandidate) <= 4;
                    jumpCandidate = frameNo;
                    if (!confirmed || h.Type == PacketType.Rtx) continue;
                    ResetStream(now);
                }

                if (sec != null)
                {
                    // a repeat of a packet already taken does not reach the buffer or the statistics
                    int slot = (int)(frameNo & (SeenSlots - 1));
                    if (seenFrame[slot] == frameNo) continue;
                    seenFrame[slot] = frameNo;
                    if (frameNo > keyedHigh) keyedHigh = frameNo;
                }

                // Opus hands audio out 2.5 ms late; the schedule compensates, from the first packet on (even a silent one)
                Buffer.DelaySamples = (h.Flags & MediaFlags.CodecPcm) != 0 ? 0 : OpusFrameEncoder.LookaheadSamples;
                bool stored = Buffer.Write(frameNo, h.SrcTimeNs, KindOf(h.Flags), primary);
                if (h.Type == PacketType.Rtx)
                {
                    if (stored) Interlocked.Increment(ref rtxRecovered);
                }
                else
                {
                    CountLoss(frameNo, stored, now);
                    var c = clockClient.Latest;
                    // silence comes from the source's filler, later than live audio: it says nothing about the network
                    if (c.Valid && h.Type == PacketType.Media) monitor.Add(c.ToRemote(now) - h.SrcTimeNs);

                    int span = 0;
                    long first = Buffer.FirstFrame;
                    for (int i = 0; i < h.RedCount; i++)
                    {
                        if (!MediaPacket.TryGetRed(red, i, out byte back, out var copy, out bool restart)) break;
                        if (back > span) span = back;
                        long f = frameNo - back;
                        if (f < first) continue;   // from before we joined
                        var k = copy.Length == 0 ? FrameKind.Silence : restart ? FrameKind.Opus | FrameKind.Restart : FrameKind.Opus;
                        if (Buffer.Write(f, h.SrcTimeNs - back * FrameNs, k, copy)) Interlocked.Increment(ref redRecovered);
                    }
                    redSpan = span;
                }
                Interlocked.Increment(ref packets);
                Interlocked.Exchange(ref lastPacketNs, now);
                RequestMissing(now);
            }
        }

        void ResetStream(long now)
        {
            Buffer.Reset();
            monitor.Reset();
            highest = -1;
            keyedHigh = -1;
            for (int i = 0; i < SeenSlots; i++) seenFrame[i] = -1;
            jumpCandidate = long.MinValue / 2;
            winStartNs = now;
            winExpected = winLost = winBurst = prevExpected = prevLost = prevBurst = 0;
            for (int i = 0; i < NackSlots; i++) nackFrame[i] = -1;
        }

        static FrameKind KindOf(MediaFlags f)
        {
            if ((f & MediaFlags.Silence) != 0) return FrameKind.Silence;
            if ((f & MediaFlags.CodecPcm) != 0) return FrameKind.Pcm;
            return (f & MediaFlags.Restart) != 0 ? FrameKind.Opus | FrameKind.Restart : FrameKind.Opus;
        }

        /// <summary>Loss of primary packets over two 5 s windows; the source sizes its redundancy from it.</summary>
        void CountLoss(long frameNo, bool stored, long now)
        {
            if (highest < 0) { highest = frameNo; winStartNs = now; return; }
            if (frameNo > highest)
            {
                int gap = (int)Math.Min(frameNo - highest - 1, 10_000);
                winExpected += gap + 1;
                winLost += gap;
                if (gap > winBurst) winBurst = gap;
                highest = frameNo;
            }
            else if (stored && frameNo < highest && winLost > 0) winLost--;   // arrived out of order, not lost

            if (now - winStartNs > LossWindowNs)
            {
                prevExpected = winExpected; prevLost = winLost; prevBurst = winBurst;
                winExpected = winLost = winBurst = 0;
                winStartNs = now;
            }
            int expected = prevExpected + winExpected;
            lossPermille = expected > 0 ? (int)(1000L * (prevLost + winLost) / expected) : 0;
            lossBurst = Math.Max(prevBurst, winBurst);
        }

        /// <summary>
        /// Asks the source to resend frames that neither arrived nor were repaired by the RED copies of the
        /// packets after them, as long as they can still make it before their playout time.
        /// </summary>
        void RequestMissing(long now)
        {
            long latest = Buffer.LatestFrame;
            long lo = Math.Max(Math.Max(Buffer.ReadFrame + 2, latest - NackWindow), Buffer.FirstFrame);
            long hi = latest - (redSpan + 1);
            if (hi < lo) return;
            long retryNs = Math.Max(30_000_000L, 2 * clockClient.Latest.RttP50Ns);

            int sent = 0;
            for (long f = lo; f <= hi && sent < 2; f++)
            {
                if (!Due(f, now, retryNs)) continue;
                uint mask = 0;
                for (int i = 1; i <= 32 && f + i <= hi; i++)
                    if (Due(f + i, now, retryNs)) mask |= 1u << (i - 1);
                NackPacket.Write(nackPkt, streamId, (uint)f, mask);
                int nlen = auth.SealControl(nackPkt, NackPacket.Size);
                try { sock.SendTo(nackPkt, 0, nlen, SocketFlags.None, source); } catch (SocketException) { } catch (ObjectDisposedException) { return; }
                Interlocked.Increment(ref nacksSent);
                sent++;
                f += 32;
            }
        }

        bool Due(long f, long now, long retryNs)
        {
            if (Buffer.Has(f)) return false;
            int slot = (int)(f & (NackSlots - 1));
            if (nackFrame[slot] != f)
            {
                nackFrame[slot] = f;
                nackTries[slot] = 0;
            }
            else if (nackTries[slot] >= MaxNackTries || now - nackAt[slot] < retryNs) return false;
            nackTries[slot]++;
            nackAt[slot] = now;
            return true;
        }

        // ---- the rooms of the group: the list from the source, and commands for any of them ----

        sealed class PendingCommand
        {
            public uint Number;
            public int Volume, Trim;
            public bool Muted;
            public long StartNs, SentNs;
        }

        readonly object roomsGate = new object();
        readonly Dictionary<uint, PendingCommand> pendingCommands = new Dictionary<uint, PendingCommand>();
        RoomEntry[] currentEntries = Array.Empty<RoomEntry>();
        uint listStream, listVersion;
        RoomEntry[][] listParts;
        int listPartsHave;
        uint commandNumber;
        Timer commandTimer;

        /// <summary>
        /// The list of rooms of the group changed (another room appeared, went, or was changed by someone). Raised on the
        /// receive thread — for the sink on the source PC on the source's housekeeping thread. A UI handler must marshal.
        /// </summary>
        public event Action RoomsChanged;

        /// <summary>
        /// All rooms of the group including this one (<see cref="RoomInfo.IsSelf"/>): in the source order (the sink on the source PC first, then by id).
        /// A room this sink has just commanded shows the commanded values until the list confirms them
        /// (<see cref="RoomInfo.Pending"/>). This sink's own room always shows its own current state. Any thread; no I/O.
        /// </summary>
        public IReadOnlyList<RoomInfo> GetRooms()
        {
            GetRoom(out string myName, out int myVolume, out bool myMuted, out int myTrim);
            uint me = roomId;
            var own = owner;
            if (own != null) return own.GetRoomInfos(me);

            RoomEntry[] entries;
            var overlay = new Dictionary<uint, PendingCommand>();
            lock (roomsGate)
            {
                entries = currentEntries;
                foreach (var kv in pendingCommands) overlay[kv.Key] = kv.Value;
            }
            var list = new List<RoomInfo>(entries.Length + 1);
            bool haveSelf = false;
            foreach (var e in entries)
            {
                if (e.RoomId == me)
                {
                    haveSelf = true;
                    list.Add(new RoomInfo(me, myName, myVolume, myMuted, myTrim, e.LossPermille, true, e.IsLocal, true, true, false, LevelDb));
                    continue;
                }
                if (overlay.TryGetValue(e.RoomId, out var pc))
                    list.Add(new RoomInfo(e.RoomId, e.Name, pc.Volume, pc.Muted, e.CanTrim ? pc.Trim : e.TrimMs, e.LossPermille, false, e.IsLocal, e.CanControl, e.CanTrim, true, e.LevelRaw - 90));
                else
                    list.Add(new RoomInfo(e.RoomId, e.Name, e.VolumePermille, e.Muted, e.TrimMs, e.LossPermille, false, e.IsLocal, e.CanControl, e.CanTrim, false, e.LevelRaw - 90));
            }
            if (!haveSelf) list.Add(new RoomInfo(me, myName, myVolume, myMuted, myTrim, lossPermille, true, IsLocal, true, true, false, LevelDb));
            return list;
        }

        /// <summary>
        /// Sets volume (0..1000 ‰), mute and trim (-300..300 ms) of any room of the group, this one included. Your own room
        /// is set at once; another one by a command through the source, repeated every 200 ms until the list shows the
        /// result (5 s at most) — the source then passes it on by its reliable path. On the source PC no network is
        /// involved. Any thread; does not block on the network.
        /// </summary>
        /// <returns>false: no such room in the list (yet), or it takes no commands (an older sink), or the source is unreachable</returns>
        public bool SetRoom(uint roomId, int permille, bool muted, int trimMs)
        {
            if (disposed || roomId == 0) return false;
            permille = Math.Max(0, Math.Min(1000, permille));
            trimMs = SubscribePacket.ClampTrim(trimMs);
            if (roomId == this.roomId)
            {
                Update(permille, muted, trimMs);
                return true;
            }
            var own = owner;
            if (own != null) return own.SetSink(roomId, permille, muted, trimMs);
            if (source == null || sock == null) return false;

            PendingCommand pc;
            lock (roomsGate)
            {
                bool known = false;
                foreach (var e in currentEntries)
                    if (e.RoomId == roomId) { if (!e.CanControl) return false; known = true; break; }
                if (!known) return false;
                if (pendingCommands.TryGetValue(roomId, out pc) && pc.Volume == permille && pc.Muted == muted && pc.Trim == trimMs) return true;
                pc = new PendingCommand { Number = ++commandNumber, Volume = permille, Muted = muted, Trim = trimMs, StartNs = clock.NowNs };
                pendingCommands[roomId] = pc;
                SendCommand(roomId, pc);
                if (commandTimer == null) commandTimer = new Timer(ResendCommands, null, 100, 100);
            }
            return true;
        }

        /// <summary>Caller holds roomsGate.</summary>
        void SendCommand(uint target, PendingCommand pc)
        {
            var s = source;
            if (s == null || sock == null) return;
            pc.SentNs = clock.NowNs;
            var b = new byte[RoomCommandPacket.Size + ControlAuth.TrailerSize];
            new RoomCommandPacket
            {
                StreamId = knownStream, Number = pc.Number, RoomId = target,
                VolumePermille = (ushort)pc.Volume, Muted = pc.Muted, HasTrim = true, TrimMs = pc.Trim,
            }.Write(b);
            int blen = auth.SealControl(b, RoomCommandPacket.Size);
            try { sock.SendTo(b, 0, blen, SocketFlags.None, s); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        void ResendCommands(object state)
        {
            if (disposed) return;
            long now = clock.NowNs;
            lock (roomsGate)
            {
                if (gcPending)
                {
                    if (now - gcStartNs > CommandTimeoutNs)
                    {
                        gcPending = false;
                        gcHasDelay = gcHasTest = false;
                        Log?.Invoke(L.T("sink.cmdUnconfirmed"));
                    }
                    else if (now - gcSentNs >= CommandRetryNs) SendGroupCommand();
                }
                if (pendingCommands.Count == 0) return;
                List<uint> done = null;
                foreach (var kv in pendingCommands)
                {
                    if (now - kv.Value.StartNs > CommandTimeoutNs) (done ?? (done = new List<uint>())).Add(kv.Key);
                    else if (now - kv.Value.SentNs >= CommandRetryNs) SendCommand(kv.Key, kv.Value);
                }
                if (done != null) foreach (var k in done) pendingCommands.Remove(k);
            }
        }

        // ---- what the whole group shares: the delay mode and the sync-test clicks ----

        bool gcPending, gcHasDelay, gcAuto, gcHasTest, gcTest;
        int gcMs;
        uint gcNumber;
        long gcStartNs, gcSentNs;

        /// <summary>The shared delay the source announces (or, on the source PC, has), ms. Follows a command at once, not when it takes effect.</summary>
        public int GroupDelayMs { get { var o = owner; return o != null ? o.DelayMs : announcedDelay; } }
        /// <summary>The shared delay follows the sinks' requests (true) or is set by hand (false).</summary>
        public bool GroupDelayAuto { get { var o = owner; return o != null ? o.DelayAuto : announcedAuto; } }
        /// <summary>The sync-test clicks are on (see <see cref="SourceNode.SyncTest"/>).</summary>
        public bool SyncTest { get { var o = owner; return o != null ? o.SyncTest : announcedTest; } }
        /// <summary>A command of this sink for the group is on its way and not yet seen in the source's beacon.</summary>
        public bool GroupCommandPending { get { lock (roomsGate) return gcPending; } }

        /// <summary>
        /// Asks the source to set the shared delay: automatic, or <paramref name="ms"/> by hand (60..2000). Repeated every
        /// 200 ms until the beacon shows it, 5 s at most. On the source PC applied directly. Any thread; does not block.
        /// </summary>
        /// <returns>false: no source to ask</returns>
        public bool SetGroupDelay(bool auto, int ms)
        {
            var o = owner;
            if (o != null) { o.ApplyGroupDelay(auto, ms); return true; }
            return QueueGroup(() => { gcHasDelay = true; gcAuto = auto; gcMs = Math.Max(DelayPolicy.MinDelayMs, Math.Min(DelayPolicy.MaxDelayMs, ms)); });
        }

        /// <summary>Asks the source to switch the sync-test clicks on or off; repeated until the beacon shows it. Any thread.</summary>
        /// <returns>false: no source to ask</returns>
        public bool SetSyncTest(bool on)
        {
            var o = owner;
            if (o != null) { o.SyncTest = on; return true; }
            return QueueGroup(() => { gcHasTest = true; gcTest = on; });
        }

        bool QueueGroup(Action set)
        {
            if (disposed || source == null || sock == null) return false;
            lock (roomsGate)
            {
                set();
                gcNumber++;
                gcPending = true;
                gcStartNs = clock.NowNs;
                SendGroupCommand();
                if (commandTimer == null) commandTimer = new Timer(ResendCommands, null, 100, 100);
            }
            return true;
        }

        /// <summary>Caller holds roomsGate.</summary>
        void SendGroupCommand()
        {
            var s = source;
            if (s == null || sock == null) return;
            gcSentNs = clock.NowNs;
            var b = new byte[GroupCommandPacket.Size + ControlAuth.TrailerSize];
            new GroupCommandPacket
            {
                StreamId = knownStream, Number = gcNumber, HasDelay = gcHasDelay, DelayAuto = gcAuto, DelayMs = (ushort)gcMs,
                HasTest = gcHasTest, TestOn = gcTest,
            }.Write(b);
            int len = auth.SealControl(b, GroupCommandPacket.Size);
            try { sock.SendTo(b, 0, len, SocketFlags.None, s); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        /// <summary>A beacon arrived: if it shows what the pending group command asked for, the command is done.</summary>
        void ConfirmGroupCommand()
        {
            lock (roomsGate)
            {
                if (!gcPending) return;
                bool ok = (!gcHasDelay || (announcedAuto == gcAuto && (gcAuto || announcedDelay == gcMs))) && (!gcHasTest || announcedTest == gcTest);
                if (!ok) return;
                gcPending = false;
                gcHasDelay = gcHasTest = false;
            }
        }

        void OnRoomList(RoomListPacket p)
        {
            bool changed;
            lock (roomsGate)
            {
                int newer = p.StreamId != listStream ? 1 : (int)(p.Version - listVersion);
                if (newer < 0) return;   // an old list that arrived late
                if (newer > 0 || listParts == null || listParts.Length != p.Parts)
                {
                    listStream = p.StreamId;
                    listVersion = p.Version;
                    listParts = new RoomEntry[p.Parts][];
                    listPartsHave = 0;
                }
                if (listParts[p.Part] == null) { listParts[p.Part] = p.Entries; listPartsHave++; }
                if (listPartsHave < listParts.Length) return;

                var all = new List<RoomEntry>();
                foreach (var part in listParts) all.AddRange(part);
                var next = all.ToArray();
                changed = !SameRooms(currentEntries, next);
                currentEntries = next;

                // commands whose result is in the list are done
                if (pendingCommands.Count > 0)
                {
                    List<uint> done = null;
                    foreach (var kv in pendingCommands)
                    {
                        bool gone = true, match = false;
                        foreach (var e in next)
                        {
                            if (e.RoomId != kv.Key) continue;
                            gone = false;
                            var c = kv.Value;
                            match = e.VolumePermille == c.Volume && e.Muted == c.Muted && (!e.CanTrim || e.TrimMs == c.Trim);
                            break;
                        }
                        if (gone || match) (done ?? (done = new List<uint>())).Add(kv.Key);
                    }
                    if (done != null) foreach (var k in done) pendingCommands.Remove(k);
                }
            }
            if (changed) RoomsChanged?.Invoke();
        }

        static bool SameRooms(RoomEntry[] a, RoomEntry[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i].RoomId != b[i].RoomId || a[i].Name != b[i].Name || a[i].VolumePermille != b[i].VolumePermille
                    || a[i].TrimMs != b[i].TrimMs || a[i].Flags != b[i].Flags || a[i].LossPermille / 10 != b[i].LossPermille / 10) return false;
            }
            return true;
        }

        void ClearRooms()
        {
            bool had;
            lock (roomsGate)
            {
                had = currentEntries.Length > 0;
                currentEntries = Array.Empty<RoomEntry>();
                listParts = null;
                listStream = 0;
                listVersion = 0;
                pendingCommands.Clear();
            }
            if (had) RoomsChanged?.Invoke();
        }

        /// <summary>The source on this PC says its room list changed (the sink on the source PC).</summary>
        internal void NotifyRoomsChanged() => RoomsChanged?.Invoke();

        // ---- statistics ----

        /// <summary>
        /// Immutable snapshot of the counters for the application's log. Any thread; reads the counters without
        /// locks, allocates only the result, and does nothing on the audio thread.
        /// </summary>
        public SinkStats Snapshot()
        {
            var p = Playout;
            var c = Clock;
            bool hasOut;
            lock (outputGate) hasOut = output != null;
            return new SinkStats(
                Volatile.Read(ref p.ErrorMs), Volatile.Read(ref p.RatePpm), Volatile.Read(ref p.BufferedMs),
                Interlocked.Read(ref p.Resyncs), lossPermille,
                RedRecovered, RtxRecovered, Late, ConcealedFrames,
                sourceDelayMs, c.Valid, c.Converged, c.RttP50Ns / 1e6, c.SkewPpm,
                Packets, p.Playing, hasOut, LevelDb);
        }

        /// <summary>Peak of what this sink plays (after volume), last ~200 ms, dBFS; -90 = silence.</summary>
        public int LevelDb => TestLevel ?? Playout.LevelDb;

        /// <summary>Tests: a level to report instead of the measured one.</summary>
        internal int? TestLevel;

        /// <summary>
        /// Measures the link to the source with a test stream shaped like the audio stream and derives the delay
        /// this sink needs. Blocks for the duration; the result is reported to the source, which applies the
        /// largest value among its sinks when its delay is on auto.
        /// </summary>
        public ProfileReport Calibrate(int durationMs = 5000)
        {
            if (IsLocal) throw new InvalidOperationException(L.T("sink.calLocal"));
            var s = source;
            if (s == null) throw new InvalidOperationException(L.T("sink.calNoSource"));
            if (calibrating) throw new InvalidOperationException(L.T("sink.calBusy"));
            calibrating = true;
            try
            {
                var prm = new ProbeParams { DurationMs = durationMs, Rate = 100, PacketSize = 600 };
                clockClient.ForceFast = true;
                clockClient.StartLog();
                ProbeRecording rec;
                using (var probe = new ProbeReceiver(new IPEndPoint(s.Address, s.Port), prm, clock))
                {
                    probe.Auth = auth;
                    probe.Start();
                    long deadline = clock.NowNs + (durationMs + 3000) * 1_000_000L;
                    while (!probe.Finished && !disposed && clock.NowNs < deadline) Thread.Sleep(50);
                    rec = probe.Snapshot();
                }
                var log = clockClient.StopLog();
                if (rec.Count < prm.Rate / 2)
                    throw new InvalidOperationException(L.T("sink.calNoStream"));

                var report = NetworkAnalyzer.Analyze(rec, log, clockClient.PredictionErrors(), clockClient.Estimate);
                calibratedDelayMs = report.RecommendedDelayMs;
                var grp = Group;
                if (grp != null) grp.CalibratedDelayMs = report.RecommendedDelayMs;
                livePeakMs = 0;
                liveDelayMs = 0;
                monitor.Reset();
                SendSubscribe();
                return report;
            }
            finally
            {
                clockClient.ForceFast = false;
                clockClient.StopLog();
                calibrating = false;
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            if (!IsLocal)
                lock (leaveGate)
                {
                    // the source would list this room again: the keep-alive thread runs while the output is being closed
                    left = true;
                    SendUnsubscribe();
                }
            disposed = true;
            Exception closeError = null;
            lock (outputGate)
            {
                var o = output;
                output = null;
                try { o?.Dispose(); } catch (Exception ex) { closeError = ex; }
            }
            lock (roomsGate) commandTimer?.Dispose();
            sock?.Close();
            discovery?.Close();
            clockClient?.Dispose();
            if (closeError != null) Log?.Invoke(L.T("sink.outStopErr", closeError.Message));
        }
    }

    /// <summary>
    /// Delay variation of the live stream: transit time of each primary packet above the smallest one seen in
    /// the last minute. One writer (receive thread), read once a second.
    /// </summary>
    sealed class DelayMonitor
    {
        const int Capacity = 6000;      // 60 s at 100 packets/s
        const int MinSamples = 1000;

        readonly long[] transit = new long[Capacity];
        readonly double[] sorted = new double[Capacity];
        int count, next;

        public void Reset() { lock (transit) { count = 0; next = 0; } }

        public void Add(long transitNs)
        {
            lock (transit)
            {
                transit[next] = transitNs;
                next = (next + 1) % Capacity;
                if (count < Capacity) count++;
            }
        }

        public double VariationP999Ms()
        {
            lock (transit)
            {
                if (count < MinSamples) return double.NaN;
                long min = long.MaxValue;
                for (int i = 0; i < count; i++) if (transit[i] < min) min = transit[i];
                for (int i = 0; i < count; i++) sorted[i] = (transit[i] - min) / 1e6;
                Array.Sort(sorted, 0, count);
                return Stats.PercentileSorted(sorted, count, 0.999);
            }
        }
    }
}
