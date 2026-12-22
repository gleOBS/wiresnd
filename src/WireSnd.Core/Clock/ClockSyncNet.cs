using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using WireSnd.Core.Net;
using WireSnd.Core.Protocol;

namespace WireSnd.Core.Clock
{
    /// <summary>Answers clock requests. T2 is taken right after the socket returns, T3 right before sending.</summary>
    public sealed class ClockSyncServer : IDisposable
    {
        readonly Socket sock;
        readonly IMonotonicClock clock;
        readonly Thread thread;
        volatile bool disposed;

        long requests;
        public long Requests => Interlocked.Read(ref requests);
        readonly IPacketAuth auth;

        public ClockSyncServer(int port = Ports.Clock, IMonotonicClock clock = null) : this(port, clock, (IPacketAuth)null) { }

        /// <summary>The same with a group pass phrase: requests must be sealed with it (blank = no key).</summary>
        public ClockSyncServer(int port, IMonotonicClock clock, string groupKey) : this(port, clock, WireSnd.Core.Session.GroupAuthFactory.ForPhrase(groupKey)) { }

        /// <summary>With <paramref name="auth"/>: requests must carry the group key's trailer, replies get one.</summary>
        internal ClockSyncServer(int port, IMonotonicClock clock, IPacketAuth auth)
        {
            this.auth = auth;
            this.clock = clock ?? StopwatchClock.Instance;
            sock = UdpSockets.Create(port, 1 << 20);
            thread = new Thread(Run) { IsBackground = true, Name = "ClockSyncServer", Priority = ThreadPriority.AboveNormal };
            thread.Start();
        }

        void Run()
        {
            var buf = new byte[1500];
            EndPoint ep = new IPEndPoint(IPAddress.Any, 0);
            while (!disposed)
            {
                int len;
                try { len = sock.ReceiveFrom(buf, ref ep); }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { if (disposed) return; continue; }
                long t2 = clock.NowNs;

                if (auth != null && !auth.OpenControl(buf, ref len, ep)) continue;
                if (!ClockPacket.TryRead(new ReadOnlySpan<byte>(buf, 0, len), out var p) || p.Type != PacketType.ClockRequest)
                    continue;
                p.Type = PacketType.ClockReply;
                p.T2 = t2;
                p.T3 = clock.NowNs;
                p.Write(buf);
                int outLen = ClockPacket.Size;
                if (auth != null) outLen = auth.SealControl(buf, outLen);
                try { sock.SendTo(buf, 0, outLen, SocketFlags.None, ep); } catch (SocketException) { } catch (ObjectDisposedException) { return; }
                Interlocked.Increment(ref requests);
            }
        }

        public void Dispose()
        {
            disposed = true;
            sock.Close();
        }
    }

    /// <summary>
    /// Sends clock requests (20/s for the first 3 s, then 4/s) and feeds replies to a <see cref="ClockEstimator"/>.
    /// </summary>
    public sealed class ClockSyncClient : IDisposable
    {
        readonly Socket sock;
        readonly IMonotonicClock clock;
        readonly Thread rx, tx;
        readonly ClockEstimator est = new ClockEstimator();
        readonly object gate = new object();
        readonly (uint Seq, long T1)?[] pending = new (uint, long)?[256];
        readonly uint clientId = WireSnd.Core.Net.SecureRandom.NextId();
        volatile IPEndPoint server;
        volatile bool disposed;
        long fastUntilNs;
        uint seq;

        List<ClockSample> log;
        readonly List<double> predictionErrors = new List<double>();

        sealed class EstimateBox
        {
            public readonly ClockEstimate Value;
            public EstimateBox(ClockEstimate v) { Value = v; }
        }
        volatile EstimateBox published;

        /// <summary>Group key seal and check (see <see cref="IPacketAuth"/>); null = plain packets.</summary>
        internal volatile IPacketAuth Auth;

        /// <summary>Pass phrase of the group (blank = none): requests are sealed, replies must be.</summary>
        public string GroupKey { set { Auth = WireSnd.Core.Session.GroupAuthFactory.ForPhrase(value); } }

        public int FastRate { get; set; } = 20;
        public int NormalRate { get; set; } = 4;
        public long FastPhaseNs { get; set; } = 3_000_000_000L;
        volatile bool forceFast;
        /// <summary>Keep the fast rate all the time (profiling needs many RTT samples).</summary>
        public bool ForceFast { get => forceFast; set => forceFast = value; }

        public ClockSyncClient(IMonotonicClock clock = null)
        {
            this.clock = clock ?? StopwatchClock.Instance;
            sock = UdpSockets.Create(0, 1 << 20);
            rx = new Thread(RxLoop) { IsBackground = true, Name = "ClockSync.rx", Priority = ThreadPriority.AboveNormal };
            tx = new Thread(TxLoop) { IsBackground = true, Name = "ClockSync.tx" };
            rx.Start();
            tx.Start();
        }

        public EndPoint Server => server;

        public void SetServer(IPEndPoint ep)
        {
            lock (gate)
            {
                server = ep;
                Array.Clear(pending, 0, pending.Length);
                est.Reset();
                predictionErrors.Clear();
                published = null;
                Volatile.Write(ref fastUntilNs, clock.NowNs + FastPhaseNs);
            }
        }

        public ClockEstimate Estimate { get { lock (gate) return est.Current; } }

        /// <summary>Lock-free snapshot for the audio thread.</summary>
        public ClockEstimate Latest
        {
            get
            {
                var b = published;
                return b != null ? b.Value : default;
            }
        }

        public void StartLog() { lock (gate) log = new List<ClockSample>(); }

        public List<ClockSample> StopLog()
        {
            lock (gate)
            {
                var l = log ?? new List<ClockSample>();
                log = null;
                return l;
            }
        }

        /// <summary>
        /// Out-of-sample prediction errors (ns) of "good" exchanges (RTT within the fastest 20 %),
        /// measured once the skew fit has converged.
        /// </summary>
        public double[] PredictionErrors() { lock (gate) return predictionErrors.ToArray(); }

        void TxLoop()
        {
            var buf = new byte[ClockPacket.Size + 32];
            while (!disposed)
            {
                IPEndPoint s;
                ClockPacket p = default;
                lock (gate)
                {
                    s = server;
                    if (s != null)
                    {
                        p = new ClockPacket { Type = PacketType.ClockRequest, ClientId = clientId, Seq = seq++, T1 = clock.NowNs };
                        pending[p.Seq & 255] = (p.Seq, p.T1);
                    }
                }
                if (s != null)
                {
                    p.Write(buf);
                    int outLen = ClockPacket.Size;
                    var au = Auth;
                    if (au != null) outLen = au.SealControl(buf, outLen);
                    try { sock.SendTo(buf, 0, outLen, SocketFlags.None, s); } catch (SocketException) { } catch (ObjectDisposedException) { return; }
                }
                bool fast = ForceFast || clock.NowNs < Volatile.Read(ref fastUntilNs);
                Thread.Sleep(1000 / (fast ? FastRate : NormalRate));
            }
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
                long t4 = clock.NowNs;

                var au = Auth;
                if (au != null && !au.OpenControl(buf, ref len, ep)) continue;
                if (!ClockPacket.TryRead(new ReadOnlySpan<byte>(buf, 0, len), out var p)) continue;
                if (p.Type != PacketType.ClockReply || p.ClientId != clientId) continue;
                var sample = new ClockSample(p.T1, p.T2, p.T3, t4);
                if (!sample.Usable) continue;
                lock (gate)
                {
                    // A new stream can reuse the same endpoint. Match and consume
                    // the request in the same critical section as the estimate.
                    if (server == null || !server.Equals(ep)) continue;
                    uint slot = p.Seq & 255;
                    if (pending[slot] != (p.Seq, p.T1)) continue;
                    pending[slot] = null;
                    var cur = est.Current;
                    if (cur.Converged && sample.RttNs <= cur.RttP20Ns)
                        predictionErrors.Add(est.PredictionErrorNs(sample));
                    est.Add(sample);
                    log?.Add(sample);
                    published = new EstimateBox(est.Current);
                }
            }
        }

        public void Dispose()
        {
            disposed = true;
            sock.Close();
        }
    }
}
