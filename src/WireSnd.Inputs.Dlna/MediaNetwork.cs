using System;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;

namespace WireSnd.Inputs.Dlna
{
    /// <summary>
    /// What a media download may reach. The default is strict: loopback, link-local, unspecified, multicast,
    /// broadcast and the addresses of this PC are refused; private LAN ranges are allowed (music usually comes
    /// from a phone or a media server in the local network).
    /// </summary>
    internal sealed class MediaNetPolicy
    {
        /// <summary>Tests only: lets the download reach 127.0.0.0/8 and ::1.</summary>
        public bool AllowLoopback;
        /// <summary>
        /// The controller is this PC itself (Windows "Play To" serves the file from the PC's own address): the addresses of this PC
        /// and loopback are allowed as the source. Everything else (link-local of others, multicast…) stays refused.
        /// </summary>
        public bool AllowOwn;
        /// <summary>A connection that delivers no byte for this long fails.</summary>
        public int NoDataTimeoutMs = 20000;
        /// <summary>Tests only: replaces DNS.</summary>
        public Func<string, IPAddress[]> Resolver;

        public static readonly MediaNetPolicy Strict = new MediaNetPolicy();

        /// <summary>A copy that also allows this PC's own addresses (for a controller running on this PC).</summary>
        public MediaNetPolicy WithOwn() => new MediaNetPolicy { AllowLoopback = AllowLoopback, AllowOwn = true, NoDataTimeoutMs = NoDataTimeoutMs, Resolver = Resolver };
    }

    /// <summary>
    /// The policy and the cancellation of the download that the current thread is opening. The playback thread
    /// sets it around <see cref="IMediaDecoderFactory.Open"/>, so any factory that goes through
    /// <see cref="HttpMediaStream"/> (also the Media Foundation one) obeys it. Without a scope the policy is strict.
    /// </summary>
    internal static class MediaOpenContext
    {
        sealed class Frame
        {
            public MediaNetPolicy Policy;
            public CancellationToken Token;
            public Frame Prev;
        }

        sealed class Scope : IDisposable
        {
            Frame frame;
            public Scope(Frame f) { frame = f; }
            public void Dispose()
            {
                var f = frame;
                frame = null;
                if (f != null) top = f.Prev;
            }
        }

        [ThreadStatic] static Frame top;

        public static MediaNetPolicy Policy => top?.Policy ?? MediaNetPolicy.Strict;
        public static CancellationToken Token => top == null ? CancellationToken.None : top.Token;

        public static IDisposable Begin(MediaNetPolicy policy, CancellationToken token)
        {
            var f = new Frame { Policy = policy ?? MediaNetPolicy.Strict, Token = token, Prev = top };
            top = f;
            return new Scope(f);
        }
    }

    /// <summary>Which destination addresses a media download may connect to.</summary>
    internal static class NetGuard
    {
        /// <summary>Strips the IPv4-in-IPv6 forms (mapped, compatible, NAT64) so the IPv4 rules apply to them.</summary>
        public static IPAddress Unmap(IPAddress a)
        {
            if (a.AddressFamily != AddressFamily.InterNetworkV6) return a;
            if (a.IsIPv4MappedToIPv6) return a.MapToIPv4();
            var b = a.GetAddressBytes();
            bool zeros = true;
            for (int i = 0; i < 12; i++) if (b[i] != 0) { zeros = false; break; }
            if (zeros)
            {
                // ::a.b.c.d, except :: and ::1 which stay IPv6
                if (b[12] == 0 && b[13] == 0 && b[14] == 0 && (b[15] == 0 || b[15] == 1)) return a;
                return new IPAddress(new[] { b[12], b[13], b[14], b[15] });
            }
            bool nat64 = b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B;
            for (int i = 4; nat64 && i < 12; i++) if (b[i] != 0) nat64 = false;
            if (nat64) return new IPAddress(new[] { b[12], b[13], b[14], b[15] });
            return a;
        }

        static bool IsLoopback(IPAddress a) => a.AddressFamily == AddressFamily.InterNetwork ? a.GetAddressBytes()[0] == 127 : a.Equals(IPAddress.IPv6Loopback);

        /// <summary>True when a download must not connect to <paramref name="raw"/>.</summary>
        public static bool IsForbidden(IPAddress raw, bool allowLoopback, bool allowOwn = false)
        {
            if (raw == null) return true;
            var a = Unmap(raw);
            if (a.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = a.GetAddressBytes();
                if (b[0] == 0) return true;                                   // unspecified / "this network"
                if (b[0] == 127) { if (!allowLoopback && !allowOwn) return true; }   // loopback
                else if (b[0] == 169 && b[1] == 254) { if (!(allowOwn && IsOwnAddressStrict(a))) return true; }   // link-local, cloud metadata 169.254.169.254
                else if (b[0] >= 224) return true;                             // multicast, reserved, broadcast
            }
            else if (a.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (a.Equals(IPAddress.IPv6Any)) return true;
                if (a.Equals(IPAddress.IPv6Loopback)) { if (!allowLoopback && !allowOwn) return true; }
                else if (a.IsIPv6Multicast) return true;
                else if (a.IsIPv6LinkLocal) { if (!(allowOwn && IsOwnAddressStrict(a))) return true; }
            }
            else return true;
            if (IsLoopback(a)) return false;   // allowed loopback is not "this PC" in the sense below
            if (allowOwn) return false;
            return IsOwnAddress(a);
        }

        /// <summary>Like <see cref="IsOwnAddress"/>, but "cannot list the interfaces" means "no".</summary>
        static bool IsOwnAddressStrict(IPAddress a)
        {
            try
            {
                foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
                    foreach (var u in n.GetIPProperties().UnicastAddresses)
                    {
                        var x = Unmap(u.Address);
                        if (x.AddressFamily == AddressFamily.InterNetworkV6 && a.AddressFamily == AddressFamily.InterNetworkV6)
                        {
                            if (Same(new IPAddress(a.GetAddressBytes()), new IPAddress(x.GetAddressBytes()))) return true;
                        }
                        else if (Same(a, x)) return true;
                    }
            }
            catch (Exception) { }
            return false;
        }

        static bool Same(IPAddress x, IPAddress y)
        {
            if (x.AddressFamily != y.AddressFamily) return false;
            var p = x.GetAddressBytes();
            var q = y.GetAddressBytes();
            if (p.Length != q.Length) return false;
            for (int i = 0; i < p.Length; i++) if (p[i] != q[i]) return false;
            return true;
        }

        /// <summary>An address of one of this PC's interfaces. When the interfaces cannot be listed the answer is "yes" (fail-closed).</summary>
        static bool IsOwnAddress(IPAddress a)
        {
            try
            {
                foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
                    foreach (var u in n.GetIPProperties().UnicastAddresses)
                        if (Same(a, Unmap(u.Address))) return true;
                return false;
            }
            catch (Exception) { return true; }
        }
    }
}
