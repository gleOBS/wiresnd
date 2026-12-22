using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using WireSnd.Core.Inputs;
using WireSnd.Inputs.AirPlay;
using Xunit;

namespace WireSnd.Tests
{
    // ---------------------------------------------------------------------------------------------------
    // fakes
    // ---------------------------------------------------------------------------------------------------

    sealed class APGate : IInputGate
    {
        public volatile bool Allow = true;
        public int Calls;
        public readonly List<string> Seen = new List<string>();
        public event Action Changed;
        public bool IsAllowed(InputService service, InputDevice device)
        {
            Interlocked.Increment(ref Calls);
            lock (Seen) Seen.Add(service + "|" + device.Id + "|" + device.Name);
            return Allow && service == InputService.AirPlay;
        }
        public void Raise() => Changed?.Invoke();
    }

    sealed class APSession : IInputSession
    {
        readonly object lk = new object();
        readonly List<float> samples = new List<float>();
        volatile bool closed;
        public int Flushes;
        public volatile float Volume = -1;
        public volatile string Title;
        public bool Closed => closed;
        public int Frames { get { lock (lk) return samples.Count / 2; } }
        public float[] Snapshot() { lock (lk) return samples.ToArray(); }
        public bool Write(float[] interleavedStereo, int frames, int sampleRate)
        {
            if (closed) return false;
            Assert.Equal(44100, sampleRate);
            lock (lk) for (int i = 0; i < frames * 2; i++) samples.Add(interleavedStereo[i]);
            return true;
        }
        public void Flush() => Interlocked.Increment(ref Flushes);
        public void SetVolume(float gain) => Volume = gain;
        public void SetTitle(string title) => Title = title;
        public void CloseFromSink() => closed = true;
        public void Dispose() => closed = true;
    }

    sealed class APSink : IInputAudioSink
    {
        public volatile bool Refuse;
        public int OpenCalls;
        public readonly List<APSession> Sessions = new List<APSession>();
        public IInputSession Open(InputService service, InputDevice device)
        {
            Interlocked.Increment(ref OpenCalls);
            if (Refuse) return null;
            var s = new APSession();
            lock (Sessions)
            {
                foreach (var p in Sessions) p.CloseFromSink();    // the newest wins
                Sessions.Add(s);
            }
            return s;
        }
        public APSession Last { get { lock (Sessions) return Sessions.Count == 0 ? null : Sessions[Sessions.Count - 1]; } }
    }

    // ---------------------------------------------------------------------------------------------------
    // a tiny ALAC encoder, only for the tests (the decoder is the product)
    // ---------------------------------------------------------------------------------------------------

    sealed class APBits
    {
        readonly List<byte> bytes = new List<byte>();
        int cur, n;
        public void Put(uint value, int bits)
        {
            for (int i = bits - 1; i >= 0; i--)
            {
                cur = (cur << 1) | (int)((value >> i) & 1);
                if (++n == 8) { bytes.Add((byte)cur); cur = 0; n = 0; }
            }
        }
        public byte[] Finish()
        {
            Put(7, 3);                       // end-of-frame element
            while (n != 0) Put(0, 1);
            return bytes.ToArray();
        }
    }

    static class APAlacEncoder
    {
        const int Hist0 = 10, KMod = 14, HistMult = 40, RiceMod = 4, Quant = 9;

        public static byte[] Uncompressed(short[] pcm)
        {
            var w = new APBits();
            w.Put(1, 3); w.Put(0, 4); w.Put(0, 12); w.Put(0, 1); w.Put(0, 2); w.Put(1, 1);
            for (int i = 0; i < pcm.Length; i++) w.Put((ushort)pcm[i], 16);
            return w.Finish();
        }

        /// <param name="coefs">null = no prediction (coefficient count 0)</param>
        public static byte[] Compressed(short[] pcm, int shift = 0, int leftWeight = 0, short[] coefs = null)
        {
            int n = pcm.Length / 2;
            var a = new int[n]; var b = new int[n];
            for (int i = 0; i < n; i++)
            {
                int l = pcm[2 * i], r = pcm[2 * i + 1];
                if (leftWeight == 0) { a[i] = l; b[i] = r; }
                else { int diff = l - r; b[i] = diff; a[i] = r + ((diff * leftWeight) >> shift); }
            }
            var w = new APBits();
            w.Put(1, 3); w.Put(0, 4); w.Put(0, 12); w.Put(0, 1); w.Put(0, 2); w.Put(0, 1);
            w.Put((uint)shift, 8); w.Put((uint)leftWeight, 8);
            int num = coefs == null ? 0 : coefs.Length;
            for (int ch = 0; ch < 2; ch++)
            {
                w.Put(0, 4); w.Put(Quant, 4); w.Put(RiceMod, 3); w.Put((uint)num, 5);
                for (int i = 0; i < num; i++) w.Put((ushort)coefs[i], 16);
            }
            Rice(w, num == 0 ? a : Predict(a, coefs), 17);
            Rice(w, num == 0 ? b : Predict(b, coefs), 17);
            return w.Finish();
        }

        // the sender-side mirror of the adaptive FIR stage: errors that the decoder turns back into s
        static int[] Predict(int[] s, short[] coefInit)
        {
            int n = s.Length, num = coefInit.Length;
            var coef = (short[])coefInit.Clone();
            var err = new int[n];
            err[0] = s[0];
            for (int i = 0; i < num && i + 1 < n; i++) err[i + 1] = s[i + 1] - s[i];
            int bo = 0;
            for (int i = num + 1; i < n; i++)
            {
                int sum = 0;
                for (int j = 0; j < num; j++) sum += (s[bo + num - j] - s[bo]) * coef[j];
                int pred = (((1 << (Quant - 1)) + sum) >> Quant) + s[bo];
                int e = s[i] - pred;
                err[i] = e;
                int ev = e;
                if (ev > 0)
                {
                    int pn = num - 1;
                    while (pn >= 0 && ev > 0)
                    {
                        int val = s[bo] - s[bo + num - pn];
                        int sign = Math.Sign(val);
                        coef[pn] -= (short)sign;
                        val *= sign;
                        ev -= (val >> Quant) * (num - pn);
                        pn--;
                    }
                }
                else if (ev < 0)
                {
                    int pn = num - 1;
                    while (pn >= 0 && ev < 0)
                    {
                        int val = s[bo] - s[bo + num - pn];
                        int sign = -Math.Sign(val);
                        coef[pn] -= (short)sign;
                        val *= sign;
                        ev -= (val >> Quant) * (num - pn);
                        pn--;
                    }
                }
                bo++;
            }
            return err;
        }

        static int Clz(int v)
        {
            uint u = (uint)v;
            if (u == 0) return 32;
            int c = 0;
            while ((u & 0x80000000) == 0) { u <<= 1; c++; }
            return c;
        }

        static void Value(APBits w, int v, int k, int readSampleSize, int mask)
        {
            int m = ((1 << k) - 1) & mask;
            int q = k == 1 ? v : v / m;
            if (q > 8)
            {
                for (int i = 0; i < 9; i++) w.Put(1, 1);
                w.Put((uint)v, readSampleSize);
                return;
            }
            for (int i = 0; i < q; i++) w.Put(1, 1);
            w.Put(0, 1);
            if (k == 1) return;
            int r = v % m;
            if (r > 0) w.Put((uint)(r + 1), k); else w.Put(0, k - 1);
        }

        static void Rice(APBits w, int[] vals, int readSampleSize)
        {
            int history = Hist0, sign = 0;
            int mask = (1 << KMod) - 1;
            for (int i = 0; i < vals.Length; i++)
            {
                int v = vals[i];
                int d = v >= 0 ? 2 * v : -2 * v - 1;
                int k = 31 - KMod - Clz((history >> 9) + 3);
                if (k < 0) k += KMod; else k = KMod;
                Value(w, d - sign, k, readSampleSize, -1);
                sign = 0;
                history += d * HistMult - ((history * HistMult) >> 9);
                if (d > 0xFFFF) history = 0xFFFF;
                if (history < 128 && i + 1 < vals.Length)
                {
                    int run = 0;
                    while (i + 1 + run < vals.Length && vals[i + 1 + run] == 0 && run < 0xFFFF) run++;
                    int k2 = Clz(history) + ((history + 16) / 64) - 24;
                    Value(w, run, k2, 16, mask);
                    i += run;
                    sign = 1;
                    history = 0;
                }
            }
        }
    }

    // ---------------------------------------------------------------------------------------------------
    // a minimal RAOP sender
    // ---------------------------------------------------------------------------------------------------

    sealed class APResponse
    {
        public int Code;
        public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public byte[] Body = Array.Empty<byte>();
        public string H(string n) => Headers.TryGetValue(n, out var v) ? v : null;
    }

    sealed class APClient : IDisposable
    {
        public readonly TcpClient Tcp = new TcpClient();
        public NetworkStream Ns;
        public UdpClient Audio, Control, Timing;
        public int ServerAudio, ServerControl, ServerTiming;
        public byte[] Key, Iv;
        public readonly Dictionary<ushort, byte[]> Sent = new Dictionary<ushort, byte[]>();
        public readonly HashSet<ushort> NeverResend = new HashSet<ushort>();
        public int ResendRequests;
        int cseq;
        volatile bool stop;
        Thread resender;

        public static readonly byte[] IpBytes = { 127, 0, 0, 1 };

        public void Connect(int port)
        {
            Tcp.Connect(IPAddress.Loopback, port);
            Tcp.ReceiveTimeout = 5000;
            Ns = Tcp.GetStream();
        }

        public APResponse Send(string method, string uri, ReadOnlySpan<string> headers = default, byte[] body = null)
        {
            var sb = new StringBuilder();
            sb.Append(method).Append(' ').Append(uri).Append(" RTSP/1.0\r\n");
            sb.Append("CSeq: ").Append(++cseq).Append("\r\n");
            sb.Append("User-Agent: AirPlay/320.20\r\n");
            sb.Append("X-Apple-Client-Name: Test iPhone\r\n");
            foreach (var h in headers) sb.Append(h).Append("\r\n");
            if (body != null) sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            sb.Append("\r\n");
            var head = Encoding.UTF8.GetBytes(sb.ToString());
            Ns.Write(head, 0, head.Length);
            if (body != null) Ns.Write(body, 0, body.Length);
            return ReadResponse();
        }

        public APResponse ReadResponse()
        {
            var buf = new List<byte>();
            int state = 0;
            while (state < 4)
            {
                int b = Ns.ReadByte();
                if (b < 0) throw new System.IO.EndOfStreamException("connection closed");
                buf.Add((byte)b);
                if ((state == 0 || state == 2) && b == '\r') state++;
                else if ((state == 1 || state == 3) && b == '\n') state++;
                else state = b == '\r' ? 1 : 0;
            }
            var lines = Encoding.UTF8.GetString(buf.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            var r = new APResponse { Code = int.Parse(lines[0].Split(' ')[1], CultureInfo.InvariantCulture) };
            for (int i = 1; i < lines.Length; i++)
            {
                int c = lines[i].IndexOf(':');
                r.Headers[lines[i].Substring(0, c).Trim()] = lines[i].Substring(c + 1).Trim();
            }
            if (r.H("Content-Length") != null)
            {
                int len = int.Parse(r.H("Content-Length"), CultureInfo.InvariantCulture);
                r.Body = new byte[len];
                int got = 0;
                while (got < len) { int n = Ns.Read(r.Body, got, len - got); if (n <= 0) throw new System.IO.EndOfStreamException(); got += n; }
            }
            return r;
        }

        public void Announce(bool encrypted, bool alac = true)
        {
            var sb = new StringBuilder();
            sb.Append("v=0\r\no=iTunes 3413821438 0 IN IP4 127.0.0.1\r\ns=iTunes\r\nc=IN IP4 127.0.0.1\r\nt=0 0\r\nm=audio 0 RTP/AVP 96\r\n");
            if (alac)
                sb.Append("a=rtpmap:96 AppleLossless\r\na=fmtp:96 352 0 16 40 10 14 2 255 0 0 44100\r\n");
            else
                sb.Append("a=rtpmap:96 L16/44100/2\r\n");
            if (encrypted)
            {
                Key = new byte[16]; Iv = new byte[16];
                RandomNumberGenerator.Create().GetBytes(Key);
                RandomNumberGenerator.Create().GetBytes(Iv);
                byte[] enc;
                using (var rsa = RSA.Create())
                {
                    rsa.ImportParameters(RaopCrypto.PublicKey);
                    enc = rsa.Encrypt(Key, RSAEncryptionPadding.OaepSHA1);
                }
                sb.Append("a=rsaaeskey:").Append(Convert.ToBase64String(enc).TrimEnd('=')).Append("\r\n");
                sb.Append("a=aesiv:").Append(Convert.ToBase64String(Iv).TrimEnd('=')).Append("\r\n");
            }
            var r = Send("ANNOUNCE", "rtsp://127.0.0.1/1234567890", ["Content-Type: application/sdp"], Encoding.UTF8.GetBytes(sb.ToString()));
            Assert.Equal(200, r.Code);
        }

        public APResponse Setup()
        {
            Audio = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            Control = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            Timing = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            int cp = ((IPEndPoint)Control.Client.LocalEndPoint).Port, tp = ((IPEndPoint)Timing.Client.LocalEndPoint).Port;
            var r = Send("SETUP", "rtsp://127.0.0.1/1234567890", new[]
            {
                "Transport: RTP/AVP/UDP;unicast;interleaved=0-1;mode=record;control_port=" + cp + ";timing_port=" + tp,
            });
            if (r.Code == 200)
            {
                string t = r.H("Transport");
                ServerAudio = Port(t, "server_port"); ServerControl = Port(t, "control_port"); ServerTiming = Port(t, "timing_port");
                resender = new Thread(ResendLoop) { IsBackground = true };
                resender.Start();
            }
            return r;
        }

        static int Port(string h, string name)
        {
            int i = h.IndexOf(name + "=", StringComparison.Ordinal) + name.Length + 1;
            int j = i;
            while (j < h.Length && char.IsDigit(h[j])) j++;
            return int.Parse(h.AsSpan(i, j - i), CultureInfo.InvariantCulture);
        }

        void ResendLoop()
        {
            var ep = new IPEndPoint(IPAddress.Any, 0);
            while (!stop)
            {
                try
                {
                    if (!Control.Client.Poll(50000, SelectMode.SelectRead)) continue;
                    var d = Control.Receive(ref ep);
                    if (d.Length == 8 && (d[1] & 0x7F) == 0x55)
                    {
                        Interlocked.Increment(ref ResendRequests);
                        ushort first = (ushort)((d[4] << 8) | d[5]);
                        int count = (d[6] << 8) | d[7];
                        for (int k = 0; k < count; k++)
                        {
                            ushort s = (ushort)(first + k);
                            byte[] pkt;
                            lock (Sent) if (!Sent.TryGetValue(s, out pkt)) continue;
                            if (NeverResend.Contains(s)) continue;
                            var r = new byte[pkt.Length + 4];
                            r[0] = 0x80; r[1] = 0xD6; r[3] = 1;
                            Buffer.BlockCopy(pkt, 0, r, 4, pkt.Length);
                            Control.Send(r, r.Length, new IPEndPoint(IPAddress.Loopback, ServerControl));
                        }
                    }
                }
                catch (Exception) { if (stop) return; }
            }
        }

        public void Record(ushort seq, uint rtp)
        {
            var r = Send("RECORD", "rtsp://127.0.0.1/1234567890", new[] { "Range: npt=0-", "RTP-Info: seq=" + seq + ";rtptime=" + rtp });
            Assert.Equal(200, r.Code);
        }

        public void SendSync(uint nowTs, uint latencyFrames)
        {
            var p = new byte[20];
            p[0] = 0x90; p[1] = 0xD4; p[2] = 0; p[3] = 4;
            uint ahead = unchecked(nowTs - latencyFrames);
            for (int i = 0; i < 4; i++) { p[4 + i] = (byte)(ahead >> (24 - 8 * i)); p[16 + i] = (byte)(nowTs >> (24 - 8 * i)); }
            Control.Send(p, p.Length, new IPEndPoint(IPAddress.Loopback, ServerControl));
        }

        public byte[] Packet(ushort seq, uint ts, byte[] alacFrame)
        {
            byte[] payload = Key != null ? RaopCrypto.EncryptAudio(Key, Iv, alacFrame) : alacFrame;
            var p = new byte[12 + payload.Length];
            p[0] = 0x80; p[1] = 0x60;
            p[2] = (byte)(seq >> 8); p[3] = (byte)seq;
            for (int i = 0; i < 4; i++) p[4 + i] = (byte)(ts >> (24 - 8 * i));
            p[8] = 0x12; p[9] = 0x34; p[10] = 0x56; p[11] = 0x78;
            Buffer.BlockCopy(payload, 0, p, 12, payload.Length);
            return p;
        }

        public void SendAudio(byte[] packet) =>
            Audio.Send(packet, packet.Length, new IPEndPoint(IPAddress.Loopback, ServerAudio));

        public bool IsClosedByPeer(int waitMs)
        {
            var end = Environment.TickCount + waitMs;
            try
            {
                while (unchecked(end - Environment.TickCount) > 0)
                {
                    if (Tcp.Client.Poll(50000, SelectMode.SelectRead))
                    {
                        if (Tcp.Client.Available == 0) return true;
                        var junk = new byte[Tcp.Client.Available];
                        Tcp.Client.Receive(junk);
                    }
                }
                return false;
            }
            catch (Exception) { return true; }
        }

        public void Dispose()
        {
            stop = true;
            try { Tcp.Close(); } catch (Exception) { }
            try { Audio?.Close(); Control?.Close(); Timing?.Close(); } catch (Exception) { }
            resender?.Join(1000);
        }
    }

    // ---------------------------------------------------------------------------------------------------
    // helpers
    // ---------------------------------------------------------------------------------------------------

    static class APUtil
    {
        public static ReadOnlySpan<int> StereoFormat => [96, 352, 0, 16, 40, 10, 14, 2, 255, 0, 0, 44100];
        public static AlacDecoder CreateStereoDecoder() => new AlacDecoder(StereoFormat.ToArray());

        public static readonly byte[] Mac = { 0x02, 0x11, 0x22, 0x33, 0x44, 0x55 };
        public const string Label = "021122334455@TestSpk";

        public static int FreeUdpPort()
        {
            using (var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0))) return ((IPEndPoint)u.Client.LocalEndPoint).Port;
        }

        public static bool WaitFor(Func<bool> f, int ms)
        {
            var end = Environment.TickCount + ms;
            while (unchecked(end - Environment.TickCount) > 0)
            {
                if (f()) return true;
                Thread.Sleep(10);
            }
            return f();
        }

        /// <summary>A receiver wired to loopback, with its own test mDNS group (a listener socket).</summary>
        public sealed class Rig : IDisposable
        {
            public AirPlayReceiver Rx;
            public UdpClient Listener;
            public int MdnsPort;
            public readonly List<string> Logs = new List<string>();
            public void Dispose()
            {
                Rx?.Dispose();
                Listener?.Close();
            }
        }

        public static Rig NewRig(APGate gate, APSink sink, int standardPort = 5353, Action<AirPlayOptions> tweak = null)
        {
            var rig = new Rig();
            rig.Listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            rig.MdnsPort = FreeUdpPort();
            var o = new AirPlayOptions
            {
                BindAddress = IPAddress.Loopback,
                Mac = Mac,
                Mdns = new MdnsOptions
                {
                    Destination = (IPEndPoint)rig.Listener.Client.LocalEndPoint,
                    BindAddress = IPAddress.Loopback,
                    Port = rig.MdnsPort,
                    StandardPort = standardPort,
                    JoinGroup = false,
                    Interfaces = new List<MdnsInterface> { new MdnsInterface { Address = IPAddress.Loopback } },
                    ProbeCount = 2, ProbeIntervalMs = 60, AnnounceGapMs = 150, ReannounceMs = 60000,
                },
            };
            tweak?.Invoke(o);
            rig.Rx = new AirPlayReceiver("TestSpk", gate, sink, o);
            var logs = rig.Logs;
            rig.Rx.Log += m => { lock (logs) logs.Add(m); };
            return rig;
        }

        public static List<DnsMessage> Drain(UdpClient u, int ms)
        {
            var res = new List<DnsMessage>();
            var end = Environment.TickCount + ms;
            var ep = new IPEndPoint(IPAddress.Any, 0);
            while (unchecked(end - Environment.TickCount) > 0)
            {
                if (!u.Client.Poll(20000, SelectMode.SelectRead)) continue;
                var d = u.Receive(ref ep);
                var m = DnsMessage.Parse(d, d.Length);
                if (m != null) res.Add(m);
            }
            return res;
        }

        public static DnsMessage WaitFor(UdpClient u, Func<DnsMessage, bool> pred, int ms)
        {
            var end = Environment.TickCount + ms;
            var ep = new IPEndPoint(IPAddress.Any, 0);
            while (unchecked(end - Environment.TickCount) > 0)
            {
                if (!u.Client.Poll(20000, SelectMode.SelectRead)) continue;
                var d = u.Receive(ref ep);
                var m = DnsMessage.Parse(d, d.Length);
                if (m != null && pred(m)) return m;
            }
            return null;
        }

        public static IEnumerable<DnsRecord> All(DnsMessage m) => m.Answers.Concat(m.Authority).Concat(m.Additional);

        public static short[] Pcm(int idx)
        {
            var p = new short[352 * 2];
            if (idx % 10 == 5) return p;                 // digital silence: exercises the zero-run coding
            uint x = (uint)(idx * 2654435761u + 12345);
            for (int i = 0; i < 352; i++)
            {
                x = x * 1664525u + 1013904223u;
                int noise = (int)((x >> 16) % 1500) - 750;
                p[2 * i] = (short)(9000 * Math.Sin((idx * 352 + i) * 0.05) + noise);
                p[2 * i + 1] = (short)(7000 * Math.Sin((idx * 352 + i) * 0.031) - noise);
            }
            return p;
        }

        public static byte[] RtspBytes(string s) => Encoding.ASCII.GetBytes(s);

        /// <summary>UDP ports 6000–6999 that some socket listens on right now.</summary>
        public static HashSet<int> Udp6000()
        {
            return new HashSet<int>(IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners()
                .Where(e => e.Port >= 6000 && e.Port <= 6999).Select(e => e.Port));
        }
    }

    // ---------------------------------------------------------------------------------------------------
    // pure-logic tests (no sockets)
    // ---------------------------------------------------------------------------------------------------

    public class AirPlayLogicTests
    {
        [Theory]
        [InlineData(null, 0, 0)]
        [InlineData("a=min-latency:-2\na=max-latency:invalid", 0, 0)]
        [InlineData("a=min-latency:2147483648\na=max-latency:8000", 0, 8000)]
        [InlineData("a=min-latency:259312", 0, 0)]
        [InlineData("a=min-latency:4000\na=max-latency:3000", 0, 0)]
        [InlineData("a=min-latency:4000\na=min-latency:2000\na=max-latency:3000", 2000, 3000)]
        public void OptionalLatencyHintsCannotBlockSync(string text, int min, int max)
        {
            var parsed = SdpInfo.Parse(text);
            Assert.Equal(min, parsed.MinLatency);
            Assert.Equal(max, parsed.MaxLatency);
            var settings = new RaopStreamParams { MinLatency = parsed.MinLatency, MaxLatency = parsed.MaxLatency };
            Assert.Equal((uint)Math.Max(1000, min), RaopStream.SyncLatency(1000, 0, settings));
            Assert.Equal((uint)(max > 0 ? max : 10000), RaopStream.SyncLatency(10000, 0, settings));
        }

        [Theory]
        [InlineData(null, 0, 0)]
        [InlineData("AirPlay/", 0, 0)]
        [InlineData("AirPlay/2147483648", 0, 0)]
        [InlineData("Test AirPlay/353.2", 353, 11025)]
        [InlineData("AirPlay/354", 354, 0)]
        [InlineData("AirPlay/370", 370, 0)]
        [InlineData("AirPlay/371", 371, 11025)]
        public void VersionAndFlagsApplyOneOffsetWithoutWrapping(string agent, int version, uint extra)
        {
            var settings = new RaopStreamParams { AirPlayVersion = RtspRequest.VersionFrom(agent) };
            Assert.Equal(version, settings.AirPlayVersion);
            Assert.Equal(10u + extra, RaopStream.SyncLatency(10, 0, settings));
            Assert.Equal(11035u, RaopStream.SyncLatency(10, 7, settings));
            Assert.Null(RaopStream.SyncLatency(uint.MaxValue, 7, settings));
        }

        [Fact]
        public void Alac_Uncompressed_FramesDecodeExactly()
        {
            var dec = APUtil.CreateStereoDecoder();
            var pcm = new short[704];
            for (int idx = 0; idx < 20; idx++)
            {
                var src = APUtil.Pcm(idx);
                int n = dec.Decode(APAlacEncoder.Uncompressed(src), 0, APAlacEncoder.Uncompressed(src).Length, pcm);
                Assert.Equal(352, n);
                Assert.Equal(src, pcm);
            }
        }

        [Fact]
        public void Alac_Compressed_AllPathsRoundTrip()
        {
            var dec = APUtil.CreateStereoDecoder();
            var pcm = new short[704];
            var variants = new List<Func<short[], byte[]>>
            {
                s => APAlacEncoder.Compressed(s),                                           // no prediction, L/R
                s => APAlacEncoder.Compressed(s, 2, 3),                                     // weighted mid/side
                s => APAlacEncoder.Compressed(s, 0, 0, new short[] { 400, -100, 50, 10 }),  // adaptive FIR, 4 taps
                s => APAlacEncoder.Compressed(s, 1, 1, new short[] { 300, 80, -20, 5, 3, 1, 0, 0 }),
            };
            int vi = 0;
            foreach (var enc in variants)
            {
                vi++;
                for (int idx = 0; idx < 40; idx++)
                {
                    var src = APUtil.Pcm(idx);
                    var frame = enc(src);
                    int n = dec.Decode(frame, 0, frame.Length, pcm);
                    Assert.True(n == 352, "variant " + vi + " frame " + idx + " decoded " + n);
                    Assert.True(src.SequenceEqual(pcm), "variant " + vi + " frame " + idx + " differs");
                }
            }
        }

        [Fact]
        public void Alac_ExtremeSignals_RoundTrip()
        {
            var dec = APUtil.CreateStereoDecoder();
            var pcm = new short[704];
            var full = new short[704];
            for (int i = 0; i < 704; i++) full[i] = (short)((i / 2) % 2 == 0 ? 20000 : -20000);   // loud square wave
            var zeros = new short[704];
            var ramp = new short[704];
            for (int i = 0; i < 704; i++) ramp[i] = (short)((i * 37) % 4000 - 2000);
            var oneSpike = new short[704]; oneSpike[300] = 12000; oneSpike[301] = -12000;           // run, spike, run
            foreach (var src in new[] { full, zeros, ramp, oneSpike })
            {
                var frame = APAlacEncoder.Compressed(src);
                Assert.Equal(352, dec.Decode(frame, 0, frame.Length, pcm));
                Assert.Equal(src, pcm);
                if (ReferenceEquals(src, zeros)) Assert.True(frame.Length < 40, "silence must compress: " + frame.Length);
            }
        }

        [Fact]
        public void Alac_Garbage_NeverThrows()
        {
            var dec = APUtil.CreateStereoDecoder();
            var pcm = new short[704];
            var rnd = new Random(7);
            for (int i = 0; i < 3000; i++)
            {
                var d = new byte[rnd.Next(0, 1500)];
                rnd.NextBytes(d);
                if (d.Length > 0 && i % 2 == 0) d[0] = (byte)((d[0] & 0x1F) | 0x20);   // looks like a stereo element
                dec.Decode(d, 0, d.Length, pcm);
            }
            Assert.Equal(0, dec.Decode(null, 0, 0, pcm));
            Assert.Equal(0, dec.Decode(new byte[1], 0, 1, pcm));
        }

        [Fact]
        public void Alac_RejectsFormatsItCannotPlay()
        {
            Assert.Throws<ArgumentException>(() => new AlacDecoder([96, 352, 0, 24, 40, 10, 14, 2, 255, 0, 0, 44100]));
            Assert.Throws<ArgumentException>(() => new AlacDecoder([96, 352, 0, 16, 40, 10, 14, 1, 255, 0, 0, 44100]));
            Assert.Throws<ArgumentException>("fmtp", () => new AlacDecoder([96, 352, 0, 16]));
        }

        [Fact]
        public void Dns_BuildParse_RoundTripWithCompression()
        {
            string svc = "_raop._tcp.local", inst = DnsMessage.JoinLabels("AABB@My. Room") + "." + svc, host = "WireSnd-AABBCC.local";
            var m = new DnsMessage { Id = 0x1234, Flags = 0x8400 };
            m.Questions.Add(new DnsQuestion { Name = svc, Type = DnsType.Ptr, UnicastResponse = true });
            m.Answers.Add(DnsRecord.MakePtr(svc, inst, 4500));
            m.Answers.Add(DnsRecord.MakeSrv(inst, host, 5123, 120));
            m.Answers.Add(DnsRecord.MakeTxt(inst, AirPlayReceiver.TxtRecords(), 4500));
            m.Additional.Add(DnsRecord.MakeA(host, IPAddress.Parse("192.168.1.7"), 120));
            var bytes = m.Build();

            int naive = 0;
            foreach (var r in m.Answers.Concat(m.Additional)) naive += r.Name.Length + 2;
            Assert.Contains(bytes, b => b == 0xC0 || (b & 0xC0) == 0xC0);        // pointers are used
            var p = DnsMessage.Parse(bytes, bytes.Length);
            Assert.NotNull(p);
            Assert.Equal(0x1234, p.Id);
            Assert.True(p.IsResponse);
            Assert.Single(p.Questions);
            Assert.True(p.Questions[0].UnicastResponse);
            Assert.Equal(DnsType.Ptr, p.Questions[0].Type);
            Assert.True(DnsMessage.NameEquals(p.Questions[0].Name, svc));
            Assert.Equal(3, p.Answers.Count);
            Assert.True(DnsMessage.NameEquals(p.Answers[0].Target, inst));
            Assert.Equal((ushort)5123, p.Answers[1].Port);
            Assert.True(DnsMessage.NameEquals(p.Answers[1].Target, host));
            Assert.True(p.Answers[1].CacheFlush);
            Assert.False(p.Answers[0].CacheFlush);
            Assert.Equal(4500u, p.Answers[0].Ttl);
            Assert.Equal(AirPlayReceiver.TxtRecords().ToList(), DnsMessage.TxtStrings(p.Answers[2].Data));
            Assert.Equal(new byte[] { 192, 168, 1, 7 }, p.Additional[0].Data);
            // the dotted instance label survives (the dot inside the label is escaped)
            Assert.Equal(inst, p.Answers[0].Target);
        }

        [Fact]
        public void Dns_ParsesHandWrittenQuery()
        {
            // a QU query for _raop._tcp.local PTR, as an Apple device sends it
            var q = new List<byte> { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
            foreach (var l in new[] { "_raop", "_tcp", "local" }) { q.Add((byte)l.Length); q.AddRange(Encoding.ASCII.GetBytes(l)); }
            q.Add(0); q.AddRange(new byte[] { 0, 12, 0x80, 1 });
            var m = DnsMessage.Parse(q.ToArray(), q.Count);
            Assert.NotNull(m);
            Assert.False(m.IsResponse);
            Assert.Equal("_raop._tcp.local", m.Questions[0].Name);
            Assert.True(m.Questions[0].UnicastResponse);
            Assert.Equal(DnsType.Ptr, m.Questions[0].Type);
        }

        [Fact]
        public void Dns_MalformedPackets_ReturnNull()
        {
            Assert.Null(DnsMessage.Parse(new byte[5], 5));
            Assert.Null(DnsMessage.Parse(null, 0));
            // a compression pointer that points at itself
            var loop = new byte[] { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0xC0, 12, 0, 1, 0, 1 };
            Assert.Null(DnsMessage.Parse(loop, loop.Length));
            // claims 60000 questions
            var big = new byte[12]; big[4] = 0xEA; big[5] = 0x60;
            Assert.Null(DnsMessage.Parse(big, big.Length));
            // truncated record
            var good = new DnsMessage { Flags = 0x8400 };
            good.Answers.Add(DnsRecord.MakeA("a.local", IPAddress.Loopback, 10));
            var gb = good.Build();
            Assert.Null(DnsMessage.Parse(gb, gb.Length - 2));
            // fuzz: never throws
            var rnd = new Random(3);
            for (int i = 0; i < 3000; i++)
            {
                var b = (byte[])gb.Clone();
                for (int k = 0; k < 4; k++) b[rnd.Next(b.Length)] = (byte)rnd.Next(256);
                DnsMessage.Parse(b, rnd.Next(0, b.Length + 1));
            }
        }

        [Fact]
        public void Sdp_ParsesAnnounce()
        {
            string sdp = "v=0\r\no=iTunes 1 0 IN IP4 10.0.0.2\r\ns=iTunes\r\ni=Phone\r\nc=IN IP4 10.0.0.1\r\nt=0 0\r\nm=audio 0 RTP/AVP 96\r\n"
                + "a=rtpmap:96 AppleLossless\r\na=fmtp:96 352 0 16 40 10 14 2 255 0 0 44100\r\na=rsaaeskey:QUJD\r\na=aesiv:REVG\r\na=min-latency:11025\r\na=max-latency:88200\r\n";
            var s = SdpInfo.Parse(sdp);
            Assert.True(s.IsAlac);
            Assert.False(s.IsL16);
            Assert.Equal(APUtil.StereoFormat, s.Fmtp);
            Assert.Equal("QUJD", s.RsaAesKey);
            Assert.Equal("REVG", s.AesIv);
            Assert.Equal(11025, s.MinLatency);
            Assert.Equal(88200, s.MaxLatency);
            Assert.Equal("Phone", s.ClientName);

            Assert.True(SdpInfo.Parse("a=rtpmap:96 L16/44100/2\n").IsL16);
            Assert.Null(SdpInfo.ParseFmtp("96 352 x 16 40 10 14 2 255 0 0 44100"));
            Assert.Null(SdpInfo.ParseFmtp("96 352"));
            Assert.Null(SdpInfo.Parse("garbage\n\n=\na\n").Fmtp);
        }

        [Fact]
        public void Dmap_ParsesTitleAndArtist()
        {
            var d = Dmap.Build(new KeyValuePair<string, string>("minm", "Песня"), new KeyValuePair<string, string>("asar", "Артист"),
                new KeyValuePair<string, string>("asal", "Альбом"));
            var items = Dmap.ParseStrings(d);
            Assert.Equal("Песня", items["minm"]);
            Assert.Equal("Артист — Песня", Dmap.Title(items));
            Assert.Equal("Песня", Dmap.Title(Dmap.ParseStrings(Dmap.Build(new KeyValuePair<string, string>("minm", "Песня")))));
            Assert.Equal("", Dmap.Title(Dmap.ParseStrings(null)));
            // a length that runs past the data stops the walk without an exception
            var bad = (byte[])d.Clone(); bad[8 + 4 + 3] = 0xFF;
            Dmap.ParseStrings(bad);
            Dmap.ParseStrings(new byte[] { 1, 2, 3 });
        }

        [Fact]
        public void Crypto_KeyAndChallenge()
        {
            // OAEP: what a sender encrypts with the public key, we get back
            var key = new byte[16]; new Random(1).NextBytes(key);
            byte[] enc;
            using (var rsa = RSA.Create()) { rsa.ImportParameters(RaopCrypto.PublicKey); enc = rsa.Encrypt(key, RSAEncryptionPadding.OaepSHA1); }
            Assert.Equal(key, RaopCrypto.DecryptStreamKey(enc));
            Assert.Null(RaopCrypto.DecryptStreamKey(new byte[256]));
            Assert.Null(RaopCrypto.DecryptStreamKey(new byte[10]));

            // the Apple-Response verifies with the public key and carries challenge ‖ address ‖ mac
            var chall = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
            string resp = RaopCrypto.AppleResponse(Convert.ToBase64String(chall).TrimEnd('='), APClient.IpBytes, APUtil.Mac);
            Assert.NotNull(resp);
            Assert.DoesNotContain("=", resp);
            var plain = PublicOp(RaopCrypto.FromBase64Lenient(resp));
            Assert.Equal(0x00, plain[0]); Assert.Equal(0x01, plain[1]);
            int at = 2; while (plain[at] == 0xFF) at++;
            Assert.Equal(0x00, plain[at]);
            var data = plain.Skip(at + 1).ToArray();
            Assert.Equal(32, data.Length);
            Assert.Equal(chall, data.Take(16).ToArray());
            Assert.Equal(APClient.IpBytes, data.Skip(16).Take(4).ToArray());
            Assert.Equal(APUtil.Mac, data.Skip(20).Take(6).ToArray());
            Assert.Null(RaopCrypto.AppleResponse(Convert.ToBase64String(new byte[20]), APClient.IpBytes, APUtil.Mac));   // oversized challenge
            Assert.Null(RaopCrypto.AppleResponse("!!!", APClient.IpBytes, APUtil.Mac));
        }

        static byte[] PublicOp(byte[] sig)
        {
            var k = RaopCrypto.PublicKey;
            var n = new BigInteger(k.Modulus.Reverse().Concat(new byte[] { 0 }).ToArray());
            var e = new BigInteger(k.Exponent.Reverse().Concat(new byte[] { 0 }).ToArray());
            var c = new BigInteger(sig.Reverse().Concat(new byte[] { 0 }).ToArray());
            var raw = BigInteger.ModPow(c, e, n).ToByteArray();
            var res = new byte[k.Modulus.Length];
            for (int i = 0; i < res.Length && i < raw.Length; i++) res[res.Length - 1 - i] = raw[i];
            return res;
        }

        [Fact]
        public void Aes_PayloadRoundTrip_TailStaysPlain()
        {
            var key = new byte[16]; var iv = new byte[16];
            new Random(5).NextBytes(key); new Random(6).NextBytes(iv);
            var data = new byte[100]; new Random(9).NextBytes(data);
            var enc = RaopCrypto.EncryptAudio(key, iv, data);
            Assert.NotEqual(data.Take(96).ToArray(), enc.Take(96).ToArray());
            Assert.Equal(data.Skip(96).ToArray(), enc.Skip(96).ToArray());
            RaopCrypto.DecryptAudio(key, iv, enc, 0, enc.Length);
            Assert.Equal(data, enc);
        }

        [Fact]
        public void Volume_Mapping()
        {
            Assert.Equal(0f, AirPlayReceiver.DbToGain(-144));
            Assert.Equal(1f, AirPlayReceiver.DbToGain(0), 5);
            Assert.Equal(1f, AirPlayReceiver.DbToGain(12), 5);
            Assert.Equal(Math.Pow(10, -15 / 20.0), AirPlayReceiver.DbToGain(-15), 5);
            Assert.Equal(Math.Pow(10, -30 / 20.0), AirPlayReceiver.DbToGain(-30), 5);
            Assert.Equal(0f, AirPlayReceiver.DbToGain(double.NaN));
        }

        [Fact]
        public void RtpInfo_Parsing()
        {
            AirPlayReceiver.ParseRtpInfo("seq=65530;rtptime=4294967000", out int seq, out uint rt, out bool have);
            Assert.Equal(65530, seq); Assert.Equal(4294967000u, rt); Assert.True(have);
            AirPlayReceiver.ParseRtpInfo("rtptime=5", out seq, out rt, out have);
            Assert.Equal(-1, seq); Assert.True(have);
            AirPlayReceiver.ParseRtpInfo("junk", out seq, out rt, out have);
            Assert.False(have);
            AirPlayReceiver.ParseRtpInfo(null, out seq, out rt, out have);
            Assert.False(have);
        }

        [Fact]
        public void Txt_MatchesShairportSyncClassicAirPlay()
        {
            var t = AirPlayReceiver.TxtRecords().ToList();
            foreach (var must in new[] { "tp=TCP,UDP", "vn=65537", "md=0,2", "ss=16", "sr=44100", "da=true", "sv=false", "et=0,1", "ek=1", "cn=0,1", "ch=2", "txtvers=1", "pw=false", "vs=105.1", "sf=0x4" })
                Assert.Contains(must, t);
            Assert.Contains(t, s => s.StartsWith("fv=", StringComparison.Ordinal));
            Assert.Contains(t, s => s.StartsWith("am=", StringComparison.Ordinal));
        }
    }

    // ---------------------------------------------------------------------------------------------------
    // network tests
    // ---------------------------------------------------------------------------------------------------

    [Collection("network")]
    public class AirPlayNetworkTests
    {
        /// <summary>Plays <paramref name="packets"/> packets through the full protocol and returns what the sink got.</summary>
        static void Stream(APClient c, APSession expectSession, int packets, ushort seq0, uint ts0, bool compressed,
            HashSet<int> dropForever, HashSet<int> dropRecoverable, bool swapNeighbours, out List<float[]> expected)
        {
            expected = new List<float[]>();
            var wire = new List<KeyValuePair<int, byte[]>>();
            for (int i = 0; i < packets; i++)
            {
                var pcm = APUtil.Pcm(i);
                var frame = compressed ? APAlacEncoder.Compressed(pcm, 0, 0, i % 3 == 0 ? new short[] { 400, -100, 50, 10 } : null) : APAlacEncoder.Uncompressed(pcm);
                ushort seq = unchecked((ushort)(seq0 + i));
                uint ts = unchecked(ts0 + (uint)(i * 352));
                var pkt = c.Packet(seq, ts, frame);
                lock (c.Sent) c.Sent[seq] = pkt;
                if (dropForever.Contains(i)) c.NeverResend.Add(seq);
                expected.Add(dropForever.Contains(i) ? new float[704] : pcm.Select(s => s / 32768f).ToArray());
                if (dropForever.Contains(i) || dropRecoverable.Contains(i)) continue;
                wire.Add(new KeyValuePair<int, byte[]>(i, pkt));
            }
            if (swapNeighbours)
                for (int i = 0; i + 1 < wire.Count; i += 4) { var t = wire[i]; wire[i] = wire[i + 1]; wire[i + 1] = t; }
            c.SendSync(ts0, 4410);                          // 0.1 s latency
            foreach (var w in wire)
            {
                c.SendAudio(w.Value);
                if (w.Key % 8 == 0) Thread.Sleep(1);
            }
        }

        /// <summary>
        /// The receiver drops sound that is more than half a second late, so a machine that freezes for that long makes the
        /// session shorter by design. Only then the session is played again; a short session without a freeze is a failure.
        /// </summary>
        static void RunFullSession(bool encrypted, bool compressed)
        {
            for (int attempt = 1; ; attempt++)
                using (var stall = new StallWatch())
                    if (PlayFullSession(encrypted, compressed, stall, attempt < 4)) return;
        }

        /// <summary>The longest time for which this process did not run.</summary>
        sealed class StallWatch : IDisposable
        {
            readonly Thread thread;
            volatile bool stop;
            long longest;

            public StallWatch()
            {
                thread = new Thread(Watch) { IsBackground = true, Name = "stall watch" };
                thread.Start();
            }

            public long LongestMs => Interlocked.Read(ref longest);

            void Watch()
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                for (long last = 0; !stop;)
                {
                    Thread.Sleep(5);
                    long now = clock.ElapsedMilliseconds;
                    if (now - last > longest) Interlocked.Exchange(ref longest, now - last);
                    last = now;
                }
            }

            public void Dispose() { stop = true; thread.Join(); }
        }

        /// <summary>False when the machine froze during the session and it may be played again.</summary>
        static bool PlayFullSession(bool encrypted, bool compressed, StallWatch stall, bool mayRepeat)
        {
            var gate = new APGate(); var sink = new APSink();
            using (var rig = APUtil.NewRig(gate, sink))
            {
                rig.Rx.Start();
                using (var c = new APClient())
                {
                    c.Connect(rig.Rx.RtspPort);
                    var o = c.Send("OPTIONS", "*", new[] { "Apple-Challenge: " + Convert.ToBase64String(new byte[16]).TrimEnd('=') });
                    Assert.Equal(200, o.Code);
                    Assert.NotNull(o.H("Apple-Response"));
                    Assert.Equal("AirTunes/105.1", o.H("Server"));
                    Assert.Contains("RECORD", o.H("Public"));
                    c.Announce(encrypted);
                    var su = c.Setup();
                    Assert.Equal(200, su.Code);
                    Assert.Equal("1", su.H("Session"));
                    Assert.InRange(c.ServerAudio, 6000, 6999);
                    ushort seq0 = 65480;                    // the sequence number wraps during the test
                    uint ts0 = 0xFFFFE000;                  // … and so does the timestamp
                    c.Record(seq0, ts0);
                    const int N = 280;                      // 2.2 s
                    var lost = new HashSet<int> { 40, 41, 150, 230 };
                    var rec = new HashSet<int> { 20, 21, 90, 120, 200 };
                    Stream(c, sink.Last, N, seq0, ts0, compressed, lost, rec, true, out var expected);
                    var ses = sink.Last;
                    Assert.NotNull(ses);
                    bool complete = APUtil.WaitFor(() => ses.Frames >= N * 352, 8000);
                    if (!complete && mayRepeat && stall.LongestMs >= 400) return false;
                    Assert.True(complete, "frames received: " + ses.Frames + ", longest freeze " + stall.LongestMs + " ms");
                    var got = ses.Snapshot();
                    for (int i = 0; i < N; i++)
                    {
                        var slice = new float[704];
                        Array.Copy(got, i * 704, slice, 0, 704);
                        Assert.True(expected[i].SequenceEqual(slice), "packet " + i + (lost.Contains(i) ? " (lost: must be silence)" : rec.Contains(i) ? " (recovered)" : ""));
                    }
                    Assert.True(c.ResendRequests > 0, "no retransmission requests seen");
                    Assert.Equal(200, c.Send("TEARDOWN", "rtsp://127.0.0.1/1234567890").Code);
                    Assert.True(APUtil.WaitFor(() => ses.Closed, 2000));
                }
            }
            return true;
        }

        [Fact]
        public void FullSession_Encrypted_UncompressedFrames_LossAndReorder() => RunFullSession(true, false);

        [Fact]
        public void FullSession_Plain_CompressedFrames_LossAndReorder() => RunFullSession(false, true);

        [Fact]
        public void FullSession_Encrypted_CompressedFrames() => RunFullSession(true, true);

        [Fact]
        public void L16Stream_WithoutSync_PlaysAfterDefaultLatencyFallback()
        {
            var gate = new APGate(); var sink = new APSink();
            using (var rig = APUtil.NewRig(gate, sink))
            {
                rig.Rx.Start();
                using (var c = new APClient())
                {
                    c.Connect(rig.Rx.RtspPort);
                    c.Announce(false, alac: false);
                    Assert.Equal(200, c.Setup().Code);
                    c.Record(10, 1000);
                    var pcm = APUtil.Pcm(1);
                    var raw = new byte[1408];
                    for (int i = 0; i < 704; i++) { raw[2 * i] = (byte)(pcm[i] >> 8); raw[2 * i + 1] = (byte)pcm[i]; }
                    for (int i = 0; i < 10; i++) c.SendAudio(c.Packet((ushort)(10 + i), (uint)(1000 + i * 352), raw));
                    var ses = sink.Last;
                    // no sync: the receiver waits 0.5 s, then plays with the default 2 s latency
                    Assert.False(APUtil.WaitFor(() => ses.Frames > 0, 1200));
                    Assert.True(APUtil.WaitFor(() => ses.Frames >= 3520, 4000), "frames " + ses.Frames);
                    var got = ses.Snapshot();
                    Assert.Equal(pcm.Select(s => s / 32768f).ToArray(), got.Take(704).ToArray());
                }
            }
        }

        [Fact]
        public void Gate_Denies_NoResponse_NoSink_NoUdpPorts()
        {
            var gate = new APGate { Allow = false }; var sink = new APSink();
            using (var rig = APUtil.NewRig(gate, sink))
            {
                rig.Rx.Start();
                var before = APUtil.Udp6000();
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    using (var c = new APClient())
                    {
                        c.Connect(rig.Rx.RtspPort);
                        var req = Encoding.ASCII.GetBytes("OPTIONS * RTSP/1.0\r\nCSeq: 1\r\nApple-Challenge: AAAAAAAAAAAAAAAAAAAAAA\r\n\r\n");
                        try { c.Ns.Write(req, 0, req.Length); } catch (Exception) { }
                        // the only acceptable outcome is a closed connection with not one byte of answer
                        int total = 0;
                        var end = Environment.TickCount + 3000;
                        bool closed = false;
                        var buf = new byte[256];
                        while (unchecked(end - Environment.TickCount) > 0)
                        {
                            try
                            {
                                if (!c.Tcp.Client.Poll(100000, SelectMode.SelectRead)) continue;
                                int n = c.Ns.Read(buf, 0, buf.Length);
                                if (n <= 0) { closed = true; break; }
                                total += n;
                            }
                            catch (Exception) { closed = true; break; }
                        }
                        Assert.True(closed, "connection must be closed");
                        Assert.Equal(0, total);
                    }
                }
                Assert.Equal(0, sink.OpenCalls);
                Assert.True(gate.Calls >= 3);
                Assert.Equal(before, APUtil.Udp6000());
                lock (gate.Seen) Assert.All(gate.Seen, s => Assert.StartsWith("AirPlay|ip:127.0.0.1", s));
            }
        }

        [Fact]
        public void Gate_RefusesLaterRequest_WhenNameRefinesIdentity()
        {
            // allowed at connect time, refused as soon as the gate says no for the next request
            var gate = new APGate(); var sink = new APSink();
            using (var rig = APUtil.NewRig(gate, sink))
            {
                rig.Rx.Start();
                using (var c = new APClient())
                {
                    c.Connect(rig.Rx.RtspPort);
                    Assert.Equal(200, c.Send("OPTIONS", "*").Code);
                    lock (gate.Seen) Assert.Contains(gate.Seen, s => s.EndsWith("|Test iPhone", StringComparison.Ordinal));    // the second check carried the real name
                    gate.Allow = false;
                    Assert.ThrowsAny<Exception>(() => c.Send("OPTIONS", "*"));
                }
            }
        }

        [Fact]
        public void Revocation_DuringPlayback_CutsEverythingWithinOneSecond()
        {
            var gate = new APGate(); var sink = new APSink();
            using (var rig = APUtil.NewRig(gate, sink))
            {
                rig.Rx.Start();
                using (var c = new APClient())
                {
                    c.Connect(rig.Rx.RtspPort);
                    c.Announce(false);
                    Assert.Equal(200, c.Setup().Code);
                    c.Record(1, 0);
                    int audioPort = c.ServerAudio;
                    Assert.Contains(audioPort, APUtil.Udp6000());
                    c.SendSync(0, 4410);
                    for (int i = 0; i < 100; i++) c.SendAudio(c.Packet((ushort)(1 + i), (uint)(i * 352), APAlacEncoder.Uncompressed(APUtil.Pcm(i))));
                    var ses = sink.Last;
                    Assert.True(APUtil.WaitFor(() => ses.Frames > 3000, 4000), "no audio before the revocation");
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    gate.Allow = false;
                    gate.Raise();
                    Assert.True(APUtil.WaitFor(() => ses.Closed, 1000), "session not closed");
                    Assert.True(c.IsClosedByPeer(1000), "TCP not closed");
                    Assert.True(APUtil.WaitFor(() => !APUtil.Udp6000().Contains(audioPort), 1000), "UDP port still open");
                    Assert.True(sw.ElapsedMilliseconds <= 1000, "took " + sw.ElapsedMilliseconds + " ms");
                    int frames = ses.Frames;
                    Thread.Sleep(300);
                    Assert.Equal(frames, ses.Frames);        // not one more sample after the cut
                }
            }
        }

        [Fact]
        public void SinkRefuses_ClientGetsErrorAndNoPortsOpen()
        {
            var gate = new APGate(); var sink = new APSink { Refuse = true };
            using (var rig = APUtil.NewRig(gate, sink))
            {
                rig.Rx.Start();
                var before = APUtil.Udp6000();
                using (var c = new APClient())
                {
                    c.Connect(rig.Rx.RtspPort);
                    var sdp = "v=0\r\nm=audio 0 RTP/AVP 96\r\na=rtpmap:96 AppleLossless\r\na=fmtp:96 352 0 16 40 10 14 2 255 0 0 44100\r\n";
                    var r = c.Send("ANNOUNCE", "rtsp://x/1", ["Content-Type: application/sdp"], Encoding.ASCII.GetBytes(sdp));
                    Assert.Equal(453, r.Code);
                    Assert.True(c.IsClosedByPeer(2000));
                    Assert.Equal(1, sink.OpenCalls);
                }
                Assert.Equal(before, APUtil.Udp6000());
            }
        }

        [Fact]
        public void SetupWithoutAnnounce_IsRefused_AndNoPortsOpen()
        {
            var gate = new APGate(); var sink = new APSink();
            using (var rig = APUtil.NewRig(gate, sink))
            {
                rig.Rx.Start();
                var before = APUtil.Udp6000();
                using (var c = new APClient())
                {
                    c.Connect(rig.Rx.RtspPort);
                    Assert.Equal(455, c.Setup().Code);
                    Assert.Equal(455, c.Send("RECORD", "rtsp://x/1").Code);
                    Assert.Equal(501, c.Send("POST", "/pair-setup").Code);
                    Assert.Equal(501, c.Send("GET", "/info").Code);
                    Assert.Equal(0, sink.OpenCalls);
                }
                Assert.Equal(before, APUtil.Udp6000());
            }
        }

        [Fact]
        public void SessionClosedBySink_DisconnectsClient()
        {
            var gate = new APGate(); var sink = new APSink();
            using (var rig = APUtil.NewRig(gate, sink))
            {
                rig.Rx.Start();
                using (var c = new APClient())
                {
                    c.Connect(rig.Rx.RtspPort);
                    c.Announce(false);
                    Assert.Equal(200, c.Setup().Code);
                    c.Record(1, 0);
                    c.SendSync(0, 4410);
                    for (int i = 0; i < 40; i++) c.SendAudio(c.Packet((ushort)(1 + i), (uint)(i * 352), APAlacEncoder.Uncompressed(APUtil.Pcm(i))));
                    var ses = sink.Last;
                    Assert.True(APUtil.WaitFor(() => ses.Frames > 0, 3000));
                    ses.CloseFromSink();                     // Write now returns false
                    Assert.True(c.IsClosedByPeer(2000));
                }
            }
        }

        [Fact]
        public void SecondClient_DisplacesFirst()
        {
            var gate = new APGate(); var sink = new APSink();
            using (var rig = APUtil.NewRig(gate, sink))
            {
                rig.Rx.Start();
                using (var a = new APClient())
                using (var b = new APClient())
                {
                    a.Connect(rig.Rx.RtspPort);
                    a.Announce(false);
                    Assert.Equal(200, a.Setup().Code);
                    var sa = sink.Last;
                    b.Connect(rig.Rx.RtspPort);
                    b.Announce(false);
                    Assert.Equal(200, b.Setup().Code);
                    var sb = sink.Last;
                    Assert.NotSame(sa, sb);
                    Assert.True(sa.Closed);
                    Assert.True(a.IsClosedByPeer(2000), "the first connection must be dropped");
                    Assert.False(sb.Closed);
                    Assert.Equal(200, b.Send("OPTIONS", "*").Code);
                }
            }
        }

        [Theory]
        [InlineData("seq=0;rtptime=1000")]
        [InlineData("seq=0")]
        [InlineData("rtptime=1000")]
        public void LatePacketBeforeFlushCannotReplaceTheFirstPacketAfterSequenceWrap(string boundary)
        {
            var sink = new APSink();
            using var rig = APUtil.NewRig(new APGate(), sink);
            rig.Rx.Start();
            using var c = new APClient();
            c.Connect(rig.Rx.RtspPort);
            c.Announce(false);
            Assert.Equal(200, c.Setup().Code);
            c.Record(65534, 296);
            var flush = c.Send("FLUSH", "rtsp://x/1", new[] { "RTP-Info: " + boundary });
            Assert.Equal(200, flush.Code);
            var fresh = APUtil.Pcm(2);
            c.SendAudio(c.Packet(0, 1000, APAlacEncoder.Uncompressed(fresh)));
            c.SendAudio(c.Packet(65535, 648, APAlacEncoder.Uncompressed(APUtil.Pcm(1))));
            c.SendSync(1000, 4410);
            Assert.True(APUtil.WaitFor(() => sink.Last.Frames >= 352, 3000));
            Assert.True(fresh.Select(s => s / 32768f).SequenceEqual(sink.Last.Snapshot().Take(704)));
        }

        [Fact]
        public void ReorderedFirstPacketsSurviveFlushWithoutAnExplicitBoundary()
        {
            var sink = new APSink();
            using var rig = APUtil.NewRig(new APGate(), sink);
            rig.Rx.Start();
            using var c = new APClient();
            c.Connect(rig.Rx.RtspPort);
            c.Announce(false);
            Assert.Equal(200, c.Setup().Code);
            c.Record(5, 100);
            Assert.Equal(200, c.Send("FLUSH", "rtsp://x/1").Code);
            var first = APUtil.Pcm(1);
            var second = APUtil.Pcm(2);
            c.SendAudio(c.Packet(0, 1000, APAlacEncoder.Uncompressed(second)));
            c.SendAudio(c.Packet(65535, 648, APAlacEncoder.Uncompressed(first)));
            c.SendSync(648, 4410);
            Assert.True(APUtil.WaitFor(() => sink.Last.Frames >= 704, 3000));
            Assert.True(first.Concat(second).Select(s => s / 32768f).SequenceEqual(sink.Last.Snapshot()));
        }

        [Fact]
        public void Parameters_Volume_Metadata_Flush_Get()
        {
            var gate = new APGate(); var sink = new APSink();
            using (var rig = APUtil.NewRig(gate, sink))
            {
                rig.Rx.Start();
                using (var c = new APClient())
                {
                    c.Connect(rig.Rx.RtspPort);
                    c.Announce(false);
                    Assert.Equal(200, c.Setup().Code);
                    c.Record(5, 5000);
                    var ses = sink.Last;
                    Assert.Equal(200, c.Send("SET_PARAMETER", "rtsp://x/1", ["Content-Type: text/parameters"], APUtil.RtspBytes("volume: -15.000000\r\n")).Code);
                    Assert.Equal((float)Math.Pow(10, -15 / 20.0), ses.Volume, 4);
                    c.Send("SET_PARAMETER", "rtsp://x/1", ["Content-Type: text/parameters"], APUtil.RtspBytes("volume: -144.000000\r\n"));
                    Assert.Equal(0f, ses.Volume);
                    var g = c.Send("GET_PARAMETER", "rtsp://x/1", ["Content-Type: text/parameters"], APUtil.RtspBytes("volume\r\n"));
                    Assert.Equal(200, g.Code);
                    Assert.StartsWith("volume: -144.0", Encoding.ASCII.GetString(g.Body));
                    c.Send("SET_PARAMETER", "rtsp://x/1", ["Content-Type: text/parameters"], APUtil.RtspBytes("progress: 1/2/3\r\n"));
                    var dmap = Dmap.Build(new KeyValuePair<string, string>("minm", "Название"), new KeyValuePair<string, string>("asar", "Исполнитель"));
                    Assert.Equal(200, c.Send("SET_PARAMETER", "rtsp://x/1", ["Content-Type: application/x-dmap-tagged", "RTP-Info: rtptime=1"], dmap).Code);
                    Assert.Equal("Исполнитель — Название", ses.Title);
                    Assert.Equal(200, c.Send("SET_PARAMETER", "rtsp://x/1", ["Content-Type: image/jpeg"], new byte[] { 0xFF, 0xD8, 1, 2 }).Code);
                    int before = ses.Flushes;
                    var f = c.Send("FLUSH", "rtsp://x/1", ["RTP-Info: seq=100;rtptime=999"]);
                    Assert.Equal(200, f.Code);
                    Assert.Equal("rtptime=999", f.H("RTP-Info"));
                    Assert.Equal(before + 1, ses.Flushes);
                }
            }
        }

        [Fact]
        public void Garbage_Oversize_TooManyConnections_Idle_ReceiverSurvives()
        {
            var gate = new APGate(); var sink = new APSink();
            using (var rig = APUtil.NewRig(gate, sink, tweak: o => { o.MaxConnections = 4; o.IdleSecondsBeforeAnnounce = 1; }))
            {
                rig.Rx.Start();
                // binary rubbish
                using (var c = new APClient())
                {
                    c.Connect(rig.Rx.RtspPort);
                    var junk = new byte[3000]; new Random(2).NextBytes(junk);
                    try { c.Ns.Write(junk, 0, junk.Length); } catch (Exception) { }
                    Assert.True(c.IsClosedByPeer(3000));
                }
                // endless header
                using (var c = new APClient())
                {
                    c.Connect(rig.Rx.RtspPort);
                    var big = Encoding.ASCII.GetBytes("OPTIONS * RTSP/1.0\r\nX: " + new string('a', 40000) + "\r\n\r\n");
                    try { c.Ns.Write(big, 0, big.Length); } catch (Exception) { }
                    Assert.True(c.IsClosedByPeer(3000));
                }
                // a body that claims to be huge
                using (var c = new APClient())
                {
                    c.Connect(rig.Rx.RtspPort);
                    var h = Encoding.ASCII.GetBytes("ANNOUNCE rtsp://x/1 RTSP/1.0\r\nCSeq: 1\r\nContent-Length: 999999999\r\n\r\n");
                    try { c.Ns.Write(h, 0, h.Length); } catch (Exception) { }
                    Assert.True(c.IsClosedByPeer(3000));
                }
                // idle connections: the limit holds, then the idle timeout frees them
                var idle = new List<TcpClient>();
                try
                {
                    for (int i = 0; i < 12; i++)
                    {
                        var t = new TcpClient(); t.Connect(IPAddress.Loopback, rig.Rx.RtspPort); idle.Add(t);
                    }
                    Thread.Sleep(300);
                    int open = idle.Count(t => !(t.Client.Poll(0, SelectMode.SelectRead) && t.Client.Available == 0));
                    Assert.True(open <= 4, "connections kept open: " + open);
                    Assert.True(APUtil.WaitFor(() => idle.All(t => t.Client.Poll(0, SelectMode.SelectRead) && t.Client.Available == 0), 4000), "idle timeout did not fire");
                }
                finally { foreach (var t in idle) t.Close(); }
                // and it still works
                using (var c = new APClient())
                {
                    c.Connect(rig.Rx.RtspPort);
                    Assert.Equal(200, c.Send("OPTIONS", "*").Code);
                }
            }
        }

        [Fact]
        public void UdpFromStranger_IsIgnored_SenderIsPlayed()
        {
            var gate = new APGate(); var sink = new APSink();
            using (var rig = APUtil.NewRig(gate, sink))
            {
                rig.Rx.Start();
                using (var c = new APClient())
                {
                    c.Connect(rig.Rx.RtspPort);
                    c.Announce(false);
                    Assert.Equal(200, c.Setup().Code);
                    c.Record(1, 0);
                    var pkt = c.Packet(1, 0, APAlacEncoder.Uncompressed(APUtil.Pcm(1)));
                    var sync = new byte[20]; sync[0] = 0x90; sync[1] = 0xD4;
                    // 127.0.0.2 is not the address the RTSP connection came from
                    using (var u = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0)))
                    {
                        for (int i = 0; i < 30; i++)
                        {
                            u.Send(sync, sync.Length, new IPEndPoint(IPAddress.Loopback, c.ServerControl));
                            u.Send(pkt, pkt.Length, new IPEndPoint(IPAddress.Loopback, c.ServerAudio));
                        }
                    }
                    Thread.Sleep(1500);
                    Assert.Equal(0, sink.Last.Frames);
                    // the real sender is still served
                    c.SendSync(0, 4410);
                    c.SendAudio(pkt);
                    Assert.True(APUtil.WaitFor(() => sink.Last.Frames >= 352, 3000));
                }
            }
        }
    }

    [Collection("network")]
    public class AirPlayDiscoveryTests
    {
        static DnsRecord First(DnsMessage m, ushort type) => APUtil.All(m).FirstOrDefault(r => r.Type == type);

        [Fact]
        public void NothingBeforeStart_AnnouncementsAfter_GoodbyeAndClosedPortAfterDispose()
        {
            var gate = new APGate(); var sink = new APSink();
            using (var rig = APUtil.NewRig(gate, sink))
            {
                Assert.Empty(APUtil.Drain(rig.Listener, 500));             // constructed, not started: silence
                // and the mDNS port is not even open
                Assert.DoesNotContain(rig.MdnsPort, IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners().Select(e => e.Port));

                rig.Rx.Start();
                int port = rig.Rx.RtspPort;
                Assert.InRange(port, 5000, 5999);
                var ann = APUtil.WaitFor(rig.Listener, m => m.IsResponse && m.Answers.Any(r => r.Type == DnsType.Ptr && DnsMessage.NameEquals(r.Name, "_raop._tcp.local") && r.Ttl > 0), 5000);
                Assert.NotNull(ann);
                var ptr = ann.Answers.First(r => r.Type == DnsType.Ptr && DnsMessage.NameEquals(r.Name, "_raop._tcp.local"));
                string inst = DnsMessage.JoinLabels(APUtil.Label) + "._raop._tcp.local";
                Assert.True(DnsMessage.NameEquals(ptr.Target, inst), ptr.Target);
                var srv = First(ann, DnsType.Srv);
                Assert.NotNull(srv);
                Assert.Equal((ushort)port, srv.Port);
                Assert.True(DnsMessage.NameEquals(srv.Name, inst));
                Assert.StartsWith("WireSnd-", srv.Target);
                Assert.EndsWith(".local", srv.Target);
                var txt = DnsMessage.TxtStrings(First(ann, DnsType.Txt).Data);
                Assert.Equal(AirPlayReceiver.TxtRecords().ToList(), txt);
                var a = First(ann, DnsType.A);
                Assert.NotNull(a);
                Assert.Equal(IPAddress.Loopback.GetAddressBytes(), a.Data);

                // the service is really there
                using (var t = new TcpClient()) { t.Connect(IPAddress.Loopback, port); }

                rig.Rx.Dispose();
                var bye = APUtil.WaitFor(rig.Listener, m => m.IsResponse && m.Answers.Any(r => r.Type == DnsType.Ptr && r.Ttl == 0), 3000);
                Assert.NotNull(bye);
                Assert.Contains(bye.Answers, r => r.Type == DnsType.Srv && r.Ttl == 0);
                Assert.Contains(bye.Answers, r => r.Type == DnsType.Txt && r.Ttl == 0);

                using (var t = new TcpClient())
                    Assert.ThrowsAny<SocketException>(() => t.Connect(IPAddress.Loopback, port));
                Assert.DoesNotContain(rig.MdnsPort, IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners().Select(e => e.Port));
                // after the goodbye: silence
                var late = APUtil.Drain(rig.Listener, 700).Where(m => m.Answers.Any(r => r.Ttl > 0)).ToList();
                Assert.Empty(late);
            }
        }

        [Fact]
        public void NoGoodbye_IfNeverStarted_AndStartOnlyOnce()
        {
            var gate = new APGate(); var sink = new APSink();
            using (var rig = APUtil.NewRig(gate, sink))
            {
                rig.Rx.Dispose();
                Assert.Empty(APUtil.Drain(rig.Listener, 300));
                Assert.Throws<InvalidOperationException>(() => rig.Rx.Start());
            }
        }

        [Fact]
        public void AnswersQueries_UnicastBit_Multicast_Legacy_KnownAnswers()
        {
            var gate = new APGate(); var sink = new APSink();
            using (var asker = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            using (var legacy = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                int askerPort = ((IPEndPoint)asker.Client.LocalEndPoint).Port;
                using (var rig = APUtil.NewRig(gate, sink, askerPort))          // "5353" is the asker's port
                {
                    rig.Rx.Start();
                    Assert.NotNull(APUtil.WaitFor(rig.Listener, m => m.IsResponse && m.Answers.Count > 0, 5000));
                    Thread.Sleep(400);                                          // let the announcements finish
                    APUtil.Drain(rig.Listener, 100);
                    var target = new IPEndPoint(IPAddress.Loopback, rig.MdnsPort);
                    string svc = "_raop._tcp.local";
                    string inst = DnsMessage.JoinLabels(APUtil.Label) + "." + svc;

                    DnsMessage Ask(string name, ushort type, bool qu, params DnsRecord[] known)
                    {
                        var q = new DnsMessage();
                        q.Questions.Add(new DnsQuestion { Name = name, Type = type, UnicastResponse = qu });
                        q.Answers.AddRange(known);
                        return q;
                    }

                    // 1. QU bit: the answer comes back to the asker, not to the group
                    var q1 = Ask(svc, DnsType.Ptr, true).Build();
                    asker.Send(q1, q1.Length, target);
                    var r1 = APUtil.WaitFor(asker, m => m.IsResponse, 2000);
                    Assert.NotNull(r1);
                    Assert.Contains(r1.Answers, r => r.Type == DnsType.Ptr && DnsMessage.NameEquals(r.Target, inst));
                    Assert.NotNull(First(r1, DnsType.Srv));        // additional records come along
                    Assert.NotNull(First(r1, DnsType.Txt));
                    Assert.NotNull(First(r1, DnsType.A));

                    // 2. no QU bit: the answer goes to the multicast group (our listener), not to the asker
                    var q2 = Ask(svc, DnsType.Ptr, false).Build();
                    asker.Send(q2, q2.Length, target);
                    Assert.NotNull(APUtil.WaitFor(rig.Listener, m => m.IsResponse && m.Answers.Any(r => r.Type == DnsType.Ptr), 2000));
                    Assert.Empty(APUtil.Drain(asker, 300));

                    // 3. known-answer suppression: the asker already has the PTR with a fresh TTL
                    APUtil.Drain(rig.Listener, 100);
                    var known = DnsRecord.MakePtr(svc, inst, 4500);
                    var q3 = Ask(svc, DnsType.Ptr, true, known).Build();
                    asker.Send(q3, q3.Length, target);
                    Assert.Empty(APUtil.Drain(asker, 500));
                    Assert.Empty(APUtil.Drain(rig.Listener, 100));
                    // … but a stale known answer (less than half the TTL left) does not suppress
                    var q3b = Ask(svc, DnsType.Ptr, true, DnsRecord.MakePtr(svc, inst, 100)).Build();
                    asker.Send(q3b, q3b.Length, target);
                    Assert.NotNull(APUtil.WaitFor(asker, m => m.IsResponse, 2000));

                    // 4. legacy unicast query (source port is not the mDNS port): ID echoed, question repeated, small TTL
                    var lq = Ask(inst, DnsType.Any, false); lq.Id = 0x4321;
                    var lb = lq.Build();
                    legacy.Send(lb, lb.Length, target);
                    var r4 = APUtil.WaitFor(legacy, m => m.IsResponse, 2000);
                    Assert.NotNull(r4);
                    Assert.Equal(0x4321, r4.Id);
                    Assert.Single(r4.Questions);
                    Assert.NotNull(First(r4, DnsType.Srv)); Assert.NotNull(First(r4, DnsType.Txt));
                    Assert.All(APUtil.All(r4), r => Assert.True(r.Ttl <= 10 && !r.CacheFlush));

                    // 5. service enumeration
                    var q5 = Ask("_services._dns-sd._udp.local", DnsType.Ptr, true).Build();
                    asker.Send(q5, q5.Length, target);
                    var r5 = APUtil.WaitFor(asker, m => m.IsResponse, 2000);
                    Assert.NotNull(r5);
                    Assert.Contains(r5.Answers, r => r.Type == DnsType.Ptr && DnsMessage.NameEquals(r.Target, svc));

                    // 6. a question about something else gets no answer; a response from somebody else gets none either
                    var q6 = Ask("_http._tcp.local", DnsType.Ptr, true).Build();
                    asker.Send(q6, q6.Length, target);
                    Assert.Empty(APUtil.Drain(asker, 400));
                    var rsp = new DnsMessage { Flags = 0x8400 };
                    rsp.Answers.Add(DnsRecord.MakePtr(svc, "Other._raop._tcp.local", 4500));
                    var rb = rsp.Build();
                    asker.Send(rb, rb.Length, target);
                    Assert.Empty(APUtil.Drain(asker, 300));
                    asker.Send(new byte[] { 1, 2, 3 }, 3, target);               // junk does not kill the responder
                    asker.Send(q1, q1.Length, target);
                    Assert.NotNull(APUtil.WaitFor(asker, m => m.IsResponse, 2000));
                }
            }
        }

        [Fact]
        public void NameConflict_AddsSuffix_AndLogs()
        {
            var gate = new APGate(); var sink = new APSink();
            using (var rig = APUtil.NewRig(gate, sink))
            using (var rival = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                rig.Rx.Start();
                string inst = DnsMessage.JoinLabels(APUtil.Label) + "._raop._tcp.local";
                // somebody else answers for our instance name with another host and port
                var m = new DnsMessage { Flags = 0x8400 };
                m.Answers.Add(DnsRecord.MakeSrv(inst, "rival.local", 7000, 120));
                var b = m.Build();
                rival.Send(b, b.Length, new IPEndPoint(IPAddress.Loopback, rig.MdnsPort));

                string want = DnsMessage.JoinLabels(APUtil.Label + " (2)") + "._raop._tcp.local";
                var ann = APUtil.WaitFor(rig.Listener, x => x.IsResponse && x.Answers.Any(r => r.Type == DnsType.Ptr && r.Ttl > 0 && DnsMessage.NameEquals(r.Target, want)), 6000);
                Assert.NotNull(ann);
                lock (rig.Logs) Assert.Contains(rig.Logs, l => l.Contains("(2)"));
            }
        }

        [Fact]
        public void LongSpeakerNameIsNotCutInsideACharacter()
        {
            // 37 one-byte characters and a four-byte one: one byte over the 63 of a DNS label
            using var mdns = new MdnsResponder("_raop._tcp.local", "021122334455@", new string('a', 47) + "\U0001F3B5", "h.local", 5000,
                Array.Empty<string>(), new MdnsOptions { Interfaces = new List<MdnsInterface>() }, null);
            string label = mdns.InstanceLabel;
            Assert.Equal(label, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(label)));
            Assert.Equal("021122334455@" + new string('a', 47), label);
        }
    }

    // ---------------------------------------------------------------------------------------------------
    // hardening: what the sender may say and from where it may say it
    // ---------------------------------------------------------------------------------------------------

    [Collection("network")]
    public class AirPlayHardeningTests
    {
        const string Alac352 = "96 352 0 16 40 10 14 2 255 0 0 44100";

        static byte[] Sdp(string rtpmap, string fmtp, int padding = 0, int extraAttributes = 0)
        {
            var sb = new StringBuilder();
            sb.Append("v=0\r\no=iTunes 1 0 IN IP4 127.0.0.1\r\ns=iTunes\r\nc=IN IP4 127.0.0.1\r\nt=0 0\r\nm=audio 0 RTP/AVP 96\r\n");
            sb.Append("a=rtpmap:96 ").Append(rtpmap).Append("\r\n");
            if (fmtp != null) sb.Append("a=fmtp:").Append(fmtp).Append("\r\n");
            for (int i = 0; i < extraAttributes; i++) sb.Append("a=x-extra").Append(i).Append(":1\r\n");
            if (padding > 0) sb.Append("a=x-pad:").Append(new string('p', padding)).Append("\r\n");
            return Encoding.ASCII.GetBytes(sb.ToString());
        }

        static APResponse Announce(APClient c, byte[] sdp) =>
            c.Send("ANNOUNCE", "rtsp://127.0.0.1/1234567890", ["Content-Type: application/sdp"], sdp);

        // ---- 1: the SDP numbers ----

        [Fact]
        public void Sdp_Numbers_AreChecked_ForEveryFormat()
        {
            Assert.True(SdpInfo.Parse("a=rtpmap:96 L16/44100/2\n").IsL16);
            Assert.True(SdpInfo.Parse("a=rtpmap:96 L16/44100/2\na=fmtp:96 4096 0 16 40 10 14 2 255 0 0 44100\n").FmtpAcceptable());
            foreach (var bad in new[]
            {
                "96 1000000 0 16 40 10 14 2 255 0 0 44100", "96 0 0 16 40 10 14 2 255 0 0 44100", "96 4097 0 16 40 10 14 2 255 0 0 44100",
                "96 -1 0 16 40 10 14 2 255 0 0 44100", "96 352 0 24 40 10 14 2 255 0 0 44100", "96 352 0 16 40 10 14 1 255 0 0 44100",
                "96 352 0 16 40 10 14 6 255 0 0 44100", "96 352 0 16 40 10 14 2 255 0 0 48000", "96 352 0 16 40 10 14 2 255 0 0 8000",
            })
                Assert.False(SdpInfo.Parse("a=rtpmap:96 L16/44100/2\na=fmtp:" + bad + "\n").FmtpAcceptable(), bad);
            Assert.True(SdpInfo.Parse("a=rtpmap:96 L16/44100\n").UnsupportedFormat);      // no channel count: mono
            Assert.True(SdpInfo.Parse("a=rtpmap:96 L16/48000/2\n").UnsupportedFormat);
            Assert.True(SdpInfo.Parse("a=rtpmap:96 L16/44100/1\n").UnsupportedFormat);
            Assert.True(SdpInfo.Parse("a=rtpmap:96 L16/44100/2\na=rtpmap:97 AppleLossless\n").UnsupportedFormat);
            Assert.Equal(352, SdpInfo.Parse("a=rtpmap:96 L16/44100/2\n").FramesPerPacket);
        }

        [Fact]
        public void Sdp_LengthAndAttributeCount_AreLimitedBeforeParsing()
        {
            var big = SdpInfo.Parse(Encoding.ASCII.GetString(Sdp("AppleLossless", Alac352, padding: 20000)));
            Assert.Equal(413, big.Rejected);
            Assert.Null(big.Fmtp);                                   // nothing was parsed
            var many = SdpInfo.Parse(Encoding.ASCII.GetString(Sdp("AppleLossless", Alac352, extraAttributes: 300)));
            Assert.Equal(400, many.Rejected);
            Assert.Null(many.Fmtp);
            Assert.Equal(0, SdpInfo.Parse(Encoding.ASCII.GetString(Sdp("AppleLossless", Alac352, extraAttributes: 20))).Rejected);
        }

        [Theory]
        [InlineData("L16/44100/2", "96 1000000 0 16 40 10 14 2 255 0 0 44100")]
        [InlineData("L16/44100/2", "96 0 0 16 40 10 14 2 255 0 0 44100")]
        [InlineData("L16/44100/2", "96 4097 0 16 40 10 14 2 255 0 0 44100")]
        [InlineData("L16/44100/2", "96 -352 0 16 40 10 14 2 255 0 0 44100")]
        [InlineData("L16/44100/2", "96 352 0 24 40 10 14 2 255 0 0 44100")]
        [InlineData("L16/44100/2", "96 352 0 16 40 10 14 1 255 0 0 44100")]
        [InlineData("L16/44100/2", "96 352 0 16 40 10 14 2 255 0 0 48000")]
        [InlineData("L16/48000/2", null)]
        [InlineData("L16/44100", null)]
        [InlineData("AppleLossless", "96 1000000 0 16 40 10 14 2 255 0 0 44100")]
        [InlineData("AppleLossless", "96 352 0 16 40 10 14 2 255 0 0 96000")]
        public void Announce_WithBadFormat_IsRefused_NothingOpened_NothingAllocated(string rtpmap, string fmtp)
        {
            var gate = new APGate(); var sink = new APSink();
            using (var rig = APUtil.NewRig(gate, sink))
            {
                rig.Rx.Start();
                var before = APUtil.Udp6000();
                long mem = GC.GetTotalMemory(true);
                using (var c = new APClient())
                {
                    c.Connect(rig.Rx.RtspPort);
                    var r = Announce(c, Sdp(rtpmap, fmtp));
                    Assert.True(r.Code == 400 || r.Code == 415, "answered " + r.Code);
                    Assert.Equal(0, sink.OpenCalls);                               // no session
                    Assert.Equal(455, c.Setup().Code);                             // and nothing to set up
                    Assert.Equal(before, APUtil.Udp6000());                        // no sockets
                    Assert.True(GC.GetTotalMemory(true) - mem < 4_000_000, "memory grew by a refused ANNOUNCE");
                    // the connection is still a clean slate: a proper ANNOUNCE works
                    c.Announce(false);
                    Assert.Equal(1, sink.OpenCalls);
                }
            }
        }

        [Fact]
        public void Announce_L16_AtTheLimit_IsAccepted_AndSetUp()
        {
            var gate = new APGate(); var sink = new APSink();
            using (var rig = APUtil.NewRig(gate, sink))
            {
                rig.Rx.Start();
                using (var c = new APClient())
                {
                    c.Connect(rig.Rx.RtspPort);
                    Assert.Equal(200, Announce(c, Sdp("L16/44100/2", "96 4096 0 16 40 10 14 2 255 0 0 44100")).Code);
                    Assert.Equal(200, c.Setup().Code);
                }
            }
        }

        [Fact]
        public void Announce_OversizedOrOverfullSdp_IsRefused()
        {
            var gate = new APGate(); var sink = new APSink();
            using (var rig = APUtil.NewRig(gate, sink))
            {
                rig.Rx.Start();
                using (var c = new APClient())
                {
                    c.Connect(rig.Rx.RtspPort);
                    Assert.Equal(413, Announce(c, Sdp("AppleLossless", Alac352, padding: 20000)).Code);
                    Assert.Equal(400, Announce(c, Sdp("AppleLossless", Alac352, extraAttributes: 300)).Code);
                    Assert.Equal(0, sink.OpenCalls);
                    Assert.Equal(200, Announce(c, Sdp("AppleLossless", Alac352, extraAttributes: 20)).Code);
                    Assert.Equal(1, sink.OpenCalls);
                }
            }
        }

        [Fact]
        public void RaopStream_RefusesAHugePacketSizeOnItsOwn()
        {
            foreach (int bad in new[] { 0, -1, 4097, 1_000_000 })
                Assert.Throws<ArgumentOutOfRangeException>(() => new RaopStream(new RaopStreamParams { FramesPerPacket = bad, ClientAddress = IPAddress.Loopback }));
        }

        // ---- 2: Announce / Setup against Abort ----

        [Fact]
        public void AnnounceRacingAbort_LeavesNoSessionBehind()
        {
            var gate = new APGate(); var sink = new APSink();
            // the gate is revoked at the worst moment: the sink has handed the session out, the connection has not stored it yet
            using (var rig = APUtil.NewRig(gate, sink, tweak: o => o.Hook = h =>
            {
                if (h == "announce-opened") { gate.Allow = false; gate.Raise(); }
            }))
            {
                rig.Rx.Start();
                using (var c = new APClient())
                {
                    c.Connect(rig.Rx.RtspPort);
                    Assert.ThrowsAny<Exception>(() => c.Announce(false));          // no 200: the connection is cut
                    Assert.NotNull(sink.Last);
                    Assert.True(APUtil.WaitFor(() => sink.Last.Closed, 2000), "the session that lost the race is still open");
                    Assert.Equal(0, sink.Last.Frames);
                }
            }
        }

        [Fact]
        public void SetupRacingAbort_LeavesNoSocketsBehind()
        {
            var gate = new APGate(); var sink = new APSink();
            bool armed = false;
            using (var rig = APUtil.NewRig(gate, sink, tweak: o => o.Hook = h =>
            {
                if (h == "setup-opened" && armed) { gate.Allow = false; gate.Raise(); }
            }))
            {
                rig.Rx.Start();
                var before = APUtil.Udp6000();
                using (var c = new APClient())
                {
                    c.Connect(rig.Rx.RtspPort);
                    c.Announce(false);
                    armed = true;
                    Assert.ThrowsAny<Exception>(() => c.Setup());
                    Assert.True(APUtil.WaitFor(() => sink.Last.Closed, 2000));
                    Assert.True(APUtil.WaitFor(() => APUtil.Udp6000().SetEquals(before), 3000), "UDP sockets left open");
                }
            }
        }

        // ---- 3: not one byte to the refused, garbage or not ----

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void GarbageAfterTheGateSaysNo_GetsNotOneByte(bool oversized)
        {
            var gate = new APGate(); var sink = new APSink();
            using (var rig = APUtil.NewRig(gate, sink))
            {
                rig.Rx.Start();
                using (var c = new APClient())
                {
                    c.Connect(rig.Rx.RtspPort);
                    Assert.Equal(200, c.Send("OPTIONS", "*").Code);
                    gate.Allow = false;                                          // no Raise(): nothing cuts the connection but the next check
                    var junk = oversized
                        ? Encoding.ASCII.GetBytes("OPTIONS * RTSP/1.0\r\nX: " + new string('a', 40000) + "\r\n\r\n")
                        : Encoding.ASCII.GetBytes("this is not rtsp\r\n\r\n");
                    try { c.Ns.Write(junk, 0, junk.Length); } catch (Exception) { }
                    int total = 0; bool closed = false;
                    var end = Environment.TickCount + 3000;
                    var buf = new byte[256];
                    while (unchecked(end - Environment.TickCount) > 0)
                    {
                        try
                        {
                            if (!c.Tcp.Client.Poll(100000, SelectMode.SelectRead)) continue;
                            int n = c.Ns.Read(buf, 0, buf.Length);
                            if (n <= 0) { closed = true; break; }
                            total += n;
                        }
                        catch (Exception) { closed = true; break; }
                    }
                    Assert.True(closed, "connection must be closed");
                    Assert.Equal(0, total);
                }
            }
        }

        [Fact]
        public void GarbageToAnAllowedDevice_StillGetsItsPlainError()
        {
            var gate = new APGate(); var sink = new APSink();
            using (var rig = APUtil.NewRig(gate, sink))
            {
                rig.Rx.Start();
                using (var c = new APClient())
                {
                    c.Connect(rig.Rx.RtspPort);
                    var junk = Encoding.ASCII.GetBytes("this is not rtsp\r\n\r\n");
                    c.Ns.Write(junk, 0, junk.Length);
                    Assert.Equal(400, c.ReadResponse().Code);
                }
            }
        }

        // ---- helper ----

        static void Ready(APClient c)
        {
            c.Announce(false);
            Assert.Equal(200, c.Setup().Code);
            c.Record(1, 0);
        }

        // ---- 5: a damaged ALAC frame is silence, not an exception and not noise ----

        [Fact]
        public void Alac_DamagedFrames_AreRejectedNotDecodedAsGarbage()
        {
            var dec = APUtil.CreateStereoDecoder();
            var pcm = new short[704];
            var good = APAlacEncoder.Compressed(APUtil.Pcm(1), 0, 0, new short[] { 400, -100, 50, 10 });
            Assert.Equal(352, dec.Decode(good, 0, good.Length, pcm));

            // cut off: the reader would supply zeros past the end, and that is not a frame
            Assert.Equal(0, dec.Decode(good, 0, good.Length / 2, pcm));
            Assert.Equal(0, dec.Decode(good, 0, 40, pcm));
            var raw = APAlacEncoder.Uncompressed(APUtil.Pcm(1));
            Assert.Equal(352, dec.Decode(raw, 0, raw.Length, pcm));
            Assert.Equal(0, dec.Decode(raw, 0, raw.Length - 100, pcm));

            // a sample size that leaves no bits (uncompressed-bytes = 3 on 16-bit audio)
            var w = new APBits();
            w.Put(1, 3); w.Put(0, 4); w.Put(0, 12); w.Put(0, 1); w.Put(3, 2); w.Put(0, 1);
            w.Put(0, 8); w.Put(0, 8);
            for (int ch = 0; ch < 2; ch++) { w.Put(0, 4); w.Put(9, 4); w.Put(4, 3); w.Put(0, 5); }
            for (int i = 0; i < 20000; i++) w.Put(0, 1);
            var noBits = w.Finish();
            Assert.Equal(0, dec.Decode(noBits, 0, noBits.Length, pcm));

            // a prediction shift of 0 with coefficients (the rounding term would be 1 << -1)
            w = new APBits();
            w.Put(1, 3); w.Put(0, 4); w.Put(0, 12); w.Put(0, 1); w.Put(0, 2); w.Put(0, 1);
            w.Put(0, 8); w.Put(0, 8);
            for (int ch = 0; ch < 2; ch++) { w.Put(0, 4); w.Put(0, 4); w.Put(4, 3); w.Put(2, 5); w.Put(5, 16); w.Put(7, 16); }
            for (int i = 0; i < 20000; i++) w.Put(0, 1);
            var noShift = w.Finish();
            Assert.Equal(0, dec.Decode(noShift, 0, noShift.Length, pcm));

            // an unknown predictor type, and an element that is not audio
            w = new APBits();
            w.Put(1, 3); w.Put(0, 4); w.Put(0, 12); w.Put(0, 1); w.Put(0, 2); w.Put(0, 1);
            w.Put(0, 8); w.Put(0, 8);
            for (int ch = 0; ch < 2; ch++) { w.Put(5, 4); w.Put(9, 4); w.Put(4, 3); w.Put(0, 5); }
            for (int i = 0; i < 20000; i++) w.Put(0, 1);
            var badType = w.Finish();
            Assert.Equal(0, dec.Decode(badType, 0, badType.Length, pcm));
            Assert.Equal(0, dec.Decode(new byte[] { 0xE0, 0, 0, 0 }, 0, 4, pcm));

            // and the decoder is still good afterwards
            Assert.Equal(352, dec.Decode(good, 0, good.Length, pcm));
        }

        [Fact]
        public void Alac_RandomDamage_NeverThrows_AndIsEitherAFrameOrZero()
        {
            var dec = APUtil.CreateStereoDecoder();
            var pcm = new short[704];
            var rnd = new Random(11);
            var good = APAlacEncoder.Compressed(APUtil.Pcm(3), 0, 0, new short[] { 400, -100, 50, 10 });
            for (int i = 0; i < 20000; i++)
            {
                var d = (byte[])good.Clone();
                int hits = rnd.Next(1, 6);
                for (int h = 0; h < hits; h++) d[rnd.Next(d.Length)] ^= (byte)(1 << rnd.Next(8));
                int len = i % 3 == 0 ? rnd.Next(0, d.Length + 1) : d.Length;
                int n = dec.Decode(d, 0, len, pcm);
                Assert.InRange(n, 0, 352);
            }
        }

        [Fact]
        public void DamagedAlacPacket_InAStream_PlaysAsSilenceOfTheRightLength()
        {
            var gate = new APGate(); var sink = new APSink();
            using (var rig = APUtil.NewRig(gate, sink))
            {
                rig.Rx.Start();
                using (var c = new APClient())
                {
                    c.Connect(rig.Rx.RtspPort);
                    Ready(c);
                    c.SendSync(0, 4410);
                    var f1 = APAlacEncoder.Compressed(APUtil.Pcm(1), 0, 0, new short[] { 400, -100, 50, 10 });
                    var f2 = APAlacEncoder.Compressed(APUtil.Pcm(2), 0, 0, new short[] { 400, -100, 50, 10 });
                    var f3 = APAlacEncoder.Compressed(APUtil.Pcm(3), 0, 0, new short[] { 400, -100, 50, 10 });
                    var damaged = new byte[f2.Length / 2];
                    Array.Copy(f2, damaged, damaged.Length);
                    c.SendAudio(c.Packet(1, 0, f1));
                    c.SendAudio(c.Packet(2, 352, damaged));
                    c.SendAudio(c.Packet(3, 704, f3));
                    Assert.True(APUtil.WaitFor(() => sink.Last.Frames >= 3 * 352, 4000), "frames " + sink.Last.Frames);
                    var got = sink.Last.Snapshot();
                    Assert.Equal(APUtil.Pcm(1).Select(s => s / 32768f).ToArray(), got.Take(704).ToArray());
                    Assert.All(got.Skip(704).Take(704), s => Assert.Equal(0f, s));
                    Assert.Equal(APUtil.Pcm(3).Select(s => s / 32768f).ToArray(), got.Skip(1408).Take(704).ToArray());
                }
            }
        }
    }

    [Collection("network")]
    public class AirPlayIdleTests
    {
        static APClient Playing(APUtil.Rig rig)
        {
            var c = new APClient();
            c.Connect(rig.Rx.RtspPort);
            c.Announce(false);
            Assert.Equal(200, c.Setup().Code);
            c.Record(1, 0);
            return c;
        }

        /// <summary>Sends RTP audio and no RTSP for the given time; returns false as soon as the peer closed.</summary>
        static bool StreamAudio(APClient c, ref ushort seq, int ms)
        {
            var frame = APAlacEncoder.Uncompressed(APUtil.Pcm(1));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms)
            {
                c.SendAudio(c.Packet(seq, (uint)((seq - 1) * 352), frame));
                seq++;
                if (c.Tcp.Client.Poll(0, SelectMode.SelectRead) && c.Tcp.Client.Available == 0) return false;
                Thread.Sleep(20);
            }
            return true;
        }

        static APUtil.Rig ShortIdleRig()
        {
            var rig = APUtil.NewRig(new APGate(), new APSink(), tweak: o => o.IdleSecondsPlaying = 1);
            rig.Rx.Start();
            return rig;
        }

        [Fact]
        public void AudioWithoutRtspKeepsTheSessionAndItsEndClosesIt()
        {
            using var rig = ShortIdleRig();
            using var c = Playing(rig);
            ushort seq = 1;
            Assert.True(StreamAudio(c, ref seq, 3000), "closed while audio was arriving");
            Assert.True(c.IsClosedByPeer(3000), "silent session stayed open");
        }

        [Fact]
        public void SessionWithoutRtspOrAudioIsClosed()
        {
            using var rig = ShortIdleRig();
            using var c = Playing(rig);
            Assert.True(c.IsClosedByPeer(3000));
        }

        [Fact]
        public void HalfARequestTimesOutEvenWhileAudioArrives()
        {
            using var rig = ShortIdleRig();
            using var c = Playing(rig);
            var half = Encoding.ASCII.GetBytes("OPTIONS * RT");
            c.Ns.Write(half, 0, half.Length);
            ushort seq = 1;
            Assert.False(StreamAudio(c, ref seq, 4000), "half a request held the connection open");
        }

        [Fact]
        public void OversizedDatagramFromAStrangerDoesNotEndTheSession()
        {
            var rig = APUtil.NewRig(new APGate(), new APSink());
            using (rig)
            {
                rig.Rx.Start();
                using var c = Playing(rig);
                using var stranger = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));
                var big = new byte[4000];
                foreach (int port in new[] { c.ServerAudio, c.ServerControl, c.ServerTiming })
                    stranger.Send(big, big.Length, new IPEndPoint(IPAddress.Loopback, port));
                Assert.False(c.IsClosedByPeer(1000), "a datagram that does not fit closed the session");
            }
        }
    }
}
