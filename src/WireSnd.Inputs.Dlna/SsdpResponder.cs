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

namespace WireSnd.Inputs.Dlna
{
    /// <summary>Network settings of the receiver; the defaults are the real ones, tests replace them.</summary>
    internal sealed class DlnaOptions
    {
        public IPAddress HttpBind = IPAddress.Any;
        public int FirstHttpPort = 8200;
        public IPEndPoint SsdpListen = new IPEndPoint(IPAddress.Any, 1900);
        public IPEndPoint NotifyTarget = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
        public bool JoinMulticast = true;
        /// <summary>null = every suitable IPv4 interface.</summary>
        public IPAddress[] Interfaces;
        public int AliveSeconds = 60;
        /// <summary>Tests only: lets media downloads reach loopback (the local test servers).</summary>
        public bool AllowLoopbackMedia;
        /// <summary>A media download that delivers no byte for this long fails.</summary>
        public int NoDataTimeoutMs = 20000;
        /// <summary>Tests only: replaces DNS for media hosts.</summary>
        public Func<string, IPAddress[]> MediaResolver;
        /// <summary>M-SEARCH: at most one set of answers per source address in this time (0 = no limit).</summary>
        public int SearchPerAddressMs = 1000;
        /// <summary>M-SEARCH: at most this many answer datagrams per second in total (0 = no limit); the PC must not amplify traffic.</summary>
        public int SearchGlobalPerSec = 20;
    }

    internal sealed class DlnaIdentity
    {
        public string Uuid = "", FriendlyName = "", ServerHeader = "";

        public static DlnaIdentity Create(string speakerName)
        {
            string mac = "";
            try
            {
                mac = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                    .Select(n => n.GetPhysicalAddress().ToString())
                    .Where(a => a.Length >= 12)
                    .OrderBy(a => a, StringComparer.Ordinal)
                    .FirstOrDefault() ?? "";
            }
            catch (Exception) { }
            byte[] h;
            using (var md5 = MD5.Create())
                h = md5.ComputeHash(Encoding.UTF8.GetBytes("WireSnd-DLNA|" + Environment.MachineName.ToUpperInvariant() + "|" + mac));
            h[6] = (byte)((h[6] & 0x0F) | 0x30);
            h[8] = (byte)((h[8] & 0x3F) | 0x80);
            var os = Environment.OSVersion.Version;
            return new DlnaIdentity
            {
                Uuid = new Guid(h).ToString(),
                FriendlyName = string.IsNullOrWhiteSpace(speakerName) ? "WireSnd" : speakerName.Trim(),
                ServerHeader = "Windows/" + os.Major + "." + os.Minor + " UPnP/1.0 WireSnd/1.0",
            };
        }
    }

    /// <summary>
    /// SSDP: answers M-SEARCH (unicast, only to devices the gate allows) and announces alive / byebye.
    /// The socket is shared: ReuseAddress, because the Windows SSDP service listens on the same port.
    /// </summary>
    internal sealed class SsdpResponder : IDisposable
    {
        static readonly string[] LineBreaks = { "\r\n", "\n" };
        readonly DlnaIdentity id;
        readonly IInputGate gate;
        readonly Func<int> httpPort;
        readonly DlnaOptions opt;
        readonly Action<string> log;
        readonly List<KeyValuePair<string, string>> targets = new List<KeyValuePair<string, string>>();   // NT, USN
        readonly HashSet<string> joined = new HashSet<string>();
        readonly object sendLock = new object();
        readonly object announceLock = new object();
        readonly object rateLock = new object();
        readonly Dictionary<string, long> lastSearch = new Dictionary<string, long>();
        double tokens;
        long tokensAt;
        bool announced, byeSent;
        Socket socket;
        Thread thread;
        volatile bool stopped;

        public SsdpResponder(DlnaIdentity id, IInputGate gate, Func<int> httpPort, DlnaOptions opt, Action<string> log)
        {
            this.id = id;
            this.gate = gate;
            this.httpPort = httpPort;
            this.opt = opt;
            this.log = log;
            tokens = opt.SearchGlobalPerSec;
            tokensAt = Stopwatch.GetTimestamp();
            string u = "uuid:" + id.Uuid;
            targets.Add(new KeyValuePair<string, string>("upnp:rootdevice", u + "::upnp:rootdevice"));
            targets.Add(new KeyValuePair<string, string>(u, u));
            targets.Add(new KeyValuePair<string, string>(Upnp.DeviceType, u + "::" + Upnp.DeviceType));
            foreach (var s in Upnp.Services) targets.Add(new KeyValuePair<string, string>(s.Type, u + "::" + s.Type));
        }

        public void Start()
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                s.ExclusiveAddressUse = false;
                s.Bind(opt.SsdpListen);
                try { s.IOControl(-1744830452, new byte[] { 0, 0, 0, 0 }, null); } catch (Exception) { }   // SIO_UDP_CONNRESET off
            }
            catch (Exception)
            {
                s.Close();
                throw;
            }
            socket = s;
            RefreshMembership();
            thread = new Thread(Loop) { IsBackground = true, Name = "DLNA ssdp" };
            thread.Start();
        }

        IEnumerable<IPAddress> Interfaces()
        {
            if (opt.Interfaces != null) return opt.Interfaces;
            var list = new List<IPAddress>();
            try
            {
                foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (n.OperationalStatus != OperationalStatus.Up || !n.SupportsMulticast) continue;
                    if (n.NetworkInterfaceType == NetworkInterfaceType.Loopback || n.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    foreach (var a in n.GetIPProperties().UnicastAddresses)
                    {
                        if (a.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        var b = a.Address.GetAddressBytes();
                        if (b[0] == 169 && b[1] == 254) continue;
                        list.Add(a.Address);
                    }
                }
            }
            catch (Exception) { }
            return list;
        }

        /// <summary>Joins the group on interfaces that appeared since the last call.</summary>
        void RefreshMembership()
        {
            if (!opt.JoinMulticast || socket == null) return;
            foreach (var a in Interfaces())
            {
                string key = a.ToString();
                lock (joined) if (joined.Contains(key)) continue;
                try
                {
                    socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(opt.NotifyTarget.Address, a));
                    lock (joined) joined.Add(key);
                }
                catch (Exception e) { log?.Invoke(L.T("dlna.ssdpIface", key, e.Message)); }
            }
        }

        string Location(IPAddress local) => "http://" + local + ":" + httpPort().ToString(CultureInfo.InvariantCulture) + "/description.xml";

        string Notify(string nt, string usn, string nts, IPAddress local)
        {
            var sb = new StringBuilder();
            sb.Append("NOTIFY * HTTP/1.1\r\nHOST: ").Append(opt.NotifyTarget.Address).Append(':').Append(opt.NotifyTarget.Port).Append("\r\n");
            if (nts == "ssdp:alive")
            {
                sb.Append("CACHE-CONTROL: max-age=1800\r\nLOCATION: ").Append(Location(local)).Append("\r\n");
            }
            sb.Append("NT: ").Append(nt).Append("\r\nNTS: ").Append(nts).Append("\r\nSERVER: ").Append(id.ServerHeader).Append("\r\nUSN: ").Append(usn).Append("\r\n\r\n");
            return sb.ToString();
        }

        /// <summary>True once at least one alive datagram went out: only then a byebye means something.</summary>
        public bool Announced { get { lock (announceLock) return announced; } }

        /// <summary>
        /// Multicast NOTIFY on every interface. Serialised: after the first byebye no alive is ever sent again, a
        /// byebye is sent only for a device that was announced, and nothing goes out once the responder is disposed.
        /// </summary>
        public void Announce(bool alive)
        {
            lock (announceLock)
            {
                if (stopped) return;
                if (alive ? byeSent : !announced) return;
                if (!alive) byeSent = true;
                if (alive) RefreshMembership();
                foreach (var a in Interfaces())
                {
                    if (stopped) return;
                    try
                    {
                        using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                        {
                            s.Bind(new IPEndPoint(a, 0));
                            try
                            {
                                s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, a.GetAddressBytes());
                                s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 4);
                            }
                            catch (Exception) { }
                            foreach (var t in targets)
                            {
                                if (stopped) return;
                                var data = Encoding.ASCII.GetBytes(Notify(t.Key, t.Value, alive ? "ssdp:alive" : "ssdp:byebye", a));
                                s.SendTo(data, opt.NotifyTarget);
                                if (alive) announced = true;
                            }
                        }
                    }
                    catch (Exception) { }
                }
            }
        }

        void Loop()
        {
            var buf = new byte[4096];
            var sk = socket;
            EndPoint ep = new IPEndPoint(IPAddress.Any, 0);
            while (!stopped)
            {
                int n;
                try { n = sk.ReceiveFrom(buf, ref ep); }
                catch (ObjectDisposedException) { return; }
                catch (SocketException)
                {
                    if (stopped) return;
                    ep = new IPEndPoint(IPAddress.Any, 0);
                    Thread.Sleep(20);
                    continue;
                }
                try { Handle(buf, n, (IPEndPoint)ep); }
                catch (Exception) { }
            }
        }

        static IPAddress LocalFor(IPEndPoint remote)
        {
            using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                s.Connect(remote.Address, remote.Port == 0 ? 1900 : remote.Port);
                return ((IPEndPoint)s.LocalEndPoint).Address;
            }
        }

        /// <summary>Parses a datagram; returns the requested ST of a valid M-SEARCH, else null.</summary>
        internal static string ParseMSearch(byte[] data, int length, out int mx)
        {
            mx = 1;
            if (length <= 0 || length > 2048) return null;
            string text = Encoding.ASCII.GetString(data, 0, length);
            var lines = text.Split(LineBreaks, StringSplitOptions.None);
            if (lines.Length == 0 || !lines[0].StartsWith("M-SEARCH", StringComparison.OrdinalIgnoreCase)) return null;
            string st = null, man = null, mxs = null;
            for (int i = 1; i < lines.Length; i++)
            {
                int c = lines[i].IndexOf(':');
                if (c <= 0) continue;
                string k = lines[i].Substring(0, c).Trim().ToUpperInvariant(), v = lines[i].Substring(c + 1).Trim();
                if (k == "ST") st = v;
                else if (k == "MAN") man = v;
                else if (k == "MX") mxs = v;
            }
            if (st == null || man == null || man.Trim('"') != "ssdp:discover") return null;
            if (mxs != null && int.TryParse(mxs, NumberStyles.None, CultureInfo.InvariantCulture, out int m)) mx = Math.Max(1, Math.Min(5, m));
            return st;
        }

        void Handle(byte[] data, int length, IPEndPoint remote)
        {
            string st = ParseMSearch(data, length, out _);
            if (st == null) return;
            var match = targets.Where(t => st == "ssdp:all" || string.Equals(st, t.Key, StringComparison.OrdinalIgnoreCase)).ToList();
            if (match.Count == 0) return;
            // fail-closed: a device that may not play gets silence
            var dev = InputDevice.FromAddress(remote.Address, "");
            if (!gate.IsAllowed(InputService.Dlna, dev)) return;
            if (!Admit(remote.Address, match.Count)) return;
            IPAddress local = LocalFor(remote);
            foreach (var t in match)
            {
                var sb = new StringBuilder();
                sb.Append("HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age=1800\r\nDATE: ").Append(DateTime.UtcNow.ToString("R", CultureInfo.InvariantCulture));
                sb.Append("\r\nEXT:\r\nLOCATION: ").Append(Location(local)).Append("\r\nSERVER: ").Append(id.ServerHeader);
                sb.Append("\r\nST: ").Append(t.Key).Append("\r\nUSN: ").Append(t.Value).Append("\r\nContent-Length: 0\r\n\r\n");
                var bytes = Encoding.ASCII.GetBytes(sb.ToString());
                lock (sendLock)
                {
                    var sk = socket;
                    if (stopped || sk == null) return;
                    try { sk.SendTo(bytes, remote); } catch (Exception) { }
                }
            }
        }

        /// <summary>
        /// Rate limit of the answers, so the PC cannot be used to amplify traffic towards a spoofed address: a token
        /// bucket for all sources together and one set of answers per second per source.
        /// </summary>
        bool Admit(IPAddress from, int cost)
        {
            long now = Stopwatch.GetTimestamp();
            lock (rateLock)
            {
                string key = from.ToString();
                if (opt.SearchPerAddressMs > 0 && lastSearch.TryGetValue(key, out long t)
                    && (now - t) * 1000 / Stopwatch.Frequency < opt.SearchPerAddressMs) return false;
                if (opt.SearchGlobalPerSec > 0)
                {
                    double cap = opt.SearchGlobalPerSec;
                    tokens = Math.Min(cap, tokens + (now - tokensAt) / (double)Stopwatch.Frequency * cap);
                    tokensAt = now;
                    double c = Math.Min(cost, cap);
                    if (tokens < c) return false;
                    tokens -= c;
                }
                if (opt.SearchPerAddressMs > 0)
                {
                    if (lastSearch.Count >= 512)
                    {
                        var old = new List<string>();
                        foreach (var kv in lastSearch) if ((now - kv.Value) * 1000 / Stopwatch.Frequency >= opt.SearchPerAddressMs) old.Add(kv.Key);
                        foreach (var k in old) lastSearch.Remove(k);
                        if (lastSearch.Count >= 512) lastSearch.Clear();
                    }
                    lastSearch[key] = now;
                }
                return true;
            }
        }

        public void Dispose()
        {
            stopped = true;
            Socket s = socket;
            socket = null;
            try { s?.Close(); } catch (Exception) { }
            if (thread != null && thread.IsAlive && Thread.CurrentThread != thread) thread.Join(1500);
        }
    }
}
