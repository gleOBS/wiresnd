using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace WireSnd.Core.Inputs
{
    /// <summary>Hardware address of a LAN neighbour (Windows ARP). An address is steadier than an IP from DHCP.</summary>
    public static class NeighborTable
    {
        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        static extern int SendARP(uint destIp, uint srcIp, byte[] mac, ref int len);

        /// <returns>"AA-BB-CC-DD-EE-FF", or null when unknown (other subnet, IPv6, not Windows)</returns>
        public static string TryGetMac(IPAddress address)
        {
            try
            {
                if (address == null || address.AddressFamily != AddressFamily.InterNetwork) return null;
                var mac = new byte[6];
                int len = mac.Length;
                uint ip = BitConverter.ToUInt32(address.GetAddressBytes(), 0);
                if (SendARP(ip, 0, mac, ref len) != 0 || len != 6) return null;
                bool zero = true;
                foreach (byte b in mac) if (b != 0) zero = false;
                return zero ? null : BitConverter.ToString(mac);
            }
            catch (Exception) { return null; }   // no iphlpapi: not Windows
        }
    }
}
