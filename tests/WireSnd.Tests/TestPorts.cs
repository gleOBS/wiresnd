using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace WireSnd.Tests
{
    /// <summary>
    /// Port numbers for the network tests. A random number alone is not enough: Windows reserves ranges
    /// (Hyper-V, dynamic ports) where a bind fails with "access denied", and two tests may draw the same one.
    /// </summary>
    static class TestPorts
    {
        static int next = 20000 + new Random().Next(0, 3000) * 3;

        /// <summary>The first of three consecutive UDP ports that can be bound right now, below the dynamic range.</summary>
        public static int Base3()
        {
            for (int attempt = 0; attempt < 400; attempt++)
            {
                int b = Interlocked.Add(ref next, 3);
                if (b > 46000)
                {
                    Interlocked.Exchange(ref next, 20000);
                    continue;
                }
                if (CanBind(b) && CanBind(b + 1) && CanBind(b + 2)) return b;
            }
            throw new InvalidOperationException("no free UDP ports for the test");
        }

        static bool CanBind(int port)
        {
            try
            {
                using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    s.ExclusiveAddressUse = true;
                    s.Bind(new IPEndPoint(IPAddress.Any, port));
                }
                return true;
            }
            catch (SocketException) { return false; }
        }
    }
}
