using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>What to do with content that is already multichannel (5.1/7.1).</summary>
    public enum NativeSurroundPolicy { Original, DownmixToStereoAndUpmix }

    public sealed class ChannelTrim
    {
        public double GainDb { get; set; }
        public double DelayMs { get; set; }
        public bool Muted { get; set; }
        public ChannelTrim Clone() => (ChannelTrim)MemberwiseClone();
        public bool Valid => GainDb >= -60 && GainDb <= 6 && DelayMs >= 0 && DelayMs <= 2000;
    }

    /// <summary>One physical endpoint. Its output nodes in the routing graph are <c>Key + ":" + channelIndex</c>.</summary>
    public sealed class OutputDevice
    {
        public string Key { get; set; }
        public string Name { get; set; }
        public string EndpointId { get; set; }
        public int Channels { get; set; } = 2;
        public List<string> ChannelNames { get; set; } = new List<string>();
        // Optional v1 extension. Empty means the saved route graph is authoritative.
        public List<string> Assignments { get; set; } = new List<string>();
        public double LatencyMs { get; set; }
        /// <summary>True once a channel test confirmed that ChannelNames match the real speakers.</summary>
        public bool Verified { get; set; }
        // Zero in legacy profiles or when Windows did not report a speaker mask.
        public int ReportedMask { get; set; }
        public List<ChannelTrim> Trims { get; set; } = new List<ChannelTrim>();
        public ChannelTrim Trim(int channel)
        {
            if (channel < 0 || channel >= Channels) throw new ArgumentOutOfRangeException(nameof(channel));
            while (Trims.Count <= channel) Trims.Add(new ChannelTrim());
            return Trims[channel];
        }

        public OutputDevice Clone()
        {
            var copy = (OutputDevice)MemberwiseClone();
            copy.ChannelNames = ChannelNames?.ToList() ?? new List<string>();
            copy.Trims = Trims.Select(t => t.Clone()).ToList();
            copy.Assignments = Assignments.ToList();
            return copy;
        }

        public string OutputId(int channel) => Key + ":" + channel.ToString(CultureInfo.InvariantCulture);
    }

    public sealed class HardwareProfile
    {
        public string Name { get; set; }
        public int SurroundFill { get; set; } = 100;
        public double DialogDb { get; set; }
        public double BassDb { get; set; }
        public double SurroundDb { get; set; }
        /// <summary>
        /// How much of the front pair joins the centre when one device plays the centre on two speakers (a stereo TV), in
        /// percent: its left speaker adds FL and its right one FR. 0 = the same centre on both, as before this setting.
        /// </summary>
        public int CenterStereo { get; set; }
        /// <summary>
        /// How much of the front bass the rear speakers repeat while stereo is played, in percent. Such sound has no LFE, so
        /// <see cref="BassManagement.SetRearShare"/> does nothing for it. Only for a subwoofer shared by all speakers.
        /// </summary>
        public int StereoRearBass { get; set; }
        public bool ValidMix => StereoRearBass >= 0 && StereoRearBass <= 100 && CenterStereo >= 0 && CenterStereo <= 100 && SurroundFill >= 0 && SurroundFill <= 100 &&
            DialogDb >= -24 && DialogDb <= 6 && BassDb >= -24 && BassDb <= 6 && SurroundDb >= -24 && SurroundDb <= 6;

        public List<OutputDevice> Devices { get; set; } = new List<OutputDevice>();
        /// <summary>Render endpoint whose loopback is the Home Cinema source; must not be one of <see cref="Devices"/>.</summary>
        public string CaptureEndpointId { get; set; }

        public HardwareProfile Clone()
        {
            var copy = (HardwareProfile)MemberwiseClone();
            copy.Devices = Devices.Select(d => d.Clone()).ToList();
            return copy;
        }
    }

    public sealed class SoundPreset
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public UpmixSettings Upmix { get; set; } = new UpmixSettings();
        public NativeSurroundPolicy Native { get; set; } = NativeSurroundPolicy.Original;
        public bool NightMode { get; set; }
        public double NightThresholdDb { get; set; } = -30;
        public double NightRatio { get; set; } = 3;
        /// <summary>Built-in preset (the UI offers "reset to factory").</summary>
        public bool Factory { get; set; }

        public SoundPreset Clone()
        {
            var c = (SoundPreset)MemberwiseClone();
            c.Upmix = Upmix?.Clone();
            return c;
        }
    }

    /// <summary>Everything Home Cinema needs to restore a setup: hardware, sound preset, routing, bass and limiter.</summary>
    public sealed class HomeCinemaProfile
    {
        public const string Schema = "wiresnd.homecinema";
        public const int CurrentVersion = 1;

        public string Name { get; set; }
        public HardwareProfile Hardware { get; set; } = new HardwareProfile();
        public SoundPreset Sound { get; set; } = new SoundPreset();
        public RouteGraph Routing { get; set; } = new RouteGraph();
        public BassManagementSettings Bass { get; set; } = new BassManagementSettings();
        public double LimiterThresholdDbfs { get; set; } = -1;
    }

    public static class FactoryPresets
    {
        /// <summary>One preset for everything: voice on the centre, fronts stay wide, a little of the sound on the rears.
        /// Discrete sources keep their positions in this preset. StereoAll explicitly folds down first.</summary>
        public const string Universal = "universal";

        /// <summary>As Universal, but the levels follow what is playing: music plays in stereo on every speaker,
        /// speech and films keep the voice in the fronts and add a quiet ambience behind.</summary>
        public const string Auto = "auto";

        /// <summary>Real 5.1/7.1 as it is; stereo untouched on the fronts and the centre speakers, only the ambience behind.</summary>
        public const string Surround = "surround";

        /// <summary>The same left and right on every pair of speakers: fronts, rears and the TV.</summary>
        public const string StereoAll = "stereo-all";

        /// <summary>The modes the window shows. The other presets are kept for saved profiles; see <see cref="ModeFor"/>.</summary>
        public static readonly IReadOnlyList<string> Basic = new[] { StereoAll, Surround };

        /// <summary>The mode that stands for a preset of an earlier version, or null for an id that is not ours.</summary>
        public static string ModeFor(string id)
        {
            string known = ReplacementFor(id) ?? id;
            if (known == StereoAll || known == "music" || known == "concert") return StereoAll;
            return Get(known) != null ? Surround : null;
        }

        /// <summary>Removed presets that old profiles can still name: "competitive" was the same as "pure-direct", and
        /// "custom" had nothing to customise, "party" became <see cref="StereoAll"/>. Null for any other id.</summary>
        public static string ReplacementFor(string id) =>
            id == "party" ? StereoAll : id == "competitive" || id == "custom" ? Universal : null;

        /// <summary>Fresh copies of every factory preset.</summary>
        public static List<SoundPreset> All() => new List<SoundPreset>
        {
            P(Universal, "Universal", new UpmixSettings
            {
                Mode = UpmixMode.AdaptiveCinema, DialogFocus = 0.7, CenterWidth = 0.4, SurroundLevelDb = -4, Decorrelation = 0.6,
                AllSpeakerFill = true, AllSpeakerFillDb = -12,
            }),
            P(Auto, "Auto", new UpmixSettings { Mode = UpmixMode.Auto, Decorrelation = 0.6, AllSpeakerMusic = 1, VoiceInFront = true }),
            P(Surround, "Surround", new UpmixSettings
            {
                Mode = UpmixMode.MusicAmbience, PreserveFront = true, DialogFocus = 0, CenterPair = true, Decorrelation = 0.6,
            }),
            P(StereoAll, "Stereo on all speakers", new UpmixSettings { Mode = UpmixMode.AllSpeakerStereo, SurroundLevelDb = 0, RearDelayMs = 0 }),
            P("pure-direct", "Pure PCM / Direct", new UpmixSettings { Mode = UpmixMode.Direct }),
            P("gaming", "Gaming", new UpmixSettings { Mode = UpmixMode.MatrixLowLatency, Intensity = 0.6, RearDelayMs = 0, Decorrelation = 0.3, DialogFocus = 0.5 }),
            P("cinema", "Cinema", new UpmixSettings { Mode = UpmixMode.AdaptiveCinema, DialogFocus = 0.8 }),
            P("youtube", "YouTube / Video", new UpmixSettings
            {
                Mode = UpmixMode.VoiceSurround, DialogFocus = 0.8, AllSpeakerFill = true, AllSpeakerFillDb = -18, SurroundLevelDb = -6,
            }),
            P("music", "Music", new UpmixSettings
            {
                Mode = UpmixMode.MusicAmbience, PreserveFront = true, DialogFocus = 0.3, CenterGainDb = -6, Decorrelation = 0.8,
                RearDelayMs = 15, RearHighPassHz = 150, RearLowPassHz = 7000, SurroundLevelDb = -6,
            }),
            P("concert", "Concert", new UpmixSettings
            {
                Mode = UpmixMode.MusicAmbience, PreserveFront = true, DialogFocus = 0.3, SurroundLevelDb = -2, RearDelayMs = 25,
                Decorrelation = 1, FrontWidth = 1.2,
            }),
            P("voice", "Voice Focus", new UpmixSettings { Mode = UpmixMode.VoiceSurround, DialogFocus = 1, CenterGainDb = 3, CenterWidth = 0, SurroundLevelDb = -12 }),
            P("night", "Night", new UpmixSettings { Mode = UpmixMode.AdaptiveCinema }, night: true),
        };

        /// <summary>A fresh copy of the preset, or null for an unknown id.</summary>
        public static SoundPreset Get(string id) => All().FirstOrDefault(p => p.Id == id);

        static SoundPreset P(string id, string name, UpmixSettings u, bool night = false) =>
            new SoundPreset { Id = id, Name = name, Upmix = u, NightMode = night, Factory = true };
    }

    public static class DefaultProfiles
    {
        const double Minus3 = -3.0103;   // equal-power share of one source on two speakers

        /// <summary>
        /// The owner's setup: Realtek 4-channel out to a Logitech Z-540 (FL FR RL RR, order still to be confirmed by a
        /// channel test) and a Samsung TV over NVIDIA HDMI as the centre. LFE reaches the shared subwoofer through the fronts.
        /// </summary>
        public static HomeCinemaProfile OwnerSetup()
        {
            var rl = new OutputDevice
            {
                Key = "rl", Name = "Realtek (Logitech Z-540)", Channels = 4,
                ChannelNames = new List<string> { "FL", "FR", "RL", "RR" }, Verified = false,
            };
            var tv = new OutputDevice
            {
                Key = "tv", Name = "Samsung TV (NVIDIA HDMI)", Channels = 2,
                ChannelNames = new List<string> { "L", "R" }, Verified = false,
            };

            var g = new RouteGraph();
            foreach (var (id, group) in new[]
            {
                ("FL", "Front"), ("FR", "Front"), ("FC", "Center"), ("LFE", "Bass"), ("SL", "Rear"), ("SR", "Rear"),
                ("BL", "Rear"), ("BR", "Rear"), ("MID", "Stereo"), ("SIDE", "Stereo"),
            })
                g.AddNode(id, NodeKind.Input, group);
            for (int i = 0; i < rl.Channels; i++) g.AddNode(rl.OutputId(i), NodeKind.Output, "Realtek", "Realtek " + rl.ChannelNames[i]);
            for (int i = 0; i < tv.Channels; i++) g.AddNode(tv.OutputId(i), NodeKind.Output, "HDMI", "TV " + tv.ChannelNames[i]);

            g.Send("FL", "rl:0");
            g.Send("FR", "rl:1");
            g.Send("SL", "rl:2");
            g.Send("SR", "rl:3");
            g.Send("BL", "rl:2", Minus3);
            g.Send("BR", "rl:3", Minus3);
            g.Send("FC", "tv:0", Minus3);
            g.Send("FC", "tv:1", Minus3);

            var bass = new BassManagementSettings
            {
                SmallChannels = new List<string>(),
                LfeLowPassHz = 120,
                Destinations = new List<BassDestination>
                {
                    new BassDestination { OutputId = "rl:0", GainDb = -6 },
                    new BassDestination { OutputId = "rl:1", GainDb = -6 },
                },
                SharedHardwareSubwoofer = true,
            };
            BassManagement.Apply(g, bass);

            return new HomeCinemaProfile
            {
                Name = "Owner setup",
                Hardware = new HardwareProfile { Name = "Realtek 4.0 + HDMI TV", Devices = new List<OutputDevice> { rl, tv } },
                Sound = FactoryPresets.Get(FactoryPresets.Universal),
                Routing = g,
                Bass = bass,
            };
        }
    }

    public sealed class ProfileImport
    {
        /// <summary>The imported profile, or null when there are errors.</summary>
        public HomeCinemaProfile Profile { get; set; }
        public List<string> Errors { get; set; } = new List<string>();
        public List<string> Warnings { get; set; } = new List<string>();
    }

    /// <summary>
    /// Profile file format: a JSON object with "schema" and "version" followed by every public settable property of the
    /// profile classes in camelCase (enums as names). Unknown members are ignored, missing ones keep their defaults.
    /// </summary>
    public static class ProfileJson
    {
        public const double MaxImportGainDb = 6;

        public static string Write(HomeCinemaProfile p)
        {
            if (p == null) throw new ArgumentNullException(nameof(p));
            var root = JsonValue.NewObject()
                .Set("schema", JsonValue.From(HomeCinemaProfile.Schema))
                .Set("version", JsonValue.From(HomeCinemaProfile.CurrentVersion));
            WriteMembers(root, p);
            return Json.Write(root);
        }

        /// <summary>Never throws: problems go to Errors (no profile) or Warnings (profile imported with fixes).</summary>
        public static ProfileImport Read(string json)
        {
            var r = new ProfileImport();
            try
            {
                JsonValue root;
                try { root = Json.Parse(json ?? ""); }
                catch (FormatException e) { r.Errors.Add("not valid JSON: " + e.Message); return r; }
                if (root.Type != JsonType.Object) { r.Errors.Add("a profile must be a JSON object"); return r; }
                var schema = root["schema"];
                if (schema == null || schema.Type != JsonType.String || schema.AsString != HomeCinemaProfile.Schema)
                {
                    r.Errors.Add("not a Home Cinema profile (schema must be \"" + HomeCinemaProfile.Schema + "\")");
                    return r;
                }
                var ver = root["version"];
                if (ver == null || ver.Type != JsonType.Number || ver.AsNumber != Math.Floor(ver.AsNumber) || ver.AsNumber < 1)
                {
                    r.Errors.Add("missing or invalid profile version");
                    return r;
                }
                if (ver.AsNumber > HomeCinemaProfile.CurrentVersion)
                {
                    r.Errors.Add("profile version " + ver.AsNumber.ToString(CultureInfo.InvariantCulture)
                        + " is newer than this program supports (" + HomeCinemaProfile.CurrentVersion + ")");
                    return r;
                }
                var p = (HomeCinemaProfile)ReadValue(root, typeof(HomeCinemaProfile), new HomeCinemaProfile(), "profile", r.Warnings);
                if (root["sound"] == null) p.Sound = FactoryPresets.Get(FactoryPresets.Universal);
                CheckGains(p, r.Warnings);
                r.Profile = p;
            }
            catch (Exception e)
            {
                r.Errors.Add("profile could not be read: " + e.Message);
                r.Profile = null;
            }
            return r;
        }

        // Import safety: a file may come from anywhere, so a loud gain is never applied automatically.
        static void CheckGains(HomeCinemaProfile p, List<string> warnings)
        {
            void Reset(string what, double db, Action clear)
            {
                if (!(db > MaxImportGainDb)) return;
                clear();
                warnings.Add(what + ": gain " + db.ToString("+0.##", CultureInfo.InvariantCulture)
                    + " dB was reset to 0 dB (do not apply dangerous gain automatically)");
            }
            if (p.Routing != null)
            {
                foreach (var n in p.Routing.Nodes) Reset("node " + n.Id, n.GainDb, () => n.GainDb = 0);
                foreach (var l in p.Routing.Links) Reset("link " + l.Id, l.GainDb, () => l.GainDb = 0);
            }
            if (p.Bass != null)
            {
                Reset("LFE", p.Bass.LfeGainDb, () => p.Bass.LfeGainDb = 0);
                foreach (var d in p.Bass.Destinations) Reset("bass destination " + d.OutputId, d.GainDb, () => d.GainDb = 0);
            }
        }

        // ---------------------------------------------------------------- reflection mapping

        // The saved members: public properties that can be both read and written, in declaration order (which is the
        // order of their metadata tokens). Computed, read-only and internal members are not part of the file.
        static IEnumerable<PropertyInfo> SavedMembers(Type t) =>
            t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.GetGetMethod() != null && p.GetSetMethod() != null && p.GetIndexParameters().Length == 0)
                .OrderBy(p => p.MetadataToken);

        static string JsonName(PropertyInfo p) => char.ToLowerInvariant(p.Name[0]) + p.Name.Substring(1);

        static bool IsList(Type t, out Type item)
        {
            item = t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>) ? t.GetGenericArguments()[0] : null;
            return item != null;
        }

        static void WriteMembers(JsonValue obj, object o)
        {
            foreach (var p in SavedMembers(o.GetType()))
            {
                // Added after v1 files were in use: written only when set, so that other files stay byte for byte the same.
                if (o is HardwareProfile hardware && p.Name == nameof(HardwareProfile.CenterStereo) && hardware.CenterStereo == 0) continue;
                if (o is HardwareProfile hw && p.Name == nameof(HardwareProfile.StereoRearBass) && hw.StereoRearBass == 0) continue;
                if (o is UpmixSettings upmix && p.Name == nameof(UpmixSettings.AllSpeakerMusic) && upmix.AllSpeakerMusic == 0) continue;
                if (o is UpmixSettings pair && p.Name == nameof(UpmixSettings.CenterPair) && !pair.CenterPair) continue;
                if (o is UpmixSettings up && p.Name == nameof(UpmixSettings.VoiceInFront) && !up.VoiceInFront) continue;
                obj.Set(JsonName(p), ToJson(p.GetValue(o), p.PropertyType));
            }
        }

        static JsonValue ToJson(object v, Type t)
        {
            if (v == null) return JsonValue.Null;
            if (t == typeof(string)) return JsonValue.From((string)v);
            if (t == typeof(double)) return JsonValue.From((double)v);
            if (t == typeof(int)) return JsonValue.From((int)v);
            if (t == typeof(bool)) return JsonValue.From((bool)v);
            if (t.IsEnum) return JsonValue.From(v.ToString());
            if (t == typeof(Dictionary<string, double>))
            {
                var o = JsonValue.NewObject();
                foreach (var kv in ((Dictionary<string, double>)v).OrderBy(k => k.Key, StringComparer.Ordinal)) o.Set(kv.Key, JsonValue.From(kv.Value));
                return o;
            }
            if (IsList(t, out var item))
            {
                var a = JsonValue.NewArray();
                foreach (var x in (IList)v) a.Add(ToJson(x, item));
                return a;
            }
            if (t.IsClass)
            {
                var o = JsonValue.NewObject();
                WriteMembers(o, v);
                return o;
            }
            throw new NotSupportedException("profile member type " + t.Name + " is not supported");
        }

        /// <summary>Reads v as type t; a missing member or a wrong type keeps <paramref name="def"/>.</summary>
        static object ReadValue(JsonValue v, Type t, object def, string path, List<string> warnings)
        {
            if (v == null) return def;
            object Wrong() { warnings.Add(path + ": unexpected value type, default kept"); return def; }

            if (t == typeof(string))
                return v.Type == JsonType.Null ? null : v.Type == JsonType.String ? v.AsString : Wrong();
            if (t == typeof(double)) return v.Type == JsonType.Number ? v.AsNumber : Wrong();
            if (t == typeof(int))
            {
                if (v.Type != JsonType.Number) return Wrong();
                double d = v.AsNumber;
                return d == Math.Floor(d) && d >= int.MinValue && d <= int.MaxValue ? (object)(int)d : Wrong();
            }
            if (t == typeof(bool)) return v.Type == JsonType.Bool ? v.AsBool : Wrong();
            if (t.IsEnum)
            {
                if (v.Type == JsonType.String && Enum.GetNames(t).Contains(v.AsString)) return Enum.Parse(t, v.AsString);
                warnings.Add(path + ": unknown value, default kept");
                return def;
            }
            if (t == typeof(Dictionary<string, double>))
            {
                if (v.Type != JsonType.Object) return Wrong();
                var d = new Dictionary<string, double>();
                foreach (var kv in v.Properties)
                    if (kv.Value.Type == JsonType.Number) d[kv.Key] = kv.Value.AsNumber;
                    else warnings.Add(path + "." + kv.Key + ": not a number, skipped");
                return d;
            }
            if (IsList(t, out var item))
            {
                if (v.Type != JsonType.Array) return Wrong();
                var list = (IList)Activator.CreateInstance(t);
                for (int i = 0; i < v.Count; i++)
                {
                    string ip = path + "[" + i.ToString(CultureInfo.InvariantCulture) + "]";
                    if (v[i].Type == JsonType.Null) { warnings.Add(ip + ": null item skipped"); continue; }
                    var x = ReadValue(v[i], item, null, ip, warnings);
                    if (x != null) list.Add(x);
                }
                return list;
            }
            if (t.IsClass)
            {
                if (v.Type != JsonType.Object) return Wrong();
                var target = def ?? Activator.CreateInstance(t);
                foreach (var member in SavedMembers(t))
                {
                    string name = JsonName(member);
                    var value = v[name];
                    // Missing v1 controls retain their defaults. A malformed mute, gain or
                    // limiter setting must never silently enable a route or raise its level.
                    if (value != null && (t == typeof(ChannelTrim) || t == typeof(RouteNode) ||
                        t == typeof(RouteLink) || t == typeof(HardwareProfile) || t == typeof(BassDestination) ||
                        t == typeof(HomeCinemaProfile)) &&
                        (member.PropertyType == typeof(bool) && value.Type != JsonType.Bool ||
                         member.PropertyType == typeof(double) && value.Type != JsonType.Number))
                        throw new FormatException(path + "." + name + ": invalid audio control");
                    member.SetValue(target, ReadValue(value, member.PropertyType, member.GetValue(target), path + "." + name, warnings));
                }
                if (target is HardwareProfile hardware && v["devices"] is JsonValue devices &&
                    (devices.Type != JsonType.Array || devices.Count != hardware.Devices.Count))
                    throw new FormatException(path + ".devices: invalid output list");
                if (target is OutputDevice device)
                {
                    // The generic list reader skips invalid entries. A skipped slot would move all subsequent speakers.
                    var trims = v["trims"];
                    if (device.Trims.Count > device.Channels || device.Trims.Any(tune => !tune.Valid) ||
                        trims != null && (trims.Type != JsonType.Array || trims.Count != device.Trims.Count))
                        throw new FormatException(path + ": invalid channel trims");
                    var raw = v["assignments"];
                    if (!Speakers.ValidAssignments(device) || raw != null &&
                        (raw.Type != JsonType.Array || raw.Count != device.Assignments.Count))
                        throw new FormatException(path + ": invalid speaker assignments");
                }
                return target;
            }
            throw new NotSupportedException("profile member type " + t.Name + " is not supported");
        }
    }
}
