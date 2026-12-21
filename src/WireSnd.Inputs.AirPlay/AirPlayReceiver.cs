using System;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using WireSnd.Core.Inputs;

namespace WireSnd.Inputs.AirPlay
{
    /// <summary>Knobs for tests; the production defaults are what <see cref="AirPlayReceiver"/> uses.</summary>
    internal sealed class AirPlayOptions
    {
        /// <summary>mDNS settings; null = the real thing (UDP 5353, 224.0.0.251).</summary>
        public MdnsOptions Mdns;
        /// <summary>Local address of the RTSP listener.</summary>
        public IPAddress BindAddress = IPAddress.Any;
        public int PortLow = 5000, PortHigh = 5999;
        /// <summary>Hardware address used in the service name and the Apple-Response; null = the first adapter's.</summary>
        public byte[] Mac;
        public int MaxConnections = 8;
        public int IdleSecondsBeforeAnnounce = 30, IdleSecondsPlaying = 120;
        /// <summary>Tests only: called at named points of request handling ("announce-opened", "setup-opened") on the connection thread.</summary>
        public Action<string> Hook;
    }

    /// <summary>
    /// An AirPlay 1 (RAOP, audio only) receiver: shows up in the AirPlay list of iPhone, iPad and Mac as
    /// <c>_raop._tcp</c> through its own mDNS responder, speaks RTSP, receives RTP over UDP and hands the
    /// decoded PCM to an <see cref="IInputAudioSink"/>. Every connection and every session passes the
    /// <see cref="IInputGate"/> first and again whenever the gate changes.
    /// </summary>
    public sealed class AirPlayReceiver : IInputReceiver
    {
        const string ServerHeader = "AirTunes/105.1";

        readonly string speakerName;
        readonly IInputGate gate;
        readonly IInputAudioSink sink;
        readonly AirPlayOptions opt;
        readonly object sync = new object();
        readonly List<Conn> conns = new List<Conn>();
        TcpListener listener;
        Thread acceptThread;
        MdnsResponder mdns;
        byte[] mac;
        bool started;
        volatile bool disposed;
        int rtspPort;

        /// <summary>Messages for the log (Russian, short). Raised on arbitrary threads.</summary>
        public event Action<string> Log;

        /// <summary>Creates a stopped receiver.</summary>
        /// <param name="speakerName">The name shown in the AirPlay list.</param>
        /// <param name="gate">Decides who may play.</param>
        /// <param name="sink">Takes the decoded audio.</param>
        public AirPlayReceiver(string speakerName, IInputGate gate, IInputAudioSink sink) : this(speakerName, gate, sink, null) { }

        internal AirPlayReceiver(string speakerName, IInputGate gate, IInputAudioSink sink, AirPlayOptions options)
        {
            this.speakerName = string.IsNullOrWhiteSpace(speakerName) ? "WireSnd" : speakerName.Trim();
            this.gate = gate ?? throw new ArgumentNullException(nameof(gate));
            this.sink = sink ?? throw new ArgumentNullException(nameof(sink));
            opt = options ?? new AirPlayOptions();
        }

        /// <summary>This receiver is the AirPlay front end.</summary>
        public InputService Service => InputService.AirPlay;

        /// <summary>The TCP port RTSP listens on (valid after <see cref="Start"/>; announced in the SRV record).</summary>
        public int RtspPort => rtspPort;

        void Say(string msg)
        {
            try { Log?.Invoke(msg); } catch (Exception) { }
        }

        /// <summary>Opens the RTSP port and starts announcing. Throws when no port is free or mDNS cannot bind.</summary>
        public void Start()
        {
            lock (sync)
            {
                if (started || disposed) throw new InvalidOperationException(L.T("air.noRestart"));
                started = true;
            }
            try
            {
                mac = opt.Mac ?? DetectMac();
                var l = OpenListener();
                listener = l;
                rtspPort = ((IPEndPoint)l.LocalEndpoint).Port;

                string macHex = BitConverter.ToString(mac).Replace("-", "");
                string host = "WireSnd-" + macHex.Substring(6);
                mdns = new MdnsResponder("_raop._tcp.local", macHex + "@", speakerName, host + ".local", rtspPort, TxtRecords(), opt.Mdns, Say);
                mdns.Start();
                gate.Changed += OnGateChanged;
                acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "AirPlay accept" };
                acceptThread.Start();
                Say(L.T("air.started", rtspPort, speakerName));
            }
            catch (Exception)
            {
                Teardown();
                throw;
            }
        }

        TcpListener OpenListener()
        {
            var rnd = new Random();
            int span = opt.PortHigh - opt.PortLow + 1;
            int first = rnd.Next(span);
            SocketException last = null;
            for (int i = 0; i < span; i++)
            {
                int port = opt.PortLow + (first + i) % span;
                var l = new TcpListener(opt.BindAddress, port);
                try
                {
                    l.ExclusiveAddressUse = true;
                    l.Start(16);
                    return l;
                }
                catch (SocketException ex) { last = ex; try { l.Stop(); } catch (Exception) { } }
            }
            throw new InvalidOperationException(L.T("air.noPort", opt.PortLow, opt.PortHigh), last);
        }

        /// <summary>The TXT strings of the _raop._tcp service, as shairport-sync advertises classic AirPlay (bonjour_strings.c).</summary>
        internal static string[] TxtRecords() => new[]
        {
            "sf=0x4", "fv=WireSnd-1.0", "am=WireSnd1,1", "vs=105.1", "tp=TCP,UDP", "vn=65537", "md=0,2",
            "ss=16", "sr=44100", "da=true", "sv=false", "et=0,1", "ek=1", "cn=0,1", "ch=2", "txtvers=1", "pw=false",
        };

        static byte[] DetectMac()
        {
            // a stable physical adapter: the one that has a default gateway, not a virtual switch or a VPN
            byte[] best = null, any = null;
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType != NetworkInterfaceType.Ethernet && ni.NetworkInterfaceType != NetworkInterfaceType.Wireless80211) continue;
                    var b = ni.GetPhysicalAddress().GetAddressBytes();
                    if (b.Length != 6 || (b[0] | b[1] | b[2] | b[3] | b[4] | b[5]) == 0) continue;
                    bool virt = IsVirtualOui(b) || ni.Name.IndexOf("vEthernet", StringComparison.OrdinalIgnoreCase) >= 0
                        || ni.Description.IndexOf("Virtual", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool gateway = ni.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                    if (any == null) any = b;
                    if (!virt && gateway && best == null) best = b;
                }
            }
            catch (Exception) { }
            if (best != null) return best;
            if (any != null) return any;
            using (var md5 = MD5.Create())
            {
                var h = md5.ComputeHash(Encoding.UTF8.GetBytes(Environment.MachineName));
                var b = new byte[6];
                Array.Copy(h, b, 6);
                b[0] = (byte)((b[0] | 0x02) & 0xFE);   // locally administered, unicast
                return b;
            }
        }

        static bool IsVirtualOui(byte[] b)
        {
            // Hyper-V, VMware, VirtualBox, Parallels
            return (b[0] == 0x00 && b[1] == 0x15 && b[2] == 0x5D) || (b[0] == 0x00 && b[1] == 0x50 && b[2] == 0x56)
                || (b[0] == 0x00 && b[1] == 0x0C && b[2] == 0x29) || (b[0] == 0x08 && b[1] == 0x00 && b[2] == 0x27)
                || (b[0] == 0x00 && b[1] == 0x1C && b[2] == 0x42);
        }

        // ---- accepting ------------------------------------------------------------------------------

        void AcceptLoop()
        {
            while (!disposed)
            {
                Socket s;
                try { s = listener.AcceptSocket(); }
                catch (Exception) { return; }
                try
                {
                    Conn c = null;
                    lock (sync)
                    {
                        if (!disposed && conns.Count < opt.MaxConnections) { c = new Conn(this, s); conns.Add(c); }
                    }
                    if (c == null) { CloseQuietly(s); continue; }
                    c.Start();
                }
                catch (Exception) { CloseQuietly(s); }
            }
        }

        static void CloseQuietly(Socket s)
        {
            try { s.Close(); } catch (Exception) { }
        }

        void OnGateChanged()
        {
            if (disposed) return;
            Conn[] all;
            lock (sync) all = conns.ToArray();
            foreach (var c in all) c.Recheck();
        }

        void Remove(Conn c)
        {
            lock (sync) conns.Remove(c);
        }

        /// <summary>A newer session replaces the old ones: close every other connection that holds a session.</summary>
        void EvictOthers(Conn keep)
        {
            Conn[] all;
            lock (sync) all = conns.ToArray();
            foreach (var c in all)
                if (c != keep && c.HasSession) { Say(L.T("air.displaced", c.Device)); c.Abort(); }
        }

        // ---- shutdown -------------------------------------------------------------------------------

        /// <summary>Sends goodbye records, closes every socket and stops every thread of the receiver.</summary>
        public void Dispose()
        {
            lock (sync)
            {
                if (disposed) return;
                disposed = true;
            }
            Teardown();
            Say(L.T("air.stopped"));
        }

        void Teardown()
        {
            try { gate.Changed -= OnGateChanged; } catch (Exception) { }
            try { mdns?.Dispose(); } catch (Exception) { }          // goodbye first: nobody should see us any more
            try { listener?.Stop(); } catch (Exception) { }
            Conn[] all;
            lock (sync) { all = conns.ToArray(); }
            foreach (var c in all) c.Abort();
            foreach (var c in all) c.Join(2000);
            var t = acceptThread;
            if (t != null && t != Thread.CurrentThread) t.Join(2000);
        }

        // ---- one RTSP connection --------------------------------------------------------------------

        sealed class Conn
        {
            readonly AirPlayReceiver o;
            readonly Socket sock;
            readonly Thread thread;
            readonly object stateLock = new object();
            InputDevice dev;
            IInputSession session;
            RaopStream stream;
            AlacDecoder alac;
            SdpInfo sdp;
            byte[] aesKey, aesIv;
            int airplayVersion;
            double volumeDb = -20;
            int aborted;
            bool closeAfter;
            long lastRequest;             // Stopwatch ticks, connection thread only

            public Conn(AirPlayReceiver owner, Socket s)
            {
                o = owner; sock = s;
                thread = new Thread(Run) { IsBackground = true, Name = "AirPlay rtsp" };
            }

            public InputDevice Device => dev;
            public bool HasSession { get { lock (stateLock) return session != null; } }

            public void Start() => thread.Start();

            public void Join(int ms)
            {
                if (thread != Thread.CurrentThread && thread.IsAlive) thread.Join(ms);
            }

            bool Allowed()
            {
                try { return dev != null && o.gate.IsAllowed(InputService.AirPlay, dev); }
                catch (Exception) { return false; }
            }

            /// <summary>The gate changed: whoever is no longer allowed is cut off now.</summary>
            public void Recheck()
            {
                if (aborted != 0 || dev == null) return;
                if (!Allowed()) { o.Say(L.T("air.revoked", dev)); Abort(); }
            }

            /// <summary>Closes the session, the UDP sockets and the TCP connection. Idempotent, any thread.</summary>
            public void Abort()
            {
                if (Interlocked.Exchange(ref aborted, 1) != 0) return;
                IInputSession ses; RaopStream st;
                lock (stateLock) { ses = session; st = stream; session = null; stream = null; }
                try { ses?.Dispose(); } catch (Exception) { }     // first: wakes a blocked Write
                try { st?.Dispose(); } catch (Exception) { }
                try { sock.Shutdown(SocketShutdown.Both); } catch (Exception) { }
                CloseQuietly(sock);
            }

            void Run()
            {
                try
                {
                    var remote = (IPEndPoint)sock.RemoteEndPoint;
                    dev = InputDevice.FromAddress(remote.Address, "");
                    // before anything is answered: is this device allowed at all?
                    if (!Allowed())
                    {
                        o.Say(L.T("air.refusedConn", dev));
                        return;
                    }
                    sock.ReceiveTimeout = o.opt.IdleSecondsBeforeAnnounce * 1000;
                    sock.SendTimeout = 10000;
                    sock.NoDelay = true;
                    using (var ns = new NetworkStream(sock, false))
                    {
                        while (aborted == 0 && !o.disposed)
                        {
                            if (HasSession && !AwaitRequest()) break;
                            var rr = RtspReader.Read(ns, out var req);
                            if (rr == RtspReadResult.Bad || rr == RtspReadResult.TooLarge)
                            {
                                // garbage: one plain error, then goodbye — but only to a device the gate still lets in
                                // (the gate may have changed while the bytes were arriving: not one byte to the refused)
                                if (aborted == 0 && Allowed()) Write(ns, new RtspResponse { Code = rr == RtspReadResult.TooLarge ? 413 : 400 });
                                break;
                            }
                            if (rr != RtspReadResult.Ok) break;
                            if (!Handle(ns, req)) break;
                            lastRequest = Stopwatch.GetTimestamp();
                        }
                    }
                }
                catch (Exception) { }
                finally
                {
                    Abort();
                    o.Remove(this);
                }
            }

            /// <summary>
            /// A playing sender may send no RTSP for hours while its audio flows over UDP, so the connection is idle only
            /// when both are older than the limit. Returns false then; true when there is something to read (the
            /// socket's receive timeout still bounds a half-sent request).
            /// </summary>
            bool AwaitRequest()
            {
                long limit = o.opt.IdleSecondsPlaying * Stopwatch.Frequency;
                while (aborted == 0 && !o.disposed)
                {
                    if (sock.Poll(100000, SelectMode.SelectRead)) return true;
                    long last = lastRequest;
                    lock (stateLock) if (stream != null) last = Math.Max(last, stream.LastAudio);
                    if (Stopwatch.GetTimestamp() - last > limit) return false;
                }
                return false;
            }

            static bool Write(NetworkStream ns, RtspResponse r)
            {
                try
                {
                    var b = r.Serialize();
                    ns.Write(b, 0, b.Length);
                    return true;
                }
                catch (Exception) { return false; }
            }

            /// <summary>Handles one request. False = close the connection afterwards.</summary>
            bool Handle(NetworkStream ns, RtspRequest req)
            {
                // who is it? the name from the headers refines the identity; the gate is asked again every time
                string name = req.Header("X-Apple-Client-Name");
                string ua = req.Header("User-Agent");
                if (!string.IsNullOrWhiteSpace(name)) dev.Name = Clip(name.Trim(), 64);
                else if (dev.Name.Length == 0 && !string.IsNullOrWhiteSpace(ua)) dev.Name = Clip(ua.Trim(), 64);
                if (airplayVersion == 0) airplayVersion = RtspRequest.VersionFrom(ua);
                if (aborted != 0) return false;
                if (!Allowed())
                {
                    o.Say(L.T("air.refused", dev));
                    return false;
                }

                var resp = new RtspResponse();
                string cseq = req.Header("CSeq");
                if (cseq != null) resp.Add("CSeq", Clip(cseq, 20));
                resp.Add("Server", ServerHeader);
                string chall = req.Header("Apple-Challenge");
                if (chall != null)
                {
                    var local = ((IPEndPoint)sock.LocalEndPoint).Address;
                    if (local.IsIPv4MappedToIPv6) local = local.MapToIPv4();
                    string ar = RaopCrypto.AppleResponse(chall, local.GetAddressBytes(), o.mac);
                    if (ar != null) resp.Add("Apple-Response", ar);
                }

                try
                {
                    switch (req.Method)
                    {
                        case "OPTIONS":
                            resp.Add("Public", "ANNOUNCE, SETUP, RECORD, PAUSE, FLUSH, TEARDOWN, OPTIONS, GET_PARAMETER, SET_PARAMETER");
                            break;
                        case "ANNOUNCE": Announce(req, resp); break;
                        case "SETUP": Setup(req, resp); break;
                        case "RECORD": Record(req, resp); break;
                        case "FLUSH": Flush(req, resp); break;
                        case "TEARDOWN":
                            resp.Add("Connection", "close");
                            closeAfter = true;
                            break;
                        case "SET_PARAMETER": SetParameter(req, resp); break;
                        case "GET_PARAMETER": GetParameter(req, resp); break;
                        default:
                            resp.Code = 501;      // GET, POST (pairing, /info), PUT … : AirPlay 2 things we do not do
                            break;
                    }
                }
                catch (Exception ex)
                {
                    o.Say(L.T("air.reqErr", req.Method, ex.Message));
                    resp = new RtspResponse { Code = 500 };
                    if (cseq != null) resp.Add("CSeq", Clip(cseq, 20));
                    closeAfter = true;
                }
                if (aborted != 0) return false;
                if (!Write(ns, resp)) return false;
                return !closeAfter && resp.Code != 453;
            }

            static string Clip(string s, int n) => s.Length <= n ? s : s.Substring(0, n);

            void Announce(RtspRequest req, RtspResponse resp)
            {
                // Everything the sender says is checked BEFORE anything is allocated, decoded or opened.
                if (req.Body.Length > SdpInfo.MaxSdpBytes) { resp.Code = 413; return; }
                var info = SdpInfo.Parse(Encoding.UTF8.GetString(req.Body));
                if (info.Rejected != 0) { resp.Code = info.Rejected; return; }
                if (info.UnsupportedFormat || !info.FmtpAcceptable())
                {
                    resp.Code = 415;
                    o.Say(L.T("air.badFormat"));
                    return;
                }
                AlacDecoder dec = null;
                if (info.IsAlac)
                {
                    if (info.Fmtp == null) { resp.Code = 400; return; }
                    try { dec = new AlacDecoder(info.Fmtp); }
                    catch (ArgumentException) { resp.Code = 415; o.Say(L.T("air.badFormat")); return; }
                }
                else if (!info.IsL16) { resp.Code = 400; return; }

                byte[] key = null, iv = null;
                if (info.RsaAesKey != null || info.AesIv != null)
                {
                    if (info.RsaAesKey == null || info.AesIv == null) { resp.Code = 456; return; }
                    var enc = RaopCrypto.FromBase64Lenient(info.RsaAesKey);
                    iv = RaopCrypto.FromBase64Lenient(info.AesIv);
                    key = RaopCrypto.DecryptStreamKey(enc);
                    if (key == null || key.Length != 16 || iv == null || iv.Length != 16) { resp.Code = 456; o.Say(L.T("air.keyFail")); return; }
                }

                IInputSession ses;
                try { ses = o.sink.Open(InputService.AirPlay, dev); }
                catch (Exception) { ses = null; }
                if (ses == null)
                {
                    resp.Code = 453;
                    o.Say(L.T("air.sinkRefused", dev));
                    return;
                }
                o.opt.Hook?.Invoke("announce-opened");
                IInputSession oldS = null; RaopStream oldT = null;
                bool lost;
                lock (stateLock)
                {
                    // Abort() sets the flag first and then takes this lock: either it sees the session we store
                    // here and disposes it, or we see the flag and the session never becomes ours.
                    lost = Volatile.Read(ref aborted) != 0;
                    if (!lost)
                    {
                        oldS = session; oldT = stream;
                        session = ses; stream = null; alac = dec; sdp = info; aesKey = key; aesIv = iv;
                    }
                }
                if (lost)
                {
                    try { ses.Dispose(); } catch (Exception) { }
                    resp.Code = 500;
                    closeAfter = true;
                    return;
                }
                try { oldS?.Dispose(); } catch (Exception) { }
                try { oldT?.Dispose(); } catch (Exception) { }
                ses.SetVolume(DbToGain(volumeDb));
                sock.ReceiveTimeout = o.opt.IdleSecondsPlaying * 1000;
                o.EvictOthers(this);
                o.Say(L.T("air.session", dev, key != null ? L.T("air.encrypted") : ""));
            }

            void Setup(RtspRequest req, RtspResponse resp)
            {
                IInputSession ses; SdpInfo info; AlacDecoder dec; byte[] key, iv;
                lock (stateLock) { ses = session; info = sdp; dec = alac; key = aesKey; iv = aesIv; }
                if (ses == null) { resp.Code = 455; return; }
                string tr = req.Header("Transport") ?? "";
                if (tr.IndexOf("TCP", StringComparison.OrdinalIgnoreCase) >= 0) { resp.Code = 461; return; }
                int cport = ParamInt(tr, "control_port"), tport = ParamInt(tr, "timing_port");
                if (cport < 1 || cport > 65535 || tport < 1 || tport > 65535) { resp.Code = 400; return; }
                // from here on UDP sockets are opened: the gate was asked at the top of Handle for this very request
                var local = ((IPEndPoint)sock.LocalEndPoint).Address;
                var remote = ((IPEndPoint)sock.RemoteEndPoint).Address;
                if (local.IsIPv4MappedToIPv6) local = local.MapToIPv4();
                if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
                if (local.AddressFamily != AddressFamily.InterNetwork) { resp.Code = 500; return; }
                var st = new RaopStream(new RaopStreamParams
                {
                    Session = ses,
                    Alac = dec,
                    FramesPerPacket = info != null ? info.FramesPerPacket : 352,
                    AesKey = key, AesIv = iv,
                    ClientAddress = remote, LocalAddress = local,
                    ClientControlPort = cport, ClientTimingPort = tport,
                    MinLatency = info?.MinLatency ?? 0, MaxLatency = info?.MaxLatency ?? 0,
                    AirPlayVersion = airplayVersion,
                    Log = o.Say,
                    Ended = why => { o.Say(L.T("air.ended", why, dev)); Abort(); },
                });
                try { st.Open(); }
                catch (Exception)
                {
                    st.Dispose();
                    resp.Code = 500;
                    o.Say(L.T("air.noUdp"));
                    return;
                }
                o.opt.Hook?.Invoke("setup-opened");
                RaopStream old;
                bool lost;
                lock (stateLock)
                {
                    lost = Volatile.Read(ref aborted) != 0;
                    old = lost ? null : stream;
                    if (!lost) stream = st;
                }
                if (lost) { st.Dispose(); resp.Code = 500; return; }
                try { old?.Dispose(); } catch (Exception) { }
                resp.Add("Transport", "RTP/AVP/UDP;unicast;interleaved=0-1;mode=record;control_port=" + st.ControlPort
                    + ";timing_port=" + st.TimingPort + ";server_port=" + st.AudioPort);
                resp.Add("Session", "1");
            }

            void Record(RtspRequest req, RtspResponse resp)
            {
                RaopStream st;
                lock (stateLock) st = stream;
                if (st == null) { resp.Code = 455; return; }
                ParseRtpInfo(req.Header("RTP-Info"), out int seq, out uint rt, out bool haveRt);
                if (haveRt || seq >= 0) st.Flush(seq, haveRt ? (uint?)rt : null);
                resp.Add("Audio-Latency", "11025");
            }

            void Flush(RtspRequest req, RtspResponse resp)
            {
                IInputSession ses; RaopStream st;
                lock (stateLock) { ses = session; st = stream; }
                ParseRtpInfo(req.Header("RTP-Info"), out int seq, out uint rt, out bool haveRt);
                if (st != null) st.Flush(seq, haveRt ? (uint?)rt : null);
                else { try { ses?.Flush(); } catch (Exception) { } }
                if (haveRt) resp.Add("RTP-Info", "rtptime=" + rt.ToString(CultureInfo.InvariantCulture));
            }

            void SetParameter(RtspRequest req, RtspResponse resp)
            {
                IInputSession ses;
                lock (stateLock) ses = session;
                string ct = (req.Header("Content-Type") ?? "").Trim();
                if (ct.StartsWith("text/parameters", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var raw in Encoding.UTF8.GetString(req.Body).Split('\n'))
                    {
                        var line = raw.Trim();
                        if (line.StartsWith("volume:", StringComparison.OrdinalIgnoreCase))
                        {
                            if (double.TryParse(line.Substring(7).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var db)
                                && !double.IsNaN(db))
                            {
                                volumeDb = db;
                                ses?.SetVolume(DbToGain(db));
                            }
                        }
                        // "progress: start/current/end" carries nothing we need
                    }
                }
                else if (ct.StartsWith("application/x-dmap-tagged", StringComparison.OrdinalIgnoreCase))
                {
                    string title = Dmap.Title(Dmap.ParseStrings(req.Body));
                    if (title.Length > 0) ses?.SetTitle(Clip(title, 200));
                }
                // image/jpeg (cover art) and anything else: accepted and ignored
            }

            void GetParameter(RtspRequest req, RtspResponse resp)
            {
                string body = Encoding.UTF8.GetString(req.Body);
                if (body.IndexOf("volume", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    resp.Add("Content-Type", "text/parameters");
                    resp.Body = Encoding.ASCII.GetBytes("volume: " + volumeDb.ToString("F6", CultureInfo.InvariantCulture) + "\r\n");
                }
            }
        }

        // ---- helpers --------------------------------------------------------------------------------

        /// <summary>AirPlay volume in dB (−30…0, −144 = mute) → linear gain.</summary>
        internal static float DbToGain(double db)
        {
            if (double.IsNaN(db) || db <= -144.0) return 0f;
            if (db > 0) db = 0;
            if (db < -30) db = -30;
            return (float)Math.Pow(10.0, db / 20.0);
        }

        static int ParamInt(string header, string name)
        {
            int i = header.IndexOf(name + "=", StringComparison.OrdinalIgnoreCase);
            if (i < 0) return -1;
            i += name.Length + 1;
            int j = i;
            while (j < header.Length && char.IsDigit(header[j])) j++;
            return int.TryParse(header.Substring(i, j - i), out int v) ? v : -1;
        }

        /// <summary>"seq=123;rtptime=456" → numbers (each optional).</summary>
        internal static void ParseRtpInfo(string h, out int seq, out uint rtptime, out bool haveRtptime)
        {
            seq = -1; rtptime = 0; haveRtptime = false;
            if (h == null) return;
            int s = ParamInt(h, "seq");
            if (s >= 0 && s <= 65535) seq = s;
            int i = h.IndexOf("rtptime=", StringComparison.OrdinalIgnoreCase);
            if (i >= 0)
            {
                i += 8;
                int j = i;
                while (j < h.Length && char.IsDigit(h[j])) j++;
                haveRtptime = uint.TryParse(h.Substring(i, j - i), out rtptime);
            }
        }
    }
}
