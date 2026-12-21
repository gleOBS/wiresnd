using System;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Threading;
using WireSnd.Core.Inputs;

namespace WireSnd.Inputs.Dlna
{
    /// <summary>Wall-clock position of what is audible: the decoder runs ahead of the speakers, so its position is not it.</summary>
    internal sealed class PlayClock
    {
        readonly long baseMs;
        Stopwatch sw;

        public PlayClock(long baseMs) { this.baseMs = baseMs; }

        public void Begin() { sw = Stopwatch.StartNew(); }

        public long Position
        {
            get { var s = sw; return baseMs + (s == null ? 0 : s.ElapsedMilliseconds); }
        }
    }

    /// <summary>
    /// The transport and rendering state of the renderer plus the playback thread. Control actions are
    /// serialised by <c>ctl</c>; fields are guarded by <c>st</c>, which is never held while calling the sink or a
    /// decoder (the gate is called under <c>st</c> in exactly one place: the re-check before playback starts, so a
    /// revocation cannot slip between the check and the state change). A job (playback thread) only reports to the
    /// renderer; it never takes <c>ctl</c>.
    /// <para>
    /// Ownership policy: playback belongs to the controller whose SetAVTransportURI + Play started it (identified
    /// by <see cref="InputDevice.Id"/>, i.e. its address). While something is PLAYING, PAUSED_PLAYBACK or
    /// TRANSITIONING, Pause, Stop, Seek, Next and SetNextAVTransportURI from any other allowed controller fail
    /// with AVTransport error 705 "Transport is locked" and change nothing; SetVolume, SetMute and SelectPreset fail
    /// with 606 "Action not authorized" (UPnP DA). Play, Seek, Next and SetNextAVTransportURI also fail with 705 when
    /// the loaded URI belongs to another controller, idle or not, so nobody resumes or steers a track somebody
    /// else chose. The only way to take over is the explicit one: SetAVTransportURI (which stops the old playback,
    /// as a new session always did) followed by Play from the new controller. Get* actions, ConnectionManager and
    /// event subscriptions are open to every allowed controller; with nothing playing the volume is open to all.
    /// The media download itself is checked by <see cref="HttpMediaStream"/>: loopback, link-local, unspecified,
    /// multicast, broadcast and this PC's own addresses are refused, private LAN ranges are fine.
    /// </para>
    /// </summary>
    internal sealed class DlnaRenderer : IDisposable
    {
        enum End { Eof, Error, SessionClosed }

        readonly IInputGate gate;
        readonly IInputAudioSink sink;
        readonly IMediaDecoderFactory decoders;
        readonly Action<string> log;
        readonly string sinkInfo;
        readonly MediaNetPolicy net;
        readonly object ctl = new object();
        readonly object st = new object();
        volatile bool disposed;

        // under st
        string transport = "NO_MEDIA_PRESENT", status = "OK";
        string uri = "", uriMeta = "", nextUri = "", nextMeta = "", title = "", mime = "";
        string nextBy;   // id of the controller that queued nextUri
        long durationMs = -1, startMs;
        Job job;
        IInputSession session;
        InputDevice owner;
        MediaNetPolicy jobNet;   // the policy of the loaded track: wider for a controller that runs on this PC
        int gen;
        int volume = 100;
        bool mute;
        volatile float gain = 1f;
        readonly Dictionary<string, string> avtPub = new Dictionary<string, string>(), rcsPub = new Dictionary<string, string>();
        readonly Dictionary<string, string> avtPend = new Dictionary<string, string>(), rcsPend = new Dictionary<string, string>();

        /// <summary>Something to publish is pending; called under no lock held by the caller's callee.</summary>
        public Action EventsPending;

        public DlnaRenderer(IInputGate gate, IInputAudioSink sink, IMediaDecoderFactory decoders, string sinkInfo, Action<string> log, MediaNetPolicy net = null)
        {
            this.net = net ?? MediaNetPolicy.Strict;
            this.gate = gate;
            this.sink = sink;
            this.decoders = decoders;
            this.sinkInfo = sinkInfo;
            this.log = log;
            lock (st) Refresh();
        }

        public string TransportState { get { lock (st) return transport; } }

        internal void Log(string m) { try { log?.Invoke(m); } catch (Exception) { } }

        // ---- state variables ---------------------------------------------------------------------------

        string ActionsLocked()
        {
            string a;
            switch (transport)
            {
                case "PLAYING":
                case "TRANSITIONING": a = "Pause,Stop,Seek"; break;
                case "PAUSED_PLAYBACK": a = "Play,Stop,Seek"; break;
                case "STOPPED": a = "Play,Seek"; break;
                default: a = ""; break;
            }
            if (uri.Length > 0 && nextUri.Length > 0) a += (a.Length > 0 ? "," : "") + "Next";
            return a;
        }

        long PositionLocked()
        {
            var j = job;
            if (j == null || (transport != "PLAYING" && transport != "TRANSITIONING")) return startMs;
            long p = j.Clock.Position;
            if (durationMs >= 0 && p > durationMs) p = durationMs;
            return p;
        }

        Dictionary<string, string> AvtVarsLocked()
        {
            string dur = Upnp.FormatTime(durationMs);
            bool has = uri.Length > 0;
            return new Dictionary<string, string>
            {
                { "TransportState", transport },
                { "TransportStatus", status },
                { "CurrentPlayMode", "NORMAL" },
                { "TransportPlaySpeed", "1" },
                { "NumberOfTracks", has ? "1" : "0" },
                { "CurrentTrack", has ? "1" : "0" },
                { "CurrentTrackDuration", dur },
                { "CurrentMediaDuration", dur },
                { "CurrentTrackMetaData", uriMeta },
                { "CurrentTrackURI", uri },
                { "AVTransportURI", uri },
                { "AVTransportURIMetaData", uriMeta },
                { "NextAVTransportURI", nextUri },
                { "NextAVTransportURIMetaData", nextMeta },
                { "CurrentTransportActions", ActionsLocked() },
            };
        }

        Dictionary<string, string> RcsVarsLocked() => new Dictionary<string, string>
        {
            { "Volume", volume.ToString(CultureInfo.InvariantCulture) },
            { "Mute", mute ? "1" : "0" },
        };

        /// <summary>Caller holds st: compares the variables with what was last published and queues the difference.</summary>
        void Refresh()
        {
            bool any = false;
            foreach (var kv in AvtVarsLocked())
                if (!avtPub.TryGetValue(kv.Key, out var o) || o != kv.Value) { avtPub[kv.Key] = kv.Value; avtPend[kv.Key] = kv.Value; any = true; }
            foreach (var kv in RcsVarsLocked())
                if (!rcsPub.TryGetValue(kv.Key, out var o) || o != kv.Value) { rcsPub[kv.Key] = kv.Value; rcsPend[kv.Key] = kv.Value; any = true; }
            if (any && !disposed) { try { EventsPending?.Invoke(); } catch (Exception) { } }
        }

        /// <summary>Takes the pending changes of both evented services.</summary>
        public void TakePending(out List<KeyValuePair<string, string>> avt, out List<KeyValuePair<string, string>> rcs)
        {
            lock (st)
            {
                avt = new List<KeyValuePair<string, string>>(avtPend);
                rcs = new List<KeyValuePair<string, string>>(rcsPend);
                avtPend.Clear();
                rcsPend.Clear();
            }
        }

        /// <summary>The full state of a service, for the first event after a subscription.</summary>
        public List<KeyValuePair<string, string>> Snapshot(ServiceDef svc)
        {
            lock (st)
            {
                if (svc == Upnp.AvTransport) return new List<KeyValuePair<string, string>>(AvtVarsLocked());
                if (svc == Upnp.RenderingControl) return new List<KeyValuePair<string, string>>(RcsVarsLocked());
            }
            return new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("SourceProtocolInfo", ""),
                new KeyValuePair<string, string>("SinkProtocolInfo", sinkInfo),
                new KeyValuePair<string, string>("CurrentConnectionIDs", "0"),
            };
        }

        // ---- actions -----------------------------------------------------------------------------------

        static List<KeyValuePair<string, string>> O(params string[] kv)
        {
            var l = new List<KeyValuePair<string, string>>();
            for (int i = 0; i < kv.Length; i += 2) l.Add(new KeyValuePair<string, string>(kv[i], kv[i + 1]));
            return l;
        }

        static readonly List<KeyValuePair<string, string>> NoOut = new List<KeyValuePair<string, string>>();

        static void CheckInstance(Dictionary<string, string> a)
        {
            if (!a.TryGetValue("InstanceID", out var s)) return;
            if (!uint.TryParse(s.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out uint id)) throw new UpnpException(402, "Invalid Args");
            if (id != 0) throw new UpnpException(718, "Invalid InstanceID");
        }

        /// <summary>Runs a SOAP action. Throws <see cref="UpnpException"/>; arguments were already checked for presence.</summary>
        public List<KeyValuePair<string, string>> Invoke(ServiceDef svc, string action, Dictionary<string, string> a, InputDevice caller)
        {
            if (disposed) throw new UpnpException(501, "Action Failed");
            if (svc == Upnp.ConnectionManager) return ConnectionAction(action, a);
            CheckInstance(a);
            return svc == Upnp.AvTransport ? AvtAction(action, a, caller) : RcsAction(action, a, caller);
        }

        List<KeyValuePair<string, string>> ConnectionAction(string action, Dictionary<string, string> a)
        {
            switch (action)
            {
                case "GetProtocolInfo": return O("Source", "", "Sink", sinkInfo);
                case "GetCurrentConnectionIDs": return O("ConnectionIDs", "0");
                case "GetCurrentConnectionInfo":
                    if (!int.TryParse(a["ConnectionID"].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int cid)) throw new UpnpException(402, "Invalid Args");
                    if (cid != 0) throw new UpnpException(706, "Invalid connection reference");
                    return O("RcsID", "0", "AVTransportID", "0", "ProtocolInfo", "", "PeerConnectionManager", "", "PeerConnectionID", "-1", "Direction", "Input", "Status", "OK");
            }
            throw new UpnpException(401, "Invalid Action");
        }

        List<KeyValuePair<string, string>> AvtAction(string action, Dictionary<string, string> a, InputDevice caller)
        {
            switch (action)
            {
                case "SetAVTransportURI": SetUri(caller, a["CurrentURI"], a["CurrentURIMetaData"]); return NoOut;
                case "SetNextAVTransportURI": SetNext(caller, a["NextURI"], a["NextURIMetaData"]); return NoOut;
                case "Play": DoPlay(caller, a["Speed"]); return NoOut;
                case "Pause": DoPause(caller); return NoOut;
                case "Stop":
                    lock (ctl)
                    {
                        lock (st) RequireOwnerLocked(caller);
                        StopNow(true, caller);
                    }
                    return NoOut;
                case "Seek": DoSeek(caller, a["Unit"], a["Target"]); return NoOut;
                case "Next": DoNext(caller); return NoOut;
                case "Previous": throw new UpnpException(701, "Transition not available");
                case "SetPlayMode":
                    if (a["NewPlayMode"].Trim() != "NORMAL") throw new UpnpException(712, "Play mode not supported");
                    return NoOut;
            }
            lock (st)
            {
                string dur = Upnp.FormatTime(durationMs);
                bool has = uri.Length > 0;
                switch (action)
                {
                    case "GetTransportInfo": return O("CurrentTransportState", transport, "CurrentTransportStatus", status, "CurrentSpeed", "1");
                    case "GetMediaInfo":
                        return O("NrTracks", has ? "1" : "0", "MediaDuration", dur, "CurrentURI", uri, "CurrentURIMetaData", uriMeta,
                            "NextURI", nextUri, "NextURIMetaData", nextMeta, "PlayMedium", has ? "NETWORK" : "NONE",
                            "RecordMedium", "NOT_IMPLEMENTED", "WriteStatus", "NOT_IMPLEMENTED");
                    case "GetPositionInfo":
                        {
                            string pos = Upnp.FormatTime(PositionLocked());
                            return O("Track", has ? "1" : "0", "TrackDuration", dur, "TrackMetaData", uriMeta, "TrackURI", uri,
                                "RelTime", pos, "AbsTime", pos, "RelCount", "2147483647", "AbsCount", "2147483647");
                        }
                    case "GetDeviceCapabilities": return O("PlayMedia", "NETWORK", "RecMedia", "NOT_IMPLEMENTED", "RecQualityModes", "NOT_IMPLEMENTED");
                    case "GetTransportSettings": return O("PlayMode", "NORMAL", "RecQualityMode", "NOT_IMPLEMENTED");
                    case "GetCurrentTransportActions": return O("Actions", ActionsLocked());
                }
            }
            throw new UpnpException(401, "Invalid Action");
        }

        List<KeyValuePair<string, string>> RcsAction(string action, Dictionary<string, string> a, InputDevice caller)
        {
            if (a.TryGetValue("Channel", out var ch) && ch.Trim() != "Master") throw new UpnpException(402, "Invalid Args");
            switch (action)
            {
                case "ListPresets": return O("CurrentPresetNameList", "FactoryDefaults");
                case "SelectPreset":
                    if (a["PresetName"].Trim() != "FactoryDefaults") throw new UpnpException(701, "Invalid Name");
                    SetVolumeMute(caller, 100, false);
                    return NoOut;
                case "GetMute": lock (st) return O("CurrentMute", mute ? "1" : "0");
                case "GetVolume": lock (st) return O("CurrentVolume", volume.ToString(CultureInfo.InvariantCulture));
                case "SetMute":
                    {
                        string v = a["DesiredMute"].Trim().ToLowerInvariant();
                        bool m;
                        if (v == "1" || v == "true" || v == "yes") m = true;
                        else if (v == "0" || v == "false" || v == "no") m = false;
                        else throw new UpnpException(402, "Invalid Args");
                        int vol;
                        lock (st) vol = volume;
                        SetVolumeMute(caller, vol, m);
                        return NoOut;
                    }
                case "SetVolume":
                    {
                        if (!long.TryParse(a["DesiredVolume"].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long v)) throw new UpnpException(402, "Invalid Args");
                        if (v < 0 || v > 100) throw new UpnpException(601, "Argument Value Out of Range");
                        bool m;
                        lock (st) m = mute;
                        SetVolumeMute(caller, (int)v, m);
                        return NoOut;
                    }
            }
            throw new UpnpException(401, "Invalid Action");
        }

        void SetVolumeMute(InputDevice caller, int v, bool m)
        {
            IInputSession s;
            lock (st)
            {
                if (ActiveLocked() && !IsOwnerLocked(caller)) throw new UpnpException(606, "Action not authorized");
                volume = v;
                mute = m;
                gain = m ? 0f : (v / 100f) * (v / 100f);   // perceptual: the slider is not a linear gain
                s = session;
                Refresh();
            }
            try { s?.SetVolume(gain); } catch (Exception) { }
        }

        // ---- ownership -----------------------------------------------------------------------------------

        bool ActiveLocked() => transport == "PLAYING" || transport == "PAUSED_PLAYBACK" || transport == "TRANSITIONING";

        bool IsOwnerLocked(InputDevice caller) => owner != null && caller != null && owner.Id == caller.Id;

        /// <summary>Caller holds st: refuses another controller while something is active. Nothing has changed when it throws.</summary>
        void RequireOwnerLocked(InputDevice caller)
        {
            if (ActiveLocked() && !IsOwnerLocked(caller)) throw new UpnpException(705, "Transport is locked");
        }

        /// <summary>Caller holds st: like <see cref="RequireOwnerLocked"/>, and also while the URI of another controller is loaded but idle.</summary>
        void RequireOwnerOfLoadedLocked(InputDevice caller)
        {
            if ((ActiveLocked() || uri.Length > 0) && !IsOwnerLocked(caller)) throw new UpnpException(705, "Transport is locked");
        }

        // ---- transport ---------------------------------------------------------------------------------

        Uri CheckUri(string u, InputDevice caller)
        {
            if (u.Length > 2048 || !Uri.TryCreate(u, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps) || url.Host.Length == 0)
                throw new UpnpException(716, "Resource not found");
            // a literal address that the download would refuse anyway is refused right here; names are resolved and checked by the download itself
            if ((url.HostNameType == UriHostNameType.IPv4 || url.HostNameType == UriHostNameType.IPv6)
                && (!IPAddress.TryParse(url.Host.Trim('[', ']'), out var ip) || NetGuard.IsForbidden(ip, net.AllowLoopback, caller != null && caller.IsLocal)))
                throw new UpnpException(716, "Resource not found");
            return url;
        }

        static string FallbackTitle(Uri url)
        {
            try
            {
                string seg = url.Segments.Length > 0 ? url.Segments[url.Segments.Length - 1] : "";
                seg = Uri.UnescapeDataString(seg.Trim('/'));
                int dot = seg.LastIndexOf('.');
                return dot > 0 && seg.Length - dot <= 5 ? seg.Substring(0, dot) : seg;
            }
            catch (Exception) { return ""; }
        }

        static string CleanMeta(string meta) => meta == null || meta.Length > 65536 || meta == "NOT_IMPLEMENTED" ? "" : meta;

        void SetUri(InputDevice caller, string rawUri, string rawMeta)
        {
            string u = (rawUri ?? "").Trim();
            Uri url = u.Length == 0 ? null : CheckUri(u, caller);
            string meta = CleanMeta(rawMeta);
            var didl = Upnp.ParseDidl(meta, u);
            string dm = didl.Mime.ToLowerInvariant();
            if (dm.StartsWith("video/", StringComparison.Ordinal) || dm.StartsWith("image/", StringComparison.Ordinal))
                throw new UpnpException(714, "Illegal MIME-type");
            lock (ctl)
            {
                StopNow(false, caller);
                lock (st)
                {
                    // a queued track belongs to what it was queued behind: not to another track or another controller.
                    // Queued before anything was loaded, it stays for the same controller.
                    if ((uri.Length > 0 && uri != u) || nextBy != caller?.Id) nextUri = nextMeta = "";
                    uri = u;
                    uriMeta = meta;
                    mime = didl.Mime;
                    title = didl.DisplayTitle.Length > 0 ? didl.DisplayTitle : (url != null ? FallbackTitle(url) : "");
                    durationMs = didl.DurationMs;
                    startMs = 0;
                    status = "OK";
                    owner = caller;
                    jobNet = caller != null && caller.IsLocal ? net.WithOwn() : net;
                    transport = u.Length == 0 ? "NO_MEDIA_PRESENT" : "STOPPED";
                    Refresh();
                }
            }
            if (url != null)
                Log(L.T("dlna.setUri", Shorten(url), didl.ProtocolInfo.Length > 0 ? didl.ProtocolInfo : L.T("dlna.notSpecified"), Who(caller)));
        }

        /// <summary>scheme://host:port/path, no query (it may carry tokens), at most 80 characters.</summary>
        internal static string Shorten(Uri url)
        {
            string s;
            try { s = url.Scheme + "://" + url.Authority + url.AbsolutePath; }
            catch (Exception) { s = "?"; }
            return s.Length > 80 ? s.Substring(0, 77) + "..." : s;
        }

        static string Who(InputDevice d)
        {
            if (d == null) return "?";
            string n = string.IsNullOrEmpty(d.Name) ? d.Id : d.Name;
            string ua = d.UserAgent ?? "";
            if (ua.Length > 80) ua = ua.Substring(0, 80);
            return n + (ua.Length > 0 ? " [" + ua + "]" : "");
        }

        void SetNext(InputDevice caller, string rawUri, string rawMeta)
        {
            string u = (rawUri ?? "").Trim();
            if (u.Length > 0) CheckUri(u, caller);
            lock (st)
            {
                RequireOwnerOfLoadedLocked(caller);
                nextUri = u;
                nextMeta = CleanMeta(rawMeta);
                nextBy = caller?.Id;
                Refresh();
            }
        }

        /// <summary>Stops everything: job, decoder, session. With <paramref name="join"/> waits briefly for the thread.</summary>
        void StopNow(bool join, InputDevice who)
        {
            Job j;
            IInputSession s;
            lock (st)
            {
                gen++;
                j = job;
                s = session;
                job = null;
                session = null;
                transport = uri.Length > 0 ? "STOPPED" : "NO_MEDIA_PRESENT";
                startMs = 0;
                Refresh();
            }
            j?.Cancel();
            try { s?.Dispose(); } catch (Exception) { }
            if (join) j?.Join(1500);
        }

        void DoPlay(InputDevice caller, string speed)
        {
            if (!string.IsNullOrEmpty(speed) && speed.Trim() != "1") throw new UpnpException(717, "Play speed not supported");
            lock (ctl)
            {
                string ttl, mimeHint, u;
                long start;
                int myGen;
                IInputSession sess, stale = null;
                lock (st)
                {
                    if (uri.Length == 0) throw new UpnpException(701, "Transition not available");
                    RequireOwnerOfLoadedLocked(caller);
                    if (transport == "PLAYING" || transport == "TRANSITIONING") return;
                    myGen = gen;
                    start = startMs;
                    u = uri;
                    mimeHint = mime;
                    ttl = title;
                    sess = session;
                    if (sess != null && (sess.Closed || owner == null || owner.Id != caller.Id)) { stale = sess; sess = null; session = null; }
                }
                try { stale?.Dispose(); } catch (Exception) { }
                if (sess == null)
                {
                    sess = sink.Open(InputService.Dlna, caller);
                    if (sess == null)
                    {
                        Log(L.T("dlna.sessRefused", caller));
                        throw new UpnpException(501, "Action Failed");
                    }
                }
                try { sess.SetTitle(ttl); sess.SetVolume(gain); } catch (Exception) { }
                bool ok = false, denied = false;
                lock (st)
                {
                    // access can be revoked while the sink opened the session: check again under the lock that guards the state
                    bool allowed;
                    try { allowed = gate.IsAllowed(InputService.Dlna, caller); }
                    catch (Exception) { allowed = false; }
                    if (!allowed && gen == myGen && !disposed)
                    {
                        denied = true;
                        gen++;
                        if (session == sess) session = null;
                        transport = uri.Length > 0 ? "STOPPED" : "NO_MEDIA_PRESENT";
                        startMs = 0;
                        Refresh();
                    }
                    else if (gen == myGen && !disposed)
                    {
                        session = sess;
                        owner = caller;
                        status = "OK";
                        transport = "TRANSITIONING";
                        job = new Job(this, new Uri(u), mimeHint, start, sess, jobNet ?? net);
                        job.Start();
                        Refresh();
                        ok = true;
                    }
                }
                if (!ok)
                {
                    try { sess.Dispose(); } catch (Exception) { }
                    if (denied) { Log(L.T("dlna.revokedBefore", caller)); throw new UpnpException(606, "Action not authorized"); }
                    throw new UpnpException(701, "Transition not available");
                }
            }
        }

        void DoPause(InputDevice caller)
        {
            lock (ctl)
            {
                Job j;
                IInputSession s;
                lock (st)
                {
                    RequireOwnerLocked(caller);
                    if (transport == "PAUSED_PLAYBACK") return;
                    if (transport != "PLAYING" && transport != "TRANSITIONING") throw new UpnpException(701, "Transition not available");
                    startMs = PositionLocked();
                    j = job;
                    job = null;
                    s = session;
                    transport = "PAUSED_PLAYBACK";
                    Refresh();
                }
                // what is queued in the sink would play on for seconds: drop it, resume re-opens at the audible position
                j?.Cancel();
                try { s?.Flush(); } catch (Exception) { }
                j?.Join(1500);
                try { s?.Flush(); } catch (Exception) { }
            }
        }

        void DoSeek(InputDevice caller, string unit, string target)
        {
            long ms;
            switch ((unit ?? "").Trim())
            {
                case "REL_TIME":
                case "ABS_TIME":
                    if (!Upnp.TryParseTime(target, out ms)) throw new UpnpException(711, "Illegal seek target");
                    break;
                case "TRACK_NR":
                    if (target == null || (target.Trim() != "0" && target.Trim() != "1")) throw new UpnpException(711, "Illegal seek target");
                    ms = 0;
                    break;
                default: throw new UpnpException(710, "Seek mode not supported");
            }
            lock (ctl)
            {
                Job j;
                IInputSession s;
                int myGen;
                string u, mimeHint;
                lock (st)
                {
                    if (uri.Length == 0) throw new UpnpException(701, "Transition not available");
                    RequireOwnerOfLoadedLocked(caller);
                    if (durationMs >= 0 && ms > durationMs) throw new UpnpException(711, "Illegal seek target");
                    startMs = ms;
                    if (transport != "PLAYING" && transport != "TRANSITIONING") { Refresh(); return; }
                    myGen = gen;
                    j = job;
                    job = null;
                    s = session;
                    u = uri;
                    mimeHint = mime;
                }
                j?.Cancel();
                try { s?.Flush(); } catch (Exception) { }
                j?.Join(1500);
                try { s?.Flush(); } catch (Exception) { }
                lock (st)
                {
                    if (gen != myGen || disposed || job != null || session != s || s == null) return;
                    job = new Job(this, new Uri(u), mimeHint, ms, s, jobNet ?? net);
                    job.Start();
                    Refresh();
                }
            }
        }

        void DoNext(InputDevice caller)
        {
            lock (ctl)
            {
                bool playing;
                lock (st)
                {
                    RequireOwnerOfLoadedLocked(caller);
                    if (nextUri.Length == 0) throw new UpnpException(701, "Transition not available");
                    playing = transport == "PLAYING" || transport == "TRANSITIONING";
                }
                StopNow(true, caller);
                lock (st)
                {
                    var didl = Upnp.ParseDidl(nextMeta, nextUri);
                    uri = nextUri;
                    uriMeta = nextMeta;
                    mime = didl.Mime;
                    title = didl.DisplayTitle.Length > 0 ? didl.DisplayTitle : FallbackTitle(new Uri(nextUri));
                    durationMs = didl.DurationMs;
                    nextUri = "";
                    nextMeta = "";
                    transport = "STOPPED";
                    Refresh();
                }
                if (playing) DoPlay(caller, "1");
            }
        }

        // ---- reports from the playback thread ------------------------------------------------------------

        void JobOpened(Job j, long duration)
        {
            lock (st)
            {
                if (job != j) return;
                if (duration >= 0) durationMs = duration;
                if (transport == "TRANSITIONING") transport = "PLAYING";
                Refresh();
            }
        }

        void JobEnded(Job j, End kind, string message)
        {
            IInputSession dispose = null;
            string newTitle = null;
            IInputSession keep = null;
            lock (st)
            {
                if (job != j) return;
                if (kind == End.Eof && nextUri.Length > 0 && Uri.TryCreate(nextUri, UriKind.Absolute, out var nu))
                {
                    var didl = Upnp.ParseDidl(nextMeta, nextUri);
                    uri = nextUri;
                    uriMeta = nextMeta;
                    mime = didl.Mime;
                    title = didl.DisplayTitle.Length > 0 ? didl.DisplayTitle : FallbackTitle(nu);
                    durationMs = didl.DurationMs;
                    nextUri = "";
                    nextMeta = "";
                    startMs = 0;
                    transport = "TRANSITIONING";
                    keep = session;
                    newTitle = title;
                    job = new Job(this, nu, mime, 0, session, jobNet ?? net);
                    job.Start();
                    Refresh();
                }
                else
                {
                    job = null;
                    transport = uri.Length > 0 ? "STOPPED" : "NO_MEDIA_PRESENT";
                    startMs = 0;
                    if (kind == End.Error) status = "ERROR_OCCURRED";
                    dispose = session;
                    session = null;
                    gen++;
                    Refresh();
                }
            }
            if (message != null) Log(message);
            if (keep != null && newTitle != null) { try { keep.SetTitle(newTitle); } catch (Exception) { } }
            try { dispose?.Dispose(); } catch (Exception) { }
        }

        /// <summary>The gate changed: if the owner of the playback is no longer allowed it stops at once.</summary>
        public void OnGateChanged()
        {
            if (disposed) return;
            InputDevice o;
            lock (st)
            {
                if (job == null && session == null) return;
                o = owner;
            }
            if (o != null && !gate.IsAllowed(InputService.Dlna, o))
            {
                Log(L.T("dlna.revokedStop", o));
                StopNow(false, o);
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            StopNow(true, null);
        }

        // ---- playback thread ---------------------------------------------------------------------------

        static string DecoderName(IMediaDecoder d)
        {
            string n = d.GetType().Name;
            if (n.StartsWith("Mf", StringComparison.Ordinal)) return "Media Foundation";
            if (n.StartsWith("Pcm", StringComparison.Ordinal)) return L.T("dlna.builtinPcm");
            return n;
        }

        static string Brief(Exception e)
        {
            string m = e.Message ?? e.GetType().Name;
            return m.Length > 120 ? m.Substring(0, 120) : m;
        }

        sealed class Job : IDisposable
        {
            readonly DlnaRenderer r;
            readonly Uri url;
            readonly string mime;
            readonly IInputSession sess;
            readonly InputSegment segment;
            readonly Thread thread;
            readonly object decLock = new object();
            readonly long startMs;
            readonly MediaNetPolicy policy;
            readonly CancellationTokenSource cts = new CancellationTokenSource();
            volatile bool cancel;
            bool cancelling, finished;
            IMediaDecoder dec;
            public readonly PlayClock Clock;

            public Job(DlnaRenderer r, Uri url, string mime, long startMs, IInputSession sess, MediaNetPolicy policy)
            {
                this.policy = policy;
                this.r = r;
                this.url = url;
                this.mime = mime;
                this.startMs = startMs;
                this.sess = sess;
                segment = new InputSegment(sess);
                Clock = new PlayClock(startMs);
                thread = new Thread(Run) { IsBackground = true, Name = "DLNA playback" };
            }

            public void Start()
            {
                try { thread.Start(); }
                catch { Dispose(); throw; }
            }

            // The worker owns the source until it has finished using its token. A bounded
            // join is not proof of completion. The last of Run and Cancel releases it.
            public void Dispose()
            {
                lock (decLock)
                {
                    if (finished) return;
                    finished = true;
                    if (cancelling) return;
                }
                cts.Dispose();
            }

            /// <summary>
            /// Stops the download at once: the token aborts a connect / handshake / request that is still opening
            /// (there is no decoder yet), and disposing the decoder aborts a blocked read.
            /// </summary>
            public void Cancel()
            {
                IMediaDecoder d;
                lock (decLock)
                {
                    if (cancel || finished) return;
                    cancel = cancelling = true;
                    d = dec;
                    dec = null;
                }
                // Token callbacks and decoder shutdown may wait for the worker.
                try { cts.Cancel(); } catch (Exception) { }
                try { d?.Dispose(); } catch (Exception) { }
                bool release;
                lock (decLock)
                {
                    cancelling = false;
                    release = finished;
                }
                if (release) cts.Dispose();
            }

            public void Join(int ms)
            {
                if (Thread.CurrentThread != thread) thread.Join(ms);
            }

            void Run()
            {
                try
                {
                    IMediaDecoder d;
                    try
                    {
                        using (MediaOpenContext.Begin(policy, cts.Token)) d = r.decoders.Open(url, mime, startMs);
                    }
                    catch (Exception e)
                    {
                        if (!cancel) r.JobEnded(this, End.Error, L.T("dlna.openFail", DlnaRenderer.Shorten(url), string.IsNullOrEmpty(mime) ? L.T("dlna.typeNotSpecified") : mime, e.GetType().Name, Brief(e)));
                        return;
                    }
                    if (d == null)
                    {
                        if (!cancel) r.JobEnded(this, End.Error, L.T("dlna.fmtUnsupported", string.IsNullOrEmpty(mime) ? L.T("dlna.typeNotSpecifiedPath", url.AbsolutePath) : mime));
                        return;
                    }
                    bool discard;
                    lock (decLock)
                    {
                        discard = cancel;
                        if (!discard) dec = d;
                    }
                    if (discard) { d.Dispose(); return; }
                    int rate = d.SampleRate;
                    r.JobOpened(this, d.DurationMs);
                    r.Log(L.T("dlna.playing", rate, d.DurationMs >= 0 ? Upnp.FormatTime(d.DurationMs) : L.T("dlna.durationUnknown"), DecoderName(d)));
                    var buf = new float[4096 * 2];
                    long frames = 0;
                    bool begun = false;
                    while (!cancel)
                    {
                        long t0 = Stopwatch.GetTimestamp();
                        int n = d.Read(buf, 4096);
                        if (n <= 0) break;
                        if ((Stopwatch.GetTimestamp() - t0) * 1000 / Stopwatch.Frequency > policy.NoDataTimeoutMs)
                        {
                            if (!cancel) r.JobEnded(this, End.Error, L.T("dlna.stall"));
                            return;
                        }
                        if (cancel) return;   // stopped while the decoder was reading: not a sample more goes to the sink
                        if (!segment.Write(buf, n, rate))
                        {
                            if (!cancel) r.JobEnded(this, End.SessionClosed, L.T("dlna.sessClosed"));
                            return;
                        }
                        frames += n;
                        if (!begun) { Clock.Begin(); begun = true; }
                    }
                    if (cancel) return;
                    // the decoder is ahead of the speakers: let the tail play out before the session is closed
                    long total = startMs + frames * 1000 / rate;
                    while (!cancel && Clock.Position < total)
                    {
                        if (sess.Closed) { r.JobEnded(this, End.SessionClosed, L.T("dlna.sessClosed")); return; }
                        Thread.Sleep(15);
                    }
                    if (!cancel) r.JobEnded(this, End.Eof, null);
                }
                catch (Exception e)
                {
                    if (!cancel) r.JobEnded(this, End.Error, L.T("dlna.playErr", e.GetType().Name, Brief(e)));
                }
                finally
                {
                    IMediaDecoder d2;
                    lock (decLock) { d2 = dec; dec = null; }
                    try { d2?.Dispose(); } catch (Exception) { }
                    Dispose();
                }
            }
        }
    }
}
