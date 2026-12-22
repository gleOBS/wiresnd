using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace WireSnd.Core.Net
{
    public static class Ports
    {
        public const int Media = 47000;
        public const int Clock = 47001;
        public const int Discovery = 47002;   // broadcast beacons only
    }

    public sealed class NetConfig
    {
        public int MediaPort { get; set; } = Ports.Media;
        public int ClockPort { get; set; } = Ports.Clock;
        public int DiscoveryPort { get; set; } = Ports.Discovery;
        /// <summary>Multicast group the source also announces itself on (discovery port) and sinks join; null = off.</summary>
        public IPAddress MulticastGroup { get; set; } = IPAddress.Parse("239.255.47.2");
    }

    public static class UdpSockets
    {
        /// <summary>
        /// 255.255.255.255 leaves through one interface only, so beacons also go to the directed broadcast
        /// address of every active IPv4 interface.
        /// </summary>
        public static List<IPAddress> BroadcastAddresses()
        {
            var list = new List<IPAddress> { IPAddress.Broadcast };
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                        byte[] a = ua.Address.GetAddressBytes(), m = ua.IPv4Mask.GetAddressBytes();
                        if (m[0] == 0) continue;
                        for (int i = 0; i < 4; i++) a[i] |= (byte)~m[i];
                        var b = new IPAddress(a);
                        if (!list.Contains(b)) list.Add(b);
                    }
                }
            }
            catch (Exception) { }   // enumeration is best effort
            return list;
        }

        /// <summary>IPv4 addresses of the active non-loopback interfaces with their masks and gateways.</summary>
        public static List<(IPAddress Address, IPAddress Mask, List<IPAddress> Gateways)> LocalIPv4()
        {
            var list = new List<(IPAddress, IPAddress, List<IPAddress>)>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    var props = ni.GetIPProperties();
                    var gws = new List<IPAddress>();
                    foreach (var g in props.GatewayAddresses)
                        if (g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) gws.Add(g.Address);
                    foreach (var ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                        byte[] a = ua.Address.GetAddressBytes();
                        if (a[0] == 169 && a[1] == 254) continue;   // no address was given: nobody to ask there
                        list.Add((ua.Address, ua.IPv4Mask, gws));
                    }
                }
            }
            catch (Exception) { }
            return list;
        }

        /// <summary>
        /// Addresses to ask "who is the source?" on one interface: the gateway first, then the hosts of the subnet by
        /// distance from <paramref name="own"/>. A /24 or narrower subnet gives every host; a wider one the nearest 254.
        /// </summary>
        public static List<IPAddress> SubnetTargets(IPAddress own, IPAddress mask, IEnumerable<IPAddress> gateways)
        {
            var result = new List<IPAddress>();
            var seen = new HashSet<uint>();
            uint ip = ToUInt(own), m = ToUInt(mask);
            seen.Add(ip);
            if (gateways != null)
                foreach (var g in gateways) { if (seen.Add(ToUInt(g))) result.Add(g); }
            if (m == 0) return result;
            uint net = ip & m, bcast = net | ~m;
            if (bcast - net < 2) return result;   // /31, /32: no hosts to ask
            long lo = (long)net + 1, hi = (long)bcast - 1;
            if (hi - lo + 1 > 254)
            {
                lo = Math.Max(lo, (long)ip - 127);
                hi = Math.Min(hi, (long)ip + 127);
            }
            var hosts = new List<uint>();
            for (long a = lo; a <= hi; a++) if (a != ip) hosts.Add((uint)a);
            hosts.Sort((x, y) => Math.Abs((long)x - ip).CompareTo(Math.Abs((long)y - ip)));
            foreach (var h in hosts) if (seen.Add(h)) result.Add(FromUInt(h));
            return result;
        }

        /// <summary>The addresses of all subnets of this PC, without repeats, at most <paramref name="max"/>.</summary>
        public static List<IPAddress> ScanAddresses(int max = 1024)
        {
            var all = new List<IPAddress>();
            var seen = new HashSet<uint>();
            var own = new HashSet<uint>();
            var ifs = LocalIPv4();
            foreach (var i in ifs) own.Add(ToUInt(i.Address));
            foreach (var i in ifs)
                foreach (var a in SubnetTargets(i.Address, i.Mask, i.Gateways))
                {
                    uint u = ToUInt(a);
                    if (own.Contains(u) || !seen.Add(u)) continue;
                    all.Add(a);
                    if (all.Count >= max) return all;
                }
            return all;
        }

        static uint ToUInt(IPAddress a)
        {
            var b = a.GetAddressBytes();
            return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
        }

        static IPAddress FromUInt(uint u) => new IPAddress(new[] { (byte)(u >> 24), (byte)(u >> 16), (byte)(u >> 8), (byte)u });

        const int SIO_UDP_CONNRESET = -1744830452;
        const int DscpEf = 0xB8;   // EF << 2; most Wi-Fi gear ignores it, WMM may honour it

        /// <summary>Bound UDP socket with large buffers, no ICMP-reset errors and DSCP EF. Port 0 = ephemeral.</summary>
        public static Socket Create(int port, int receiveBufferBytes = 4 << 20)
        {
            return OpenWithRetry(port, () => ConfigureAndBind(
                new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp), port, receiveBufferBytes));
        }

        // Windows may transiently exhaust UDP resources when several rooms start together.
        // Only retry ephemeral sockets, with a fresh handle each time and a bounded startup delay.
        internal static Socket OpenWithRetry(int port, Func<Socket> open)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { return open(); }
                catch (SocketException e) when (port == 0 && attempt < 2 &&
                    e.SocketErrorCode == SocketError.NoBufferSpaceAvailable)
                {
                    System.Threading.Thread.Sleep(10 << attempt);
                }
            }
        }

        // Takes ownership immediately, including when Bind fails before Create can return.
        internal static Socket ConfigureAndBind(Socket s, int port, int receiveBufferBytes)
        {
            try
            {
                try { s.ReceiveBufferSize = receiveBufferBytes; s.SendBufferSize = 1 << 20; } catch (SocketException) { }

                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    // otherwise an ICMP "port unreachable" makes the next ReceiveFrom throw WSAECONNRESET
                    try { s.IOControl(SIO_UDP_CONNRESET, new byte[4], null); } catch (SocketException) { }
                }
                try { s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, DscpEf); } catch (SocketException) { }

                s.Bind(new IPEndPoint(IPAddress.Any, port));
                return s;
            }
            catch
            {
                s.Dispose();
                throw;
            }
        }
    }
}
