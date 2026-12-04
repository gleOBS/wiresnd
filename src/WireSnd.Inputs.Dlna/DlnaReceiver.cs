using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Threading;
using WireSnd.Core.Inputs;

namespace WireSnd.Inputs.Dlna
{
    /// <summary>
    /// DLNA / UPnP AV MediaRenderer:1 (audio only). The PC shows up as a playback device for controllers
    /// (BubbleUPnP, Windows "Cast to device", foobar2000…). The controller only sends a URL; this receiver downloads
    /// the stream itself and delivers decoded audio to the sink. Fail-closed: every HTTP request and every
    /// M-SEARCH passes <see cref="IInputGate.IsAllowed"/> first, and playback belongs to the controller that started it.
    /// </summary>
    public sealed class DlnaReceiver : IInputReceiver
    {
        readonly string speakerName;
        readonly IInputGate gate;
        readonly IInputAudioSink sink;
        readonly IMediaDecoderFactory decoders;
        readonly DlnaOptions opt;
        readonly object life = new object();
        readonly Dictionary<string, long> refusedLogged = new Dictionary<string, long>();
        bool started;
        volatile bool disposed;
        int flushQueued;
        int tornDown;
        DlnaIdentity identity;
        MiniHttpServer http;
        SsdpResponder ssdp;
        WorkQueue work;
        EventHub hub;
        DlnaRenderer renderer;

        /// <summary>Raised for notable events, in Russian, short. May come from any thread.</summary>
        public event Action<string> Log;

        /// <summary>Creates a stopped receiver; nothing is opened or announced until <see cref="Start"/>.</summary>
        public DlnaReceiver(string speakerName, IInputGate gate, IInputAudioSink sink, IMediaDecoderFactory decoders)
            : this(speakerName, gate, sink, decoders, new DlnaOptions()) { }

        internal DlnaReceiver(string speakerName, IInputGate gate, IInputAudioSink sink, IMediaDecoderFactory decoders, DlnaOptions options)
        {
            this.speakerName = speakerName;
            this.gate = gate ?? throw new ArgumentNullException(nameof(gate));
            this.sink = sink ?? throw new ArgumentNullException(nameof(sink));
            this.decoders = decoders ?? throw new ArgumentNullException(nameof(decoders));
            opt = options ?? new DlnaOptions();
        }

        /// <summary>This receiver is the DLNA service.</summary>
        public InputService Service => InputService.Dlna;

        /// <summary>TCP port of the description / control / event server; 0 before <see cref="Start"/>.</summary>
        public int HttpPort => http?.Port ?? 0;

        /// <summary>The device UUID (stable per PC); empty before <see cref="Start"/>.</summary>
        internal string Uuid => identity?.Uuid ?? "";

        internal string TransportState => renderer?.TransportState ?? "";

        void Raise(string m)
        {
            try { Log?.Invoke(m); } catch (Exception) { }
        }

        /// <summary>Opens the HTTP port and the SSDP socket and announces the device. Throws when it cannot (port taken, no network).</summary>
        public void Start()
        {
            lock (life)
            {
                if (disposed) throw new ObjectDisposedException(nameof(DlnaReceiver));
                if (started) throw new InvalidOperationException("Уже запущен");
                started = true;
            }
            try
            {
                identity = DlnaIdentity.Create(speakerName);
                work = new WorkQueue(Raise);
                work.Start();
                renderer = new DlnaRenderer(gate, sink, decoders, BuildSinkInfo(), Raise,
                    new MediaNetPolicy { AllowLoopback = opt.AllowLoopbackMedia, NoDataTimeoutMs = opt.NoDataTimeoutMs, Resolver = opt.MediaResolver });
                hub = new EventHub(work, gate, identity.ServerHeader, renderer.Snapshot, Raise);
                renderer.EventsPending = ScheduleFlush;
                http = new MiniHttpServer(identity.ServerHeader) { Preflight = Preflight, Handler = Handle, Log = Raise };
                http.Start(opt.HttpBind, opt.FirstHttpPort);
                ssdp = new SsdpResponder(identity, gate, () => http.Port, opt, Raise);
                ssdp.Start();
                gate.Changed += OnGateChanged;
                ssdp.Announce(true);
                work.Post(() => ssdp?.Announce(true), 400);
                work.Post(AliveTick, opt.AliveSeconds * 1000);
                Raise("DLNA: «" + identity.FriendlyName + "» доступна, порт " + http.Port);
            }
            catch (Exception)
            {
                Teardown(false);
                throw;
            }
        }

        void AliveTick()
        {
            if (disposed) return;
            ssdp?.Announce(true);
            work?.Post(AliveTick, opt.AliveSeconds * 1000);
        }

        string BuildSinkInfo()
        {
            IEnumerable<string> mimes = (decoders as IMediaFormatSupport)?.MimeTypes ?? new ManagedMediaDecoderFactory().MimeTypes;
            return SinkProtocols.Build(mimes);
        }

        void ScheduleFlush()
        {
            if (Interlocked.Exchange(ref flushQueued, 1) == 0) work?.Post(FlushEvents, 40);
        }

        void FlushEvents()
        {
            Interlocked.Exchange(ref flushQueued, 0);
            var r = renderer;
            var h = hub;
            if (r == null || h == null || disposed) return;
            r.TakePending(out var avt, out var rcs);
            h.Publish(Upnp.AvTransport, avt);
            h.Publish(Upnp.RenderingControl, rcs);
        }

        void OnGateChanged()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (disposed) return;
                    renderer?.OnGateChanged();
                    hub?.DropDisallowed();
                }
                catch (Exception) { }
            });
        }

        // ---- HTTP --------------------------------------------------------------------------------------

        InputDevice DeviceFor(HttpRequest req)
        {
            if (req.Remote == null) return null;
            var cached = req.Conn.Tag as InputDevice;
            if (cached == null)
            {
                cached = InputDevice.FromAddress(req.Remote.Address, "");
                req.Conn.Tag = cached;
            }
            string ua = req.Header("User-Agent") ?? "";
            var raw = new StringBuilder();
            foreach (char c in ua) { if (c >= 0x20) raw.Append(c); if (raw.Length >= 120) break; }
            // this PC keeps its own fixed name; any other device gets a readable one ("Android 11 · BubbleUPnP"), never the raw signature
            string name = cached.IsLocal ? cached.Name : DeviceNames.FromUserAgent(raw.ToString());
            return new InputDevice { Id = cached.Id, Name = name, Address = cached.Address, IsLocal = cached.IsLocal, UserAgent = raw.ToString().Trim() };
        }

        HttpResponse Preflight(HttpRequest req)
        {
            var dev = DeviceFor(req);
            req.Tag = dev;
            if (dev != null && gate.IsAllowed(InputService.Dlna, dev)) return null;
            if (dev != null) LogRefused(dev);
            var r = HttpResponse.Make(403, "Forbidden", "text/plain", "Forbidden");
            r.Close = true;
            return r;
        }

        void LogRefused(InputDevice dev)
        {
            long now = Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;   // monotonic, unlike Environment.TickCount
            lock (refusedLogged)
            {
                if (refusedLogged.TryGetValue(dev.Id, out long t) && unchecked(now - t) < 30000) return;
                if (refusedLogged.Count > 200) refusedLogged.Clear();
                refusedLogged[dev.Id] = now;
            }
            Raise("DLNA: отказано устройству " + dev);
        }

        static HttpResponse Xml(string body) => HttpResponse.Make(200, "OK", "text/xml; charset=\"utf-8\"", body);

        HttpResponse Handle(HttpRequest req)
        {
            var dev = (InputDevice)req.Tag;
            string path = req.Path;
            bool get = req.Method == "GET" || req.Method == "HEAD";
            if (path == "/description.xml")
                return get ? Xml(Upnp.BuildDescription(identity.Uuid, identity.FriendlyName)) : NotAllowed();
            foreach (var svc in Upnp.Services)
            {
                if (path == svc.ScpdPath) return get ? Xml(Upnp.BuildScpd(svc)) : NotAllowed();
                if (path == svc.ControlPath) return req.Method == "POST" ? Soap(req, svc, dev) : NotAllowed();
                if (path == svc.EventPath)
                {
                    if (req.Method == "SUBSCRIBE") return Subscribe(req, svc, dev);
                    if (req.Method == "UNSUBSCRIBE") return Unsubscribe(req, svc, dev);
                    return NotAllowed();
                }
            }
            return HttpResponse.Make(404, "Not Found", "text/plain", "Not Found");
        }

        static HttpResponse NotAllowed() => HttpResponse.Make(405, "Method Not Allowed", "text/plain", "Method Not Allowed");

        static HttpResponse Fault(int code, string desc)
        {
            return HttpResponse.Make(500, "Internal Server Error", "text/xml; charset=\"utf-8\"", Upnp.SoapFault(code, desc)).Add("EXT", "");
        }

        HttpResponse Soap(HttpRequest req, ServiceDef svc, InputDevice dev)
        {
            Upnp.SoapRequest sr;
            try { sr = Upnp.ParseSoap(req.Body); }
            catch (SoapFormatException) { return HttpResponse.Make(400, "Bad Request", "text/plain", "Bad SOAP"); }
            var act = svc.Find(sr.Action);
            if (act == null) return Fault(401, "Invalid Action");
            string header = req.Header("SOAPACTION");
            if (header != null)
            {
                int hash = header.LastIndexOf('#');
                if (hash >= 0 && header.Substring(hash + 1).Trim().Trim('"') != sr.Action) return Fault(401, "Invalid Action");
            }
            foreach (var a in act.In)
                if (!sr.Args.ContainsKey(a.Name)) return Fault(402, "Invalid Args");
            try
            {
                var outs = renderer.Invoke(svc, act.Name, sr.Args, dev);
                return Xml(Upnp.SoapResponse(svc, act.Name, outs)).Add("EXT", "");
            }
            catch (UpnpException e)
            {
                if (act.Name == "SetAVTransportURI" || act.Name == "Play" || act.Name == "Seek" || act.Name == "SetNextAVTransportURI")
                    Raise("DLNA: " + act.Name + " отклонено: код " + e.Code + " «" + e.Message + "», контроллер " + dev);
                return Fault(e.Code, e.Message);
            }
            catch (Exception e)
            {
                Raise("DLNA: ошибка действия " + act.Name + ": " + e.Message);
                return Fault(501, "Action Failed");
            }
        }

        static int ParseTimeout(string h)
        {
            int sec = 1800;
            if (!string.IsNullOrEmpty(h))
            {
                string t = h.Trim();
                if (t.StartsWith("Second-", StringComparison.OrdinalIgnoreCase) && int.TryParse(t.Substring(7), NumberStyles.None, CultureInfo.InvariantCulture, out int v)) sec = v;
            }
            return Math.Max(30, Math.Min(3600, sec));
        }

        static Uri ParseCallback(string cb, IPAddress remote)
        {
            if (cb == null) return null;
            if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
            int i = 0;
            while (i < cb.Length)
            {
                int s = cb.IndexOf('<', i);
                if (s < 0) return null;
                int e = cb.IndexOf('>', s + 1);
                if (e < 0) return null;
                string u = cb.Substring(s + 1, e - s - 1).Trim();
                i = e + 1;
                if (!Uri.TryCreate(u, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttp) continue;
                // events go to the controller itself, never to a third host named in the request
                // and never to a service port of this PC's neighbours: real controllers listen on ephemeral ports
                if (!EventHub.CallbackPortAllowed(url.Port)) continue;
                if (IPAddress.TryParse(url.Host, out var ip) && ip.Equals(remote)) return url;
            }
            return null;
        }

        HttpResponse Subscribe(HttpRequest req, ServiceDef svc, InputDevice dev)
        {
            string sid = req.Header("SID"), cb = req.Header("CALLBACK"), nt = req.Header("NT");
            int timeout = ParseTimeout(req.Header("TIMEOUT"));
            string tmo = "Second-" + timeout.ToString(CultureInfo.InvariantCulture);
            if (sid != null)
            {
                if (cb != null || nt != null) return HttpResponse.Make(400, "Bad Request");
                if (!hub.Renew(sid.Trim(), dev, timeout, svc)) return HttpResponse.Make(412, "Precondition Failed");
                return HttpResponse.Make(200, "OK").Add("SID", sid.Trim()).Add("TIMEOUT", tmo);
            }
            if (nt == null || nt.Trim() != "upnp:event" || cb == null) return HttpResponse.Make(412, "Precondition Failed");
            var url = ParseCallback(cb, req.Remote.Address);
            if (url == null) return HttpResponse.Make(412, "Precondition Failed");
            string id = hub.Subscribe(svc, url, dev, timeout, out var activate);
            if (id == null) return HttpResponse.Make(503, "Service Unavailable");
            var r = HttpResponse.Make(200, "OK").Add("SID", id).Add("TIMEOUT", tmo);
            r.AfterSent = activate;   // the first event goes out only after the controller has the SID
            return r;
        }

        HttpResponse Unsubscribe(HttpRequest req, ServiceDef svc, InputDevice dev)
        {
            string sid = req.Header("SID");
            if (sid == null) return HttpResponse.Make(412, "Precondition Failed");
            return hub.Unsubscribe(sid.Trim(), dev, svc) ? HttpResponse.Make(200, "OK") : HttpResponse.Make(412, "Precondition Failed");
        }

        // ---- shutdown ----------------------------------------------------------------------------------

        /// <summary>Sends byebye, stops playback and closes every socket and thread.</summary>
        public void Dispose()
        {
            lock (life)
            {
                if (disposed) return;
                disposed = true;
                if (!started) return;
            }
            Teardown(true);
        }

        void Teardown(bool bye)
        {
            // once: a failed Start already tore everything down, and a later Dispose must not do it (or say byebye) again
            if (Interlocked.Exchange(ref tornDown, 1) != 0) return;
            try { gate.Changed -= OnGateChanged; } catch (Exception) { }
            // byebye only for a device that was announced at all
            if (bye && ssdp != null && ssdp.Announced)
            {
                try { ssdp.Announce(false); ssdp.Announce(false); } catch (Exception) { }
            }
            try { ssdp?.Dispose(); } catch (Exception) { }
            try { renderer?.Dispose(); } catch (Exception) { }
            try { http?.Dispose(); } catch (Exception) { }
            try { hub?.Dispose(); } catch (Exception) { }
            try { work?.Dispose(); } catch (Exception) { }
            if (bye) Raise("DLNA: остановлена");
        }
    }
}
