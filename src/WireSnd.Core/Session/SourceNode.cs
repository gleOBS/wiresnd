using System;
using System.Globalization;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using WireSnd.Core.Audio;
using WireSnd.Core.Clock;
using WireSnd.Core.Codec;
using WireSnd.Core.Net;
using WireSnd.Core.Profiling;
using WireSnd.Core.Protocol;

namespace WireSnd.Core.Session
{
    public enum StreamCodec
    {
        Opus,
        Pcm,   // uncompressed, 1.5 Mbit/s in fragmented datagrams: wired links and tests only
    }

    public sealed class SourceOptions
    {
        public string Name { get; set; } = "";
        public StreamCodec Codec { get; set; } = StreamCodec.Opus;
        public int Bitrate { get; set; } = 160_000;
        public bool DelayAuto { get; set; } = true;
        public int DelayMs { get; set; } = DelayPolicy.DefaultDelayMs;
        /// <summary>Pass phrase of the group; empty = no protection (see <see cref="SourceNode.GroupKey"/>).</summary>
        public string GroupKey { get; set; } = "";
    }

    /// <summary>
    /// Capture → continuous sample scale → 10 ms frames → Opus → unicast to every subscribed sink, plus a direct
    /// PCM feed to the sink on this PC. Each packet repeats the previous frames (RED) and lost packets are
    /// resent on request (NACK). Also answers clock and calibration requests, announces itself with beacons
    /// and owns the playout delay shared by all sinks.
    /// </summary>
    public sealed class SourceNode : IDisposable
    {
        const int Frame = PcmFrameBuffer.FrameSamples;
        const long SilenceLagNs = 40_000_000;       // fill silence only for time the device surely has delivered
        const long CaptureStallNs = 300_000_000;    // capture thread silent this long: its device queue has overflowed
        const long SinkTimeoutNs = 5_000_000_000L;
        const int MaxSilenceFill = SampleTimeline.SampleRate * 5;
        const int StallSamples = SampleTimeline.SampleRate;   // a gap this long is skipped, not filled
        const int MaxPeers = 32;
        const int RingSize = 256;                   // 2.5 s of sent frames for RED and retransmission
        const int MaxPacket = 1400;                 // keeps a packet with RED copies inside one Wi-Fi frame
        /// <summary>A delay change takes effect this long after it is decided, at one moment in every room.</summary>
        public const int DelayLeadMs = 300;
        static readonly byte[] RedOffsets = { 1, 2, 4 };

        sealed class Peer
        {
            public EndPoint Ep;
            public long LastSeenNs;
            public SubscribePacket Report;

            // room state as last reported by the sink (HasRoom = false: an older sink without it); under lock (peers)
            public bool HasRoom;
            public string Name = "";
            public int Volume = 1000;
            public bool Muted;
            public uint Rev;
            public bool HasRoomId;      // the sink sent a stable room id (and so has a trim); otherwise the id is made up
            public uint RoomId;
            public int Trim;
            public bool HasLevel;       // the sink reports the peak level of its output
            public byte LevelRaw;
            public bool HasGroupCmd;    // newest GroupCommand number taken from this sink
            public uint GroupCmdNumber;

            // room command not confirmed by the sink yet
            public bool CmdPending;
            public int CmdVolume;
            public bool CmdMuted;
            public bool CmdHasTrim;
            public int CmdTrim;
            public uint CmdRev;
            public long CmdStartNs, CmdSentNs;

            // newest RoomCommand number taken from this sink, per target room
            public readonly Dictionary<uint, uint> CommandNumbers = new Dictionary<uint, uint>();
        }

        sealed class SentFrame
        {
            public long FrameNo = -1;
            public long SrcNs;
            public int Len;
            public FrameKind Kind;
            public readonly byte[] Data = new byte[FrameJitterBuffer.MaxPayload];
        }

        volatile IAudioCapture capture;
        CaptureCallback captureHandler;
        long captureGen;                            // under gate: a callback of an older capture is ignored
        bool newCaptureBlock;                       // under gate: the first block of a new capture is a discontinuity
        bool started;
        readonly object captureSwap = new object(); // SetCapture vs Start vs Dispose
        readonly IMonotonicClock clock;
        readonly NetConfig net;
        readonly Socket sock;
        readonly ClockSyncServer clockServer;
        readonly ProbeServer probe;
        readonly StreamCodec codec;
        readonly OpusFrameEncoder encoder;
        readonly SampleTimeline timeline = new SampleTimeline();
        readonly object gate = new object();       // capture thread vs housekeeping: the sample scale
        readonly object ringGate = new object();   // frame ring: emit vs retransmission
        readonly float[] frame = new float[Frame * 2];
        readonly byte[] pkt = new byte[PacketHeader.Size + 2 + FrameJitterBuffer.MaxPayload + 64];
        readonly byte[] rtxPkt = new byte[PacketHeader.Size + 2 + FrameJitterBuffer.MaxPayload + 64];
        readonly SentFrame[] ring = new SentFrame[RingSize];
        readonly uint streamId = SecureRandom.NextId();
        readonly Dictionary<string, Peer> peers = new Dictionary<string, Peer>();
        volatile EndPoint[] targets = Array.Empty<EndPoint>();
        volatile SinkNode[] locals = Array.Empty<SinkNode>();
        readonly object localGate = new object();
        volatile GroupSecurity security;
        readonly GroupAuthChannel auth;
        readonly PeakMeter meter = new PeakMeter();
        volatile bool syncTest;
        long syncTestStartNs;      // Interlocked
        volatile bool disposed;
        volatile bool delayAuto;
        volatile int manualDelayMs, delayMs, wantedBySinks, redDepth = 2;
        volatile string wantedRoom;
        readonly object delayGate = new object();   // delayMs, delayEffectiveNs and the auto policy
        readonly AutoDelayController autoDelay;
        bool autoActive;
        long delayEffectiveNs;                      // when the current delay takes effect, source clock; 0 = since start
        volatile bool beaconNow;
        volatile int beaconBurst;
        Thread rx, house;
        long nextIndex;
        long drainedNs;      // when the capture thread last saw the device queue empty (under gate)
        bool idleReports;    // the capture reports that at all; a capture that does not is trusted by time alone
        int frameFill;
        bool lastSilent = true;

        /// <summary>Tests simulate a lossy link by dropping received room commands here (header: type, command number as Seq).</summary>
        internal Func<PacketHeader, bool> TestDrop;

        /// <summary>Tests: no broadcast beacon, no multicast beacon (a sink must find the source by asking).</summary>
        internal volatile bool TestNoBroadcast, TestNoMulticast;
        /// <summary>The sync-test clicks switch themselves off after this long (tests shorten it).</summary>
        internal long SyncTestMaxNs = 120_000_000_000L;
        /// <summary>The wall clock of the group key's stamps (tests move it).</summary>
        internal Func<long> TestWallClock { set { var s = security; if (s != null) s.Control.NowMs = value; } }
        internal long AuthRejected => auth.RejectedCount;

        /// <summary>Tests: what the sinks ask for, without running the housekeeping that recomputes it.</summary>
        internal void TestSetWanted(int ms, string room) { wantedRoom = room; wantedBySinks = ms; }

        public string Name { get; }
        long framesSent, silentFrames, captureBlocks, retransmits, bytesSent;
        public long FramesSent => Interlocked.Read(ref framesSent);
        public long SilentFrames => Interlocked.Read(ref silentFrames);
        public long CaptureBlocks => Interlocked.Read(ref captureBlocks);
        public long Retransmits => Interlocked.Read(ref retransmits);
        public long BytesSent => Interlocked.Read(ref bytesSent);
        public int SinkCount => targets.Length;
        public uint StreamId => streamId;
        public StreamCodec Codec => codec;
        public event Action<string> Log;

        /// <summary>The delay every sink plays with, ms.</summary>
        public int DelayMs => delayMs;
        /// <summary>Largest delay the subscribed sinks ask for (calibration and live measurement); 0 = no data.</summary>
        public int WantedBySinks => wantedBySinks;
        /// <summary>Earlier frames repeated in every packet.</summary>
        public int RedDepth => redDepth;

        public bool DelayAuto
        {
            get => delayAuto;
            set { delayAuto = value; UpdateDelay(); }
        }

        /// <summary>Immutable snapshot of the counters for the application's log. Any thread.</summary>
        public SourceStats Snapshot() => new SourceStats(SinkCount, delayMs, wantedBySinks, redDepth,
            Retransmits, FramesSent, SilentFrames, BytesSent,
            meter.LevelDb);

        /// <summary>Peak of the captured signal over the last ~200 ms, dBFS; -90 = silence.</summary>
        public int LevelDb => meter.LevelDb;

        public int ManualDelayMs
        {
            get => manualDelayMs;
            set { manualDelayMs = ClampDelay(value); UpdateDelay(); }
        }

        public SourceNode(IAudioCapture capture, string name, NetConfig net = null, IMonotonicClock clock = null)
            : this(capture, new SourceOptions { Name = name }, net, clock) { }

        public SourceNode(IAudioCapture capture, SourceOptions options, NetConfig net = null, IMonotonicClock clock = null)
        {
            this.clock = clock ?? StopwatchClock.Instance;
            this.net = net ?? new NetConfig();
            SetKeyCore(options.GroupKey);
            auth = new GroupAuthChannel(() => security, m => Log?.Invoke(m), this.clock);
            Name = options.Name ?? "";
            codec = options.Codec;
            if (codec == StreamCodec.Opus) encoder = new OpusFrameEncoder(options.Bitrate);
            for (int i = 0; i < RingSize; i++) ring[i] = new SentFrame();
            delayAuto = options.DelayAuto;
            manualDelayMs = ClampDelay(options.DelayMs);
            delayMs = manualDelayMs;
            autoDelay = new AutoDelayController(delayMs);

            sock = UdpSockets.Create(this.net.MediaPort);
            sock.EnableBroadcast = true;
            try { clockServer = new ClockSyncServer(this.net.ClockPort, this.clock, auth); }
            catch { sock.Close(); throw; }
            probe = new ProbeServer(sock, this.clock);
            probe.Auth = auth;
            probe.Log += m => Log?.Invoke(L.T("src.calib", m));
            AttachCapture(capture);
        }

        // ---- the capture can be replaced while the source keeps running ----

        /// <summary>Caller holds captureSwap (or is the constructor).</summary>
        void AttachCapture(IAudioCapture c)
        {
            CaptureCallback h = null;
            lock (gate)
            {
                captureGen++;
                idleReports = false;          // an old "device queue is empty" report says nothing about the new device
                newCaptureBlock = c != null;
                if (c != null)
                {
                    long gen = captureGen;
                    h = (s, f, t, fl) => OnCapture(gen, s, f, t, fl);
                }
            }
            capture = c;
            captureHandler = h;
            if (c != null) c.Data += h;
        }

        /// <summary>
        /// Replaces the capture device without touching anything else: sockets, subscribers, stream id, rooms, key and the
        /// local sinks stay, and the sample scale goes on without a break (the gap is filled with silence, the encoder
        /// restarts after it). The old capture is detached and disposed; the new one is started if the source is running.
        /// null = no capture: the scale continues with silence. Any thread. If the new capture fails to start, it is left
        /// attached (the exception is rethrown) so that a later <see cref="SetCapture"/> can replace it.
        /// </summary>
        public void SetCapture(IAudioCapture newCapture)
        {
            IAudioCapture old;
            lock (captureSwap)
            {
                if (disposed) { newCapture?.Dispose(); return; }   // checked under the lock: Dispose takes it too
                old = capture;
                if (ReferenceEquals(old, newCapture)) return;
                var oldHandler = captureHandler;
                if (old != null) old.Data -= oldHandler;
                AttachCapture(newCapture);
                if (newCapture != null && started)
                {
                    try { old?.Dispose(); } catch (Exception) { }
                    old = null;
                    newCapture.Start();
                }
            }
            try { old?.Dispose(); } catch (Exception) { }
            Log?.Invoke(L.T(newCapture == null ? "src.capOff" : "src.capReplaced"));
        }

        // ---- the group key ----

        /// <summary>
        /// Pass phrase of the group, "" = no protection. With a key, control packets in both directions carry an
        /// authentication trailer, media is encrypted, and packets without the right key are ignored. Changing it drops the
        /// current subscribers (they must have the new key to come back). Any thread.
        /// </summary>
        public string GroupKey
        {
            get { var s = security; return s != null ? s.Phrase : ""; }
            set
            {
                if (!SetKeyCore(value)) return;
                lock (peers) { peers.Clear(); RebuildTargets(); }
                beaconNow = true;
                Log?.Invoke(L.T(GroupKey.Length == 0 ? "src.keyCleared" : "src.keySet"));
            }
        }

        /// <summary>false while a key that was just set is still being derived (about a second).</summary>
        public bool GroupKeyReady { get { var s = security; return s == null || s.Ready; } }

        readonly object keyGate = new object();

        /// <summary>
        /// Takes a new phrase. Deriving the key takes about a second, so unless it is already known the work goes to the
        /// thread pool and meanwhile the source has a key whose material nobody knows: it neither accepts nor sends
        /// anything that could be verified (fail closed, not "no key"). Returns false if the phrase is the one already set.
        /// </summary>
        bool SetKeyCore(string value)
        {
            var phrase = (value ?? "").Trim();
            lock (keyGate)
            {
                var cur = security;
                if ((cur != null ? cur.Phrase : "") == phrase) return false;
                if (phrase.Length == 0) security = null;
                else if (GroupKeys.IsCached(phrase)) security = GroupSecurity.Create(phrase);
                else
                {
                    var pending = GroupSecurity.CreatePending(phrase);
                    security = pending;
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        var real = GroupSecurity.Create(phrase);
                        lock (keyGate) { if (!ReferenceEquals(security, pending)) return; security = real; }
                        if (disposed) return;
                        beaconNow = true;
                        Log?.Invoke(L.T("grp.keyReady"));
                    });
                }
            }
            return true;
        }

        // ---- the sync test: a click every second at the same sample of the scale in every room ----

        internal const int ClickLength = 240;                 // 5 ms
        internal const int DoubleClickOffset = 12000;         // 250 ms after the click, in every 4th second
        internal static readonly float[] Click = MakeClick();

        static float[] MakeClick()
        {
            var c = new float[ClickLength];
            double max = 0;
            for (int i = 0; i < ClickLength; i++)
            {
                double v = Math.Sin(2 * Math.PI * 1000 * i / SampleTimeline.SampleRate) * Math.Exp(-i / 48.0);
                c[i] = (float)v;
                if (Math.Abs(v) > max) max = Math.Abs(v);
            }
            float g = (float)(Math.Pow(10, -12 / 20.0) / max);   // peak -12 dBFS
            for (int i = 0; i < ClickLength; i++) c[i] *= g;
            return c;
        }

        /// <summary>
        /// Clicks for checking by ear that the rooms are in sync: 5 ms of a decaying 1 kHz sine at -12 dBFS at every sample
        /// of the scale that is a multiple of 48000, doubled (a second one 250 ms later) in every 4th second. Mixed into
        /// the outgoing signal, network and local sinks alike. Switches itself off after 2 minutes.
        /// </summary>
        public bool SyncTest
        {
            get => syncTest;
            set
            {
                if (value == syncTest) return;   // nothing changed: the auto-off timer is not restarted
                Interlocked.Exchange(ref syncTestStartNs, clock.NowNs);
                syncTest = value;
                beaconBurst = 3;
                beaconNow = true;
                Log?.Invoke(L.T(value ? "src.syncOn" : "src.syncOff"));
            }
        }

        /// <summary>Mixes the click into <see cref="frame"/> if one starts in it (clicks are frame-aligned: 48000 and 12000 are multiples of 480).</summary>
        void MixClick(long startIndex)
        {
            long second = startIndex / SampleTimeline.SampleRate;
            long inSecond = startIndex % SampleTimeline.SampleRate;
            if (inSecond != 0 && !(inSecond == DoubleClickOffset && second % 4 == 0)) return;
            for (int i = 0; i < ClickLength; i++)
            {
                float c = Click[i];
                float l = frame[2 * i] + c, r = frame[2 * i + 1] + c;
                frame[2 * i] = l > 1f ? 1f : l < -1f ? -1f : l;
                frame[2 * i + 1] = r > 1f ? 1f : r < -1f ? -1f : r;
            }
        }

        /// <summary>The group's delay mode from a sink's GroupCommand: one evaluation, no intermediate value.</summary>
        internal void ApplyGroupDelay(bool auto, int ms)
        {
            if (!auto) manualDelayMs = ClampDelay(ms);
            delayAuto = auto;
            UpdateDelay();
        }

        static int ClampDelay(int ms) => Math.Max(DelayPolicy.MinDelayMs, Math.Min(DelayPolicy.MaxDelayMs, ms));

        /// <summary>Feeds the sink on this PC directly: no network, no codec, same schedule and delay.</summary>
        public void AttachLocal(SinkNode sink)
        {
            if (sink == null) throw new ArgumentNullException(nameof(sink));
            if (!sink.IsLocal) throw new ArgumentException("SinkNode.Local(...) only", nameof(sink));
            sink.ApplySourceDelay(delayMs, delayAuto);
            lock (localGate)
            {
                var cur = locals;
                if (Array.IndexOf(cur, sink) >= 0) return;
                sink.AttachOwner(this, clock);
                if (firstLocal == null) firstLocal = sink;
                var next = new SinkNode[cur.Length + 1];
                Array.Copy(cur, next, cur.Length);
                next[cur.Length] = sink;
                locals = next;   // a new array each time: the capture thread works on the one it took
            }
            beaconNow = true;
        }

        /// <summary>Stops feeding a local sink; it keeps what it has but gets no more. false: it was not attached.</summary>
        public bool DetachLocal(SinkNode sink)
        {
            if (sink == null) return false;
            lock (localGate)
            {
                var cur = locals;
                int i = Array.IndexOf(cur, sink);
                if (i < 0) return false;
                var next = new SinkNode[cur.Length - 1];
                Array.Copy(cur, 0, next, 0, i);
                Array.Copy(cur, i + 1, next, i, cur.Length - i - 1);
                // Emit runs under gate. Wait out any frame that already took the old
                // snapshot, then publish the new one with no work on the audio thread.
                lock (gate) locals = next;
                sink.DetachOwner();
            }
            return true;
        }

        /// <summary>The local sinks, in the order they were attached.</summary>
        public IReadOnlyList<SinkNode> LocalSinks => locals;

        /// <summary>"local" for the first local sink, "local:" + the room id in hex (8 digits) for the others.</summary>
        static string LocalId(int index, SinkNode l, SinkNode first) => ReferenceEquals(l, first) ? LocalSinkId : "local:" + l.RoomId.ToString("x8", CultureInfo.InvariantCulture);

        SinkNode firstLocal;   // the first sink ever attached: "local" belongs to it for good, even after it is detached

        static bool IsLocalId(string id) => id == LocalSinkId || id.StartsWith("local:", StringComparison.Ordinal);

        /// <summary>The local sink behind an id of <see cref="GetSinks"/> ("local" = the first, or "local:xxxxxxxx" by room id).</summary>
        SinkNode FindLocal(string id)
        {
            var ls = locals;
            if (id == LocalSinkId) { var f = firstLocal; return f != null && Array.IndexOf(ls, f) >= 0 ? f : null; }
            foreach (var l in ls) if (id == "local:" + l.RoomId.ToString("x8", CultureInfo.InvariantCulture)) return l;
            return null;
        }

        // ---- rooms: the sinks as the UI sees them, and their volume ----

        /// <summary><see cref="SinkInfo.Id"/> of the sink attached with <see cref="AttachLocal"/>.</summary>
        public const string LocalSinkId = "local";
        const long ControlRetryNs = 200_000_000;        // a command is repeated this often until the sink confirms it…
        const long ControlTimeoutNs = 5_000_000_000L;   // …and given up after this long (the sink's timeout as a subscriber)
        readonly byte[] ctlPkt = new byte[SinkControlPacket.MaxSize + ControlAuth.TrailerSize];   // under lock (peers)
        Timer controlTimer;                                          // created with the first command; under lock (peers)

        /// <summary>
        /// Snapshot of the sinks: the local one first, then the subscribers ordered by id. Any thread.
        /// </summary>
        public IReadOnlyList<SinkInfo> GetSinks()
        {
            var list = new List<SinkInfo>();
            lock (peers)
            {
                foreach (var kv in peers)
                {
                    var p = kv.Value;
                    list.Add(new SinkInfo(kv.Key, p.Ep as IPEndPoint, p.Name,
                        p.CmdPending ? p.CmdVolume : p.Volume, p.CmdPending ? p.CmdMuted : p.Muted,
                        p.Report.LossPermille, p.Report.WantDelayMs, false, p.HasRoom, p.CmdPending,
                        p.HasRoomId ? p.RoomId : SyntheticRoomId(kv.Key),
                        p.CmdPending && p.CmdHasTrim ? p.CmdTrim : p.Trim, p.HasRoomId, p.HasLevel ? p.LevelRaw - 90 : -90));
                }
            }
            list.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
            var ls = locals;
            for (int i = ls.Length - 1; i >= 0; i--)
            {
                var l = ls[i];
                l.GetRoom(out string name, out int volume, out bool muted, out int trim);
                list.Insert(0, new SinkInfo(LocalId(i, l, firstLocal), null, name, volume, muted, 0, 0, true, true, false, l.RoomId, trim, true, l.LevelDb));
            }
            return list;
        }

        /// <summary>The sink with this room id (<see cref="SinkInfo.RoomId"/>), or null.</summary>
        public SinkInfo FindSink(uint roomId)
        {
            if (roomId == 0) return null;
            foreach (var s in GetSinks()) if (s.RoomId == roomId) return s;
            return null;
        }

        /// <summary>The rooms for the sink on this PC; <paramref name="selfRoomId"/> marks its own.</summary>
        internal IReadOnlyList<RoomInfo> GetRoomInfos(uint selfRoomId)
        {
            var sinks = GetSinks();
            var list = new List<RoomInfo>(sinks.Count);
            foreach (var s in sinks)
                list.Add(new RoomInfo(s.RoomId, s.Name, s.VolumePermille, s.Muted, s.TrimMs, s.LossPermille,
                    s.RoomId == selfRoomId, s.IsLocal, s.CanControl, s.CanTrim, s.Pending, s.LevelDb));
            return list;
        }

        /// <summary>A stable id for a sink that has none (an older version): from its address and port.</summary>
        static uint SyntheticRoomId(string key)
        {
            uint h = 2166136261;
            foreach (char c in key) h = (h ^ c) * 16777619;
            return h == 0 ? 1u : h;
        }

        /// <summary>
        /// Sets the volume (0..1000 ‰) and mute of one sink; its trim stays as it is. The local sink is set directly; a
        /// network sink gets a command that is repeated every 200 ms until its Subscribe confirms it, for 5 s at most.
        /// Meanwhile <see cref="GetSinks"/> shows the commanded value (<see cref="SinkInfo.Pending"/>), afterwards
        /// what the sink reports — which is the sink's own value if its user changed it at the same moment.
        /// Any thread; does not block.
        /// </summary>
        /// <returns>false: no such sink, or it is of a version without volume control</returns>
        public bool SetSinkVolume(string id, int permille, bool muted) => SetSinkCore(id, permille, muted, null);

        /// <summary>
        /// Like <see cref="SetSinkVolume"/> and also sets the room trim (-300..300 ms). The trim of a sink of an older
        /// version, which has none, is left alone (volume and mute are still set).
        /// </summary>
        public bool SetSink(string id, int permille, bool muted, int trimMs) => SetSinkCore(id, permille, muted, trimMs);

        /// <summary>The same by the stable room id (<see cref="SinkInfo.RoomId"/>).</summary>
        public bool SetSink(uint roomId, int permille, bool muted, int trimMs)
        {
            if (roomId == 0 || disposed) return false;
            string key = KeyOfRoom(roomId);
            return key != null && SetSinkCore(key, permille, muted, trimMs);
        }

        bool SetSinkCore(string id, int permille, bool muted, int? trim)
        {
            if (id == null || disposed) return false;
            permille = Math.Max(0, Math.Min(1000, permille));
            if (IsLocalId(id))
            {
                var l = FindLocal(id);
                if (l == null) return false;
                l.ApplyRemoteRoom(permille, muted, trim, null);
                return true;
            }
            lock (peers)
            {
                if (disposed || !peers.TryGetValue(id, out var p) || !p.HasRoom) return false;
                int? tr = trim.HasValue && p.HasRoomId ? SubscribePacket.ClampTrim(trim.Value) : (int?)null;
                if (!tr.HasValue && p.CmdPending && p.CmdHasTrim) tr = p.CmdTrim;   // a trim already on its way is not dropped
                int curTrim = p.CmdPending && p.CmdHasTrim ? p.CmdTrim : p.Trim;
                bool sameVolume = p.CmdPending ? p.CmdVolume == permille && p.CmdMuted == muted : p.Volume == permille && p.Muted == muted;
                if (sameVolume && (!tr.HasValue || curTrim == tr.Value)) return true;   // already so, or already on its way
                // one above everything known: the sink takes a command only if it is newer than its own state
                uint known = p.CmdPending && (int)(p.CmdRev - p.Rev) > 0 ? p.CmdRev : p.Rev;
                p.CmdRev = known + 1;
                p.CmdVolume = permille;
                p.CmdMuted = muted;
                p.CmdHasTrim = tr.HasValue;
                p.CmdTrim = tr ?? 0;
                p.CmdPending = true;
                p.CmdStartNs = clock.NowNs;
                SendControl(p, p.CmdStartNs);
                if (controlTimer == null) controlTimer = new Timer(ResendControls, null, 100, 100);
            }
            return true;
        }

        /// <summary>Caller holds lock (peers).</summary>
        void SendControl(Peer p, long now)
        {
            p.CmdSentNs = now;
            int len = new SinkControlPacket
            {
                StreamId = streamId, Revision = p.CmdRev, VolumePermille = (ushort)p.CmdVolume, Muted = p.CmdMuted,
                HasTrim = p.CmdHasTrim, TrimMs = p.CmdTrim,
            }.Write(ctlPkt);
            len = auth.SealControl(ctlPkt, len);
            try { sock.SendTo(ctlPkt, 0, len, SocketFlags.None, p.Ep); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        void ResendControls(object state)
        {
            if (disposed) return;
            long now = clock.NowNs;
            lock (peers)
            {
                foreach (var kv in peers)
                {
                    var p = kv.Value;
                    if (!p.CmdPending) continue;
                    if (now - p.CmdStartNs > ControlTimeoutNs)
                    {
                        p.CmdPending = false;   // GetSinks falls back to what the sink reports
                        Log?.Invoke(L.T("src.volUnconfirmed", Label(kv.Key, p)));
                    }
                    else if (now - p.CmdSentNs >= ControlRetryNs) SendControl(p, now);
                }
            }
        }

        /// <summary>"Кухня (192.168.1.50)" where the name is known, else "ip:port".</summary>
        static string Label(string key, Peer p)
        {
            var ip = p.Ep as IPEndPoint;
            return p.Name.Length > 0 && ip != null ? p.Name + " (" + ip.Address + ")" : key;
        }

        /// <summary>Room state from a Subscribe; also the acknowledgement of a command. Caller holds lock (peers).</summary>
        static void TakeRoom(Peer p, SubscribePacket r)
        {
            if (!r.HasRoom) return;
            p.HasLevel = r.HasLevel;
            p.LevelRaw = r.LevelRaw;
            p.Name = r.Name ?? "";
            if (r.RoomId != 0) { p.HasRoomId = true; p.RoomId = r.RoomId; }
            // a Subscribe overtaken on the way by a later one must not bring the old value back
            if (p.HasRoom && (int)(r.Revision - p.Rev) < 0) return;
            p.HasRoom = true;
            p.Volume = r.VolumePermille;
            p.Muted = r.Muted;
            if (r.RoomId != 0) p.Trim = r.TrimMs;
            p.Rev = r.Revision;
            // confirmed — or overtaken by a change made on the sink itself, which then is the newer one and stays
            if (p.CmdPending && (int)(p.Rev - p.CmdRev) >= 0) p.CmdPending = false;
        }

        /// <summary>The key of the sink with this room id in <see cref="GetSinks"/> ("local" for the sink on this PC), or null.</summary>
        string KeyOfRoom(uint roomId)
        {
            var ls = locals;
            for (int i = 0; i < ls.Length; i++)
                if (ls[i].RoomId == roomId) return LocalId(i, ls[i], firstLocal);
            lock (peers)
            {
                foreach (var kv in peers)
                    if ((kv.Value.HasRoomId ? kv.Value.RoomId : SyntheticRoomId(kv.Key)) == roomId) return kv.Key;
            }
            return null;
        }

        /// <summary>A command of a subscribed sink for any room; a packet from anybody else is not listened to.</summary>
        void OnRoomCommand(string senderKey, RoomCommandPacket c)
        {
            lock (peers)
            {
                if (!peers.TryGetValue(senderKey, out var sender)) return;
                if (sender.CommandNumbers.TryGetValue(c.RoomId, out uint last) && (int)(c.Number - last) <= 0) return;   // a repeat, or an old one
                if (sender.CommandNumbers.Count >= 64) sender.CommandNumbers.Clear();
                sender.CommandNumbers[c.RoomId] = c.Number;
            }
            // from here the same path as a change by the source's own user
            string key = KeyOfRoom(c.RoomId);
            if (key != null) SetSinkCore(key, c.VolumePermille, c.Muted, c.HasTrim ? c.TrimMs : (int?)null);
        }

        public void Start()
        {
            lock (gate) timeline.Anchor(nextIndex, clock.NowNs - SilenceLagNs);
            rx = new Thread(RxLoop) { IsBackground = true, Name = "Source.rx" };
            house = new Thread(Housekeeping) { IsBackground = true, Name = "Source.house" };
            rx.Start();
            house.Start();
            lock (captureSwap)
            {
                started = true;
                capture?.Start();
            }
        }

        void OnCapture(long gen, float[] stereo, int frames, long hostNs, CaptureFlags flags)
        {
            if (disposed) return;
            if ((flags & CaptureFlags.Idle) != 0)
            {
                lock (gate) { if (gen == captureGen) { idleReports = true; drainedNs = hostNs; } }
                return;
            }
            if (frames <= 0) return;
            lock (gate)
            {
                if (gen != captureGen) return;   // a capture that has been replaced
                if (newCaptureBlock) { flags |= CaptureFlags.Discontinuity; newCaptureBlock = false; }
                Interlocked.Increment(ref captureBlocks);
                long start = timeline.Place(frames, hostNs, (flags & CaptureFlags.Discontinuity) != 0, nextIndex);
                int skip = 0;
                if (start > nextIndex) Append(null, 0, (int)Math.Min(start - nextIndex, MaxSilenceFill));
                else if (start < nextIndex) skip = (int)Math.Min(frames, nextIndex - start);   // already covered by silence
                if (skip < frames)
                    Append((flags & CaptureFlags.Silent) != 0 ? null : stereo, skip, frames - skip);
            }
        }

        /// <param name="src">null = zeros</param>
        void Append(float[] src, int from, int count)
        {
            while (count > 0)
            {
                int n = Math.Min(count, Frame - frameFill);
                if (src == null) Array.Clear(frame, frameFill * 2, n * 2);
                else Array.Copy(src, from * 2, frame, frameFill * 2, n * 2);
                frameFill += n;
                from += n;
                count -= n;
                nextIndex += n;
                if (frameFill == Frame)
                {
                    Emit(nextIndex - Frame);
                    frameFill = 0;
                }
            }
        }

        void Emit(long startIndex)
        {
            long frameNo = startIndex / Frame;
            long srcNs = timeline.TimeOf(startIndex);
            meter.Add(frame, Frame);
            if (syncTest) MixClick(startIndex);
            bool silent = IsSilent(frame);
            int len;

            lock (ringGate)
            {
                var e = ring[frameNo & (RingSize - 1)];
                e.FrameNo = -1;
                if (silent)
                {
                    e.Len = 0;
                    e.Kind = FrameKind.Silence;
                }
                else if (codec == StreamCodec.Pcm)
                {
                    Pcm16.Encode(frame, 0, Frame * 2, e.Data);
                    e.Len = Frame * 4;
                    e.Kind = FrameKind.Pcm;
                }
                else
                {
                    // digital silence is not encoded, so the codec starts afresh after it; the decoder is told to do the same
                    if (lastSilent) encoder.Reset();
                    e.Len = encoder.Encode(frame, e.Data);
                    e.Kind = lastSilent ? FrameKind.Opus | FrameKind.Restart : FrameKind.Opus;
                }
                lastSilent = silent;
                e.SrcNs = srcNs;
                e.FrameNo = frameNo;
                len = BuildPacket(pkt, e, false);
                var sc = security;
                if (sc != null) len = sc.Media.Seal(pkt, len);
            }

            foreach (var ep in targets)
            {
                try { sock.SendTo(pkt, 0, len, SocketFlags.None, ep); Interlocked.Add(ref bytesSent, len); }
                catch (SocketException) { }
                catch (ObjectDisposedException) { return; }
            }
            var ls = locals;
            for (int i = 0; i < ls.Length; i++) ls[i].LocalBuffer.WriteFloat(frameNo, srcNs, frame, silent);

            Interlocked.Increment(ref framesSent);
            if (silent) Interlocked.Increment(ref silentFrames);
        }

        /// <summary>Caller holds ringGate.</summary>
        int BuildPacket(byte[] buf, SentFrame e, bool retransmission)
        {
            bool silent = (e.Kind & FrameKind.Silence) != 0;
            var flags = MediaFlags.None;
            if (silent) flags |= MediaFlags.Silence;
            if (codec == StreamCodec.Pcm) flags |= MediaFlags.CodecPcm;   // also on silent frames: tells the sink the codec delay
            if ((e.Kind & FrameKind.Restart) != 0) flags |= MediaFlags.Restart;
            var h = new PacketHeader
            {
                Type = retransmission ? PacketType.Rtx : silent ? PacketType.Silence : PacketType.Media,
                StreamId = streamId,
                Seq = (uint)e.FrameNo,
                SampleIndex = (ulong)(e.FrameNo * Frame),
                SrcTimeNs = e.SrcNs,
                Flags = flags,
                FrameSamples = Frame,
            };

            var w = new MediaPacketWriter(buf, h);
            w.Primary(new ReadOnlySpan<byte>(e.Data, 0, e.Len));
            if (!retransmission && codec == StreamCodec.Opus)
            {
                int depth = redDepth;
                for (int i = 0; i < depth; i++)
                {
                    byte back = RedOffsets[i];
                    var prev = ring[(e.FrameNo - back) & (RingSize - 1)];
                    if (e.FrameNo < back || prev.FrameNo != e.FrameNo - back || w.Length + 3 + prev.Len > MaxPacket) continue;
                    w.Red(back, new ReadOnlySpan<byte>(prev.Data, 0, prev.Len), (prev.Kind & FrameKind.Restart) != 0);
                }
            }
            return w.Finish();
        }

        static bool IsSilent(float[] f)
        {
            for (int i = 0; i < f.Length; i++)
                if (f[i] > 1e-5f || f[i] < -1e-5f) return false;
            return true;
        }

        void Housekeeping()
        {
            long nextBeacon = 0, nextSecond = 0, nextAddresses = 0, nextBurst = 0, nextRooms = 0, lastRoomsSentNs = 0;
            var beacon = new byte[BeaconPacket.MaxSize + ControlAuth.TrailerSize];
            var work = new byte[BeaconPacket.MaxSize + ControlAuth.TrailerSize];
            var broadcast = new List<IPAddress>();
            var ifaces = new List<IPAddress>();
            while (!disposed)
            {
                Thread.Sleep(10);
                long now = clock.NowNs;
                if (syncTest && now - Interlocked.Read(ref syncTestStartNs) > SyncTestMaxNs) SyncTest = false;

                // loopback delivers nothing while Windows plays nothing; keep the scale running with zeros
                lock (gate)
                {
                    // Zeros are safe only for time the capture thread has confirmed empty. If that thread is
                    // held up while Windows plays, the audio waits in the device queue (100 ms deep) and must
                    // not find its place taken by silence. Past the queue depth the audio is lost anyway.
                    long upTo = now;
                    if (idleReports && now - drainedNs < CaptureStallNs) upTo = drainedNs;
                    long target = (long)timeline.IndexAt(upTo - SilenceLagNs);
                    if (target - nextIndex > StallSamples)
                    {
                        // the PC slept or the process was frozen: do not flood the sinks with seconds of stale frames
                        nextIndex = target / Frame * Frame;
                        frameFill = 0;
                        timeline.Anchor(nextIndex, now - SilenceLagNs);
                    }
                    else if (target > nextIndex) Append(null, 0, (int)(target - nextIndex));
                }

                if (now >= nextSecond)
                {
                    nextSecond = now + 1_000_000_000L;
                    lock (peers)
                    {
                        var dead = new List<string>();
                        foreach (var kv in peers) if (now - kv.Value.LastSeenNs > SinkTimeoutNs) dead.Add(kv.Key);
                        foreach (var k in dead) { var gone = peers[k]; peers.Remove(k); Log?.Invoke(L.T("src.sinkLeft", Label(k, gone))); }
                        if (dead.Count > 0) RebuildTargets();
                    }
                    Adapt();
                }

                if (now >= nextRooms)
                {
                    nextRooms = now + RoomsCheckNs;
                    SendRoomList(now, ref lastRoomsSentNs);
                }

                // a delay change is announced at once and twice more shortly after, in case a packet is lost
                if (now >= nextBeacon || beaconNow || (beaconBurst > 0 && now >= nextBurst))
                {
                    beaconNow = false;
                    nextBeacon = now + 1_000_000_000L;
                    if (beaconBurst > 0) { beaconBurst--; nextBurst = now + 60_000_000L; }
                    if (now >= nextAddresses)
                    {
                        nextAddresses = now + 30_000_000_000L;
                        broadcast = UdpSockets.BroadcastAddresses();
                        ifaces = new List<IPAddress>();
                        foreach (var i in UdpSockets.LocalIPv4()) ifaces.Add(i.Address);
                    }
                    int len = BuildBeacon(beacon, false);
                    try
                    {
                        if (!TestNoBroadcast)
                            foreach (var a in broadcast) SendSealed(sock, beacon, len, work, new IPEndPoint(a, net.DiscoveryPort));
                        // subscribers also get it directly: broadcast may not cross their router
                        foreach (var ep in targets) SendSealed(sock, beacon, len, work, ep);
                        if (!TestNoMulticast) SendMulticast(ifaces, beacon, len, work);
                    }
                    catch (ObjectDisposedException) { return; }
                }
            }
        }

        /// <summary>Once a second: redundancy and delay from what the sinks report.</summary>
        void Adapt()
        {
            int want = 0, loss = 0, burst = 0;
            string room = null;
            lock (peers)
            {
                foreach (var kv in peers)
                {
                    var p = kv.Value;
                    if (p.Report.WantDelayMs > want)
                    {
                        want = p.Report.WantDelayMs;
                        room = p.Name.Length > 0 ? p.Name : kv.Key;
                    }
                    loss = Math.Max(loss, p.Report.LossPermille);
                    burst = Math.Max(burst, p.Report.MaxBurst);
                }
            }
            redDepth = burst >= 3 || loss > 30 ? 3 : burst >= 1 || loss > 0 ? 2 : 1;
            wantedRoom = room;
            wantedBySinks = want;
            UpdateDelay();
        }

        void UpdateDelay() => EvaluateDelay(clock.NowNs);

        /// <summary>
        /// Sets the shared delay from the mode: the manual value, or in auto mode what the calm policy
        /// (<see cref="AutoDelayController"/>) makes of the sinks' requests. A change takes effect everywhere at one
        /// moment, <see cref="DelayLeadMs"/> ahead. <paramref name="nowNs"/> is the policy's time (tests pass their own).
        /// </summary>
        internal void EvaluateDelay(long nowNs)
        {
            string why = null;
            int d;
            lock (delayGate)
            {
                int old = delayMs;
                d = old;
                if (!delayAuto)
                {
                    autoActive = false;
                    d = manualDelayMs;
                    autoDelay.Follow(d);
                    if (d != old) why = L.T("src.why.manual");
                }
                else
                {
                    if (!autoActive) { autoActive = true; autoDelay.Reset(old); }
                    int wanted = wantedBySinks;
                    string room = wantedRoom ?? "?";
                    switch (autoDelay.Evaluate(nowNs, wanted, out int nd))
                    {
                        case DelayChange.First:
                        case DelayChange.Raise:
                            d = nd;
                            why = L.T("src.why.room", room, wanted);
                            break;
                        case DelayChange.Lower:
                            d = nd;
                            why = L.T("src.why.lower", AutoDelayController.LowerHoldNs / 60_000_000_000L, room, wanted);
                            break;
                    }
                }
                if (d == old) return;
                delayMs = d;
                long at = clock.NowNs + DelayLeadMs * 1_000_000L;
                delayEffectiveNs = at;
                foreach (var ls in locals) ls.ApplySourceDelay(d, delayAuto, at);
                beaconBurst = 3;
                beaconNow = true;
            }
            Log?.Invoke(L.T("src.delayLog", d, why));
        }

        // ---- the list of rooms for every sink ----

        const long RoomsCheckNs = 100_000_000;      // a change of a room reaches the others within this
        const long RoomsRefreshNs = 2_000_000_000L; // …and the list is repeated this often anyway
        RoomEntry[] lastRooms;                      // housekeeping thread only
        uint roomsVersion;

        void SendRoomList(long now, ref long lastSentNs)
        {
            var targetsNow = targets;
            var ls = locals;
            if (targetsNow.Length == 0 && ls.Length == 0) { lastRooms = null; return; }

            var sinks = GetSinks();
            int n = Math.Min(sinks.Count, RoomListPacket.MaxRooms);
            var rooms = new RoomEntry[n];
            for (int i = 0; i < n; i++)
            {
                var s = sinks[i];
                byte flags = 0;
                if (s.Muted) flags |= RoomEntry.FlagMuted;
                if (s.IsLocal) flags |= RoomEntry.FlagLocal;
                if (s.CanControl) flags |= RoomEntry.FlagControllable;
                if (s.CanTrim) flags |= RoomEntry.FlagCanTrim;
                rooms[i] = new RoomEntry
                {
                    RoomId = s.RoomId, VolumePermille = (ushort)s.VolumePermille, TrimMs = s.TrimMs,
                    LossPermille = (ushort)Math.Max(0, Math.Min(1000, s.LossPermille)), Flags = flags, Name = s.Name,
                    LevelRaw = PeakMeter.ToRaw(s.LevelDb),
                };
            }

            bool changed = lastRooms == null || lastRooms.Length != n;
            for (int i = 0; !changed && i < n; i++)
            {
                var a = lastRooms[i];
                var b = rooms[i];
                changed = a.RoomId != b.RoomId || a.Name != b.Name || a.VolumePermille != b.VolumePermille || a.TrimMs != b.TrimMs
                    || a.Flags != b.Flags || a.LossPermille / 10 != b.LossPermille / 10;
            }
            // a level that moved by 3 dB or more is worth a new list, but not more often than every 400 ms
            bool levelMoved = false;
            for (int i = 0; !changed && !levelMoved && i < n; i++)
                levelMoved = Math.Abs(lastRooms[i].LevelRaw - rooms[i].LevelRaw) >= 3;
            if (!changed && !(levelMoved && now - lastSentNs >= 400_000_000L) && now - lastSentNs < RoomsRefreshNs) return;
            if (changed || levelMoved) { lastRooms = rooms; roomsVersion++; }
            lastSentNs = now;

            if (targetsNow.Length > 0)
            {
                var sc = security;
                foreach (var part in RoomListPacket.Build(streamId, roomsVersion, rooms))
                {
                    var pkt = part;
                    int plen = pkt.Length;
                    if (sc != null)
                    {
                        pkt = new byte[plen + ControlAuth.TrailerSize];
                        Array.Copy(part, pkt, plen);
                        plen = sc.Control.Seal(pkt, plen);
                    }
                    foreach (var ep in targetsNow)
                    {
                        try { sock.SendTo(pkt, 0, plen, SocketFlags.None, ep); }
                        catch (SocketException) { }
                        catch (ObjectDisposedException) { return; }
                    }
                }
            }
            if (changed) foreach (var l in ls) l.NotifyRoomsChanged();
        }

        // ---- calibration requests: a sink may start only so many test streams per minute ----

        const double CalibrationsPerMinute = 2;
        sealed class CalibrationBudget
        {
            public double Tokens = CalibrationsPerMinute;
            public long LastNs;
            public long LastLogNs;
            public bool Logged;
            public readonly Dictionary<uint, bool> Judged = new Dictionary<uint, bool>();   // session id → let through
        }
        readonly Dictionary<IPAddress, CalibrationBudget> calibrations = new Dictionary<IPAddress, CalibrationBudget>();   // receive thread only

        /// <summary>
        /// Token bucket per sink address: 2 test streams a minute (an automatic one at connect and a manual one right
        /// after both pass). A repeated start packet of a request already judged follows that judgement, costs nothing
        /// and is not logged. The refusals of one address are logged once a minute.
        /// </summary>
        bool AllowCalibration(byte[] buf, int len, EndPoint ep)
        {
            if (!ProbeStartPacket.TryRead(new ReadOnlySpan<byte>(buf, 0, len), out var req)) return true;   // the probe server drops it
            var addr = ((IPEndPoint)ep).Address;
            long now = clock.NowNs;
            if (!calibrations.TryGetValue(addr, out var b))
            {
                if (calibrations.Count >= 64) calibrations.Clear();
                calibrations[addr] = b = new CalibrationBudget { LastNs = now };
            }
            if (b.Judged.TryGetValue(req.SessionId, out bool ok)) return ok;
            if (b.Judged.Count >= 16) b.Judged.Clear();

            b.Tokens = Math.Min(CalibrationsPerMinute, b.Tokens + (now - b.LastNs) / 60e9 * CalibrationsPerMinute);
            b.LastNs = now;
            if (b.Tokens >= 1)
            {
                b.Tokens -= 1;
                b.Judged[req.SessionId] = true;
                return true;
            }
            b.Judged[req.SessionId] = false;
            if (!b.Logged || now - b.LastLogNs >= 60_000_000_000L)
            {
                b.Logged = true;
                b.LastLogNs = now;
                Log?.Invoke(L.T("src.calLimit", LabelOf(addr)));
            }
            return false;
        }

        /// <summary>Name and address of the sink at this address, if it is subscribed; else just the address.</summary>
        string LabelOf(IPAddress addr)
        {
            lock (peers)
            {
                foreach (var kv in peers)
                {
                    var ip = kv.Value.Ep as IPEndPoint;
                    if (ip != null && ip.Address.Equals(addr)) return Label(kv.Key, kv.Value);
                }
            }
            return addr.ToString();
        }

        void RxLoop()
        {
            var buf = new byte[1500];
            EndPoint ep = new IPEndPoint(IPAddress.Any, 0);
            while (!disposed)
            {
                int len;
                try { len = sock.ReceiveFrom(buf, ref ep); }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { if (disposed) return; continue; }

                var span = new ReadOnlySpan<byte>(buf, 0, len);
                if (!PacketHeader.TryRead(span, out var h)) continue;
                if (IsControlType(h.Type))
                {
                    // with a key: only packets sealed with it; without: a sealed packet is not for this source
                    if (!auth.OpenControl(buf, ref len, ep)) continue;
                    span = new ReadOnlySpan<byte>(buf, 0, len);
                }
                switch (h.Type)
                {
                    case PacketType.FindSource:
                        AnswerFind(ep);
                        break;

                    case PacketType.GroupCommand:
                        if (GroupCommandPacket.TryRead(span, out var gc) && gc.StreamId == streamId && (TestDrop == null || !TestDrop(h))) OnGroupCommand(ep.ToString(), gc);
                        break;

                    case PacketType.Nack:
                        if (NackPacket.TryRead(span, out uint sid, out uint first, out uint mask) && sid == streamId && IsSubscriber(ep))
                            Retransmit(first, mask, ep);
                        break;

                    case PacketType.Subscribe:
                        SubscribePacket.TryRead(span, out var report);   // a bare header is a valid keep-alive
                        string key = ep.ToString();
                        if (recentSubscribers.Count >= 256) recentSubscribers.Clear();
                        recentSubscribers[((IPEndPoint)ep).Address] = clock.NowNs;
                        lock (peers)
                        {
                            if (peers.TryGetValue(key, out var p))
                            {
                                p.LastSeenNs = clock.NowNs;
                                p.Report = report;
                                TakeRoom(p, report);
                            }
                            else
                            {
                                var np = new Peer { Ep = ep, LastSeenNs = clock.NowNs, Report = report };
                                TakeRoom(np, report);

                                // the same room under another port is a sink that was restarted: it replaces its old entry
                                // (and takes over a command that was still on its way) instead of showing up twice
                                string oldKey = null;
                                if (np.HasRoomId)
                                    foreach (var kv in peers)
                                        if (kv.Value.HasRoomId && kv.Value.RoomId == np.RoomId
                                            && ((IPEndPoint)kv.Value.Ep).Address.Equals(((IPEndPoint)ep).Address)) { oldKey = kv.Key; break; }
                                Peer old = null;
                                if (oldKey != null) { old = peers[oldKey]; peers.Remove(oldKey); }

                                if (peers.Count < MaxPeers)
                                {
                                    if (old != null && old.CmdPending)
                                    {
                                        np.CmdPending = true;
                                        np.CmdVolume = old.CmdVolume; np.CmdMuted = old.CmdMuted;
                                        np.CmdHasTrim = old.CmdHasTrim; np.CmdTrim = old.CmdTrim;
                                        np.CmdRev = old.CmdRev; np.CmdStartNs = old.CmdStartNs;
                                        if ((int)(np.Rev - np.CmdRev) >= 0) np.CmdPending = false;
                                    }
                                    peers[key] = np;
                                    ep = new IPEndPoint(IPAddress.Any, 0);   // the peer keeps the old instance
                                    RebuildTargets();
                                    beaconNow = true;                        // tell the newcomer the delay right away
                                    Log?.Invoke(L.T(old != null ? "src.sinkReconnected" : "src.sinkJoined", Label(key, np)));
                                }
                                else if (old != null) RebuildTargets();
                            }
                        }
                        break;

                    case PacketType.Unsubscribe:
                        string k = ep.ToString();
                        lock (peers)
                        {
                            if (peers.TryGetValue(k, out var leaving))
                            {
                                peers.Remove(k);
                                RebuildTargets();
                                Log?.Invoke(L.T("src.sinkLeft", Label(k, leaving)));
                            }
                        }
                        break;

                    case PacketType.RoomCommand:
                        // only a subscribed sink (its address and port are in the table) may command the rooms
                        if (RoomCommandPacket.TryRead(span, out var rc) && rc.StreamId == streamId
                            && (TestDrop == null || !TestDrop(h))) OnRoomCommand(ep.ToString(), rc);
                        break;

                    case PacketType.ProbeStart:
                    case PacketType.ProbeKeepAlive:
                        if (!IsSubscriber(ep)) break;   // calibration is for our sinks only
                        if (h.Type == PacketType.ProbeStart && !AllowCalibration(buf, len, ep)) break;
                        probe.Handle(buf, len, ep);
                        break;
                }
            }
        }

        /// <summary>By address: a sink calibrates from another socket than the one it subscribed with.</summary>
        bool IsSubscriber(EndPoint ep)
        {
            var addr = ((IPEndPoint)ep).Address;
            foreach (var t in targets)
                if (((IPEndPoint)t).Address.Equals(addr)) return true;
            return false;
        }

        static bool IsControlType(PacketType t)
        {
            switch (t)
            {
                case PacketType.Nack: case PacketType.Subscribe: case PacketType.Unsubscribe: case PacketType.RoomCommand:
                case PacketType.ProbeStart: case PacketType.ProbeKeepAlive: case PacketType.GroupCommand: case PacketType.FindSource:
                    return true;
                default: return false;
            }
        }

        /// <summary>The beacon: stream, shared delay and mode, sync-test state. <paramref name="reply"/>: an answer to a FindSource.</summary>
        int BuildBeacon(byte[] buf, bool reply, int maxNameBytes = BeaconPacket.MaxName)
        {
            string name = Name;
            while (name.Length > 0 && Encoding.UTF8.GetByteCount(name) > maxNameBytes) name = name.Substring(0, name.Length - 1);
            int announcedDelay;
            long effectiveAt;
            lock (delayGate) { announcedDelay = delayMs; effectiveAt = delayEffectiveNs; }
            byte flags = delayAuto ? BeaconPacket.FlagDelayAuto : (byte)0;
            if (syncTest) flags |= BeaconPacket.FlagSyncTest;
            if (reply) flags |= BeaconPacket.FlagReply;
            return new BeaconPacket
            {
                StreamId = streamId,
                DelayMs = (ushort)announcedDelay,
                Flags = flags,
                Name = name,
                ApplyAtNs = effectiveAt,
                ForceApplyAt = security != null,
            }.Write(buf);
        }

        /// <summary>Sends the beacon (sealed with a stamp of its own when there is a key). <paramref name="work"/> is scratch, same size.</summary>
        void SendSealed(Socket s, byte[] plain, int len, byte[] work, EndPoint to)
        {
            try
            {
                var sc = security;
                if (sc == null) { s.SendTo(plain, 0, len, SocketFlags.None, to); return; }
                Buffer.BlockCopy(plain, 0, work, 0, len);
                int l = sc.Control.Seal(work, len);
                s.SendTo(work, 0, l, SocketFlags.None, to);
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }   // Dispose closed the socket under an answer or a beacon
        }

        /// <summary>
        /// Goes out of the media socket: a sink takes the port a beacon came from as the source's media port.
        /// Housekeeping thread only (it owns the socket's multicast interface and <paramref name="work"/>).
        /// </summary>
        void SendMulticast(List<IPAddress> ifaces, byte[] plain, int len, byte[] work)
        {
            var group = net.MulticastGroup;
            if (group == null || ifaces.Count == 0) return;
            try
            {
                var to = new IPEndPoint(group, net.DiscoveryPort);
                foreach (var a in ifaces)
                {
                    try
                    {
                        sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, a.GetAddressBytes());
                        SendSealed(sock, plain, len, work, to);
                    }
                    catch (SocketException) { }
                }
                // back to the system's choice, so the interface picked last does not stay on the media socket
                sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, IPAddress.Any.GetAddressBytes());
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }   // Dispose closed the socket between two interfaces
        }

        // ---- "who is the source?": a sink asks, the source answers with an addressed beacon ----

        readonly Dictionary<IPAddress, long> lastAnswer = new Dictionary<IPAddress, long>();   // receive thread only
        readonly RateLimiter answerLimiter = new RateLimiter(100, 20);
        readonly byte[] replyBeacon = new byte[BeaconPacket.MaxSize + ControlAuth.TrailerSize];
        readonly byte[] replyWork = new byte[BeaconPacket.MaxSize + ControlAuth.TrailerSize];

        // A question costs the asker 32 bytes and anybody can send it with a forged address, so the answers are rationed: one
        // per address per 400 ms, 20 a second for addresses we do not know, and a reserve of 50 a second for those that
        // subscribed lately, so a flood of questions from strangers cannot push out the real sinks. The answer is short.
        readonly RateLimiter strangerLimiter = new RateLimiter(20, 10), knownLimiter = new RateLimiter(50, 20);
        readonly Dictionary<IPAddress, long> recentSubscribers = new Dictionary<IPAddress, long>();   // receive thread only

        internal void AnswerFind(EndPoint ep)
        {
            var addr = ((IPEndPoint)ep).Address;
            long now = clock.NowNs;
            if (lastAnswer.TryGetValue(addr, out long t) && now - t < 400_000_000L) return;   // one answer per address, not a flood
            bool known = recentSubscribers.TryGetValue(addr, out long seen) && now - seen < 600_000_000_000L;
            if (!(known ? knownLimiter : strangerLimiter).TryTake(now)) return;
            if (lastAnswer.Count >= 1024) lastAnswer.Clear();
            lastAnswer[addr] = now;
            int len = BuildBeacon(replyBeacon, true, 32);
            SendSealed(sock, replyBeacon, len, replyWork, ep);
        }

        /// <summary>A GroupCommand of a subscribed sink: the shared delay mode and the sync test.</summary>
        void OnGroupCommand(string senderKey, GroupCommandPacket c)
        {
            string who;
            lock (peers)
            {
                if (!peers.TryGetValue(senderKey, out var sender)) return;
                if (sender.HasGroupCmd && (int)(c.Number - sender.GroupCmdNumber) <= 0) return;   // a repeat, or an old one
                sender.HasGroupCmd = true;
                sender.GroupCmdNumber = c.Number;
                who = Label(senderKey, sender);
            }
            if (c.HasDelay)
            {
                ApplyGroupDelay(c.DelayAuto, c.DelayMs);
                Log?.Invoke(L.T("src.groupCmd", who, c.DelayAuto ? L.T("src.auto") : L.T("src.ms", c.DelayMs)));
            }
            if (c.HasTest) SyncTest = c.TestOn;
        }

        void Retransmit(uint first, uint mask, EndPoint to)
        {
            for (int i = 0; i <= 32; i++)
            {
                if (i > 0 && (mask & (1u << (i - 1))) == 0) continue;
                uint seq = first + (uint)i;
                int len;
                lock (ringGate)
                {
                    var e = ring[seq & (RingSize - 1)];
                    if (e.FrameNo < 0 || (uint)e.FrameNo != seq) continue;   // too old
                    len = BuildPacket(rtxPkt, e, true);
                    var sc = security;
                    if (sc != null) len = sc.Media.Seal(rtxPkt, len);
                }
                try { sock.SendTo(rtxPkt, 0, len, SocketFlags.None, to); }
                catch (SocketException) { }
                catch (ObjectDisposedException) { return; }
                Interlocked.Increment(ref retransmits);
            }
        }

        void RebuildTargets()
        {
            var a = new EndPoint[peers.Count];
            int i = 0;
            foreach (var p in peers.Values) a[i++] = p.Ep;
            targets = a;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Exception closeError = null;
            lock (captureSwap)
            {
                var c = capture;
                capture = null;
                if (c != null)
                {
                    try { c.Data -= captureHandler; } catch (Exception ex) { closeError = ex; }
                    try { c.Dispose(); } catch (Exception ex) { closeError = ex; }
                }
            }
            probe.Dispose();
            sock.Close();
            clockServer.Dispose();
            lock (peers) controlTimer?.Dispose();
            if (closeError != null) Log?.Invoke(L.T("src.capStopErr", closeError.Message));
        }
    }
}
