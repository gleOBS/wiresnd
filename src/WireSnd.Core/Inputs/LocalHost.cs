using System;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace WireSnd.Core.Inputs
{
    /// <summary>
    /// Recognises requests that come from this PC itself: loopback or the address of any local interface (the
    /// physical adapter, Hyper-V, VPN…). Windows' own "Play To" and Function Discovery talk to the renderer from
    /// those addresses, and the neighbour table would show a different MAC for each of them.
    /// </summary>
    public sealed class LocalHost
    {
        /// <summary>The one identifier of this PC in the access rules.</summary>
        public const string Id = "local:this-pc";
        /// <summary>The name shown for it.</summary>
        public static string Name => L.T("local.name");

        /// <summary>The real interfaces of this PC.</summary>
        public static readonly LocalHost Default = ForRealInterfaces();

        internal static LocalHost ForRealInterfaces() => new LocalHost(ListInterfaceAddresses, 15000);

        readonly Func<IEnumerable<IPAddress>> provider;
        readonly int cacheMs;
        readonly object gate = new object();
        /// <summary>Tests only: the receivers' tests use 127.0.0.1 and 127.0.0.2 as two different controllers.</summary>
        internal volatile bool Off;
        HashSet<string> cache;
        long cachedAt;

        /// <summary>Tests: the addresses come from <paramref name="provider"/>.</summary>
        internal LocalHost(Func<IEnumerable<IPAddress>> provider, int cacheMs)
        {
            this.provider = provider;
            this.cacheMs = cacheMs;
        }

        static IEnumerable<IPAddress> ListInterfaceAddresses()
        {
            var l = new List<IPAddress>();
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
                foreach (var u in n.GetIPProperties().UnicastAddresses) l.Add(u.Address);
            return l;
        }

        static string Key(IPAddress a)
        {
            if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
            if (a.AddressFamily == AddressFamily.InterNetworkV6)
            {
                a = new IPAddress(a.GetAddressBytes());   // drop the scope id: fe80::1%12 is the same host as fe80::1
            }
            return a.ToString();
        }

        /// <summary>Never throws. An unreadable interface list means "not local" (the device then gets the ordinary identity and rules).</summary>
        public bool IsLocal(IPAddress address)
        {
            try
            {
                if (address == null || Off) return false;
                if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
                if (IPAddress.IsLoopback(address)) return true;
                long now = Environment.TickCount;
                HashSet<string> set;
                lock (gate)
                {
                    if (cache == null || unchecked(now - cachedAt) > cacheMs || unchecked(now - cachedAt) < 0)
                    {
                        var s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var a in provider()) if (a != null) s.Add(Key(a));
                        cache = s;
                        cachedAt = now;
                    }
                    set = cache;
                }
                return set.Contains(Key(address));
            }
            catch (Exception) { return false; }
        }
    }
}
