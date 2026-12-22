using System;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using WireSnd.Core.Clock;
using WireSnd.Core.Net;
using WireSnd.Core.Protocol;

namespace WireSnd.Core.Profiling
{
    public sealed class ProbeParams
    {
        public int DurationMs { get; set; } = 30_000;
        public int Rate { get; set; } = 50;            // packets per second (20 ms frames)
        public int PacketSize { get; set; } = 1200;    // ~160 kbit/s Opus frame + two RED copies

        internal static bool Valid(long durationMs, int rate, int size) =>
            durationMs > 0 && durationMs <= 3_600_000 && rate >= 1 && rate <= 1000 && size >= 64 && size <= 1472;

        public static bool TryFromSeconds(int seconds, int rate, int size, out ProbeParams parameters)
        {
            long duration = seconds * 1000L;
            parameters = null;
            if (!Valid(duration, rate, size)) return false;
            parameters = new ProbeParams { DurationMs = (int)duration, Rate = rate, PacketSize = size };
            return true;
        }
    }

    /// <summary>Raw arrivals in arrival order.</summary>
    public sealed class ProbeRecording
    {
        public uint[] Seq { get; set; }
        public long[] SrcTimeNs { get; set; }     // sender clock
        public long[] ArrivalNs { get; set; }     // receiver clock
        public int Count { get; set; }
        public long TotalSent { get; set; } = -1;  // from ProbeStop; -1 if it never arrived
        public int Rate { get; set; }
        public int PacketSize { get; set; }
    }

    /// <summary>Source side of the profiler: streams media-sized packets to whoever asks.</summary>
    public sealed class ProbeServer : IDisposable
    {
        sealed class Session
        {
            public uint Id;
            public EndPoint Ep;
            public ProbeStartPacket Req;
            public long LastSeenNs;
        }

        readonly Socket sock;
        readonly IMonotonicClock clock;
        readonly Thread rx;
        readonly Dictionary<uint, Session> sessions = new Dictionary<uint, Session>();
        volatile bool disposed;

        public event Action<string> Log;

        readonly bool ownsSocket;
        readonly bool limited;   // inside a live source, or standalone without --unlimited: modest sessions only

        /// <summary>Group key: the test stream is tagged (8 bytes) so that only the key's holder accepts it.</summary>
        internal volatile IPacketAuth Auth;

        public ProbeServer(int port = Ports.Media, IMonotonicClock clock = null)
        {
            this.clock = clock ?? StopwatchClock.Instance;
            sock = UdpSockets.Create(port);
            ownsSocket = true;
            rx = new Thread(RxLoop) { IsBackground = true, Name = "ProbeServer.rx" };
            rx.Start();
        }

        /// <summary>
        /// A standalone server for the command-line tool. Unless <paramref name="unlimited"/>, its sessions are limited like those
        /// of a source: 2 at a time, 250 000 bytes/s, 60 s. With <paramref name="groupKey"/> only the key's holders are served.
        /// </summary>
        public ProbeServer(int port, IMonotonicClock clock, bool unlimited, string groupKey)
        {
            this.clock = clock ?? StopwatchClock.Instance;
            Auth = WireSnd.Core.Session.GroupAuthFactory.ForPhrase(groupKey);
            limited = !unlimited;
            sock = UdpSockets.Create(port);
            ownsSocket = true;
            rx = new Thread(RxLoop) { IsBackground = true, Name = "ProbeServer.rx" };
            rx.Start();
        }

        /// <summary>Shares the media socket of a running source, which passes probe packets to <see cref="Handle"/>.</summary>
        public ProbeServer(Socket shared, IMonotonicClock clock = null)
        {
            this.clock = clock ?? StopwatchClock.Instance;
            limited = true;
            sock = shared;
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
                var au = Auth;
                if (au != null && !au.OpenControl(buf, ref len, ep)) continue;
                Handle(buf, len, ep);
            }
        }

        /// <returns>true if the packet was a probe request</returns>
        public bool Handle(byte[] buf, int len, EndPoint from)
        {
            var span = new ReadOnlySpan<byte>(buf, 0, len);
            if (!PacketHeader.TryRead(span, out var h)) return false;

            if (h.Type == PacketType.ProbeStart)
            {
                if (!ProbeStartPacket.TryRead(span, out var req)) return true;
                if (!ProbeParams.Valid(req.DurationMs, req.Rate, req.PacketSize)) return true;
                if (limited && (req.Rate * req.PacketSize > 250_000 || req.DurationMs > 60_000)) return true;   // modest probes only
                Session s;
                lock (sessions)
                {
                    if (sessions.TryGetValue(req.SessionId, out s)) { s.LastSeenNs = clock.NowNs; return true; }
                    if (sessions.Count >= (limited ? 2 : 8)) return true;
                    var ip = (IPEndPoint)from;   // the caller reuses its instance
                    s = new Session { Id = req.SessionId, Ep = new IPEndPoint(ip.Address, ip.Port), Req = req, LastSeenNs = clock.NowNs };
                    sessions[s.Id] = s;
                }
                Log?.Invoke(L.T("probe.stream", s.Ep, req.Rate, req.PacketSize, req.DurationMs / 1000));
                new Thread(() => Stream(s)) { IsBackground = true, Name = "ProbeServer.tx", Priority = ThreadPriority.Highest }.Start();
                return true;
            }
            if (h.Type == PacketType.ProbeKeepAlive)
            {
                lock (sessions)
                    if (sessions.TryGetValue(h.StreamId, out var s)) s.LastSeenNs = clock.NowNs;
                return true;
            }
            return false;
        }

        void Stream(Session s)
        {
            var buf = new byte[s.Req.PacketSize + 32];
            new Random((int)s.Id).NextBytes(buf);   // incompressible payload, like real Opus
            long interval = 1_000_000_000L / s.Req.Rate;
            ushort frameSamples = (ushort)(48000 / s.Req.Rate);
            long start = clock.NowNs;
            long end = start + s.Req.DurationMs * 1_000_000L;
            uint seq = 0;

            try
            {
                while (!disposed)
                {
                    long due = start + seq * interval;
                    if (due >= end) break;
                    WaitUntil(due);
                    long lastSeen;
                    lock (sessions) lastSeen = s.LastSeenNs;
                    if (clock.NowNs - lastSeen > 5_000_000_000L) { Log?.Invoke(L.T("probe.gone", s.Ep)); break; }

                    var h = new PacketHeader
                    {
                        Type = PacketType.Media, StreamId = s.Id, Seq = seq,
                        SampleIndex = (ulong)seq * frameSamples, FrameSamples = frameSamples,
                        SrcTimeNs = clock.NowNs,
                    };
                    var w = new MediaPacketWriter(buf, h);
                    w.Primary(new ReadOnlySpan<byte>(buf, PacketHeader.Size + 2, s.Req.PacketSize - PacketHeader.Size - 2));
                    int len = w.Finish();
                    var au = Auth;
                    if (au != null) len = au.SealProbe(buf, len);
                    sock.SendTo(buf, 0, len, SocketFlags.None, s.Ep);
                    seq++;
                }

                // the stop packet carries the total; repeat it so one loss doesn't matter
                var stop = new byte[PacketHeader.Size + 16];
                new PacketHeader { Type = PacketType.ProbeStop, StreamId = s.Id, Seq = seq }.Write(stop);
                int stopLen = PacketHeader.Size;
                var au2 = Auth;
                if (au2 != null) stopLen = au2.SealProbe(stop, stopLen);
                for (int i = 0; i < 5 && !disposed; i++)
                {
                    sock.SendTo(stop, 0, stopLen, SocketFlags.None, s.Ep);
                    Thread.Sleep(20);
                }
                Log?.Invoke(L.T("probe.sent", s.Ep, seq));
            }
            catch (SocketException ex) { Log?.Invoke(L.T("probe.sendErr", s.Ep, ex.Message)); }
            catch (ObjectDisposedException) { }
            finally
            {
                lock (sessions) sessions.Remove(s.Id);
            }
        }

        void WaitUntil(long dueNs)
        {
            while (true)
            {
                long rem = dueNs - clock.NowNs;
                if (rem <= 0) return;
                if (rem > 2_000_000) Thread.Sleep(1);
                else Thread.SpinWait(200);
            }
        }

        public void Dispose()
        {
            disposed = true;
            if (ownsSocket) sock.Close();
        }
    }

    /// <summary>Sink side of the profiler: requests a stream and records every arrival.</summary>
    public sealed class ProbeReceiver : IDisposable
    {
        /// <summary>Group key: requests are sealed, the stream must carry the key's tag.</summary>
        internal volatile IPacketAuth Auth;

        /// <summary>Pass phrase of the group (blank = none).</summary>
        public string GroupKey { set { Auth = WireSnd.Core.Session.GroupAuthFactory.ForPhrase(value); } }

        readonly Socket sock;
        readonly IMonotonicClock clock;
        readonly EndPoint server;
        readonly ProbeParams prm;
        readonly uint sessionId = WireSnd.Core.Net.SecureRandom.NextId();
        readonly uint[] seqs;
        readonly long[] src, arr;
        Thread rx, tx;
        volatile int count;
        volatile bool disposed;
        long totalSent = -1;

        volatile bool finished;
        public bool Finished => finished;

        public ProbeReceiver(IPEndPoint server, ProbeParams prm, IMonotonicClock clock = null)
        {
            if (prm == null) throw new ArgumentNullException(nameof(prm));
            // One validated snapshot determines both the storage size and the request on the wire.
            prm = new ProbeParams { DurationMs = prm.DurationMs, Rate = prm.Rate, PacketSize = prm.PacketSize };
            if (!ProbeParams.Valid(prm.DurationMs, prm.Rate, prm.PacketSize))
                throw new ArgumentOutOfRangeException(nameof(prm));
            if (server == null) throw new ArgumentNullException(nameof(server));
            if (server.AddressFamily != AddressFamily.InterNetwork || server.Port == 0)
                throw new ArgumentException("An IPv4 endpoint with a nonzero port is required.", nameof(server));
            this.server = new IPEndPoint(server.Address, server.Port);
            this.prm = prm;
            this.clock = clock ?? StopwatchClock.Instance;
            int cap = (int)((long)prm.Rate * prm.DurationMs / 1000 * 12 / 10) + 1000;
            seqs = new uint[cap];
            src = new long[cap];
            arr = new long[cap];
            sock = UdpSockets.Create(0);
        }

        public int Count => count;

        public void Start()
        {
            rx = new Thread(RxLoop) { IsBackground = true, Name = "ProbeReceiver.rx", Priority = ThreadPriority.Highest };
            tx = new Thread(TxLoop) { IsBackground = true, Name = "ProbeReceiver.tx" };
            rx.Start();
            tx.Start();
        }

        void TxLoop()
        {
            var start = new byte[ProbeStartPacket.Size + 32];
            new ProbeStartPacket
            {
                SessionId = sessionId, DurationMs = (uint)prm.DurationMs,
                Rate = (ushort)prm.Rate, PacketSize = (ushort)prm.PacketSize,
            }.Write(start);
            var keep = new byte[PacketHeader.Size + 32];
            new PacketHeader { Type = PacketType.ProbeKeepAlive, StreamId = sessionId }.Write(keep);

            while (!disposed && !Finished)
            {
                var au = Auth;
                bool starting = count == 0;
                int n = starting ? ProbeStartPacket.Size : PacketHeader.Size;
                var pk = starting ? start : keep;
                if (au != null)
                {
                    // a fresh stamp for every copy: the receiving source takes each packet once
                    n = au.SealControl(pk, n);
                }
                try { sock.SendTo(pk, 0, n, SocketFlags.None, server); }
                catch (SocketException) { }
                catch (ObjectDisposedException) { return; }
                Thread.Sleep(count == 0 ? 300 : 1000);
            }
        }

        void RxLoop()
        {
            var buf = new byte[2048];
            EndPoint ep = new IPEndPoint(IPAddress.Any, 0);
            while (!disposed)
            {
                int len;
                try { len = sock.ReceiveFrom(buf, ref ep); }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { if (disposed) return; continue; }
                long t = clock.NowNs;

                var au = Auth;
                if (au != null && !au.OpenProbe(buf, ref len, ep)) continue;
                if (!PacketHeader.TryRead(new ReadOnlySpan<byte>(buf, 0, len), out var h) || h.StreamId != sessionId) continue;
                if (h.Type == PacketType.Media)
                {
                    int i = count;
                    if (i >= seqs.Length || h.Seq >= seqs.Length) continue;   // the analysis allocates by the number
                    seqs[i] = h.Seq; src[i] = h.SrcTimeNs; arr[i] = t;
                    count = i + 1;
                }
                else if (h.Type == PacketType.ProbeStop)
                {
                    if (h.Seq <= seqs.Length) Interlocked.Exchange(ref totalSent, h.Seq);
                    finished = true;
                }
            }
        }

        public ProbeRecording Snapshot()
        {
            int n = count;
            var r = new ProbeRecording
            {
                Seq = new uint[n], SrcTimeNs = new long[n], ArrivalNs = new long[n], Count = n,
                TotalSent = Interlocked.Read(ref totalSent), Rate = prm.Rate, PacketSize = prm.PacketSize,
            };
            Array.Copy(seqs, r.Seq, n);
            Array.Copy(src, r.SrcTimeNs, n);
            Array.Copy(arr, r.ArrivalNs, n);
            return r;
        }

        public void Dispose()
        {
            disposed = true;
            sock.Close();
        }
    }
}
