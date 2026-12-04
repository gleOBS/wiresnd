using System;
using System.Collections.Generic;
using System.Net;
using WireSnd.Core.Clock;
using WireSnd.Core.Protocol;

namespace WireSnd.Core.Session
{
    /// <summary>The seal/check calls for a fixed pass phrase (the command-line tools).</summary>
    internal static class GroupAuthFactory
    {
        public static IPacketAuth ForPhrase(string phrase)
        {
            var sec = GroupSecurity.Create(phrase);
            return sec == null ? null : new GroupAuthChannel(() => sec, null, StopwatchClock.Instance);
        }
    }

    /// <summary>
    /// The seal/check calls of one node, over whatever key the node has right now (none = nothing is sealed, and a
    /// sealed packet is refused). Rejections are written to the log once a minute per address.
    /// </summary>
    internal sealed class GroupAuthChannel : IPacketAuth
    {
        readonly Func<GroupSecurity> get;
        readonly Action<string> log;
        readonly IMonotonicClock clock;
        readonly Dictionary<IPAddress, long> lastLog = new Dictionary<IPAddress, long>();
        const long LogEveryNs = 60_000_000_000L;

        /// <summary>Raised for every refused packet (any thread): what was wrong, and whether this node has a key.</summary>
        public Action<AuthResult, bool, EndPoint> Rejected;
        public long RejectedCount;

        public GroupAuthChannel(Func<GroupSecurity> get, Action<string> log, IMonotonicClock clock)
        {
            this.get = get;
            this.log = log;
            this.clock = clock;
        }

        public int SealControl(byte[] buf, int len)
        {
            var s = get();
            return s == null ? len : s.Control.Seal(buf, len);
        }

        public bool OpenControl(byte[] buf, ref int len, EndPoint from)
        {
            var s = get();
            if (s == null)
            {
                if (!ControlAuth.HasTrailer(buf, len)) return true;
                Reject(from, AuthResult.NoTrailer, false);
                return false;
            }
            var r = s.Control.Open(buf, ref len);
            if (r == AuthResult.Ok) return true;
            Reject(from, r, true);
            return false;
        }

        public int SealProbe(byte[] buf, int len)
        {
            var s = get();
            return s == null ? len : s.Media.TagOnly(buf, len);
        }

        public bool OpenProbe(byte[] buf, ref int len, EndPoint from)
        {
            var s = get();
            if (s == null) return true;
            if (s.Media.OpenTagOnly(buf, ref len)) return true;
            Reject(from, AuthResult.BadTag, true);
            return false;
        }

        /// <summary>A media packet that failed its tag.</summary>
        public void RejectMedia(EndPoint from, bool plain = false) => Reject(from, plain ? AuthResult.NoTrailer : AuthResult.BadTag, true);

        void Reject(EndPoint from, AuthResult why, bool keyed)
        {
            RejectedCount++;
            Rejected?.Invoke(why, keyed, from);
            if (why == AuthResult.Replay) return;   // a duplicate of a packet that was taken: nothing to report
            var ip = from as IPEndPoint;
            var addr = ip != null ? ip.Address : IPAddress.None;
            long now = clock.NowNs;
            lock (lastLog)
            {
                if (lastLog.TryGetValue(addr, out long t) && now - t < LogEveryNs) return;
                if (lastLog.Count >= 256) lastLog.Clear();
                lastLog[addr] = now;
            }
            string reason = !keyed ? "у отправителя задан ключ связки, у этого узла нет"
                : why == AuthResult.Stale ? "расходятся часы ПК (более 2 минут) или повтор старого пакета"
                : "неверный ключ связки";
            log?.Invoke("отклонён " + addr + ": " + reason);
        }
    }
}
