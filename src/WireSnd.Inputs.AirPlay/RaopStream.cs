using System;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using WireSnd.Core.Inputs;

namespace WireSnd.Inputs.AirPlay
{
    /// <summary>What a stream needs to know about the sender's ANNOUNCE and SETUP.</summary>
    internal sealed class RaopStreamParams
    {
        public IInputSession Session;
        /// <summary>Null for uncompressed L16 streams.</summary>
        public AlacDecoder Alac;
        public int FramesPerPacket = 352;
        public byte[] AesKey, AesIv;
        public IPAddress ClientAddress, LocalAddress;
        public int ClientControlPort, ClientTimingPort;
        public int MinLatency, MaxLatency, AirPlayVersion;
        public Action<string> Log = _ => { };
        /// <summary>The stream ended (sink closed the session, or Write refused): the connection must go.</summary>
        public Action<string> Ended = _ => { };
    }

    /// <summary>
    /// The UDP side of one AirPlay 1 session: audio, control (sync, retransmission) and timing sockets that
    /// accept packets only from the sender's address, a reorder buffer with retransmission requests, and a
    /// playout thread that hands decoded PCM to the session in real time using the sender's RTP timeline.
    /// Lost packets become silence of the right length.
    /// </summary>
    internal sealed class RaopStream : IDisposable
    {
        const int Slots = 1024;                 // about 8 s of packets
        const double Rate = 44100.0;
        const uint ExtraLatencyFrames = 11025;  // shairport-sync "fixedLatencyOffset"
        const double DefaultLatencySeconds = 2.0;
        const int PortLow = 6000, PortHigh = 6999;
        /// <summary>The most frames one packet may carry (ALAC frames are at most 4096).</summary>
        public const int MaxFramesPerPacket = 4096;

        struct Slot
        {
            public int Seq;           // -1 = empty
            public uint Ts;
            public byte[] Payload;    // null = a gap we asked to have resent
            public int Requests;
            public long LastRequestTick;
        }

        readonly RaopStreamParams p;
        readonly Slot[] ring = new Slot[Slots];
        readonly object gate = new object();
        readonly ManualResetEventSlim kick = new ManualResetEventSlim(false);
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly short[] pcm;
        readonly float[] fbuf;
        readonly IPEndPoint clientControl, clientTiming;

        Socket audio, control, timing;
        Thread rxThread, playThread;
        volatile bool stop;
        int disposed;

        // timeline (under gate)
        bool haveBase, explicitStart, playedAny, anchorValid;
        bool waitingForFirst = true;
        uint? startTime;
        ushort nextSeq, highSeq;
        uint nextTs;
        uint refTs;                  // an RTP timestamp …
        double refLocal;             // … and the local time (s) at which it plays
        readonly Queue<double> refWindow = new Queue<double>();
        bool haveRef;
        double firstPacketLocal;
        uint firstPacketTs;
        bool fallbackTried;
        int farAheadCount;
        InputSegment segment;
        long lastAudio;

        /// <summary>Stopwatch timestamp of the last audio packet taken into the buffer; 0 before the first.</summary>
        public long LastAudio => Interlocked.Read(ref lastAudio);

        /// <summary>UDP port for audio packets (sent to the sender in the SETUP reply).</summary>
        public int AudioPort { get; private set; }
        /// <summary>UDP port for sync packets and retransmissions.</summary>
        public int ControlPort { get; private set; }
        /// <summary>UDP port for timing exchange.</summary>
        public int TimingPort { get; private set; }
        /// <summary>Packets played as silence because they never arrived (for diagnostics and tests).</summary>
        public int LostPackets;
        /// <summary>Packets recovered through a retransmission request.</summary>
        public int Recovered;

        public RaopStream(RaopStreamParams parameters)
        {
            p = parameters;
            segment = new InputSegment(p.Session);
            // defence in depth: the sender's numbers are validated at ANNOUNCE, but the buffers are sized here
            if (p.FramesPerPacket < 1 || p.FramesPerPacket > MaxFramesPerPacket)
                throw new ArgumentOutOfRangeException(nameof(parameters), "frames per packet");
            pcm = new short[Math.Max(p.FramesPerPacket, 352) * 2];
            fbuf = new float[pcm.Length];
            clientControl = new IPEndPoint(p.ClientAddress, p.ClientControlPort);
            clientTiming = new IPEndPoint(p.ClientAddress, p.ClientTimingPort);
            for (int i = 0; i < Slots; i++) ring[i].Seq = -1;
        }

        double Now => clock.ElapsedTicks / (double)Stopwatch.Frequency;

        /// <summary>Monotonic milliseconds (Environment.TickCount wraps after 24.9 days).</summary>
        long NowMs => clock.ElapsedMilliseconds;

        /// <summary>Binds the three UDP sockets (to the local address of the RTSP connection) and starts the threads.</summary>
        /// <exception cref="SocketException">No free ports in the range.</exception>
        public void Open()
        {
            var rnd = new Random();
            int start = PortLow + rnd.Next(0, (PortHigh - PortLow) / 3 - 3) * 3;
            Exception last = null;
            for (int attempt = 0; attempt < 300; attempt++)
            {
                int b = PortLow + ((start - PortLow) + attempt * 3) % (PortHigh - PortLow - 2);
                Socket a = null, c = null, t = null;
                try
                {
                    a = NewUdp(b); c = NewUdp(b + 1); t = NewUdp(b + 2);
                    audio = a; control = c; timing = t;
                    AudioPort = b; ControlPort = b + 1; TimingPort = b + 2;
                    break;
                }
                catch (Exception ex)
                {
                    last = ex;
                    a?.Close(); c?.Close(); t?.Close();
                }
            }
            if (audio == null) throw new SocketException((int)SocketError.AddressAlreadyInUse);
            _ = last;
            rxThread = new Thread(RxLoop) { IsBackground = true, Name = "AirPlay udp" };
            playThread = new Thread(PlayLoop) { IsBackground = true, Name = "AirPlay play" };
            rxThread.Start();
            playThread.Start();
        }

        Socket NewUdp(int port)
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                s.ExclusiveAddressUse = true;
                s.ReceiveBufferSize = 256 * 1024;
                try { s.IOControl(-1744830452, new byte[] { 0 }, null); } catch (Exception) { }
                s.Bind(new IPEndPoint(p.LocalAddress, port));
                return s;
            }
            catch (Exception) { s.Close(); throw; }
        }

        // ---- receiving ------------------------------------------------------------------------------

        void RxLoop()
        {
            var buf = new byte[2048];
            var list = new List<Socket>(3);
            long nextTiming = 0;
            try
            {
                while (!stop)
                {
                    list.Clear();
                    list.Add(audio); list.Add(control); list.Add(timing);
                    Socket.Select(list, null, null, 100000);
                    if (stop) break;
                    foreach (var s in list)
                    {
                        // a bounded burst per socket so that one noisy socket cannot starve the others
                        for (int k = 0; k < 64 && s.Available > 0; k++)
                        {
                            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                            int n;
                            // Windows reports a datagram larger than the buffer as an error, and it comes before the sender
                            // check: anyone on the LAN can send one, so it is dropped like any other junk.
                            try { n = s.ReceiveFrom(buf, ref from); }
                            catch (SocketException e) when (e.SocketErrorCode == SocketError.MessageSize) { continue; }
                            var ep = (IPEndPoint)from;
                            var addr = ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address;
                            if (!addr.Equals(p.ClientAddress)) continue;           // only the sender of this session
                            if (n < 4) continue;
                            // Only the ADDRESS is checked, for all three sockets. The source port is deliberately not
                            // checked: shairport-sync does not check it either, and the identity of a device (what the
                            // gate decides on) is its address, so a packet from the same address is the same device.
                            if (s == audio) OnAudio(buf, n, false);
                            else if (s == control) OnControl(buf, n);
                            else OnTiming(buf, n, ep);
                        }
                    }
                    long tick = NowMs;
                    if (tick >= nextTiming)
                    {
                        nextTiming = tick + 3000;
                        SendTimingRequest();
                    }
                }
            }
            catch (Exception) { if (!stop) Finish(L.T("raop.udpErr")); }
        }

        /// <summary>True when the packet is a well-formed audio packet (it was handed on to the buffer).</summary>
        bool OnAudio(byte[] b, int n, bool resent)
        {
            int type = b[1] & 0x7F;
            int off = 0;
            if (type == 0x56) { off = 4; if (n < off + 12) return false; type = b[off + 1] & 0x7F; resent = true; }
            if (type != 0x60) return false;
            if (n < off + 12 + 8 || n > 1600) return false;
            ushort seq = (ushort)((b[off + 2] << 8) | b[off + 3]);
            uint ts = (uint)((b[off + 4] << 24) | (b[off + 5] << 16) | (b[off + 6] << 8) | b[off + 7]);
            var payload = new byte[n - off - 12];
            Buffer.BlockCopy(b, off + 12, payload, 0, payload.Length);
            Insert(seq, ts, payload, resent);
            return true;
        }

        void Insert(ushort seq, uint ts, byte[] payload, bool resent)
        {
            ushort rqFirst = 0; int rqCount = 0;
            lock (gate)
            {
                // RTP-Info can specify just a timestamp. Compare modulo 2^32 until playout starts.
                if (!explicitStart && !playedAny && startTime.HasValue && unchecked((int)(ts - startTime.Value)) < 0) return;
                if (!haveBase)
                {
                    haveBase = true; nextSeq = highSeq = seq; nextTs = ts;
                }
                ushort d = (ushort)(seq - nextSeq);
                if (d >= 0xFC00 && !playedAny && !explicitStart)
                {
                    // Extend the inferred start without erasing packets already received.
                    if ((ushort)(highSeq - seq) >= Slots) return;
                    nextSeq = seq; nextTs = ts; d = 0;
                }
                if (d >= Slots)
                {
                    if (d < 0x8000 && ++farAheadCount > 200)
                    {
                        // the sender jumped (new timeline): start over from here
                        for (int i = 0; i < Slots; i++) { ring[i].Seq = -1; ring[i].Payload = null; }
                        nextSeq = highSeq = seq; nextTs = ts; farAheadCount = 0; d = 0;
                        anchorValid = false; haveRef = false; refWindow.Clear();
                        explicitStart = playedAny = fallbackTried = false;
                        waitingForFirst = true;
                        startTime = null;
                    }
                    else return;     // too old, or too far ahead
                }
                if (waitingForFirst)
                {
                    // A sequence-only boundary gets its time from the first accepted packet,
                    // including any gap. A pause before that packet is not playout time.
                    if (explicitStart) nextTs = startTime ?? unchecked(ts - (uint)(d * p.FramesPerPacket));
                    firstPacketLocal = Now;
                    firstPacketTs = nextTs;
                    waitingForFirst = false;
                }
                farAheadCount = 0;
                ref var slot = ref ring[seq % Slots];
                bool wasGap = slot.Seq == seq && slot.Payload == null;
                if (slot.Seq == seq && slot.Payload != null) return;      // duplicate
                slot.Seq = seq; slot.Ts = ts; slot.Payload = payload;
                Interlocked.Exchange(ref lastAudio, Stopwatch.GetTimestamp());
                if (wasGap) { if (resent) Recovered++; }
                else { slot.Requests = 0; slot.LastRequestTick = 0; }

                ushort ahead = (ushort)(seq - highSeq);
                if (ahead != 0 && ahead < 0x8000)
                {
                    int gapCount = ahead - 1;
                    if (gapCount > 0)
                    {
                        if (gapCount > 256) gapCount = 256;
                        for (int g = 1; g <= gapCount; g++)
                        {
                            ushort gs = (ushort)(highSeq + g);
                            if ((ushort)(gs - nextSeq) >= Slots) continue;
                            ref var gslot = ref ring[gs % Slots];
                            if (gslot.Seq != gs) { gslot.Seq = gs; gslot.Payload = null; gslot.Requests = 1; gslot.LastRequestTick = NowMs; gslot.Ts = 0; }
                        }
                        rqFirst = (ushort)(highSeq + 1); rqCount = gapCount;
                    }
                    highSeq = seq;
                }
            }
            if (rqCount > 0) SendResend(rqFirst, rqCount);
            kick.Set();
        }

        internal const int MaxLatencyFrames = 3 * Slots * 352 / 4 - (int)ExtraLatencyFrames;

        internal static uint? SyncLatency(uint delta, int flags, RaopStreamParams settings)
        {
            // Timestamp subtraction wraps by design. The extra offset must not.
            ulong latency = delta;
            int version = settings.AirPlayVersion;
            if (flags == 7 || (version > 0 && version <= 353) || version >= 371)
                latency += ExtraLatencyFrames;
            if (settings.MaxLatency > 0 && (uint)settings.MaxLatency < latency) latency = (uint)settings.MaxLatency;
            if (settings.MinLatency > 0 && (uint)settings.MinLatency > latency) latency = (uint)settings.MinLatency;
            return latency <= MaxLatencyFrames ? (uint?)latency : null;
        }

        void OnControl(byte[] b, int n)
        {
            int type = b[1] & 0x7F;
            if (type == 0x54 && n >= 20)            // sync
            {
                uint ahead = U32(b, 4);              // timestamp less latency
                uint now = U32(b, 16);               // timestamp being sent now
                int flags = (b[2] << 8) | b[3];
                uint? latency = SyncLatency(unchecked(now - ahead), flags, p);
                if (latency.HasValue) OnSync(now, latency.Value);
            }
            else if (type == 0x56) OnAudio(b, n, true);   // retransmitted packet
        }

        void OnSync(uint nowTs, uint latencyFrames)
        {
            double t = Now;
            lock (gate)
            {
                if (!haveRef) { refTs = nowTs; haveRef = true; }
                double cand = t + latencyFrames / Rate - unchecked((int)(nowTs - refTs)) / Rate;
                refWindow.Enqueue(cand);
                while (refWindow.Count > 8) refWindow.Dequeue();
                double min = double.MaxValue;
                foreach (var v in refWindow) if (v < min) min = v;
                refLocal = min;
                anchorValid = true;
            }
            kick.Set();
        }

        void OnTiming(byte[] b, int n, IPEndPoint from)
        {
            int type = b[1] & 0x7F;
            if (type == 0x52 && n >= 32)     // timing request: answer it
            {
                var r = new byte[32];
                r[0] = 0x80; r[1] = 0xD3; r[2] = 0; r[3] = 7;
                Buffer.BlockCopy(b, 24, r, 8, 8);      // originate = the request's transmit time
                WriteNtp(r, 16); WriteNtp(r, 24);      // receive, transmit
                try { timing.SendTo(r, from); } catch (Exception) { }
            }
            // type 0x53 (reply to our request) needs no action: playout uses the sync packets
        }

        void SendTimingRequest()
        {
            try
            {
                var r = new byte[32];
                r[0] = 0x80; r[1] = 0xD2; r[2] = 0; r[3] = 7;
                WriteNtp(r, 24);
                timing.SendTo(r, clientTiming);
            }
            catch (Exception) { }
        }

        void SendResend(ushort first, int count)
        {
            try
            {
                var r = new byte[8];
                r[0] = 0x80; r[1] = 0xD5; r[2] = 0; r[3] = 1;
                r[4] = (byte)(first >> 8); r[5] = (byte)first;
                r[6] = (byte)(count >> 8); r[7] = (byte)count;
                control.SendTo(r, clientControl);
            }
            catch (Exception) { }
        }

        static uint U32(byte[] b, int i) => (uint)((b[i] << 24) | (b[i + 1] << 16) | (b[i + 2] << 8) | b[i + 3]);

        static void WriteNtp(byte[] b, int at)
        {
            var epoch = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            double sec = (DateTime.UtcNow - epoch).TotalSeconds;
            uint whole = (uint)sec;
            uint frac = (uint)((sec - Math.Floor(sec)) * 4294967296.0);
            for (int i = 0; i < 4; i++) { b[at + i] = (byte)(whole >> (24 - 8 * i)); b[at + 4 + i] = (byte)(frac >> (24 - 8 * i)); }
        }

        // ---- flush ----------------------------------------------------------------------------------

        /// <summary>Pause or seek: forget everything buffered; the next packets start a new timeline.</summary>
        /// <param name="seq">First sequence number to play after the flush, or -1 when unknown.</param>
        /// <param name="rtpTime">Its RTP timestamp.</param>
        public void Flush(int seq, uint? rtpTime)
        {
            // Invalidate packets already decoding as well as PCM queued at the sink.
            // Until the timeline changes under gate, Step still holds the previous segment.
            try { p.Session.Flush(); } catch (Exception) { }
            var nextSegment = new InputSegment(p.Session);
            lock (gate)
            {
                for (int i = 0; i < Slots; i++) { ring[i].Seq = -1; ring[i].Payload = null; }
                // Only a start inferred from the first arriving packet may move backwards.
                // A late pre-FLUSH packet must not erase the new timeline, even at sequence wrap.
                explicitStart = seq >= 0;
                farAheadCount = 0;
                playedAny = false;
                anchorValid = false; haveRef = false; refWindow.Clear();
                fallbackTried = false;
                segment = nextSegment;
                waitingForFirst = true;
                startTime = rtpTime;
                haveBase = explicitStart;
                if (explicitStart)
                {
                    nextSeq = (ushort)seq;
                    highSeq = unchecked((ushort)(nextSeq - 1));
                }
            }
            kick.Set();
        }

        // ---- playout --------------------------------------------------------------------------------

        void PlayLoop()
        {
            try
            {
                while (!stop)
                {
                    if (p.Session.Closed) { Finish(L.T("raop.sessClosed")); return; }
                    double wait = Step();
                    if (wait < 0) continue;               // more to do right now
                    int ms = (int)Math.Max(1, Math.Min(20, wait * 1000));
                    kick.Reset();
                    kick.Wait(ms);
                }
            }
            catch (Exception ex) { if (!stop) Finish(L.T("raop.playErr", ex.Message)); }
        }

        /// <summary>Plays at most one packet. Returns seconds to wait, or -1 when it did something and should run again.</summary>
        double Step()
        {
            InputSegment destination;
            byte[] payload = null;
            bool has = false, play = false;
            double due = 0;
            double now = Now;
            long tickNow = NowMs;
            var resend = new List<KeyValuePair<ushort, int>>();
            lock (gate)
            {
                if (waitingForFirst) return 0.02;
                destination = segment;
                if (!anchorValid)
                {
                    // no sync packet yet: a sender that never syncs gets the default two seconds
                    if (!fallbackTried && now - firstPacketLocal > 0.5)
                    {
                        fallbackTried = true;
                        refTs = firstPacketTs; refLocal = firstPacketLocal + DefaultLatencySeconds; anchorValid = true;
                        haveRef = true;
                        refWindow.Clear();
                    }
                    else return 0.02;
                }
                ushort seq = nextSeq;
                ref var slot = ref ring[seq % Slots];
                has = slot.Seq == seq && slot.Payload != null;
                bool beyond = (ushort)(highSeq - seq) >= 0x8000;      // nothing newer was seen: nothing to wait for
                if (!has && beyond) return 0.02;
                uint ts = has ? slot.Ts : nextTs;
                if (has) payload = slot.Payload;
                due = refLocal + unchecked((int)(ts - refTs)) / Rate;

                if (!has)
                {
                    // ask again for gaps that are still open and not about to be played
                    for (int k = 0; k < 256; k++)
                    {
                        ushort s = (ushort)(seq + k);
                        if ((ushort)(highSeq - s) >= 0x8000) break;
                        ref var g = ref ring[s % Slots];
                        if (g.Seq == s && g.Payload == null && g.Requests < 3 && tickNow - g.LastRequestTick > 150)
                        {
                            double gdue = refLocal + unchecked((int)(nextTs + (uint)(k * p.FramesPerPacket) - refTs)) / Rate;
                            if (gdue - now > 0.05) { g.Requests++; g.LastRequestTick = tickNow; resend.Add(new KeyValuePair<ushort, int>(s, 1)); }
                        }
                    }
                }
                if (due - now <= 0.001)
                {
                    slot.Seq = -1; slot.Payload = null;       // consume it
                    nextSeq = (ushort)(seq + 1);
                    nextTs = ts + (uint)p.FramesPerPacket;
                    playedAny = true;
                    play = true;
                    if (!has) LostPackets++;
                }
            }
            foreach (var r in resend) SendResend(r.Key, r.Value);
            if (!play) return Math.Max(0.001, due - now);
            if (now - due > 0.5) return -1;                    // far behind (the machine stalled): drop it, do not burst

            int frames = has ? Decode(payload) : 0;
            if (frames <= 0)
            {
                frames = p.FramesPerPacket;                    // lost or undecodable: silence of the same length
                Array.Clear(fbuf, 0, frames * 2);
            }
            else
            {
                for (int i = 0; i < frames * 2; i++) fbuf[i] = pcm[i] / 32768f;
            }
            if (!destination.Write(fbuf, frames, 44100)) { Finish(L.T("raop.sinkClosed")); return 1; }
            return -1;
        }

        int Decode(byte[] payload)
        {
            if (p.AesKey != null) RaopCrypto.DecryptAudio(p.AesKey, p.AesIv, payload, 0, payload.Length);
            if (p.Alac != null) return p.Alac.Decode(payload, 0, payload.Length, pcm);
            int frames = Math.Min(payload.Length / 4, p.FramesPerPacket);
            for (int i = 0; i < frames * 2; i++) pcm[i] = (short)((payload[2 * i] << 8) | payload[2 * i + 1]);
            return frames;
        }

        void Finish(string why)
        {
            if (stop) return;
            try { p.Ended(why); } catch (Exception) { }
        }

        // ---- shutdown -------------------------------------------------------------------------------

        /// <summary>Closes the sockets and stops the threads.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            stop = true;
            foreach (var s in new[] { audio, control, timing })
                try { s?.Close(); } catch (Exception) { }
            kick.Set();
            if (rxThread != null && rxThread != Thread.CurrentThread) rxThread.Join(2000);
            if (playThread != null && playThread != Thread.CurrentThread) playThread.Join(3000);
        }
    }
}
