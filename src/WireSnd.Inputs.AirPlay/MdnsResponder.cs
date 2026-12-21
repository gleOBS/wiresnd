using System;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace WireSnd.Inputs.AirPlay
{
    /// <summary>A local IPv4 interface the responder speaks on.</summary>
    internal sealed class MdnsInterface
    {
        public IPAddress Address;
        /// <summary>Subnet mask; null means "treat every sender as on-link" (tests).</summary>
        public IPAddress Mask;

        public bool Contains(IPAddress other)
        {
            if (Mask == null) return true;
            var a = Address.GetAddressBytes(); var m = Mask.GetAddressBytes(); var o = other.GetAddressBytes();
            if (o.Length != 4) return false;
            for (int i = 0; i < 4; i++) if ((a[i] & m[i]) != (o[i] & m[i])) return false;
            return true;
        }
    }

    /// <summary>Where and how the responder talks. The defaults are the real mDNS; tests override them.</summary>
    internal sealed class MdnsOptions
    {
        /// <summary>Where announcements and multicast answers go.</summary>
        public IPEndPoint Destination = new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353);
        /// <summary>Local address of the receiving socket.</summary>
        public IPAddress BindAddress = IPAddress.Any;
        /// <summary>Local UDP port of the receiving socket.</summary>
        public int Port = 5353;
        /// <summary>Queries from this source port are ordinary mDNS; from any other port they are legacy unicast queries.</summary>
        public int StandardPort = 5353;
        /// <summary>Join the multicast group on every interface (false when the destination is not multicast).</summary>
        public bool JoinGroup = true;
        /// <summary>Interfaces to use; null = every suitable adapter, re-read at each announcement.</summary>
        public List<MdnsInterface> Interfaces;
        public int ProbeCount = 3;
        public int ProbeIntervalMs = 250;
        public int AnnounceGapMs = 1000;
        public int ReannounceMs = 60000;
    }

    /// <summary>
    /// A small multicast DNS responder for one DNS-SD service (no Bonjour needed): probes the name, announces
    /// PTR/SRV/TXT/A records, answers queries (unicast-response bit, legacy unicast, known-answer suppression),
    /// renames itself on a conflict and sends goodbye records (TTL 0) when disposed.
    /// </summary>
    internal sealed class MdnsResponder : IDisposable
    {
        const string EnumName = "_services._dns-sd._udp.local";
        const uint TtlHost = 120, TtlOther = 4500;

        readonly string serviceType;       // "_raop._tcp.local"
        readonly string instancePrefix;    // "AABBCCDDEEFF@"
        readonly string baseName;
        readonly string hostName;          // "WireSnd-AABBCC.local"
        readonly ushort port;
        readonly string[] txt;
        readonly MdnsOptions opt;
        readonly Action<string> log;

        readonly object sendLock = new object();
        readonly object stateLock = new object();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly HashSet<string> joined = new HashSet<string>();
        Socket socket;
        Thread runThread, recvThread;
        volatile bool stop, started, announced, conflict;
        int disposed;
        string instance;                   // current label, "AABBCCDDEEFF@Name (2)"
        int suffix = 1;
        List<MdnsInterface> ifaces = new List<MdnsInterface>();
        long limiterWindow; int limiterCount;

        /// <param name="serviceType">e.g. "_raop._tcp.local"</param>
        /// <param name="instancePrefix">e.g. "AABBCCDDEEFF@" (kept in front of the name, also after a rename)</param>
        /// <param name="baseName">the speaker name; " (2)", " (3)" … is appended on a conflict</param>
        /// <param name="hostName">host name for SRV/A, e.g. "WireSnd-AABBCC.local"</param>
        /// <param name="port">TCP port of the service (SRV)</param>
        /// <param name="txtStrings">the TXT record strings</param>
        /// <param name="options">sockets and timing; null = the real mDNS</param>
        /// <param name="log">message sink</param>
        public MdnsResponder(string serviceType, string instancePrefix, string baseName, string hostName, int port,
            IEnumerable<string> txtStrings, MdnsOptions options, Action<string> log)
        {
            this.serviceType = serviceType;
            this.instancePrefix = instancePrefix ?? "";
            this.baseName = baseName ?? "";
            this.hostName = hostName;
            this.port = (ushort)port;
            txt = new List<string>(txtStrings).ToArray();
            opt = options ?? new MdnsOptions();
            this.log = log ?? (_ => { });
            instance = MakeInstance(1);
        }

        /// <summary>The instance label in use now (may carry a " (2)" suffix after a conflict).</summary>
        public string InstanceLabel { get { lock (stateLock) return instance; } }

        string FullInstance => DnsMessage.JoinLabels(InstanceLabel) + "." + serviceType;

        string MakeInstance(int n)
        {
            string tail = n > 1 ? " (" + n + ")" : "";
            string name = baseName;
            while (Encoding.UTF8.GetByteCount(instancePrefix + name + tail) > 63 && name.Length > 1)
                // never half of a surrogate pair: phones would get a name that no query of theirs can match
                name = name.Substring(0, name.Length - (char.IsSurrogatePair(name, name.Length - 2) ? 2 : 1));
            return instancePrefix + name + tail;
        }

        /// <summary>Opens the socket and starts announcing. Throws when the port cannot be bound.</summary>
        public void Start()
        {
            if (started) throw new InvalidOperationException();
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                try { s.ExclusiveAddressUse = false; } catch (Exception) { }
                s.Bind(new IPEndPoint(opt.BindAddress, opt.Port));
                try { s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255); } catch (Exception) { }
                try { s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true); } catch (Exception) { }
                try { s.IOControl(-1744830452, new byte[] { 0 }, null); } catch (Exception) { }   // SIO_UDP_CONNRESET off
            }
            catch (Exception)
            {
                s.Close();
                throw;
            }
            socket = s;
            started = true;
            RefreshInterfaces();
            recvThread = new Thread(ReceiveLoop) { IsBackground = true, Name = "AirPlay mDNS rx" };
            runThread = new Thread(RunLoop) { IsBackground = true, Name = "AirPlay mDNS" };
            recvThread.Start();
            runThread.Start();
        }

        // ---- interfaces -----------------------------------------------------------------------------

        void RefreshInterfaces()
        {
            List<MdnsInterface> list;
            if (opt.Interfaces != null) list = new List<MdnsInterface>(opt.Interfaces);
            else
            {
                list = new List<MdnsInterface>();
                try
                {
                    foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                    {
                        if (ni.OperationalStatus != OperationalStatus.Up) continue;
                        if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                        if (!ni.SupportsMulticast) continue;
                        foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                        {
                            if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                            if (ua.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal)) continue;
                            list.Add(new MdnsInterface { Address = ua.Address, Mask = ua.IPv4Mask });
                        }
                    }
                }
                catch (Exception) { }
            }
            lock (stateLock) ifaces = list;
            if (opt.JoinGroup && socket != null)
            {
                foreach (var i in list)
                {
                    string key = i.Address.ToString();
                    if (joined.Contains(key)) continue;
                    try
                    {
                        socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
                            new MulticastOption(opt.Destination.Address, i.Address));
                        joined.Add(key);
                    }
                    catch (Exception) { }
                }
            }
        }

        List<MdnsInterface> Ifaces() { lock (stateLock) return new List<MdnsInterface>(ifaces); }

        // ---- records --------------------------------------------------------------------------------

        List<DnsRecord> Records(MdnsInterface via, uint ttlOverride, bool all, bool legacy = false)
        {
            string full = FullInstance;
            uint other = ttlOverride != uint.MaxValue ? ttlOverride : TtlOther;
            uint host = ttlOverride != uint.MaxValue ? ttlOverride : TtlHost;
            if (legacy) { other = Math.Min(other, 10); host = Math.Min(host, 10); }
            var list = new List<DnsRecord>
            {
                DnsRecord.MakePtr(serviceType, full, other),
                DnsRecord.MakeSrv(full, hostName, port, host),
                DnsRecord.MakeTxt(full, txt, other),
            };
            if (all) list.Insert(1, DnsRecord.MakePtr(EnumName, serviceType, other));
            if (via != null) list.Add(DnsRecord.MakeA(hostName, via.Address, host));
            else foreach (var i in Ifaces()) list.Add(DnsRecord.MakeA(hostName, i.Address, host));
            if (legacy) foreach (var r in list) r.CacheFlush = false;
            return list;
        }

        // ---- run loop: probe, announce, keep announcing ----------------------------------------------

        void RunLoop()
        {
            try
            {
                while (!stop)
                {
                    if (!Probe()) continue;
                    if (stop) break;
                    SendAnnouncement(false);
                    announced = true;
                    if (Wait(opt.AnnounceGapMs)) { if (stop) break; }
                    if (!conflict) SendAnnouncement(false);
                    while (!stop && !conflict)
                    {
                        if (Wait(opt.ReannounceMs)) { if (stop) break; if (conflict) break; continue; }
                        RefreshInterfaces();
                        SendAnnouncement(false);
                    }
                    if (stop) break;
                    if (conflict)
                    {
                        SendAnnouncement(true);
                        announced = false;
                        Rename();
                    }
                }
            }
            catch (Exception ex) { log(L.T("mdns.err", ex.Message)); }
        }

        /// <summary>Waits; true when woken early (stop or conflict).</summary>
        bool Wait(int ms) => wake.WaitOne(ms);

        void Rename()
        {
            string old = InstanceLabel;
            lock (stateLock) { suffix++; instance = MakeInstance(suffix); }
            conflict = false;
            log(L.T("mdns.nameTaken", old, InstanceLabel));
        }

        /// <summary>Probes for the name. False when a conflict forced a rename (the caller starts over).</summary>
        bool Probe()
        {
            for (int i = 0; i < opt.ProbeCount; i++)
            {
                if (stop) return false;
                SendProbe();
                if (Wait(opt.ProbeIntervalMs))
                {
                    if (stop) return false;
                    if (conflict) { Rename(); return false; }
                }
            }
            return !conflict || RenameFalse();
        }

        bool RenameFalse() { Rename(); return false; }

        void SendProbe()
        {
            foreach (var i in Ifaces())
            {
                var m = new DnsMessage();
                string full = FullInstance;
                m.Questions.Add(new DnsQuestion { Name = full, Type = DnsType.Any, UnicastResponse = true });
                m.Authority.Add(DnsRecord.MakeSrv(full, hostName, port, TtlHost));
                m.Authority.Add(DnsRecord.MakeTxt(full, txt, TtlOther));
                Send(m.Build(), opt.Destination, i);
            }
        }

        void SendAnnouncement(bool goodbye)
        {
            foreach (var i in Ifaces())
            {
                var m = new DnsMessage { Flags = 0x8400 };
                m.Answers.AddRange(Records(i, goodbye ? 0u : uint.MaxValue, true));
                Send(m.Build(), opt.Destination, i);
            }
        }

        void Send(byte[] data, IPEndPoint to, MdnsInterface via)
        {
            try
            {
                lock (sendLock)
                {
                    var s = socket;
                    if (s == null) return;
                    if (via != null && IsMulticast(to.Address))
                        s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, via.Address.GetAddressBytes());
                    s.SendTo(data, to);
                }
            }
            catch (Exception) { }
        }

        static bool IsMulticast(IPAddress a)
        {
            var b = a.GetAddressBytes();
            return b.Length == 4 && b[0] >= 224 && b[0] <= 239;
        }

        // ---- receiving ------------------------------------------------------------------------------

        void ReceiveLoop()
        {
            var buf = new byte[9000];
            while (!stop)
            {
                try
                {
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    var sk = socket; if (sk == null) return;
                    int n = sk.ReceiveFrom(buf, ref from);
                    var msg = DnsMessage.Parse(buf, n);
                    if (msg != null) Handle(msg, (IPEndPoint)from);
                }
                catch (SocketException) { if (stop) return; Thread.Sleep(5); }
                catch (ObjectDisposedException) { return; }
                catch (Exception) { if (stop) return; }
            }
        }

        internal void Handle(DnsMessage msg, IPEndPoint from)
        {
            string full = FullInstance;
            // a conflict is somebody else claiming our instance name with other data
            foreach (var list in new[] { msg.Answers, msg.Authority, msg.Additional })
                foreach (var r in list)
                    if (r.Type == DnsType.Srv && DnsMessage.NameEquals(r.Name, full) && r.Ttl > 0
                        && (!DnsMessage.NameEquals(r.Target, hostName) || r.Port != port))
                    {
                        conflict = true;
                        wake.Set();
                        return;
                    }
            if (msg.IsResponse || msg.Authority.Count > 0 || msg.Questions.Count == 0) return;
            if (stop || !started) return;

            bool legacy = from.Port != opt.StandardPort;
            MdnsInterface via = null;
            foreach (var i in Ifaces()) if (i.Contains(from.Address)) { via = i; break; }
            if (via == null && Ifaces().Count > 0 && opt.Interfaces == null) return;   // not on-link: ignore
            if (via == null) via = Ifaces().Count > 0 ? Ifaces()[0] : null;

            var all = Records(via, uint.MaxValue, true, legacy);
            var ptrSvc = all[0]; var ptrEnum = all[1]; var srv = all[2]; var txtRec = all[3];
            var addr = all.GetRange(4, all.Count - 4);

            var ans = new List<DnsRecord>();
            var add = new List<DnsRecord>();
            bool unicast = legacy;
            foreach (var q in msg.Questions)
            {
                bool any = q.Type == DnsType.Any;
                bool hit = false;
                if (DnsMessage.NameEquals(q.Name, serviceType) && (any || q.Type == DnsType.Ptr))
                { ans.Add(ptrSvc); add.Add(srv); add.Add(txtRec); add.AddRange(addr); hit = true; }
                else if (DnsMessage.NameEquals(q.Name, EnumName) && (any || q.Type == DnsType.Ptr))
                { ans.Add(ptrEnum); hit = true; }
                else if (DnsMessage.NameEquals(q.Name, full))
                {
                    if (any || q.Type == DnsType.Srv) { ans.Add(srv); add.AddRange(addr); hit = true; }
                    if (any || q.Type == DnsType.Txt) { ans.Add(txtRec); hit = true; }
                }
                else if (DnsMessage.NameEquals(q.Name, hostName) && (any || q.Type == DnsType.A))
                { ans.AddRange(addr); hit = true; }
                if (hit && q.UnicastResponse) unicast = true;
            }
            if (ans.Count == 0) return;

            // known-answer suppression: the asker already holds this record with at least half its life left
            Func<DnsRecord, bool> known = r =>
            {
                foreach (var k in msg.Answers) if (k.SameData(r) && k.Ttl >= r.Ttl / 2) return true;
                return false;
            };
            ans.RemoveAll(r => known(r));
            if (ans.Count == 0) return;
            var seen = new HashSet<DnsRecord>(ans);
            add.RemoveAll(r => seen.Contains(r) || known(r));

            if (!AllowResponse()) return;
            var resp = new DnsMessage { Flags = 0x8400 };
            if (legacy)
            {
                resp.Id = msg.Id;
                resp.Questions.AddRange(msg.Questions);
            }
            DedupInto(resp.Answers, ans);
            DedupInto(resp.Additional, add);
            Send(resp.Build(), unicast ? from : opt.Destination, via);
        }

        static void DedupInto(List<DnsRecord> into, List<DnsRecord> from)
        {
            foreach (var r in from)
            {
                bool dup = false;
                foreach (var e in into) if (ReferenceEquals(e, r) || e.SameData(r)) { dup = true; break; }
                if (!dup) into.Add(r);
            }
        }

        /// <summary>At most 200 answers per second: a flood of queries gets no more than that out of us.</summary>
        static readonly Stopwatch Mono = Stopwatch.StartNew();

        bool AllowResponse()
        {
            long now = Mono.ElapsedMilliseconds / 1000;   // monotonic: Environment.TickCount wraps after 24.9 days
            lock (stateLock)
            {
                if (now != limiterWindow) { limiterWindow = now; limiterCount = 0; }
                return ++limiterCount <= 200;
            }
        }

        // ---- shutdown -------------------------------------------------------------------------------

        /// <summary>Stops, sends goodbye records (TTL 0) if anything was announced and closes the socket.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            stop = true;
            try { wake.Set(); } catch (Exception) { }
            if (runThread != null && runThread != Thread.CurrentThread) runThread.Join(3000);
            if (started && announced)
            {
                try { SendAnnouncement(true); SendAnnouncement(true); } catch (Exception) { }
            }
            Socket s;
            lock (sendLock) { s = socket; socket = null; }
            try { s?.Close(); } catch (Exception) { }
            if (recvThread != null && recvThread != Thread.CurrentThread) recvThread.Join(2000);
        }
    }
}
