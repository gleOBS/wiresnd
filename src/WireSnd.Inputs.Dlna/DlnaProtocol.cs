using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace WireSnd.Inputs.Dlna
{
    /// <summary>An error returned to the controller as a SOAP Fault with a UPnP error code.</summary>
    internal sealed class UpnpException : Exception
    {
        public readonly int Code;
        public UpnpException(int code, string description) : base(description) { Code = code; }
    }

    /// <summary>The input of malformed XML or SOAP.</summary>
    internal sealed class SoapFormatException : Exception
    {
        public SoapFormatException(string message) : base(message) { }
    }

    internal sealed class ArgDef
    {
        public readonly string Name, Var;
        public ArgDef(string name, string var) { Name = name; Var = var; }
    }

    internal sealed class ActionDef
    {
        public string Name;
        public ArgDef[] In, Out;
    }

    internal sealed class StateVarDef
    {
        public string Name, Type;
        public bool Evented;
        public string[] Allowed;
        public int[] Range;   // min, max, step
    }

    internal sealed class ServiceDef
    {
        public string Short, Type, Id;
        public ActionDef[] Actions;
        public StateVarDef[] Vars;
        public string ScpdPath => "/" + Short + "/scpd.xml";
        public string ControlPath => "/" + Short + "/control";
        public string EventPath => "/" + Short + "/event";
        public ActionDef Find(string action) => Actions.FirstOrDefault(a => a.Name == action);
    }

    internal static class Upnp
    {
        public const string DeviceType = "urn:schemas-upnp-org:device:MediaRenderer:1";
        public const string AvtNs = "urn:schemas-upnp-org:metadata-1-0/AVT/";
        public const string RcsNs = "urn:schemas-upnp-org:metadata-1-0/RCS/";

        static ArgDef[] Args(params string[] pairs)
        {
            var l = new List<ArgDef>();
            for (int i = 0; i < pairs.Length; i += 2) l.Add(new ArgDef(pairs[i], pairs[i + 1]));
            return l.ToArray();
        }

        static ActionDef Act(string name, ArgDef[] inArgs, ArgDef[] outArgs) =>
            new ActionDef { Name = name, In = inArgs, Out = outArgs };

        static StateVarDef V(string name, string type, bool evented = false, string[] allowed = null, int[] range = null) =>
            new StateVarDef { Name = name, Type = type, Evented = evented, Allowed = allowed, Range = range };

        static readonly ArgDef[] Inst = Args("InstanceID", "A_ARG_TYPE_InstanceID");
        static readonly ArgDef[] None = Array.Empty<ArgDef>();

        public static readonly ServiceDef AvTransport = new ServiceDef
        {
            Short = "AVTransport",
            Type = "urn:schemas-upnp-org:service:AVTransport:1",
            Id = "urn:upnp-org:serviceId:AVTransport",
            Actions = new[]
            {
                Act("SetAVTransportURI", Args("InstanceID", "A_ARG_TYPE_InstanceID", "CurrentURI", "AVTransportURI", "CurrentURIMetaData", "AVTransportURIMetaData"), None),
                Act("SetNextAVTransportURI", Args("InstanceID", "A_ARG_TYPE_InstanceID", "NextURI", "NextAVTransportURI", "NextURIMetaData", "NextAVTransportURIMetaData"), None),
                Act("GetMediaInfo", Inst, Args("NrTracks", "NumberOfTracks", "MediaDuration", "CurrentMediaDuration", "CurrentURI", "AVTransportURI",
                    "CurrentURIMetaData", "AVTransportURIMetaData", "NextURI", "NextAVTransportURI", "NextURIMetaData", "NextAVTransportURIMetaData",
                    "PlayMedium", "PlaybackStorageMedium", "RecordMedium", "RecordStorageMedium", "WriteStatus", "RecordMediumWriteStatus")),
                Act("GetTransportInfo", Inst, Args("CurrentTransportState", "TransportState", "CurrentTransportStatus", "TransportStatus", "CurrentSpeed", "TransportPlaySpeed")),
                Act("GetPositionInfo", Inst, Args("Track", "CurrentTrack", "TrackDuration", "CurrentTrackDuration", "TrackMetaData", "CurrentTrackMetaData",
                    "TrackURI", "CurrentTrackURI", "RelTime", "RelativeTimePosition", "AbsTime", "AbsoluteTimePosition",
                    "RelCount", "RelativeCounterPosition", "AbsCount", "AbsoluteCounterPosition")),
                Act("GetDeviceCapabilities", Inst, Args("PlayMedia", "PossiblePlaybackStorageMedia", "RecMedia", "PossibleRecordStorageMedia", "RecQualityModes", "PossibleRecordQualityModes")),
                Act("GetTransportSettings", Inst, Args("PlayMode", "CurrentPlayMode", "RecQualityMode", "CurrentRecordQualityMode")),
                Act("Stop", Inst, None),
                Act("Play", Args("InstanceID", "A_ARG_TYPE_InstanceID", "Speed", "TransportPlaySpeed"), None),
                Act("Pause", Inst, None),
                Act("Seek", Args("InstanceID", "A_ARG_TYPE_InstanceID", "Unit", "A_ARG_TYPE_SeekMode", "Target", "A_ARG_TYPE_SeekTarget"), None),
                Act("Next", Inst, None),
                Act("Previous", Inst, None),
                Act("SetPlayMode", Args("InstanceID", "A_ARG_TYPE_InstanceID", "NewPlayMode", "CurrentPlayMode"), None),
                Act("GetCurrentTransportActions", Inst, Args("Actions", "CurrentTransportActions")),
            },
            Vars = new[]
            {
                V("TransportState", "string", false, new[] { "STOPPED", "PLAYING", "PAUSED_PLAYBACK", "TRANSITIONING", "NO_MEDIA_PRESENT" }),
                V("TransportStatus", "string", false, new[] { "OK", "ERROR_OCCURRED" }),
                V("PlaybackStorageMedium", "string"), V("RecordStorageMedium", "string"),
                V("PossiblePlaybackStorageMedia", "string"), V("PossibleRecordStorageMedia", "string"),
                V("CurrentPlayMode", "string", false, new[] { "NORMAL" }),
                V("TransportPlaySpeed", "string", false, new[] { "1" }),
                V("RecordMediumWriteStatus", "string"), V("CurrentRecordQualityMode", "string"), V("PossibleRecordQualityModes", "string"),
                V("NumberOfTracks", "ui4", false, null, new[] { 0, 1, 0 }),
                V("CurrentTrack", "ui4", false, null, new[] { 0, 1, 1 }),
                V("CurrentTrackDuration", "string"), V("CurrentMediaDuration", "string"),
                V("CurrentTrackMetaData", "string"), V("CurrentTrackURI", "string"),
                V("AVTransportURI", "string"), V("AVTransportURIMetaData", "string"),
                V("NextAVTransportURI", "string"), V("NextAVTransportURIMetaData", "string"),
                V("RelativeTimePosition", "string"), V("AbsoluteTimePosition", "string"),
                V("RelativeCounterPosition", "i4"), V("AbsoluteCounterPosition", "i4"),
                V("CurrentTransportActions", "string"),
                V("LastChange", "string", true),
                V("A_ARG_TYPE_SeekMode", "string", false, new[] { "REL_TIME", "ABS_TIME", "TRACK_NR" }),
                V("A_ARG_TYPE_SeekTarget", "string"),
                V("A_ARG_TYPE_InstanceID", "ui4"),
            },
        };

        public static readonly ServiceDef RenderingControl = new ServiceDef
        {
            Short = "RenderingControl",
            Type = "urn:schemas-upnp-org:service:RenderingControl:1",
            Id = "urn:upnp-org:serviceId:RenderingControl",
            Actions = new[]
            {
                Act("ListPresets", Inst, Args("CurrentPresetNameList", "PresetNameList")),
                Act("SelectPreset", Args("InstanceID", "A_ARG_TYPE_InstanceID", "PresetName", "A_ARG_TYPE_PresetName"), None),
                Act("GetMute", Args("InstanceID", "A_ARG_TYPE_InstanceID", "Channel", "A_ARG_TYPE_Channel"), Args("CurrentMute", "Mute")),
                Act("SetMute", Args("InstanceID", "A_ARG_TYPE_InstanceID", "Channel", "A_ARG_TYPE_Channel", "DesiredMute", "Mute"), None),
                Act("GetVolume", Args("InstanceID", "A_ARG_TYPE_InstanceID", "Channel", "A_ARG_TYPE_Channel"), Args("CurrentVolume", "Volume")),
                Act("SetVolume", Args("InstanceID", "A_ARG_TYPE_InstanceID", "Channel", "A_ARG_TYPE_Channel", "DesiredVolume", "Volume"), None),
            },
            Vars = new[]
            {
                V("PresetNameList", "string"),
                V("LastChange", "string", true),
                V("Mute", "boolean"),
                V("Volume", "ui2", false, null, new[] { 0, 100, 1 }),
                V("A_ARG_TYPE_Channel", "string", false, new[] { "Master" }),
                V("A_ARG_TYPE_InstanceID", "ui4"),
                V("A_ARG_TYPE_PresetName", "string", false, new[] { "FactoryDefaults" }),
            },
        };

        public static readonly ServiceDef ConnectionManager = new ServiceDef
        {
            Short = "ConnectionManager",
            Type = "urn:schemas-upnp-org:service:ConnectionManager:1",
            Id = "urn:upnp-org:serviceId:ConnectionManager",
            Actions = new[]
            {
                Act("GetProtocolInfo", None, Args("Source", "SourceProtocolInfo", "Sink", "SinkProtocolInfo")),
                Act("GetCurrentConnectionIDs", None, Args("ConnectionIDs", "CurrentConnectionIDs")),
                Act("GetCurrentConnectionInfo", Args("ConnectionID", "A_ARG_TYPE_ConnectionID"),
                    Args("RcsID", "A_ARG_TYPE_RcsID", "AVTransportID", "A_ARG_TYPE_AVTransportID", "ProtocolInfo", "A_ARG_TYPE_ProtocolInfo",
                        "PeerConnectionManager", "A_ARG_TYPE_ConnectionManager", "PeerConnectionID", "A_ARG_TYPE_ConnectionID",
                        "Direction", "A_ARG_TYPE_Direction", "Status", "A_ARG_TYPE_ConnectionStatus")),
            },
            Vars = new[]
            {
                V("SourceProtocolInfo", "string", true), V("SinkProtocolInfo", "string", true), V("CurrentConnectionIDs", "string", true),
                V("A_ARG_TYPE_ConnectionStatus", "string", false, new[] { "OK", "ContentFormatMismatch", "InsufficientBandwidth", "UnreliableChannel", "Unknown" }),
                V("A_ARG_TYPE_ConnectionManager", "string"),
                V("A_ARG_TYPE_Direction", "string", false, new[] { "Input", "Output" }),
                V("A_ARG_TYPE_ProtocolInfo", "string"),
                V("A_ARG_TYPE_ConnectionID", "i4"), V("A_ARG_TYPE_AVTransportID", "i4"), V("A_ARG_TYPE_RcsID", "i4"),
            },
        };

        public static readonly ServiceDef[] Services = { AvTransport, RenderingControl, ConnectionManager };

        // ---- XML helpers -------------------------------------------------------------------------------

        /// <summary>Escapes text for XML content and attributes; drops characters XML cannot carry.</summary>
        public static string Esc(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length + 16);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '&': sb.Append("&amp;"); break;
                    case '<': sb.Append("&lt;"); break;
                    case '>': sb.Append("&gt;"); break;
                    case '"': sb.Append("&quot;"); break;
                    case '\'': sb.Append("&apos;"); break;
                    default:
                        if (c == '\t' || c == '\n' || c == '\r' || (c >= 0x20 && c != 0xFFFE && c != 0xFFFF && !char.IsSurrogate(c))) sb.Append(c);
                        else if (char.IsSurrogate(c)) sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        static XmlReaderSettings SafeSettings() => new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 1 << 20,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        };

        /// <summary>Parses untrusted XML: no DTD, no external entities, bounded size.</summary>
        public static XDocument ParseSafe(byte[] data)
        {
            try
            {
                using (var r = XmlReader.Create(new MemoryStream(data), SafeSettings()))
                    return XDocument.Load(r, LoadOptions.None);
            }
            catch (XmlException e) { throw new SoapFormatException(e.Message); }
        }

        /// <summary>Same for text.</summary>
        public static XDocument ParseSafe(string text)
        {
            try
            {
                using (var r = XmlReader.Create(new StringReader(text), SafeSettings()))
                    return XDocument.Load(r, LoadOptions.None);
            }
            catch (XmlException e) { throw new SoapFormatException(e.Message); }
        }

        // ---- documents ---------------------------------------------------------------------------------

        public static string BuildDescription(string uuid, string friendlyName)
        {
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n");
            sb.Append("<root xmlns=\"urn:schemas-upnp-org:device-1-0\" xmlns:dlna=\"urn:schemas-dlna-org:device-1-0\">");
            sb.Append("<specVersion><major>1</major><minor>0</minor></specVersion><device>");
            sb.Append("<dlna:X_DLNADOC>DMR-1.50</dlna:X_DLNADOC>");
            sb.Append("<deviceType>").Append(DeviceType).Append("</deviceType>");
            sb.Append("<friendlyName>").Append(Esc(friendlyName)).Append("</friendlyName>");
            sb.Append("<manufacturer>WireSnd</manufacturer>");
            sb.Append("<modelDescription>WireSnd network speaker</modelDescription><modelName>WireSnd</modelName><modelNumber>1</modelNumber>");
            sb.Append("<serialNumber>").Append(Esc(uuid)).Append("</serialNumber>");
            sb.Append("<UDN>uuid:").Append(Esc(uuid)).Append("</UDN>");
            sb.Append("<serviceList>");
            foreach (var s in Services)
            {
                sb.Append("<service><serviceType>").Append(s.Type).Append("</serviceType><serviceId>").Append(s.Id).Append("</serviceId>");
                sb.Append("<SCPDURL>").Append(s.ScpdPath).Append("</SCPDURL><controlURL>").Append(s.ControlPath).Append("</controlURL>");
                sb.Append("<eventSubURL>").Append(s.EventPath).Append("</eventSubURL></service>");
            }
            sb.Append("</serviceList></device></root>");
            return sb.ToString();
        }

        public static string BuildScpd(ServiceDef svc)
        {
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n");
            sb.Append("<scpd xmlns=\"urn:schemas-upnp-org:service-1-0\"><specVersion><major>1</major><minor>0</minor></specVersion><actionList>");
            foreach (var a in svc.Actions)
            {
                sb.Append("<action><name>").Append(a.Name).Append("</name>");
                if (a.In.Length + a.Out.Length > 0)
                {
                    sb.Append("<argumentList>");
                    foreach (var g in a.In) sb.Append("<argument><name>").Append(g.Name).Append("</name><direction>in</direction><relatedStateVariable>").Append(g.Var).Append("</relatedStateVariable></argument>");
                    foreach (var g in a.Out) sb.Append("<argument><name>").Append(g.Name).Append("</name><direction>out</direction><relatedStateVariable>").Append(g.Var).Append("</relatedStateVariable></argument>");
                    sb.Append("</argumentList>");
                }
                sb.Append("</action>");
            }
            sb.Append("</actionList><serviceStateTable>");
            foreach (var v in svc.Vars)
            {
                sb.Append("<stateVariable sendEvents=\"").Append(v.Evented ? "yes" : "no").Append("\"><name>").Append(v.Name).Append("</name><dataType>").Append(v.Type).Append("</dataType>");
                if (v.Allowed != null)
                {
                    sb.Append("<allowedValueList>");
                    foreach (var a in v.Allowed) sb.Append("<allowedValue>").Append(a).Append("</allowedValue>");
                    sb.Append("</allowedValueList>");
                }
                if (v.Range != null)
                    sb.Append("<allowedValueRange><minimum>").Append(v.Range[0]).Append("</minimum><maximum>").Append(v.Range[1]).Append("</maximum><step>").Append(v.Range[2]).Append("</step></allowedValueRange>");
                sb.Append("</stateVariable>");
            }
            sb.Append("</serviceStateTable></scpd>");
            return sb.ToString();
        }

        // ---- SOAP --------------------------------------------------------------------------------------

        public sealed class SoapRequest
        {
            public string ServiceType = "", Action = "";
            public Dictionary<string, string> Args = new Dictionary<string, string>();
        }

        public static SoapRequest ParseSoap(byte[] body)
        {
            var doc = ParseSafe(body);
            var env = doc.Root;
            if (env == null || env.Name.LocalName != "Envelope") throw new SoapFormatException("no Envelope");
            var b = env.Elements().FirstOrDefault(e => e.Name.LocalName == "Body");
            var act = b?.Elements().FirstOrDefault();
            if (act == null) throw new SoapFormatException("no action");
            var r = new SoapRequest { Action = act.Name.LocalName, ServiceType = act.Name.NamespaceName };
            foreach (var a in act.Elements())
            {
                string name = a.Name.LocalName;
                if (r.Args.ContainsKey(name)) continue;
                // a well-formed controller escapes DIDL as text; a sloppy one nests it as elements
                r.Args[name] = a.HasElements ? string.Concat(a.Nodes().Select(n => n.ToString(SaveOptions.DisableFormatting))) : a.Value;
            }
            return r;
        }

        public static string SoapResponse(ServiceDef svc, string action, IEnumerable<KeyValuePair<string, string>> outs)
        {
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n");
            sb.Append("<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body>");
            sb.Append("<u:").Append(action).Append("Response xmlns:u=\"").Append(svc.Type).Append("\">");
            foreach (var kv in outs) sb.Append('<').Append(kv.Key).Append('>').Append(Esc(kv.Value)).Append("</").Append(kv.Key).Append('>');
            sb.Append("</u:").Append(action).Append("Response></s:Body></s:Envelope>");
            return sb.ToString();
        }

        public static string SoapFault(int code, string description)
        {
            return "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
                   "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body><s:Fault>" +
                   "<faultcode>s:Client</faultcode><faultstring>UPnPError</faultstring><detail>" +
                   "<UPnPError xmlns=\"urn:schemas-upnp-org:control-1-0\"><errorCode>" + code.ToString(CultureInfo.InvariantCulture) +
                   "</errorCode><errorDescription>" + Esc(description) + "</errorDescription></UPnPError></detail></s:Fault></s:Body></s:Envelope>";
        }

        // ---- DIDL-Lite and time ------------------------------------------------------------------------

        public sealed class DidlInfo
        {
            public string Title = "", Artist = "", Mime = "";
            /// <summary>The whole protocolInfo of the chosen resource, e.g. "http-get:*:audio/mpeg:DLNA.ORG_PN=MP3;DLNA.ORG_OP=01".</summary>
            public string ProtocolInfo = "";
            public long DurationMs = -1;
            public string DisplayTitle => Artist.Length > 0 && Title.Length > 0 ? Artist + " — " + Title : (Title.Length > 0 ? Title : Artist);
        }

        static string Clean(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder();
            foreach (char c in s.Trim())
            {
                if (c < 0x20) continue;
                sb.Append(c);
                if (sb.Length >= max) break;
            }
            return sb.ToString();
        }

        /// <summary>Reads title, artist, MIME and duration; never throws (bad metadata is simply ignored).</summary>
        public static DidlInfo ParseDidl(string didl, string currentUri = null)
        {
            var info = new DidlInfo();
            if (string.IsNullOrWhiteSpace(didl)) return info;
            try
            {
                var doc = ParseSafe(didl);
                var item = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "item" || e.Name.LocalName == "container");
                if (item == null) return info;
                info.Title = Clean(item.Elements().FirstOrDefault(e => e.Name.LocalName == "title")?.Value, 200);
                var artist = item.Elements().FirstOrDefault(e => e.Name.LocalName == "artist") ?? item.Elements().FirstOrDefault(e => e.Name.LocalName == "creator");
                info.Artist = Clean(artist?.Value, 200);
                // several <res>: the one whose address is the URI being played, else the first
                var all = item.Elements().Where(e => e.Name.LocalName == "res").ToList();
                var chosen = currentUri != null ? all.FirstOrDefault(e => string.Equals(e.Value.Trim(), currentUri, StringComparison.Ordinal)) : null;
                if (chosen != null) { all.Remove(chosen); all.Insert(0, chosen); }
                foreach (var res in all)
                {
                    string pi = (string)res.Attribute("protocolInfo");
                    if (pi != null)
                    {
                        var p = pi.Split(':');
                        if (p.Length >= 3 && info.Mime.Length == 0) { info.Mime = p[2].Trim(); info.ProtocolInfo = Clean(pi, 160); }
                    }
                    string dur = (string)res.Attribute("duration");
                    if (dur != null && info.DurationMs < 0 && TryParseTime(dur, out long ms)) info.DurationMs = ms;
                }
            }
            catch (Exception) { }
            return info;
        }

        /// <summary>"H:MM:SS" (UPnP also allows a fraction after the seconds).</summary>
        public static string FormatTime(long ms)
        {
            if (ms < 0) ms = 0;
            long s = ms / 1000;
            return (s / 3600).ToString(CultureInfo.InvariantCulture) + ":" + (s / 60 % 60).ToString("00", CultureInfo.InvariantCulture) + ":" + (s % 60).ToString("00", CultureInfo.InvariantCulture);
        }

        /// <summary>Parses "H+:MM:SS[.F+]" (a sign is accepted and ignored for "+").</summary>
        public static bool TryParseTime(string text, out long ms)
        {
            ms = 0;
            if (text == null) return false;
            text = text.Trim();
            if (text.StartsWith("+", StringComparison.Ordinal)) text = text.Substring(1);
            var p = text.Split(':');
            if (p.Length != 3) return false;
            if (!int.TryParse(p[0], NumberStyles.None, CultureInfo.InvariantCulture, out int h)) return false;
            if (!int.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out int m) || m > 59) return false;
            string sec = p[2];
            int slash = sec.IndexOf('/');
            if (slash >= 0) sec = sec.Substring(0, slash);   // "F0/F1" fractions are not used by anyone
            if (!double.TryParse(sec, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double s) || s >= 60 || s < 0) return false;
            if (h > 1000) return false;
            ms = (long)(((h * 60L + m) * 60 + s) * 1000);
            return true;
        }
    }
}
