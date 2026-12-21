using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security;
using System.Text;
using System.Threading;
using System.Xml.Linq;
using WireSnd.Core.Inputs;
using WireSnd.Inputs.Dlna;
using Xunit;

namespace WireSnd.Tests
{
    /// <summary>The DLNA renderer against a mini controller, a fake sink and a local HTTP audio server.</summary>
    [Collection("network")]
    public class DlnaTests
    {
        const string AvtType = "urn:schemas-upnp-org:service:AVTransport:1";
        const string RcsType = "urn:schemas-upnp-org:service:RenderingControl:1";
        const string CmType = "urn:schemas-upnp-org:service:ConnectionManager:1";

        // ---- fakes -----------------------------------------------------------------------------------------

        sealed class FakeGate : IInputGate
        {
            public volatile bool Allow = true;
            public int Calls;
            public readonly ConcurrentBag<string> Seen = new ConcurrentBag<string>();
            public event Action Changed;
            public bool IsAllowed(InputService service, InputDevice device)
            {
                Interlocked.Increment(ref Calls);
                Seen.Add(service + "/" + device.Id);
                return Allow && service == InputService.Dlna;
            }
            public void RaiseChanged() => Changed?.Invoke();
        }

        sealed class FakeSession : IInputSession
        {
            readonly object sync = new object();
            readonly List<float> pcm = new List<float>();
            long queued;
            Stopwatch sw;
            readonly FakeSink owner;
            public volatile bool Closed_;
            public int Rate, Flushes, DisposeCalls;
            public float Volume = 1f;
            public string Title = "";
            public FakeSession(FakeSink owner) { this.owner = owner; }
            public bool Closed => Closed_;
            public bool Write(float[] data, int frames, int sampleRate)
            {
                if (Closed_) return false;
                if (owner.Paced)
                {
                    while (!Closed_)
                    {
                        double lead;
                        lock (sync) lead = sw == null ? 0 : queued / (double)Rate - sw.Elapsed.TotalSeconds;
                        if (lead < 0.4) break;
                        Thread.Sleep(5);
                    }
                }
                lock (sync)
                {
                    // closed while this write waited for room: nothing may be stored after the session is closed
                    if (Closed_) return false;
                    for (int i = 0; i < frames * 2; i++) pcm.Add(data[i]);
                    Rate = sampleRate;
                    if (sw == null) sw = Stopwatch.StartNew();
                    queued += frames;
                }
                return !Closed_;
            }
            public void Flush() { lock (sync) { Flushes++; queued = 0; sw = null; } }
            public void SetVolume(float gain) => Volume = gain;
            public void SetTitle(string title) => Title = title;
            public void Dispose() { Closed_ = true; Interlocked.Increment(ref DisposeCalls); }
            public float[] Pcm() { lock (sync) return pcm.ToArray(); }
            public int Frames() { lock (sync) return pcm.Count / 2; }
        }

        sealed class FakeSink : IInputAudioSink
        {
            readonly FakeGate gate;
            public bool Paced, ReturnNull;
            public int OpenCount;
            /// <summary>Runs inside Open, after the session exists and before it is returned.</summary>
            public Action AfterOpen;
            public FakeSession Last;
            public readonly List<FakeSession> All = new List<FakeSession>();
            public FakeSink(FakeGate gate) { this.gate = gate; }
            public IInputSession Open(InputService service, InputDevice device)
            {
                Interlocked.Increment(ref OpenCount);
                if (ReturnNull || !gate.IsAllowed(service, device)) return null;
                var s = new FakeSession(this);
                lock (All) { Last?.Dispose(); Last = s; All.Add(s); }
                AfterOpen?.Invoke();
                return s;
            }
            public int TotalFrames() { lock (All) return All.Sum(x => x.Frames()); }
        }

        // ---- local HTTP audio server -----------------------------------------------------------------------

        sealed class Resource
        {
            public byte[] Data = Array.Empty<byte>();
            public string ContentType = "audio/wav";
            public bool Ranges = true;
            public string Redirect;
            public int ThrottleMsPer8K;
        }

        sealed class AudioServer : IDisposable
        {
            readonly TcpListener listener;
            readonly Thread thread;
            public readonly ConcurrentDictionary<string, Resource> Routes = new ConcurrentDictionary<string, Resource>();
            public readonly ConcurrentQueue<string> Log = new ConcurrentQueue<string>();
            public int Requests, Aborted;
            volatile bool stop;

            public AudioServer(IPAddress bind = null)
            {
                listener = new TcpListener(bind ?? IPAddress.Loopback, 0);
                listener.Start();
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                thread = new Thread(Accept) { IsBackground = true };
                thread.Start();
            }

            public int Port { get; }
            public string Url(string path) => "http://127.0.0.1:" + Port + path;
            public string UrlAt(IPAddress host, string path) => "http://" + host + ":" + Port + path;

            void Accept()
            {
                while (!stop)
                {
                    TcpClient c;
                    try { c = listener.AcceptTcpClient(); } catch (Exception) { return; }
                    ThreadPool.QueueUserWorkItem(_ => Serve(c));
                }
            }

            void Serve(TcpClient c)
            {
                try
                {
                    using (c)
                    {
                        var s = c.GetStream();
                        var sr = new StreamReader(s, Encoding.ASCII);
                        string line = sr.ReadLine();
                        if (line == null) return;
                        string range = null, h;
                        while (!string.IsNullOrEmpty(h = sr.ReadLine()))
                            if (h.StartsWith("Range:", StringComparison.OrdinalIgnoreCase)) range = h.Substring(6).Trim();
                        Interlocked.Increment(ref Requests);
                        string path = line.Split(' ')[1];
                        Log.Enqueue(path + (range != null ? " " + range : ""));
                        if (!Routes.TryGetValue(path, out var r)) { Write(s, "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"); return; }
                        if (r.Redirect != null) { Write(s, "HTTP/1.1 302 Found\r\nLocation: " + r.Redirect + "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"); return; }
                        long from = 0;
                        bool partial = false;
                        if (r.Ranges && range != null && range.StartsWith("bytes=", StringComparison.Ordinal))
                        {
                            string a = range.Substring(6).Split('-')[0];
                            if (long.TryParse(a, out from)) partial = true;
                        }
                        if (from >= r.Data.Length) { Write(s, "HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */" + r.Data.Length + "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"); return; }
                        long len = r.Data.Length - from;
                        string head = partial
                            ? "HTTP/1.1 206 Partial Content\r\nContent-Range: bytes " + from + "-" + (r.Data.Length - 1) + "/" + r.Data.Length + "\r\n"
                            : "HTTP/1.1 200 OK\r\n";
                        head += "Content-Type: " + r.ContentType + "\r\n" + (r.Ranges ? "Accept-Ranges: bytes\r\n" : "") + "Content-Length: " + len + "\r\nConnection: close\r\n\r\n";
                        Write(s, head);
                        try
                        {
                            long pos = from;
                            while (pos < r.Data.Length && !stop)
                            {
                                int n = (int)Math.Min(8192, r.Data.Length - pos);
                                s.Write(r.Data, (int)pos, n);
                                pos += n;
                                if (r.ThrottleMsPer8K > 0) Thread.Sleep(r.ThrottleMsPer8K);
                            }
                        }
                        catch (Exception) { Interlocked.Increment(ref Aborted); }
                    }
                }
                catch (Exception) { }
            }

            static void Write(NetworkStream s, string text)
            {
                var b = Encoding.ASCII.GetBytes(text);
                s.Write(b, 0, b.Length);
            }

            public void Dispose()
            {
                stop = true;
                try { listener.Stop(); } catch (Exception) { }
            }
        }

        // ---- audio helpers ---------------------------------------------------------------------------------

        static short[] Samples(int frames)
        {
            var s = new short[frames * 2];
            for (int i = 0; i < frames; i++)
            {
                s[2 * i] = (short)((i * 37) % 20000 - 10000);
                s[2 * i + 1] = (short)((i * 91) % 24000 - 12000);
            }
            return s;
        }

        static float[] Expected(short[] s) => s.Select(v => v / 32768f).ToArray();

        static byte[] Wav16(short[] stereo, int rate, bool unknownSize = false)
        {
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            int dataLen = stereo.Length * 2;
            w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(unknownSize ? -1 : 36 + dataLen); w.Write(Encoding.ASCII.GetBytes("WAVE"));
            w.Write(Encoding.ASCII.GetBytes("LIST")); w.Write(5); w.Write(Encoding.ASCII.GetBytes("abcde")); w.Write((byte)0);   // odd-sized chunk with padding
            w.Write(Encoding.ASCII.GetBytes("fmt ")); w.Write(16); w.Write((short)1); w.Write((short)2); w.Write(rate); w.Write(rate * 4); w.Write((short)4); w.Write((short)16);
            w.Write(Encoding.ASCII.GetBytes("data")); w.Write(unknownSize ? 0 : dataLen);
            foreach (var v in stereo) w.Write(v);
            return ms.ToArray();
        }

        static byte[] WavRaw(int tag, int channels, int bits, int rate, byte[] data)
        {
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            int ba = channels * bits / 8;
            w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + data.Length); w.Write(Encoding.ASCII.GetBytes("WAVE"));
            w.Write(Encoding.ASCII.GetBytes("fmt ")); w.Write(16); w.Write((short)tag); w.Write((short)channels); w.Write(rate); w.Write(rate * ba); w.Write((short)ba); w.Write((short)bits);
            w.Write(Encoding.ASCII.GetBytes("data")); w.Write(data.Length); w.Write(data);
            return ms.ToArray();
        }

        static byte[] L16(short[] stereo)
        {
            var b = new byte[stereo.Length * 2];
            for (int i = 0; i < stereo.Length; i++) { b[2 * i] = (byte)(stereo[i] >> 8); b[2 * i + 1] = (byte)stereo[i]; }
            return b;
        }

        static string Didl(string title, string artist, string mime, string url) =>
            "<DIDL-Lite xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\">" +
            "<item id=\"1\" parentID=\"0\" restricted=\"1\"><dc:title>" + SecurityElement.Escape(title) + "</dc:title><upnp:artist>" + SecurityElement.Escape(artist) +
            "</upnp:artist><upnp:class>object.item.audioItem.musicTrack</upnp:class><res protocolInfo=\"http-get:*:" + mime + ":*\">" + SecurityElement.Escape(url) + "</res></item></DIDL-Lite>";

        static bool Until(Func<bool> cond, int ms)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { if (cond()) return true; Thread.Sleep(10); }
            return cond();
        }

        static int FreeUdpPort()
        {
            using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                s.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                return ((IPEndPoint)s.LocalEndPoint).Port;
            }
        }

        static long ParseTime(string t)
        {
            var p = t.Split(':');
            return (long.Parse(p[0], CultureInfo.InvariantCulture) * 3600 + long.Parse(p[1], CultureInfo.InvariantCulture) * 60 + long.Parse(p[2], CultureInfo.InvariantCulture)) * 1000;
        }

        // ---- UDP listener for NOTIFY -----------------------------------------------------------------------

        sealed class UdpCapture : IDisposable
        {
            readonly Socket socket;
            readonly Thread thread;
            public readonly ConcurrentQueue<string> Packets = new ConcurrentQueue<string>();
            public int Port { get; }
            public UdpCapture()
            {
                socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                Port = ((IPEndPoint)socket.LocalEndPoint).Port;
                thread = new Thread(Loop) { IsBackground = true };
                thread.Start();
            }
            void Loop()
            {
                var buf = new byte[4096];
                EndPoint ep = new IPEndPoint(IPAddress.Any, 0);
                while (true)
                {
                    try { int n = socket.ReceiveFrom(buf, ref ep); Packets.Enqueue(Encoding.ASCII.GetString(buf, 0, n)); }
                    catch (ObjectDisposedException) { return; }
                    catch (SocketException) { if (!IsOpen) return; }
                }
            }
            bool IsOpen { get { try { return socket.IsBound; } catch (Exception) { return false; } } }
            public void Dispose() { try { socket.Close(); } catch (Exception) { } }
        }

        // ---- GENA callback server --------------------------------------------------------------------------

        sealed class EventListener : IDisposable
        {
            readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            readonly Thread thread;
            public readonly BlockingCollection<(Dictionary<string, string> Headers, string Body)> Events = new BlockingCollection<(Dictionary<string, string>, string)>();
            public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
            public EventListener()
            {
                listener.Start();
                thread = new Thread(Loop) { IsBackground = true };
                thread.Start();
            }
            void Loop()
            {
                while (true)
                {
                    TcpClient c;
                    try { c = listener.AcceptTcpClient(); } catch (Exception) { return; }
                    try
                    {
                        using (c)
                        {
                            var s = c.GetStream();
                            var sr = new StreamReader(s, Encoding.UTF8);
                            string first = sr.ReadLine();
                            var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "_line", first ?? "" } };
                            string line;
                            while (!string.IsNullOrEmpty(line = sr.ReadLine()))
                            {
                                int i = line.IndexOf(':');
                                if (i > 0) h[line.Substring(0, i).Trim()] = line.Substring(i + 1).Trim();
                            }
                            int len = int.Parse(h["Content-Length"], CultureInfo.InvariantCulture);
                            var buf = new char[len];
                            int got = 0;
                            while (got < len) { int n = sr.Read(buf, got, len - got); if (n <= 0) break; got += n; }
                            var ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                            s.Write(ok, 0, ok.Length);
                            Events.Add((h, new string(buf, 0, got)));
                        }
                    }
                    catch (Exception) { }
                }
            }
            public void Dispose() { try { listener.Stop(); } catch (Exception) { } }

            public static string LastChangeValue(string body, string variable)
            {
                var ps = XDocument.Parse(body);
                var lc = ps.Descendants().First(e => e.Name.LocalName == "LastChange").Value;
                var ev = XDocument.Parse(lc);
                var el = ev.Descendants().FirstOrDefault(e => e.Name.LocalName == variable);
                return (string)el?.Attribute("val");
            }
        }

        // ---- the rig ---------------------------------------------------------------------------------------

        sealed class Reply
        {
            public int Status;
            public string Body = "";
            public XDocument Doc;
            public Dictionary<string, string> Out = new Dictionary<string, string>();
            public int FaultCode;
        }

        sealed class Rig : IDisposable
        {
            public readonly FakeGate Gate = new FakeGate();
            public readonly FakeSink Sink;
            public readonly AudioServer Audio = new AudioServer();
            public readonly UdpCapture Notify = new UdpCapture();
            public readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            public readonly int SsdpPort = FreeUdpPort();
            public readonly DlnaReceiver Receiver;
            public readonly List<string> Logs = new List<string>();
            /// <summary>A second controller: the same HTTP client family, but its requests come from 127.0.0.2.</summary>
            public readonly HttpClient Other;
            HttpClient cli;
            bool disposed;

            static HttpClient MakeOther()
            {
                var h = new SocketsHttpHandler
                {
                    ConnectCallback = async (ctx, ct) =>
                    {
                        var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                        sock.Bind(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));
                        await sock.ConnectAsync(ctx.DnsEndPoint, ct);
                        return new NetworkStream(sock, true);
                    }
                };
                var c = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(15) };
                c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "OtherController/1.0");
                return c;
            }

            /// <summary>Runs the calls of <paramref name="f"/> as the second controller.</summary>
            public T AsOther<T>(Func<T> f)
            {
                var prev = cli;
                cli = Other;
                try { return f(); }
                finally { cli = prev; }
            }

            public Rig(bool paced = false, IMediaDecoderFactory decoders = null, bool start = true, bool allowLoopback = true, bool searchLimits = false, Action<DlnaOptions> tweak = null)
            {
                Other = MakeOther();
                Sink = new FakeSink(Gate) { Paced = paced };
                var opt = new DlnaOptions
                {
                    HttpBind = IPAddress.Loopback,
                    FirstHttpPort = 18200 + new Random().Next(0, 500),
                    SsdpListen = new IPEndPoint(IPAddress.Loopback, SsdpPort),
                    NotifyTarget = new IPEndPoint(IPAddress.Loopback, Notify.Port),
                    JoinMulticast = false,
                    Interfaces = new[] { IPAddress.Loopback },
                    AliveSeconds = 3600,
                    AllowLoopbackMedia = allowLoopback,
                    SearchPerAddressMs = searchLimits ? 1000 : 0,
                    SearchGlobalPerSec = searchLimits ? 20 : 0,
                };
                tweak?.Invoke(opt);
                Receiver = new DlnaReceiver("Тест-колонка", Gate, Sink, decoders ?? new ManagedMediaDecoderFactory(), opt);
                Receiver.Log += m => { lock (Logs) Logs.Add(m); };
                Http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "TestController/1.0");
                if (start) Receiver.Start();
            }

            public string Base => "http://127.0.0.1:" + Receiver.HttpPort;

            public HttpResponseMessage Send(HttpRequestMessage m) => (cli ?? Http).SendAsync(m).GetAwaiter().GetResult();

            public Reply Get(string path)
            {
                using (var resp = (cli ?? Http).GetAsync(Base + path).GetAwaiter().GetResult())
                    return new Reply { Status = (int)resp.StatusCode, Body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult() };
            }

            public Reply Soap(string svc, string type, string action, params string[] kv)
            {
                var sb = new StringBuilder();
                for (int i = 0; i < kv.Length; i += 2) sb.Append('<').Append(kv[i]).Append('>').Append(SecurityElement.Escape(kv[i + 1])).Append("</").Append(kv[i]).Append('>');
                string body = "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body><u:" +
                              action + " xmlns:u=\"" + type + "\">" + sb + "</u:" + action + "></s:Body></s:Envelope>";
                return PostRaw("/" + svc + "/control", body, "\"" + type + "#" + action + "\"", type, action);
            }

            public Reply PostRaw(string path, string body, string soapAction = null, string type = null, string action = null)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, Base + path) { Content = new StringContent(body, new UTF8Encoding(false), "text/xml") };
                if (soapAction != null) req.Headers.TryAddWithoutValidation("SOAPACTION", soapAction);
                using (var resp = (cli ?? Http).SendAsync(req).GetAwaiter().GetResult())
                {
                    var r = new Reply { Status = (int)resp.StatusCode, Body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult() };
                    if (r.Status == 200 || r.Status == 500)
                    {
                        try
                        {
                            r.Doc = XDocument.Parse(r.Body);
                            var fault = r.Doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "errorCode");
                            if (fault != null) r.FaultCode = int.Parse(fault.Value, CultureInfo.InvariantCulture);
                            var resp2 = r.Doc.Descendants().FirstOrDefault(e => e.Name.LocalName == action + "Response");
                            if (resp2 != null) foreach (var c in resp2.Elements()) r.Out[c.Name.LocalName] = c.Value;
                        }
                        catch (Exception) { }
                    }
                    return r;
                }
            }

            public Reply Avt(string action, params string[] kv) => Soap("AVTransport", AvtType, action, ["InstanceID", "0", .. kv]);
            public Reply Rcs(string action, params string[] kv) => Soap("RenderingControl", RcsType, action, ["InstanceID", "0", .. kv]);

            public string State => Avt("GetTransportInfo").Out["CurrentTransportState"];
            public long Pos => ParseTime(Avt("GetPositionInfo").Out["RelTime"]);

            public Reply SetAndPlay(string url, string mime = "audio/wav", string title = "Название", string artist = "Исполнитель")
            {
                var r = Avt("SetAVTransportURI", "CurrentURI", url, "CurrentURIMetaData", Didl(title, artist, mime, url));
                Assert.Equal(200, r.Status);
                return Avt("Play", "Speed", "1");
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                Receiver.Dispose();
                Audio.Dispose();
                Notify.Dispose();
                Http.Dispose();
                Other.Dispose();
            }
        }

        // ---- tests -----------------------------------------------------------------------------------------

        [Fact]
        public void Description_And_Scpd_AreValidXml_WithServicesAndActions()
        {
            using (var rig = new Rig())
            {
                var d = rig.Get("/description.xml");
                Assert.Equal(200, d.Status);
                var doc = XDocument.Parse(d.Body);
                XNamespace ns = "urn:schemas-upnp-org:device-1-0";
                XNamespace dlna = "urn:schemas-dlna-org:device-1-0";
                var dev = doc.Root.Element(ns + "device");
                Assert.Equal("urn:schemas-upnp-org:device:MediaRenderer:1", (string)dev.Element(ns + "deviceType"));
                Assert.Equal("Тест-колонка", (string)dev.Element(ns + "friendlyName"));
                Assert.Equal("DMR-1.50", (string)dev.Element(dlna + "X_DLNADOC"));
                Assert.StartsWith("uuid:", (string)dev.Element(ns + "UDN"));
                var types = dev.Element(ns + "serviceList").Elements(ns + "service").Select(s => (string)s.Element(ns + "serviceType")).ToList();
                Assert.Equal(new[] { AvtType, RcsType, CmType }, types);

                var expect = new Dictionary<string, string[]>
                {
                    { "AVTransport", ["SetAVTransportURI", "SetNextAVTransportURI", "Play", "Pause", "Stop", "Seek", "GetTransportInfo", "GetPositionInfo", "GetMediaInfo", "GetTransportSettings", "GetDeviceCapabilities", "GetCurrentTransportActions", "Next", "Previous"] },
                    { "RenderingControl", ["GetVolume", "SetVolume", "GetMute", "SetMute", "ListPresets", "SelectPreset"] },
                    { "ConnectionManager", ["GetProtocolInfo", "GetCurrentConnectionIDs", "GetCurrentConnectionInfo"] },
                };
                foreach (var svc in dev.Element(ns + "serviceList").Elements(ns + "service"))
                {
                    string name = ((string)svc.Element(ns + "SCPDURL")).Split('/')[1];
                    var scpd = rig.Get((string)svc.Element(ns + "SCPDURL"));
                    Assert.Equal(200, scpd.Status);
                    XNamespace sn = "urn:schemas-upnp-org:service-1-0";
                    var sd = XDocument.Parse(scpd.Body);
                    var actions = sd.Root.Element(sn + "actionList").Elements(sn + "action").Select(a => (string)a.Element(sn + "name")).ToList();
                    foreach (var a in expect[name]) Assert.Contains(a, actions);
                    // every argument points at a declared state variable
                    var vars = sd.Root.Element(sn + "serviceStateTable").Elements(sn + "stateVariable").Select(v => (string)v.Element(sn + "name")).ToList();
                    foreach (var rv in sd.Descendants(sn + "relatedStateVariable")) Assert.Contains(rv.Value, vars);
                    Assert.Equal(200, rig.Get((string)svc.Element(ns + "controlURL")).Status == 405 ? 200 : 0);
                }
                Assert.Equal(404, rig.Get("/nothing").Status);
            }
        }

        [Fact]
        public void Wav_Played_SinkGetsSamePcm_TitleAndEndOfTrackStops()
        {
            using (var rig = new Rig())
            {
                var pcm = Samples(44100);
                rig.Audio.Routes["/a.wav"] = new Resource { Data = Wav16(pcm, 44100) };
                var r = rig.SetAndPlay(rig.Audio.Url("/a.wav"), "audio/wav", "Песня & <Ко>", "Группа");
                Assert.Equal(200, r.Status);
                Assert.True(Until(() => rig.Sink.TotalFrames() >= 44100, 5000), "no samples");
                var s = rig.Sink.Last;
                Assert.Equal(44100, s.Rate);
                Assert.Equal("Группа \u2014 Песня & <Ко>", s.Title);
                Assert.True(Until(() => rig.State == "STOPPED", 6000), "track end did not stop: " + rig.State);
                Assert.Equal(Expected(pcm), s.Pcm());
                Assert.True(s.Closed);
                var info = rig.Avt("GetPositionInfo");
                Assert.Equal("0:00:00", info.Out["RelTime"]);
                Assert.Equal("Песня & <Ко>", XDocument.Parse(info.Out["TrackMetaData"]).Descendants().First(e => e.Name.LocalName == "title").Value);
                Assert.Equal(rig.Audio.Url("/a.wav"), info.Out["TrackURI"]);
                Assert.Equal("1", info.Out["Track"]);
            }
        }

        [Fact]
        public void Redirect_And_WavWithoutSize_Work()
        {
            using (var rig = new Rig())
            {
                var pcm = Samples(8000);
                rig.Audio.Routes["/real.wav"] = new Resource { Data = Wav16(pcm, 8000, unknownSize: true), Ranges = false };
                rig.Audio.Routes["/go"] = new Resource { Redirect = "/real.wav" };
                Assert.Equal(200, rig.SetAndPlay(rig.Audio.Url("/go")).Status);
                Assert.True(Until(() => rig.Sink.Last != null && rig.Sink.Last.Frames() >= 8000, 5000));
                Assert.Equal(Expected(pcm), rig.Sink.Last.Pcm());
                Assert.Equal(8000, rig.Sink.Last.Rate);
            }
        }

        [Fact]
        public void L16_BigEndian_ParametersFromContentType_AndFromMetadata()
        {
            using (var rig = new Rig())
            {
                var pcm = Samples(22050);
                rig.Audio.Routes["/l16"] = new Resource { Data = L16(pcm), ContentType = "audio/L16;rate=22050;channels=2" };
                Assert.Equal(200, rig.SetAndPlay(rig.Audio.Url("/l16"), "audio/L16;rate=22050;channels=2").Status);
                Assert.True(Until(() => rig.Sink.Last != null && rig.Sink.Last.Frames() >= 22050, 5000));
                Assert.Equal(22050, rig.Sink.Last.Rate);
                Assert.Equal(Expected(pcm), rig.Sink.Last.Pcm());
            }
        }

        [Theory]
        [InlineData(32)]
        [InlineData(64)]
        public void FloatingWaveSilencesNonFiniteSamplesBeforeResampling(int bits)
        {
            using (var srv = new AudioServer())
            using (MediaOpenContext.Begin(new MediaNetPolicy { AllowLoopback = true }, CancellationToken.None))
            {
                var values = new[] { double.NaN, 0.25, double.PositiveInfinity, double.NegativeInfinity, double.MaxValue, -0.75 };
                var data = values.SelectMany(x => bits == 32 ? BitConverter.GetBytes((float)x) : BitConverter.GetBytes(x)).ToArray();
                srv.Routes["/float.wav"] = new Resource { Data = WavRaw(3, 2, bits, 44100, data) };
                using (var decoder = new ManagedMediaDecoderFactory().Open(new Uri(srv.Url("/float.wav")), "audio/wav", 0))
                {
                    var samples = new float[6];
                    Assert.Equal(3, decoder.Read(samples, 3));
                    Assert.Equal(new[] { 0f, 0.25f, 0f, 0f, 0f, -0.75f }, samples);
                }
            }
        }

        [Fact]
        public void ManagedDecoder_Formats_8_24_32_Float_Mono_AndSeek()
        {
            using (var srv = new AudioServer())
            using (MediaOpenContext.Begin(new MediaNetPolicy { AllowLoopback = true }, CancellationToken.None))
            {
                var f = new ManagedMediaDecoderFactory();
                // 8-bit unsigned stereo
                srv.Routes["/u8"] = new Resource { Data = WavRaw(1, 2, 8, 8000, new byte[] { 128, 255, 0, 64 }) };
                using (var d = f.Open(new Uri(srv.Url("/u8")), "audio/x-wav", 0))
                {
                    var b = new float[8];
                    Assert.Equal(2, d.Read(b, 4));
                    Assert.Equal(0f, b[0]); Assert.Equal(127 / 128f, b[1]); Assert.Equal(-1f, b[2]); Assert.Equal(-0.5f, b[3]);
                    Assert.Equal(0, d.Read(b, 4));
                }
                // 24-bit mono
                srv.Routes["/s24"] = new Resource { Data = WavRaw(1, 1, 24, 48000, new byte[] { 0, 0, 0x40, 0, 0, 0xC0 }) };
                using (var d = f.Open(new Uri(srv.Url("/s24")), "", 0))
                {
                    var b = new float[8];
                    Assert.Equal(2, d.Read(b, 4));
                    Assert.Equal(0.5f, b[0]); Assert.Equal(0.5f, b[1]); Assert.Equal(-0.5f, b[2]); Assert.Equal(-0.5f, b[3]);
                    Assert.Equal(48000, d.SampleRate);
                }
                // 32-bit int
                srv.Routes["/s32"] = new Resource { Data = WavRaw(1, 2, 32, 44100, BitConverter.GetBytes(int.MinValue / 2).Concat(BitConverter.GetBytes(1 << 30)).ToArray()) };
                using (var d = f.Open(new Uri(srv.Url("/s32")), "", 0))
                {
                    var b = new float[4];
                    Assert.Equal(1, d.Read(b, 2));
                    Assert.Equal(-0.5f, b[0]); Assert.Equal(0.5f, b[1]);
                }
                // float 32 with a seek: frames 10 ms apart
                var fl = Array.Empty<byte>();
                var fm = new MemoryStream();
                for (int i = 0; i < 800; i++) { fm.Write(BitConverter.GetBytes((float)i / 800), 0, 4); fm.Write(BitConverter.GetBytes(-(float)i / 800), 0, 4); }
                fl = fm.ToArray();
                srv.Routes["/f32"] = new Resource { Data = WavRaw(3, 2, 32, 8000, fl) };
                using (var d = f.Open(new Uri(srv.Url("/f32")), "audio/wav", 40))
                {
                    Assert.Equal(100, d.DurationMs);
                    var b = new float[2];
                    Assert.Equal(1, d.Read(b, 1));
                    Assert.Equal(0.4f, b[0]); Assert.Equal(-0.4f, b[1]);
                }
                // not ours: another MIME → null without a request
                int before = srv.Requests;
                Assert.Null(f.Open(new Uri(srv.Url("/u8")), "audio/mpeg", 0));
                Assert.Equal(before, srv.Requests);
                // MP3-looking bytes with no hint: null after a sniff
                srv.Routes["/mp3"] = new Resource { Data = Encoding.ASCII.GetBytes("ID3\u0003\0\0\0\0\0\0padpadpadpadpad"), ContentType = "application/octet-stream" };
                Assert.Null(f.Open(new Uri(srv.Url("/mp3")), "", 0));
                // missing file → IOException (not a silent null)
                Assert.Throws<IOException>(() => f.Open(new Uri(srv.Url("/missing")), "audio/wav", 0));
            }
        }

        [Fact]
        public void Pause_Resume_Seek_Stop_AndPositions()
        {
            using (var rig = new Rig(paced: true))
            {
                rig.Audio.Routes["/long.wav"] = new Resource { Data = Wav16(Samples(44100 * 8), 44100) };
                Assert.Equal(200, rig.SetAndPlay(rig.Audio.Url("/long.wav")).Status);
                Assert.True(Until(() => rig.State == "PLAYING", 3000));
                var media = rig.Avt("GetMediaInfo");
                Assert.Equal("0:00:08", media.Out["MediaDuration"]);
                Thread.Sleep(1700);
                long p1 = rig.Pos;
                Assert.InRange(p1, 1000, 2000);
                var actions = rig.Avt("GetCurrentTransportActions").Out["Actions"];
                Assert.Contains("Pause", actions);

                Assert.Equal(200, rig.Avt("Pause").Status);
                Assert.Equal("PAUSED_PLAYBACK", rig.State);
                long pa = rig.Pos;
                int fa = rig.Sink.TotalFrames();
                Thread.Sleep(400);
                Assert.Equal(pa, rig.Pos);
                Assert.Equal(fa, rig.Sink.TotalFrames());   // nothing is delivered while paused
                Assert.False(rig.Sink.Last.Closed);

                Assert.Equal(200, rig.Avt("Play", "Speed", "1").Status);
                Assert.True(Until(() => rig.State == "PLAYING", 3000));
                Thread.Sleep(300);
                Assert.True(rig.Pos >= pa);
                Assert.Equal(1, rig.Sink.OpenCount);   // the same session continues

                Assert.Equal(200, rig.Avt("Seek", "Unit", "REL_TIME", "Target", "0:00:05").Status);
                Assert.True(Until(() => rig.Pos >= 5000, 2000));
                Assert.InRange(rig.Pos, 5000, 6500);
                Assert.True(Until(() => rig.Audio.Log.Any(l => l.StartsWith("/long.wav bytes=", StringComparison.Ordinal) && long.Parse(l.Substring(l.IndexOf('=') + 1).TrimEnd('-'), CultureInfo.InvariantCulture) >= 5 * 44100 * 4), 3000), "no Range request for the seek");

                // seek beyond the end, wrong mode, bad target
                Assert.Equal(711, rig.Avt("Seek", "Unit", "REL_TIME", "Target", "0:00:30").FaultCode);
                Assert.Equal(710, rig.Avt("Seek", "Unit", "FRAME", "Target", "1").FaultCode);
                Assert.Equal(711, rig.Avt("Seek", "Unit", "ABS_TIME", "Target", "banana").FaultCode);

                var s = rig.Sink.Last;
                Assert.Equal(200, rig.Avt("Stop").Status);
                Assert.Equal("STOPPED", rig.State);
                Assert.True(s.Closed);
                Assert.Equal(0, rig.Pos);
            }
        }

        [Fact]
        public void Errors_AreUpnpFaults_AndNothingThrows()
        {
            using (var rig = new Rig())
            {
                Assert.Equal(701, rig.Avt("Play", "Speed", "1").FaultCode);                   // no media
                Assert.Equal(716, rig.Avt("SetAVTransportURI", "CurrentURI", "ftp://h/x.mp3", "CurrentURIMetaData", "").FaultCode);
                Assert.Equal(716, rig.Avt("SetAVTransportURI", "CurrentURI", "file:///C:/x.wav", "CurrentURIMetaData", "").FaultCode);
                Assert.Equal(716, rig.Avt("SetAVTransportURI", "CurrentURI", "not a url", "CurrentURIMetaData", "").FaultCode);
                Assert.Equal(714, rig.Avt("SetAVTransportURI", "CurrentURI", "http://h/x.mp4", "CurrentURIMetaData", Didl("v", "a", "video/mp4", "http://h/x.mp4")).FaultCode);
                Assert.Equal(401, rig.Avt("NoSuchAction").FaultCode);
                Assert.Equal(402, rig.Avt("SetAVTransportURI", "CurrentURI", "http://h/x").FaultCode);   // missing argument
                Assert.Equal(718, rig.Soap("AVTransport", AvtType, "Stop", "InstanceID", "7").FaultCode);
                Assert.Equal(402, rig.Soap("AVTransport", AvtType, "Stop", "InstanceID", "abc").FaultCode);
                Assert.Equal(717, rig.Avt("Play", "Speed", "2").FaultCode);
                Assert.Equal(601, rig.Rcs("SetVolume", "Channel", "Master", "DesiredVolume", "101").FaultCode);
                Assert.Equal(402, rig.Rcs("SetVolume", "Channel", "Master", "DesiredVolume", "loud").FaultCode);
                Assert.Equal(402, rig.Rcs("GetVolume", "Channel", "LF").FaultCode);
                Assert.Equal(706, rig.Soap("ConnectionManager", CmType, "GetCurrentConnectionInfo", "ConnectionID", "5").FaultCode);
                // nothing was remembered by the refused calls
                Assert.Equal("NO_MEDIA_PRESENT", rig.State);
                Assert.Equal("", rig.Avt("GetMediaInfo").Out["CurrentURI"]);
                // the SOAPACTION header must agree with the body
                var bad = rig.PostRaw("/AVTransport/control",
                    "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><u:Stop xmlns:u=\"" + AvtType + "\"><InstanceID>0</InstanceID></u:Stop></s:Body></s:Envelope>",
                    "\"" + AvtType + "#Play\"", AvtType, "Stop");
                Assert.Equal(401, bad.FaultCode);
            }
        }

        [Fact]
        public void UnreachableUrl_And_UnknownFormat_StopWithError_NoCrash()
        {
            using (var rig = new Rig())
            {
                // a port nobody listens on
                var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
                int dead = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
                Assert.Equal(200, rig.SetAndPlay("http://127.0.0.1:" + dead + "/x.wav").Status);
                Assert.True(Until(() => rig.State == "STOPPED", 8000));
                Assert.Equal("ERROR_OCCURRED", rig.Avt("GetTransportInfo").Out["CurrentTransportStatus"]);
                Assert.True(rig.Sink.Last == null || rig.Sink.Last.Closed);

                // 404
                Assert.Equal(200, rig.SetAndPlay(rig.Audio.Url("/missing.wav")).Status);
                Assert.True(Until(() => rig.State == "STOPPED", 5000));

                // a format nobody decodes (the managed factory alone): error, not an exception
                rig.Audio.Routes["/x.mp3"] = new Resource { Data = new byte[2000], ContentType = "audio/mpeg" };
                Assert.Equal(200, rig.SetAndPlay(rig.Audio.Url("/x.mp3"), "audio/mpeg").Status);
                Assert.True(Until(() => rig.State == "STOPPED", 5000));
                Assert.Equal("ERROR_OCCURRED", rig.Avt("GetTransportInfo").Out["CurrentTransportStatus"]);
                Assert.Contains(rig.Logs, m => m.Contains("формат не поддержан"));
                // a following good track clears the error
                rig.Audio.Routes["/ok.wav"] = new Resource { Data = Wav16(Samples(4410), 44100) };
                Assert.Equal(200, rig.SetAndPlay(rig.Audio.Url("/ok.wav")).Status);
                Assert.Equal("OK", rig.Avt("GetTransportInfo").Out["CurrentTransportStatus"]);
            }
        }

        [Fact]
        public void SinkRefusesSession_PlayFaults_NothingPlays()
        {
            using (var rig = new Rig())
            {
                rig.Sink.ReturnNull = true;
                rig.Audio.Routes["/a.wav"] = new Resource { Data = Wav16(Samples(4410), 44100) };
                Assert.Equal(200, rig.Avt("SetAVTransportURI", "CurrentURI", rig.Audio.Url("/a.wav"), "CurrentURIMetaData", "").Status);
                Assert.Equal(501, rig.Avt("Play", "Speed", "1").FaultCode);
                Assert.Equal("STOPPED", rig.State);
                Assert.Equal(0, rig.Audio.Requests);
                Assert.Equal(0, rig.Sink.TotalFrames());
            }
        }

        [Fact]
        public void SessionClosedBySink_StopsPlayback()
        {
            using (var rig = new Rig(paced: true))
            {
                rig.Audio.Routes["/long.wav"] = new Resource { Data = Wav16(Samples(44100 * 8), 44100) };
                Assert.Equal(200, rig.SetAndPlay(rig.Audio.Url("/long.wav")).Status);
                Assert.True(Until(() => rig.State == "PLAYING", 3000));
                rig.Sink.Last.Dispose();   // e.g. replaced by AirPlay
                Assert.True(Until(() => rig.State == "STOPPED", 2000));
            }
        }

        [Fact]
        public void NextUri_PlaysAfterTheFirstTrack_ThenStops()
        {
            using (var rig = new Rig())
            {
                rig.Audio.Routes["/1.wav"] = new Resource { Data = Wav16(Samples(8000), 8000) };
                rig.Audio.Routes["/2.wav"] = new Resource { Data = Wav16(Samples(8000), 8000) };
                Assert.Equal(200, rig.Avt("SetNextAVTransportURI", "NextURI", rig.Audio.Url("/2.wav"), "NextURIMetaData", Didl("Второй", "Он", "audio/wav", rig.Audio.Url("/2.wav"))).Status);
                Assert.Equal(200, rig.SetAndPlay(rig.Audio.Url("/1.wav")).Status);
                Assert.True(Until(() => rig.Avt("GetMediaInfo").Out["CurrentURI"].EndsWith("/2.wav", StringComparison.Ordinal), 4000));
                Assert.Equal("", rig.Avt("GetMediaInfo").Out["NextURI"]);
                Assert.True(Until(() => rig.State == "STOPPED", 6000));
                Assert.Equal(1, rig.Sink.OpenCount);   // one session for both tracks
                Assert.Equal(16000, rig.Sink.TotalFrames());
            }
        }

        [Fact]
        public void RenderingControl_Volume_Mute_And_ConnectionManager_Responses()
        {
            using (var rig = new Rig(paced: true))
            {
                Assert.Equal("100", rig.Rcs("GetVolume", "Channel", "Master").Out["CurrentVolume"]);
                Assert.Equal(200, rig.Rcs("SetVolume", "Channel", "Master", "DesiredVolume", "50").Status);
                Assert.Equal("50", rig.Rcs("GetVolume", "Channel", "Master").Out["CurrentVolume"]);
                rig.Audio.Routes["/long.wav"] = new Resource { Data = Wav16(Samples(44100 * 4), 44100) };
                Assert.Equal(200, rig.SetAndPlay(rig.Audio.Url("/long.wav")).Status);
                Assert.True(Until(() => rig.Sink.Last != null, 2000));
                Assert.Equal(0.25f, rig.Sink.Last.Volume, 3);   // the volume set before playing reaches the session; 50 % is a quarter of the gain
                Assert.Equal(200, rig.Rcs("SetVolume", "Channel", "Master", "DesiredVolume", "100").Status);
                Assert.Equal(1f, rig.Sink.Last.Volume, 3);
                Assert.Equal(200, rig.Rcs("SetMute", "Channel", "Master", "DesiredMute", "1").Status);
                Assert.Equal("1", rig.Rcs("GetMute", "Channel", "Master").Out["CurrentMute"]);
                Assert.Equal(0f, rig.Sink.Last.Volume, 3);
                Assert.Equal(200, rig.Rcs("SetMute", "Channel", "Master", "DesiredMute", "0").Status);
                Assert.Equal("FactoryDefaults", rig.Rcs("ListPresets").Out["CurrentPresetNameList"]);
                Assert.Equal(200, rig.Rcs("SelectPreset", "PresetName", "FactoryDefaults").Status);
                Assert.Equal(701, rig.Rcs("SelectPreset", "PresetName", "Other").FaultCode);

                var pi = rig.Soap("ConnectionManager", CmType, "GetProtocolInfo");
                Assert.Equal("", pi.Out["Source"]);
                Assert.Contains("http-get:*:audio/L16;rate=44100;channels=2:DLNA.ORG_PN=LPCM", pi.Out["Sink"]);
                Assert.Contains("http-get:*:audio/wav:*", pi.Out["Sink"]);
                Assert.DoesNotContain("mpeg", pi.Out["Sink"]);   // only what is really decodable
                Assert.Equal("0", rig.Soap("ConnectionManager", CmType, "GetCurrentConnectionIDs").Out["ConnectionIDs"]);
                var ci = rig.Soap("ConnectionManager", CmType, "GetCurrentConnectionInfo", "ConnectionID", "0");
                Assert.Equal("Input", ci.Out["Direction"]);
                Assert.Equal("OK", ci.Out["Status"]);

                // the reference responses of the transport actions: well-formed, with the expected elements
                Assert.Equal<string>(["CurrentSpeed", "CurrentTransportState", "CurrentTransportStatus"], rig.Avt("GetTransportInfo").Out.Keys.OrderBy(x => x).ToArray());
                string[] mediaKeys = ["MediaDuration", "NrTracks", "CurrentURI", "CurrentURIMetaData", "NextURI", "NextURIMetaData", "PlayMedium", "RecordMedium", "WriteStatus"];
                Assert.Equal(mediaKeys.OrderBy(x => x),
                    rig.Avt("GetMediaInfo").Out.Keys.OrderBy(x => x).ToArray());
                Assert.Equal<string>(["AbsCount", "AbsTime", "RelCount", "RelTime", "Track", "TrackDuration", "TrackMetaData", "TrackURI"],
                    rig.Avt("GetPositionInfo").Out.Keys.OrderBy(x => x).ToArray());
                Assert.Equal("NORMAL", rig.Avt("GetTransportSettings").Out["PlayMode"]);
                Assert.Equal("NETWORK", rig.Avt("GetDeviceCapabilities").Out["PlayMedia"]);
                var raw = rig.Avt("GetTransportInfo");
                Assert.Contains("xmlns:u=\"" + AvtType + "\"", raw.Body);
                Assert.Contains("<u:GetTransportInfoResponse", raw.Body);
            }
        }

        [Fact]
        public void Gena_Subscribe_InitialEvent_And_LastChange_OnPlayAndStop()
        {
            using (var rig = new Rig(paced: true))
            using (var ev = new EventListener())
            {
                rig.Audio.Routes["/long.wav"] = new Resource { Data = Wav16(Samples(44100 * 4), 44100) };
                var sub = new HttpRequestMessage(new HttpMethod("SUBSCRIBE"), rig.Base + "/AVTransport/event");
                sub.Headers.TryAddWithoutValidation("CALLBACK", "<http://127.0.0.1:" + ev.Port + "/cb>");
                sub.Headers.TryAddWithoutValidation("NT", "upnp:event");
                sub.Headers.TryAddWithoutValidation("TIMEOUT", "Second-120");
                string sid;
                using (var resp = rig.Send(sub))
                {
                    Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                    sid = resp.Headers.GetValues("SID").Single();
                    Assert.StartsWith("uuid:", sid);
                    Assert.Equal("Second-120", resp.Headers.GetValues("TIMEOUT").Single());
                }
                Assert.True(ev.Events.TryTake(out var first, 3000), "no initial event");
                Assert.Equal("0", first.Headers["SEQ"]);
                Assert.Equal(sid, first.Headers["SID"]);
                Assert.Equal("upnp:propchange", first.Headers["NTS"]);
                Assert.Equal("NO_MEDIA_PRESENT", EventListener.LastChangeValue(first.Body, "TransportState"));
                Assert.NotNull(EventListener.LastChangeValue(first.Body, "CurrentTransportActions"));

                Assert.Equal(200, rig.SetAndPlay(rig.Audio.Url("/long.wav")).Status);
                string seen = "";
                var sw = Stopwatch.StartNew();
                long lastSeq = 0;
                while (!seen.Contains("PLAYING") && sw.ElapsedMilliseconds < 4000)
                {
                    if (ev.Events.TryTake(out var e, 200))
                    {
                        long seq = long.Parse(e.Headers["SEQ"], CultureInfo.InvariantCulture);
                        Assert.True(seq > lastSeq);
                        lastSeq = seq;
                        string st = EventListener.LastChangeValue(e.Body, "TransportState");
                        if (st != null) seen += st + ";";
                    }
                }
                Assert.Contains("PLAYING", seen);
                Assert.Equal(200, rig.Avt("Stop").Status);
                string stopped = null;
                sw.Restart();
                while (stopped != "STOPPED" && sw.ElapsedMilliseconds < 4000)
                    if (ev.Events.TryTake(out var e, 200)) stopped = EventListener.LastChangeValue(e.Body, "TransportState") ?? stopped;
                Assert.Equal("STOPPED", stopped);

                // renew and unsubscribe
                var renew = new HttpRequestMessage(new HttpMethod("SUBSCRIBE"), rig.Base + "/AVTransport/event");
                renew.Headers.TryAddWithoutValidation("SID", sid);
                renew.Headers.TryAddWithoutValidation("TIMEOUT", "Second-300");
                using (var resp = rig.Send(renew)) Assert.Equal("Second-300", resp.Headers.GetValues("TIMEOUT").Single());
                var bogus = new HttpRequestMessage(new HttpMethod("SUBSCRIBE"), rig.Base + "/AVTransport/event");
                bogus.Headers.TryAddWithoutValidation("SID", "uuid:nope");
                using (var resp = rig.Send(bogus)) Assert.Equal(HttpStatusCode.PreconditionFailed, resp.StatusCode);
                var un = new HttpRequestMessage(new HttpMethod("UNSUBSCRIBE"), rig.Base + "/AVTransport/event");
                un.Headers.TryAddWithoutValidation("SID", sid);
                using (var resp = rig.Send(un)) Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                while (ev.Events.TryTake(out _)) { }
                rig.Rcs("SetVolume", "Channel", "Master", "DesiredVolume", "30");
                rig.Avt("SetAVTransportURI", "CurrentURI", "http://127.0.0.1:1/x", "CurrentURIMetaData", "");
                Assert.False(ev.Events.TryTake(out _, 600), "an unsubscribed controller still gets events");
            }
        }

        [Fact]
        public void Gena_RenderingControl_VolumeEvent_And_CallbackToThirdHostRefused()
        {
            using (var rig = new Rig())
            using (var ev = new EventListener())
            {
                var third = new HttpRequestMessage(new HttpMethod("SUBSCRIBE"), rig.Base + "/RenderingControl/event");
                third.Headers.TryAddWithoutValidation("CALLBACK", "<http://10.9.8.7:" + ev.Port + "/cb>");
                third.Headers.TryAddWithoutValidation("NT", "upnp:event");
                using (var resp = rig.Send(third)) Assert.Equal(HttpStatusCode.PreconditionFailed, resp.StatusCode);

                var sub = new HttpRequestMessage(new HttpMethod("SUBSCRIBE"), rig.Base + "/RenderingControl/event");
                sub.Headers.TryAddWithoutValidation("CALLBACK", "<http://127.0.0.1:" + ev.Port + "/cb>");
                sub.Headers.TryAddWithoutValidation("NT", "upnp:event");
                using (var resp = rig.Send(sub)) Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.True(ev.Events.TryTake(out var first, 3000));
                Assert.Equal("100", EventListener.LastChangeValue(first.Body, "Volume"));
                rig.Rcs("SetVolume", "Channel", "Master", "DesiredVolume", "42");
                Assert.True(ev.Events.TryTake(out var second, 3000));
                Assert.Equal("42", EventListener.LastChangeValue(second.Body, "Volume"));
                Assert.Equal("1", second.Headers["SEQ"]);
            }
        }

        [Fact]
        public void Ssdp_MSearch_Answers_Alive_Announced_ByeBye_OnDispose()
        {
            using (var cap = new UdpCapture())
            {
                int ssdpPort = FreeUdpPort();
                var gate = new FakeGate();
                var opt = new DlnaOptions
                {
                    HttpBind = IPAddress.Loopback,
                    FirstHttpPort = 18700 + new Random().Next(0, 300),
                    SsdpListen = new IPEndPoint(IPAddress.Loopback, ssdpPort),
                    NotifyTarget = new IPEndPoint(IPAddress.Loopback, cap.Port),
                    JoinMulticast = false,
                    Interfaces = new[] { IPAddress.Loopback },
                    AliveSeconds = 3600,
                    SearchPerAddressMs = 0,   // this test fires many searches from one address; the limit has its own tests
                    SearchGlobalPerSec = 0,
                };
                {
                    var rx = new DlnaReceiver("SSDP-тест", gate, new FakeSink(gate), new ManagedMediaDecoderFactory(), opt);
                    rx.Start();
                    try
                    {
                        int port = rx.HttpPort;
                        Assert.True(Until(() => cap.Packets.Count(p => p.Contains("ssdp:alive")) >= 6, 3000), "no alive");
                        var alive = cap.Packets.Where(p => p.Contains("ssdp:alive")).ToList();
                        Assert.All(alive, p =>
                        {
                            Assert.StartsWith("NOTIFY * HTTP/1.1", p);
                            Assert.Contains("LOCATION: http://127.0.0.1:" + port + "/description.xml", p);
                            Assert.Contains("CACHE-CONTROL: max-age=", p);
                            Assert.Contains("USN: uuid:" + rx.Uuid, p);
                        });
                        var nts = alive.Select(p => p.Split("\r\n", StringSplitOptions.None).First(l => l.StartsWith("NT: ", StringComparison.Ordinal))).Distinct().ToList();
                        Assert.Contains("NT: upnp:rootdevice", nts);
                        Assert.Contains("NT: urn:schemas-upnp-org:device:MediaRenderer:1", nts);
                        Assert.Contains("NT: " + AvtType, nts);
                        Assert.Contains("NT: " + RcsType, nts);
                        Assert.Contains("NT: " + CmType, nts);
                        Assert.Contains("NT: uuid:" + rx.Uuid, nts);

                        List<string> Search(string st)
                        {
                            using (var c = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                            {
                                c.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                                c.ReceiveTimeout = 700;
                                var req = Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 1\r\nST: " + st + "\r\n\r\n");
                                c.SendTo(req, new IPEndPoint(IPAddress.Loopback, ssdpPort));
                                var res = new List<string>();
                                var buf = new byte[2048];
                                while (true)
                                {
                                    try { int n = c.Receive(buf); res.Add(Encoding.ASCII.GetString(buf, 0, n)); }
                                    catch (SocketException) { break; }
                                }
                                return res;
                            }
                        }

                        var all = Search("ssdp:all");
                        Assert.Equal(6, all.Count);
                        Assert.All(all, p =>
                        {
                            Assert.StartsWith("HTTP/1.1 200 OK", p);
                            Assert.Contains("LOCATION: http://127.0.0.1:" + port + "/description.xml", p);
                            Assert.Contains("CACHE-CONTROL: max-age=1800", p);
                            Assert.Contains("SERVER: ", p);
                            Assert.Contains("EXT:", p);
                        });
                        var one = Search("urn:schemas-upnp-org:device:MediaRenderer:1");
                        Assert.Single(one);
                        Assert.Contains("ST: urn:schemas-upnp-org:device:MediaRenderer:1", one[0]);
                        Assert.Contains("USN: uuid:" + rx.Uuid + "::urn:schemas-upnp-org:device:MediaRenderer:1", one[0]);
                        Assert.Single(Search("upnp:rootdevice"));
                        Assert.Single(Search("uuid:" + rx.Uuid));
                        Assert.Single(Search(AvtType));
                        Assert.Empty(Search("urn:schemas-upnp-org:device:MediaServer:1"));
                        Assert.Empty(Search("urn:schemas-upnp-org:device:MediaRenderer:2"));

                        // garbage and a wrong MAN are ignored
                        using (var c = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                        {
                            c.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                            c.ReceiveTimeout = 400;
                            c.SendTo(Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nMAN: \"other\"\r\nST: ssdp:all\r\n\r\n"), new IPEndPoint(IPAddress.Loopback, ssdpPort));
                            c.SendTo(new byte[] { 1, 2, 3, 0xFF }, new IPEndPoint(IPAddress.Loopback, ssdpPort));
                            Assert.Throws<SocketException>(() => c.Receive(new byte[512]));
                        }
                    }
                    finally { rx.Dispose(); }

                    // byebye for every NT, and the HTTP port is closed
                    Assert.True(Until(() => cap.Packets.Count(p => p.Contains("ssdp:byebye")) >= 6, 2000), "no byebye");
                    var bye = cap.Packets.First(p => p.Contains("ssdp:byebye"));
                    Assert.StartsWith("NOTIFY * HTTP/1.1", bye);
                    Assert.Contains("USN: uuid:", bye);
                    Assert.DoesNotContain("LOCATION", bye);
                }
            }
        }

        [Fact]
        public void Ssdp_PortIsShared_WithAnotherListener_InBothOrders()
        {
            for (int order = 0; order < 2; order++)
            {
                int ssdpPort = FreeUdpPort();
                var gate = new FakeGate();
                using (var cap = new UdpCapture())
                using (var other = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    var opt = new DlnaOptions
                    {
                        HttpBind = IPAddress.Loopback,
                        FirstHttpPort = 18700 + new Random().Next(0, 300),
                        SsdpListen = new IPEndPoint(IPAddress.Loopback, ssdpPort),
                        NotifyTarget = new IPEndPoint(IPAddress.Loopback, cap.Port),
                        JoinMulticast = false,
                        Interfaces = new[] { IPAddress.Loopback },
                    };
                    void BindOther()
                    {
                        other.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                        other.Bind(new IPEndPoint(IPAddress.Loopback, ssdpPort));   // like the Windows SSDP service
                    }
                    if (order == 0) BindOther();
                    using (var rx = new DlnaReceiver("shared", gate, new FakeSink(gate), new ManagedMediaDecoderFactory(), opt))
                    {
                        rx.Start();   // must not fail with "address in use"
                        if (order == 1) BindOther();
                        Assert.True(Until(() => cap.Packets.Any(p => p.Contains("ssdp:alive")), 2000));
                    }
                }
            }
        }

        [Fact]
        public void Dispose_ClosesHttpPort_And_SilencesSsdp_NoAnnouncementsBeforeStart()
        {
            // not started: nothing in the network, nothing open
            using (var idle = new Rig(start: false))
            {
                Thread.Sleep(300);
                Assert.Empty(idle.Notify.Packets);
                Assert.Equal(0, idle.Receiver.HttpPort);
                idle.Receiver.Dispose();
                Assert.Empty(idle.Notify.Packets);
            }
            using (var rig = new Rig())
            {
                int port = rig.Receiver.HttpPort;
                Assert.InRange(port, 18200, 18800);
                Assert.Equal(200, rig.Get("/description.xml").Status);
                rig.Receiver.Dispose();
                Assert.Throws<SocketException>(() =>
                {
                    using (var c = new TcpClient()) c.Connect(IPAddress.Loopback, port);
                });
                // the SSDP socket is closed as well: a search gets no answer
                using (var c = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    c.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                    c.ReceiveTimeout = 400;
                    try { c.SendTo(Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nMAN: \"ssdp:discover\"\r\nMX: 1\r\nST: ssdp:all\r\n\r\n"), new IPEndPoint(IPAddress.Loopback, rig.SsdpPort)); } catch (SocketException) { }
                    Assert.Throws<SocketException>(() => c.Receive(new byte[512]));
                }
                Assert.True(Until(() => rig.Notify.Packets.Count(p => p.Contains("ssdp:byebye")) >= 6, 2000));
                Assert.Throws<ObjectDisposedException>(() => rig.Receiver.Start());
            }
        }

        [Fact]
        public void DisposeWhilePlaying_StopsSessionAndDownload()
        {
            var rig = new Rig(paced: true);
            try
            {
                rig.Audio.Routes["/long.wav"] = new Resource { Data = Wav16(Samples(44100 * 10), 44100), ThrottleMsPer8K = 5 };
                Assert.Equal(200, rig.SetAndPlay(rig.Audio.Url("/long.wav")).Status);
                Assert.True(Until(() => rig.State == "PLAYING", 3000));
                var s = rig.Sink.Last;
                var sw = Stopwatch.StartNew();
                rig.Receiver.Dispose();
                Assert.True(sw.ElapsedMilliseconds < 3000, "Dispose took " + sw.ElapsedMilliseconds);
                Assert.True(s.Closed);
                Assert.True(Until(() => rig.Audio.Aborted >= 1, 2000), "download was not aborted");
            }
            finally { rig.Dispose(); }
        }

        // ---- fail-closed -----------------------------------------------------------------------------------

        [Fact]
        public void GateDenies_403OnEverything_SilenceOnMSearch_NoSamples_NoAudioRequests()
        {
            using (var rig = new Rig())
            using (var ev = new EventListener())
            {
                rig.Gate.Allow = false;
                rig.Audio.Routes["/a.wav"] = new Resource { Data = Wav16(Samples(4410), 44100) };
                Assert.Equal(403, rig.Get("/description.xml").Status);
                Assert.Equal(403, rig.Get("/AVTransport/scpd.xml").Status);
                Assert.Equal(403, rig.Get("/RenderingControl/scpd.xml").Status);
                Assert.Equal(403, rig.Get("/ConnectionManager/scpd.xml").Status);
                Assert.Equal(403, rig.Get("/does-not-exist").Status);
                Assert.Equal(403, rig.Avt("SetAVTransportURI", "CurrentURI", rig.Audio.Url("/a.wav"), "CurrentURIMetaData", "").Status);
                Assert.Equal(403, rig.Avt("Play", "Speed", "1").Status);
                Assert.Equal(403, rig.Avt("GetTransportInfo").Status);
                Assert.Equal(403, rig.Rcs("SetVolume", "Channel", "Master", "DesiredVolume", "10").Status);
                Assert.Equal(403, rig.Soap("ConnectionManager", CmType, "GetProtocolInfo").Status);
                var sub = new HttpRequestMessage(new HttpMethod("SUBSCRIBE"), rig.Base + "/AVTransport/event");
                sub.Headers.TryAddWithoutValidation("CALLBACK", "<http://127.0.0.1:" + ev.Port + "/cb>");
                sub.Headers.TryAddWithoutValidation("NT", "upnp:event");
                using (var resp = rig.Send(sub)) Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
                Assert.False(ev.Events.TryTake(out _, 400), "a refused subscriber got an event");

                // M-SEARCH: silence
                using (var c = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    c.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                    c.ReceiveTimeout = 600;
                    c.SendTo(Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nMAN: \"ssdp:discover\"\r\nMX: 1\r\nST: ssdp:all\r\n\r\n"), new IPEndPoint(IPAddress.Loopback, rig.SsdpPort));
                    Assert.Throws<SocketException>(() => c.Receive(new byte[2048]));
                }

                Assert.Equal(0, rig.Audio.Requests);
                Assert.Equal(0, rig.Sink.OpenCount);
                Assert.Equal(0, rig.Sink.TotalFrames());
                Assert.All(rig.Gate.Seen, s => Assert.StartsWith("Dlna/ip:127.0.0.1", s));

                // allowed again: the URL was never remembered, and now everything works
                rig.Gate.Allow = true;
                Assert.Equal("NO_MEDIA_PRESENT", rig.State);
                Assert.Equal("", rig.Avt("GetMediaInfo").Out["CurrentURI"]);
            }
        }

        [Fact]
        public void GateRevoked_DuringPlay_StopsWithinOneSecond_DownloadAborted()
        {
            using (var rig = new Rig(paced: true))
            {
                rig.Audio.Routes["/long.wav"] = new Resource { Data = Wav16(Samples(44100 * 20), 44100), ThrottleMsPer8K = 5 };
                Assert.Equal(200, rig.SetAndPlay(rig.Audio.Url("/long.wav")).Status);
                Assert.True(Until(() => rig.State == "PLAYING", 3000));
                var s = rig.Sink.Last;
                Thread.Sleep(300);

                rig.Gate.Allow = false;
                var sw = Stopwatch.StartNew();
                rig.Gate.RaiseChanged();
                Assert.True(Until(() => s.Closed, 1000), "session still open 1 s after the revocation");
                Assert.True(Until(() => rig.Receiver.TransportState == "STOPPED", 1000), "state: " + rig.Receiver.TransportState);
                Assert.True(sw.ElapsedMilliseconds <= 1000, "took " + sw.ElapsedMilliseconds);
                Assert.True(Until(() => rig.Audio.Aborted >= 1, 1500), "the download was not aborted");
                int frames = s.Frames();
                Thread.Sleep(400);
                Assert.True(frames == s.Frames(), "frames after stop: " + frames + " -> " + s.Frames());   // not a sample after the stop

                // the controller is refused now, and a later allow does not resume anything
                { var g = rig.Avt("GetTransportInfo"); Assert.True(g.Status == 403, "status after revoke: " + g.Status); }
                rig.Gate.Allow = true;
                rig.Gate.RaiseChanged();
                Thread.Sleep(300);
                Assert.Equal("STOPPED", rig.State);
                Assert.Equal(frames, s.Frames());
            }
        }

        [Fact]
        public void GateRevoked_RemovesSubscription()
        {
            using (var rig = new Rig())
            using (var ev = new EventListener())
            {
                var sub = new HttpRequestMessage(new HttpMethod("SUBSCRIBE"), rig.Base + "/RenderingControl/event");
                sub.Headers.TryAddWithoutValidation("CALLBACK", "<http://127.0.0.1:" + ev.Port + "/cb>");
                sub.Headers.TryAddWithoutValidation("NT", "upnp:event");
                using (var resp = rig.Send(sub)) Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.True(ev.Events.TryTake(out _, 3000));
                rig.Gate.Allow = false;
                rig.Gate.RaiseChanged();
                Thread.Sleep(300);
                rig.Gate.Allow = true;   // even if it is allowed again the subscription is gone: the controller must subscribe anew
                rig.Rcs("SetVolume", "Channel", "Master", "DesiredVolume", "20");
                Assert.False(ev.Events.TryTake(out _, 600));
            }
        }

        // ---- robustness ------------------------------------------------------------------------------------

        static string RawExchange(int port, string request, int readMs = 2000)
        {
            using (var c = new TcpClient())
            {
                c.Connect(IPAddress.Loopback, port);
                c.ReceiveTimeout = readMs;
                var s = c.GetStream();
                var b = Encoding.UTF8.GetBytes(request);
                s.Write(b, 0, b.Length);
                var ms = new MemoryStream();
                var buf = new byte[4096];
                try { int n; while ((n = s.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n); } catch (IOException) { }
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        [Fact]
        public void MalformedInput_Hostile_DoesNotCrash()
        {
            using (var rig = new Rig())
            {
                int port = rig.Receiver.HttpPort;
                // broken XML
                Assert.Equal(400, rig.PostRaw("/AVTransport/control", "<s:Envelope><oops").Status);
                Assert.Equal(400, rig.PostRaw("/AVTransport/control", "").Status);
                Assert.Equal(400, rig.PostRaw("/AVTransport/control", "<a/>").Status);
                // a DTD / external entity is refused outright (never resolved)
                string xxe = "<?xml version=\"1.0\"?><!DOCTYPE x [<!ENTITY e SYSTEM \"" + rig.Audio.Url("/secret") + "\">]><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><u:Stop xmlns:u=\"" + AvtType + "\"><InstanceID>&e;</InstanceID></u:Stop></s:Body></s:Envelope>";
                Assert.Equal(400, rig.PostRaw("/AVTransport/control", xxe).Status);
                Assert.Equal(0, rig.Audio.Requests);
                // a billion laughs
                string bomb = "<?xml version=\"1.0\"?><!DOCTYPE l [<!ENTITY a \"aaaaaaaaaa\"><!ENTITY b \"&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;\">]><l>&b;</l>";
                Assert.Equal(400, rig.PostRaw("/AVTransport/control", bomb).Status);
                // too big
                Assert.Equal(413, rig.PostRaw("/AVTransport/control", new string('x', 300 * 1024)).Status);
                // garbage request lines
                Assert.Contains("400", RawExchange(port, "GARBAGE\r\n\r\n").Split('\n')[0]);
                Assert.Contains("431", RawExchange(port, "GET /" + new string('a', 20000) + " HTTP/1.1\r\n\r\n").Split('\n')[0]);
                Assert.Contains("400", RawExchange(port, "GET / HTTP/1.1\r\nbroken header\r\n\r\n").Split('\n')[0]);
                // wrong content length
                Assert.Contains("400", RawExchange(port, "POST /AVTransport/control HTTP/1.1\r\nContent-Length: abc\r\n\r\n").Split('\n')[0]);
                Assert.Contains("413", RawExchange(port, "POST /AVTransport/control HTTP/1.1\r\nContent-Length: 99999999\r\n\r\n").Split('\n')[0]);
                // wrong method
                Assert.Contains("405", RawExchange(port, "DELETE /description.xml HTTP/1.1\r\nConnection: close\r\n\r\n").Split('\n')[0]);
                Assert.Equal("NO_MEDIA_PRESENT", rig.State);
            }
        }

        [Fact]
        public void ChunkedBody_And_KeepAlive_Work_And_SlowHeadersCannotBlockOthers()
        {
            using (var rig = new Rig())
            {
                int port = rig.Receiver.HttpPort;
                string body = "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><u:GetTransportInfo xmlns:u=\"" + AvtType + "\"><InstanceID>0</InstanceID></u:GetTransportInfo></s:Body></s:Envelope>";
                string h1 = body.Substring(0, 40), h2 = body.Substring(40);
                string req = "POST /AVTransport/control HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\nContent-Type: text/xml\r\n\r\n" +
                             h1.Length.ToString("X", CultureInfo.InvariantCulture) + "\r\n" + h1 + "\r\n" + h2.Length.ToString("X", CultureInfo.InvariantCulture) + "\r\n" + h2 + "\r\n0\r\n\r\n";
                // two requests on one connection (keep-alive), the second asks to close
                string two = req + "GET /description.xml HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n";
                string res = RawExchange(port, two);
                Assert.Contains("HTTP/1.1 200 OK", res);
                Assert.Contains("<CurrentTransportState>NO_MEDIA_PRESENT</CurrentTransportState>", res);
                Assert.Contains("<friendlyName>Тест-колонка</friendlyName>", res);
                Assert.Equal(2, res.Split("HTTP/1.1 200 OK", StringSplitOptions.None).Length - 1);

                // a client that opens connections and says nothing does not stop the others
                var idle = new List<TcpClient>();
                try
                {
                    for (int i = 0; i < 10; i++) { var c = new TcpClient(); c.Connect(IPAddress.Loopback, port); idle.Add(c); }
                    var one = idle[0].GetStream();
                    one.Write(Encoding.ASCII.GetBytes("GET /desc"), 0, 9);   // a half request line
                    Assert.Equal(200, rig.Get("/description.xml").Status);
                }
                finally { foreach (var c in idle) c.Dispose(); }
            }
        }

        [Fact]
        public void FaultResponse_HasUpnpErrorStructure()
        {
            using (var rig = new Rig())
            {
                var r = rig.Avt("Play", "Speed", "1");
                Assert.Equal(500, r.Status);
                var err = r.Doc.Descendants().First(e => e.Name.LocalName == "UPnPError");
                Assert.Equal("urn:schemas-upnp-org:control-1-0", err.Name.NamespaceName);
                Assert.Equal("701", err.Elements().First(e => e.Name.LocalName == "errorCode").Value);
                Assert.False(string.IsNullOrEmpty(err.Elements().First(e => e.Name.LocalName == "errorDescription").Value));
                Assert.Equal("UPnPError", r.Doc.Descendants().First(e => e.Name.LocalName == "faultstring").Value);
            }
        }

        [Fact]
        public void TimeFormat_RoundTrips()
        {
            Assert.Equal("0:00:00", Upnp.FormatTime(-5));
            Assert.Equal("1:02:03", Upnp.FormatTime(3723999));
            Assert.True(Upnp.TryParseTime("0:01:30.500", out long ms));
            Assert.Equal(90500, ms);
            Assert.True(Upnp.TryParseTime("+1:00:00", out ms));
            Assert.Equal(3600000, ms);
            Assert.False(Upnp.TryParseTime("1:99:00", out _));
            Assert.False(Upnp.TryParseTime("-0:00:01", out _));
            Assert.False(Upnp.TryParseTime("12", out _));
        }

        // ---- security review: network, ownership, limits ---------------------------------------------------

        static IPAddress OwnLanAddress()
        {
            foreach (var n in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up || n.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                foreach (var u in n.GetIPProperties().UnicastAddresses)
                    if (u.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(u.Address) && !u.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                        return u.Address;
            }
            return null;
        }

        /// <summary>Accepts connections, reads the request and then says what it was told to (maybe nothing) and holds the socket.</summary>
        sealed class StallServer : IDisposable
        {
            readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            volatile bool stop;
            public int Requests, ClosedByClient;
            /// <summary>Sent right after the request; then silence.</summary>
            public byte[] Head = Array.Empty<byte>();

            public StallServer()
            {
                listener.Start();
                new Thread(Accept) { IsBackground = true }.Start();
            }

            public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
            public string Url(string path) => "http://127.0.0.1:" + Port + path;

            void Accept()
            {
                while (!stop)
                {
                    TcpClient c;
                    try { c = listener.AcceptTcpClient(); } catch (Exception) { return; }
                    ThreadPool.QueueUserWorkItem(_ => Hold(c));
                }
            }

            void Hold(TcpClient c)
            {
                try
                {
                    using (c)
                    {
                        var s = c.GetStream();
                        int state = 0;
                        while (state < 4)
                        {
                            int b = s.ReadByte();
                            if (b < 0) return;
                            state = (b == '\r' && (state == 0 || state == 2)) || (b == '\n' && (state == 1 || state == 3)) ? state + 1 : (b == '\r' ? 1 : 0);
                        }
                        Interlocked.Increment(ref Requests);
                        if (Head.Length > 0) s.Write(Head, 0, Head.Length);
                        while (!stop)
                            if (c.Client.Poll(100000, SelectMode.SelectRead) && c.Client.Available == 0) { Interlocked.Increment(ref ClosedByClient); return; }
                    }
                }
                catch (Exception) { Interlocked.Increment(ref ClosedByClient); }
            }

            public void Dispose()
            {
                stop = true;
                try { listener.Stop(); } catch (Exception) { }
            }
        }

        /// <summary>Answers every request with the raw bytes registered for its path, then closes.</summary>
        sealed class ScriptServer : IDisposable
        {
            readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            public readonly ConcurrentDictionary<string, byte[]> Routes = new ConcurrentDictionary<string, byte[]>();

            public ScriptServer()
            {
                listener.Start();
                new Thread(Accept) { IsBackground = true }.Start();
            }

            public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

            void Accept()
            {
                while (true)
                {
                    TcpClient c;
                    try { c = listener.AcceptTcpClient(); } catch (Exception) { return; }
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            using (c)
                            {
                                var sr = new StreamReader(c.GetStream(), Encoding.ASCII);
                                string line = sr.ReadLine();
                                while (!string.IsNullOrEmpty(sr.ReadLine())) { }
                                string path = line.Split(' ')[1];
                                var data = Routes.TryGetValue(path, out var d) ? d : Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n");
                                c.GetStream().Write(data, 0, data.Length);
                            }
                        }
                        catch (Exception) { }
                    });
                }
            }

            public void Dispose() { try { listener.Stop(); } catch (Exception) { } }
        }

        static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);

        static byte[] ReadAll(HttpMediaStream s)
        {
            var ms = new MemoryStream();
            var buf = new byte[1000];
            int n;
            while ((n = s.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n);
            return ms.ToArray();
        }

        static byte[] WavFmt(int tag, int channels, int bits, int rate, int blockAlign, int dataLen = 64)
        {
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write(Ascii("RIFF")); w.Write(36 + dataLen); w.Write(Ascii("WAVE"));
            w.Write(Ascii("fmt ")); w.Write(16); w.Write((short)tag); w.Write((short)channels); w.Write(rate); w.Write(rate * 4); w.Write((ushort)blockAlign); w.Write((short)bits);
            w.Write(Ascii("data")); w.Write(dataLen); w.Write(new byte[dataLen]);
            return ms.ToArray();
        }

        [Fact]
        public void NetGuard_RefusesLoopbackLinkLocalUnspecifiedMulticastBroadcastAndOwn_AllowsPrivateLan()
        {
            foreach (var a in new[] { "127.0.0.1", "127.5.5.5", "::1", "169.254.169.254", "169.254.1.1", "fe80::1", "0.0.0.0", "::", "224.0.0.251", "239.255.255.250", "ff02::c", "255.255.255.255", "::ffff:127.0.0.1", "::ffff:169.254.169.254", "::127.0.0.1", "64:ff9b::7f00:1" })
                Assert.True(NetGuard.IsForbidden(IPAddress.Parse(a), false), a);
            var own = new HashSet<string>(System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(u => u.Address.ToString()));
            foreach (var a in new[] { "10.254.253.252", "172.16.5.5", "172.31.255.1", "192.168.254.253", "8.8.8.8", "fd00::1234", "::ffff:192.168.254.253" })
                if (!own.Contains(a)) Assert.False(NetGuard.IsForbidden(IPAddress.Parse(a), false), a);
            // the test switch opens loopback and nothing else
            Assert.False(NetGuard.IsForbidden(IPAddress.Loopback, true));
            Assert.False(NetGuard.IsForbidden(IPAddress.IPv6Loopback, true));
            Assert.True(NetGuard.IsForbidden(IPAddress.Parse("169.254.169.254"), true));
            Assert.True(NetGuard.IsForbidden(IPAddress.Parse("0.0.0.0"), true));
            var lan = OwnLanAddress();
            if (lan != null)
            {
                Assert.True(NetGuard.IsForbidden(lan, false));
                Assert.True(NetGuard.IsForbidden(lan, true));   // the PC's own LAN address stays refused even in tests
            }
        }

        [Fact]
        public void Ssrf_RefusedAddresses_Fault_Or_Stopped_AndNeverARequest()
        {
            var lan = OwnLanAddress();
            using (var lanSrv = new AudioServer(IPAddress.Any))
            using (var rig = new Rig(allowLoopback: false, tweak: o => o.MediaResolver = h =>
                h == "meta.test" ? new[] { IPAddress.Parse("169.254.169.254") } :
                h == "self.test" && lan != null ? new[] { lan } :
                h == "loop.test" ? new[] { IPAddress.Loopback, IPAddress.IPv6Loopback } : null))
            {
                var wav = Wav16(Samples(4410), 44100);
                rig.Audio.Routes["/a.wav"] = new Resource { Data = wav };
                lanSrv.Routes["/a.wav"] = new Resource { Data = wav };

                // literal addresses are refused at once, by the SOAP action
                var literals = new List<string> { rig.Audio.Url("/a.wav"), "http://[::1]:" + rig.Audio.Port + "/a.wav", "http://169.254.169.254/latest/meta-data", "http://0.0.0.0:80/x", "http://127.1.2.3/x", "http://[fe80::1]/x", "http://224.0.0.1/x" };
                if (lan != null) literals.Add(lanSrv.UrlAt(lan, "/a.wav"));
                foreach (var u in literals)
                    Assert.Equal(716, rig.Avt("SetAVTransportURI", "CurrentURI", u, "CurrentURIMetaData", "").FaultCode);
                Assert.Equal("NO_MEDIA_PRESENT", rig.State);
                Assert.Equal("", rig.Avt("GetMediaInfo").Out["CurrentURI"]);

                // names are accepted, resolved by the download, and refused there: STOPPED with an error, quickly, nothing requested
                var names = new List<string> { "meta.test", "loop.test", "localhost" };
                if (lan != null) names.Add("self.test");
                foreach (var name in names)
                {
                    var sw = Stopwatch.StartNew();
                    Assert.Equal(200, rig.SetAndPlay("http://" + name + ":" + rig.Audio.Port + "/a.wav").Status);
                    Assert.True(Until(() => rig.State == "STOPPED", 3000), name + ": " + rig.State);
                    Assert.True(sw.ElapsedMilliseconds < 3000);
                    Assert.Equal("ERROR_OCCURRED", rig.Avt("GetTransportInfo").Out["CurrentTransportStatus"]);
                }
                lock (rig.Logs) Assert.Contains(rig.Logs, m => m.Contains("запрещён"));
                Assert.Equal(0, rig.Audio.Requests);
                Assert.Equal(0, lanSrv.Requests);
                Assert.Equal(0, rig.Sink.TotalFrames());
            }
        }

        [Fact]
        public void Ssrf_Redirect_To_LinkLocal_Or_OwnAddress_IsRefused_NoRequestToTheTarget()
        {
            var lan = OwnLanAddress();
            using (var target = new AudioServer(IPAddress.Any))
            using (var rig = new Rig())   // loopback is allowed here, so the first hop works; the target hops must still be refused
            {
                target.Routes["/a.wav"] = new Resource { Data = Wav16(Samples(4410), 44100) };
                rig.Audio.Routes["/to-meta"] = new Resource { Redirect = "http://169.254.169.254/latest/meta-data" };
                rig.Audio.Routes["/to-any"] = new Resource { Redirect = "http://0.0.0.0:" + target.Port + "/a.wav" };
                if (lan != null) rig.Audio.Routes["/to-lan"] = new Resource { Redirect = target.UrlAt(lan, "/a.wav") };
                var paths = new List<string> { "/to-meta", "/to-any" };
                if (lan != null) paths.Add("/to-lan");
                foreach (var p in paths)
                {
                    Assert.Equal(200, rig.SetAndPlay(rig.Audio.Url(p)).Status);
                    Assert.True(Until(() => rig.State == "STOPPED", 3000), p + ": " + rig.State);
                    Assert.Equal("ERROR_OCCURRED", rig.Avt("GetTransportInfo").Out["CurrentTransportStatus"]);
                }
                Assert.Equal(paths.Count, rig.Audio.Requests);   // the first hop only
                Assert.Equal(0, target.Requests);
                Assert.Equal(0, rig.Sink.TotalFrames());
            }
        }

        [Fact]
        public void Connect_GoesToTheCheckedAddress_NameResolvedOncePerHop_RefusedNamesDoNotConnect()
        {
            using (var srv = new AudioServer())
            {
                srv.Routes["/a.wav"] = new Resource { Data = Wav16(Samples(2000), 8000) };
                int calls = 0;
                var pol = new MediaNetPolicy { AllowLoopback = true, Resolver = h => { Interlocked.Increment(ref calls); return new[] { IPAddress.Parse("169.254.169.254"), IPAddress.Loopback }; } };
                using (var st = HttpMediaStream.Open(new Uri("http://mixed.test:" + srv.Port + "/a.wav"), 0, 5000, pol, CancellationToken.None))
                    Assert.Equal(Wav16(Samples(2000), 8000).Length, ReadAll(st).Length);
                Assert.Equal(1, calls);        // one lookup, one connection, to the address that passed the check
                Assert.Equal(1, srv.Requests);

                var bad = new MediaNetPolicy { AllowLoopback = false, Resolver = h => new[] { IPAddress.Loopback } };
                Assert.Throws<IOException>(() => HttpMediaStream.Open(new Uri("http://x.test:" + srv.Port + "/a.wav"), 0, 5000, bad, CancellationToken.None));
                Assert.Equal(1, srv.Requests);
                // and the public entry point without any scope is strict
                Assert.Throws<IOException>(() => HttpMediaStream.Open(new Uri(srv.Url("/a.wav"))));
                Assert.Equal(1, srv.Requests);
            }
        }

        [Fact]
        public void HttpMediaStream_Chunked_ToEof_Truncated_And_HostileBodies()
        {
            using (var srv = new ScriptServer())
            {
                srv.Routes["/chunked"] = Ascii("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nContent-Type: audio/x-test\r\nConnection: close\r\n\r\n5\r\nhello\r\n6;ext=1\r\n world\r\n0\r\nX-T: 1\r\n\r\n");
                srv.Routes["/eof"] = Ascii("HTTP/1.0 200 OK\r\nConnection: close\r\n\r\nabc");
                srv.Routes["/trunc"] = Ascii("HTTP/1.1 200 OK\r\nContent-Length: 10\r\nConnection: close\r\n\r\nabc");
                srv.Routes["/badchunk"] = Ascii("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\nzz\r\nxx\r\n");
                srv.Routes["/trailers"] = Ascii("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n1\r\na\r\n0\r\n" + string.Concat(Enumerable.Range(0, 100).Select(i => "X" + i + ": v\r\n")) + "\r\n");
                srv.Routes["/continue"] = Ascii("HTTP/1.1 100 Continue\r\n\r\nHTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
                var pol = new MediaNetPolicy { AllowLoopback = true };
                HttpMediaStream Open(string p) => HttpMediaStream.Open(new Uri("http://127.0.0.1:" + srv.Port + p), 0, 5000, pol, CancellationToken.None);
                using (var s = Open("/chunked")) { Assert.Equal("hello world", Encoding.ASCII.GetString(ReadAll(s))); Assert.Equal("audio/x-test", s.ContentType); Assert.Equal(-1, s.KnownLength); }
                using (var s = Open("/eof")) Assert.Equal("abc", Encoding.ASCII.GetString(ReadAll(s)));
                using (var s = Open("/continue")) Assert.Equal("ok", Encoding.ASCII.GetString(ReadAll(s)));
                using (var s = Open("/trunc")) Assert.Throws<IOException>(() => ReadAll(s));
                using (var s = Open("/badchunk")) Assert.Throws<IOException>(() => ReadAll(s));
                using (var s = Open("/trailers")) Assert.Throws<IOException>(() => ReadAll(s));
                Assert.Throws<IOException>(() => Open("/nothing"));
            }
        }

        [Fact]
        public void Wav_LyingHeaders_Refused_BeforeAnyBigAllocation_L16Limits()
        {
            using (var srv = new AudioServer())
            using (MediaOpenContext.Begin(new MediaNetPolicy { AllowLoopback = true }, CancellationToken.None))
            {
                var f = new ManagedMediaDecoderFactory();
                var cases = new[]
                {
                    (1, 2, 16, 44100, 65535),   // the block that used to become a 256 MB buffer
                    (1, 2, 16, 44100, 8), (1, 2, 16, 44100, 3), (1, 9, 16, 44100, 18), (1, 0, 16, 44100, 0),
                    (1, 2, 16, 4000, 4), (1, 2, 16, 500000, 4), (1, 2, 12, 44100, 3), (3, 2, 16, 44100, 4), (1, 1, 24, 44100, 4),
                };
                long before = GC.GetAllocatedBytesForCurrentThread();
                int i = 0;
                foreach (var c in cases)
                {
                    string path = "/bad" + i++;
                    srv.Routes[path] = new Resource { Data = WavFmt(c.Item1, c.Item2, c.Item3, c.Item4, c.Item5) };
                    Assert.Throws<NotSupportedException>(() => f.Open(new Uri(srv.Url(path)), "audio/wav", 0));
                }
                long used = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.True(used < 8 * 1024 * 1024, "allocated " + used);

                // a header that is right still opens
                srv.Routes["/good"] = new Resource { Data = WavFmt(1, 2, 16, 44100, 4) };
                using (var d = f.Open(new Uri(srv.Url("/good")), "audio/wav", 0)) Assert.Equal(44100, d.SampleRate);

                // L16: nonsense in the MIME is refused before any request
                int req = srv.Requests;
                Assert.Throws<NotSupportedException>(() => f.Open(new Uri(srv.Url("/good")), "audio/L16;rate=44100;channels=200", 0));
                Assert.Throws<NotSupportedException>(() => f.Open(new Uri(srv.Url("/good")), "audio/L16;rate=4;channels=2", 0));
                Assert.Throws<NotSupportedException>(() => f.Open(new Uri(srv.Url("/good")), "audio/L16;rate=44100000;channels=2", 0));
                Assert.Equal(req, srv.Requests);
            }
        }

        [Fact]
        public void Wav_BlockAlign65535_StopsPlayback_NoSamples()
        {
            using (var rig = new Rig())
            {
                rig.Audio.Routes["/lie.wav"] = new Resource { Data = WavFmt(1, 2, 16, 44100, 65535, 400000) };
                Assert.Equal(200, rig.SetAndPlay(rig.Audio.Url("/lie.wav")).Status);
                Assert.True(Until(() => rig.State == "STOPPED", 3000));
                Assert.Equal("ERROR_OCCURRED", rig.Avt("GetTransportInfo").Out["CurrentTransportStatus"]);
                Assert.Equal(0, rig.Sink.TotalFrames());
            }
        }

        [Fact]
        public void OnlyTheOwner_ControlsActivePlayback_TakeoverNeedsSetUriAndPlay()
        {
            using (var rig = new Rig(paced: true))
            {
                string a = rig.Audio.Url("/a.wav"), b = rig.Audio.Url("/b.wav");
                rig.Audio.Routes["/a.wav"] = new Resource { Data = Wav16(Samples(44100 * 8), 44100) };
                rig.Audio.Routes["/b.wav"] = new Resource { Data = Wav16(Samples(44100 * 8), 44100) };
                Assert.Equal(200, rig.SetAndPlay(a).Status);
                Assert.True(Until(() => rig.State == "PLAYING", 3000));
                Assert.Equal(200, rig.Avt("SetNextAVTransportURI", "NextURI", b, "NextURIMetaData", "").Status);
                var sess = rig.Sink.Last;
                int flushes = sess.Flushes, opens = rig.Sink.OpenCount;

                var foreign = rig.AsOther(() => new[]
                {
                    rig.Avt("Pause").FaultCode,
                    rig.Avt("Stop").FaultCode,
                    rig.Avt("Seek", "Unit", "REL_TIME", "Target", "0:00:03").FaultCode,
                    rig.Avt("Next").FaultCode,
                    rig.Avt("SetNextAVTransportURI", "NextURI", a, "NextURIMetaData", "").FaultCode,
                    rig.Avt("Play", "Speed", "1").FaultCode,
                    rig.Rcs("SetVolume", "Channel", "Master", "DesiredVolume", "10").FaultCode,
                    rig.Rcs("SetMute", "Channel", "Master", "DesiredMute", "1").FaultCode,
                    rig.Rcs("SelectPreset", "PresetName", "FactoryDefaults").FaultCode,
                });
                Assert.Equal<int>([705, 705, 705, 705, 705, 705, 606, 606, 606], foreign);

                // no side effects at all
                Assert.Equal("PLAYING", rig.State);
                Assert.False(sess.Closed);
                Assert.Equal(flushes, sess.Flushes);
                Assert.Equal(opens, rig.Sink.OpenCount);
                Assert.Equal(1f, sess.Volume, 3);
                Assert.Equal("100", rig.Rcs("GetVolume", "Channel", "Master").Out["CurrentVolume"]);
                Assert.Equal("0", rig.Rcs("GetMute", "Channel", "Master").Out["CurrentMute"]);
                Assert.Equal(b, rig.Avt("GetMediaInfo").Out["NextURI"]);
                Assert.Equal(a, rig.Avt("GetMediaInfo").Out["CurrentURI"]);

                // reading is open to every allowed controller
                Assert.Equal<int>([200, 200, 200, 200], rig.AsOther(() => new[]
                {
                    rig.Avt("GetTransportInfo").Status, rig.Avt("GetPositionInfo").Status,
                    rig.Rcs("GetVolume", "Channel", "Master").Status, rig.Soap("ConnectionManager", CmType, "GetProtocolInfo").Status,
                }));

                // the owner still can
                Assert.Equal(200, rig.Rcs("SetVolume", "Channel", "Master", "DesiredVolume", "50").Status);
                Assert.Equal(0.25f, sess.Volume, 3);
                Assert.Equal(200, rig.Avt("Pause").Status);
                Assert.Equal("PAUSED_PLAYBACK", rig.State);
                Assert.Equal(705, rig.AsOther(() => rig.Avt("Play", "Speed", "1")).FaultCode);   // a paused track is still the owner's
                Assert.Equal(200, rig.Avt("Play", "Speed", "1").Status);
                Assert.True(Until(() => rig.State == "PLAYING", 3000));

                // takeover: the explicit way
                Assert.Equal(200, rig.AsOther(() => rig.SetAndPlay(b)).Status);
                Assert.True(Until(() => rig.State == "PLAYING", 3000));
                Assert.Equal(opens + 1, rig.Sink.OpenCount);
                Assert.Equal(b, rig.Avt("GetMediaInfo").Out["CurrentURI"]);
                // ... and now the first controller is the stranger
                Assert.Equal(705, rig.Avt("Pause").FaultCode);
                Assert.Equal(705, rig.Avt("Stop").FaultCode);
                Assert.Equal(606, rig.Rcs("SetVolume", "Channel", "Master", "DesiredVolume", "30").FaultCode);
                Assert.Equal("PLAYING", rig.State);

                // nothing playing: the volume is open to everybody; a track somebody else loaded cannot be resumed
                Assert.Equal(200, rig.AsOther(() => rig.Avt("Stop")).Status);
                Assert.Equal("STOPPED", rig.State);
                Assert.Equal(200, rig.Rcs("SetVolume", "Channel", "Master", "DesiredVolume", "30").Status);
                Assert.Equal(705, rig.Avt("Play", "Speed", "1").FaultCode);
                Assert.Equal(705, rig.Avt("Seek", "Unit", "REL_TIME", "Target", "0:00:01").FaultCode);
                Assert.Equal("STOPPED", rig.State);
            }
        }

        [Fact]
        public void GateRevoked_BetweenSinkOpenAndStart_NothingPlays_SessionClosed()
        {
            using (var rig = new Rig())
            {
                rig.Audio.Routes["/a.wav"] = new Resource { Data = Wav16(Samples(4410), 44100) };
                Assert.Equal(200, rig.Avt("SetAVTransportURI", "CurrentURI", rig.Audio.Url("/a.wav"), "CurrentURIMetaData", "").Status);
                rig.Sink.AfterOpen = () => rig.Gate.Allow = false;   // revoked while the sink opens the session
                var r = rig.Avt("Play", "Speed", "1");
                rig.Gate.Allow = true;
                Assert.Equal(606, r.FaultCode);
                Assert.Equal("STOPPED", rig.State);
                Assert.True(rig.Sink.Last.Closed);
                Thread.Sleep(300);
                Assert.Equal(0, rig.Audio.Requests);
                Assert.Equal(0, rig.Sink.TotalFrames());
                Assert.Equal("STOPPED", rig.State);
            }
        }

        [Fact]
        public void Ssdp_NoAliveAfterByebye_And_NoByebyeForADeviceThatWasNeverAnnounced()
        {
            using (var cap = new UdpCapture())
            {
                var gate = new FakeGate();
                var id = DlnaIdentity.Create("ssdp-unit");
                DlnaOptions Opts() => new DlnaOptions
                {
                    SsdpListen = new IPEndPoint(IPAddress.Loopback, FreeUdpPort()),
                    NotifyTarget = new IPEndPoint(IPAddress.Loopback, cap.Port),
                    JoinMulticast = false,
                    Interfaces = new[] { IPAddress.Loopback },
                };
                using (var quiet = new SsdpResponder(id, gate, () => 1234, Opts(), null))
                {
                    quiet.Start();
                    quiet.Announce(false);
                    Thread.Sleep(300);
                    Assert.Empty(cap.Packets);
                    Assert.False(quiet.Announced);
                }
                using (var r = new SsdpResponder(id, gate, () => 1234, Opts(), null))
                {
                    r.Start();
                    r.Announce(true);
                    Assert.True(Until(() => cap.Packets.Count(p => p.Contains("ssdp:alive")) >= 6, 2000));
                    r.Announce(false);
                    Assert.True(Until(() => cap.Packets.Count(p => p.Contains("ssdp:byebye")) >= 6, 2000));
                    int total = cap.Packets.Count;
                    r.Announce(true);   // the periodic timer racing with the shutdown
                    Thread.Sleep(300);
                    Assert.Equal(total, cap.Packets.Count);
                }
            }
        }

        [Fact]
        public void FailedStart_SaysNoByebye_And_DisposeDoesNotTearDownAgain()
        {
            using (var rig = new Rig(start: false, tweak: o => o.SsdpListen = new IPEndPoint(IPAddress.Parse("203.0.113.77"), 1900)))
            {
                Assert.ThrowsAny<Exception>(() => rig.Receiver.Start());
                rig.Receiver.Dispose();
                Thread.Sleep(300);
                Assert.Empty(rig.Notify.Packets);
                lock (rig.Logs) Assert.DoesNotContain(rig.Logs, m => m.Contains("остановлена"));
            }
        }

        [Fact]
        public void ConnectionAcceptedWhileDisposing_IsClosed_NotLeftOpen()
        {
            var srv = new MiniHttpServer("t") { Handler = r => HttpResponse.Make(200, "OK") };
            using (var accepted = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                srv.AfterAccept = () => { accepted.Set(); release.Wait(3000); };
                srv.Start(IPAddress.Loopback, 19300 + new Random().Next(0, 500));
                using (var c = new TcpClient())
                {
                    c.Connect(IPAddress.Loopback, srv.Port);
                    Assert.True(accepted.Wait(3000));
                    var dispose = new Thread(srv.Dispose) { IsBackground = true };
                    dispose.Start();
                    Thread.Sleep(150);
                    release.Set();
                    Assert.True(dispose.Join(5000));
                    c.ReceiveTimeout = 2000;
                    int n;
                    try { n = c.GetStream().Read(new byte[16], 0, 16); } catch (IOException) { n = 0; }
                    Assert.Equal(0, n);
                    Assert.Equal(0, srv.ConnectionCount);
                }
            }
        }

        [Fact]
        public void ChunkedRequest_TooManyOrTooBigTrailers_Refused()
        {
            using (var rig = new Rig())
            {
                int port = rig.Receiver.HttpPort;
                string body = "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><u:GetTransportInfo xmlns:u=\"" + AvtType + "\"><InstanceID>0</InstanceID></u:GetTransportInfo></s:Body></s:Envelope>";
                string Make(string trailers) => "POST /AVTransport/control HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\nConnection: close\r\nContent-Type: text/xml\r\n\r\n" +
                                                body.Length.ToString("X", CultureInfo.InvariantCulture) + "\r\n" + body + "\r\n0\r\n" + trailers + "\r\n";
                Assert.Contains("200", RawExchange(port, Make("X-Checksum: 1\r\nX-Other: 2\r\n")).Split('\n')[0]);
                Assert.Contains("431", RawExchange(port, Make(string.Concat(Enumerable.Range(0, 200).Select(i => "X-T" + i + ": v\r\n")))).Split('\n')[0]);
                Assert.Contains("431", RawExchange(port, Make("X-Big: " + new string('a', 5000) + "\r\n")).Split('\n')[0]);
                Assert.Contains("431", RawExchange(port, Make(string.Concat(Enumerable.Range(0, 10).Select(i => "X-T" + i + ": " + new string('b', 900) + "\r\n")))).Split('\n')[0]);
            }
        }

        [Fact]
        public void Cancel_DuringHungSourceOpen_ReturnsFast_AndClosesTheConnection()
        {
            using (var srv = new StallServer())
            using (var rig = new Rig())
            {
                Assert.Equal(200, rig.SetAndPlay(srv.Url("/hang.wav")).Status);
                Assert.True(Until(() => srv.Requests == 1, 3000), "the source was never requested");
                Thread.Sleep(100);
                var sw = Stopwatch.StartNew();
                Assert.Equal(200, rig.Avt("Stop").Status);
                sw.Stop();
                Assert.True(sw.ElapsedMilliseconds < 1000, "Stop took " + sw.ElapsedMilliseconds);
                Assert.Equal("STOPPED", rig.State);
                Assert.True(Until(() => srv.ClosedByClient == 1, 1000), "the request was not aborted");
                Assert.Equal("OK", rig.Avt("GetTransportInfo").Out["CurrentTransportStatus"]);   // a cancel is not an error
            }
        }

        [Fact]
        public void RepeatedStopWhileOpeningReleasesEachRequest()
        {
            using (var srv = new StallServer())
            using (var rig = new Rig())
            {
                for (int attempt = 1; attempt <= 3; attempt++)
                {
                    Assert.Equal(200, rig.SetAndPlay(srv.Url("/hang.wav")).Status);
                    Assert.True(Until(() => srv.Requests == attempt, 3000));
                    Assert.Equal(200, rig.Avt("Stop").Status);
                    Assert.Equal(200, rig.Avt("Stop").Status);
                    Assert.True(Until(() => srv.ClosedByClient == attempt, 2000));
                    Assert.Equal("STOPPED", rig.State);
                }
            }
        }

        [Fact]
        public void SourceThatStopsSendingData_FailsAfterTheNoDataLimit()
        {
            using (var srv = new StallServer())
            using (var rig = new Rig(tweak: o => o.NoDataTimeoutMs = 500))
            {
                var full = Wav16(Samples(44100 * 10), 44100);
                srv.Head = Ascii("HTTP/1.1 200 OK\r\nContent-Type: audio/wav\r\nContent-Length: " + full.Length + "\r\nConnection: close\r\n\r\n").Concat(full.Take(2000)).ToArray();
                Assert.Equal(200, rig.SetAndPlay(srv.Url("/slow.wav")).Status);
                Assert.True(Until(() => rig.State == "STOPPED", 4000), "still " + rig.State);
                Assert.Equal("ERROR_OCCURRED", rig.Avt("GetTransportInfo").Out["CurrentTransportStatus"]);
                Assert.True(Until(() => srv.ClosedByClient == 1, 1500));
            }
        }

        [Fact]
        public void MSearch_PerAddress_OneSetOfAnswersPerSecond()
        {
            using (var rig = new Rig(searchLimits: true))
            using (var c = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                c.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                c.ReceiveTimeout = 500;
                var req = Ascii("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 1\r\nST: ssdp:all\r\n\r\n");
                var to = new IPEndPoint(IPAddress.Loopback, rig.SsdpPort);
                for (int i = 0; i < 5; i++) { c.SendTo(req, to); Thread.Sleep(20); }
                Assert.Equal(6, Drain(c).Count);   // one set, not five
                Thread.Sleep(1100);
                c.SendTo(req, to);
                Assert.Equal(6, Drain(c).Count);   // a second later it answers again
            }
        }

        static List<string> Drain(Socket c)
        {
            var res = new List<string>();
            var buf = new byte[2048];
            while (true)
            {
                try { int n = c.Receive(buf); res.Add(Encoding.ASCII.GetString(buf, 0, n)); }
                catch (SocketException) { return res; }
            }
        }

        [Fact]
        public void MSearch_GlobalLimit_ManyAddresses_CannotAmplify()
        {
            using (var rig = new Rig(searchLimits: true))
            {
                var req = Ascii("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 1\r\nST: ssdp:all\r\n\r\n");
                var to = new IPEndPoint(IPAddress.Loopback, rig.SsdpPort);
                var socks = new List<Socket>();
                try
                {
                    for (int i = 0; i < 12; i++)
                    {
                        var c = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                        c.Bind(new IPEndPoint(IPAddress.Parse("127.0.0." + (2 + i)), 0));
                        c.ReceiveTimeout = 250;
                        socks.Add(c);
                    }
                    foreach (var c in socks) c.SendTo(req, to);
                    int total = socks.Sum(c => Drain(c).Count);
                    Assert.InRange(total, 6, 24);   // 12 sources x 6 answers = 72 without the limit
                    Assert.Equal(0, total % 6);
                }
                finally { foreach (var c in socks) c.Dispose(); }
            }
        }

        [Fact]
        public void Gena_CallbackToWellKnownPort_Refused()
        {
            using (var rig = new Rig())
            {
                foreach (int port in new[] { 22, 25, 445, 1023 })
                {
                    var sub = new HttpRequestMessage(new HttpMethod("SUBSCRIBE"), rig.Base + "/AVTransport/event");
                    sub.Headers.TryAddWithoutValidation("CALLBACK", "<http://127.0.0.1:" + port + "/cb>");
                    sub.Headers.TryAddWithoutValidation("NT", "upnp:event");
                    using (var resp = rig.Send(sub)) Assert.Equal(HttpStatusCode.PreconditionFailed, resp.StatusCode);
                }
                Assert.True(EventHub.CallbackPortAllowed(80));
                Assert.True(EventHub.CallbackPortAllowed(443));
                Assert.True(EventHub.CallbackPortAllowed(1024));
                Assert.True(EventHub.CallbackPortAllowed(49152));
                Assert.False(EventHub.CallbackPortAllowed(0));
            }
        }

        [Fact]
        public void SetUriForAnotherTrackDropsTheQueuedNextTrack()
        {
            using (var rig = new Rig(paced: true))
            {
                string a = rig.Audio.Url("/a.wav"), old = rig.Audio.Url("/old.wav"), b = rig.Audio.Url("/b.wav");
                foreach (var path in new[] { "/a.wav", "/old.wav", "/b.wav" })
                    rig.Audio.Routes[path] = new Resource { Data = Wav16(Samples(44100 * 8), 44100) };
                Assert.Equal(200, rig.SetAndPlay(a).Status);
                Assert.Equal(200, rig.Avt("SetNextAVTransportURI", "NextURI", old, "NextURIMetaData", "").Status);
                Assert.Equal(200, rig.SetAndPlay(b).Status);
                Assert.Equal("", rig.Avt("GetMediaInfo").Out["NextURI"]);
                Assert.Equal(701, rig.Avt("Next").FaultCode);
            }
        }

        [Fact]
        public void NextTrackTakesDetailsOfTheResourceWithItsAddress()
        {
            using (var rig = new Rig())
            {
                string a = rig.Audio.Url("/a.wav"), b = rig.Audio.Url("/b.wav");
                string meta = "<DIDL-Lite xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><item><dc:title>B</dc:title>" +
                    "<res protocolInfo=\"http-get:*:audio/flac:*\" duration=\"0:09:00\">" + rig.Audio.Url("/b.flac") + "</res>" +
                    "<res protocolInfo=\"http-get:*:audio/wav:*\" duration=\"0:03:00\">" + b + "</res></item></DIDL-Lite>";
                Assert.Equal(200, rig.Avt("SetAVTransportURI", "CurrentURI", a, "CurrentURIMetaData", "").Status);
                Assert.Equal(200, rig.Avt("SetNextAVTransportURI", "NextURI", b, "NextURIMetaData", meta).Status);
                Assert.Equal(200, rig.Avt("Next").Status);
                Assert.Equal("0:03:00", rig.Avt("GetPositionInfo").Out["TrackDuration"]);
            }
        }
    }
}
