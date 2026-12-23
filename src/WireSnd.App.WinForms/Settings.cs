using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using WireSnd.Core.Localization;
using WireSnd.Core.Inputs;
using WireSnd.Core.Profiling;

namespace WireSnd.App.WinForms
{
    /// <summary>One output of this PC as a room: a device, its own room id, name, volume, mute and trim.</summary>
    sealed class OutputSetting
    {
        static readonly char[] OutputSeparator = { '|' };
        public string DeviceId = "";   // empty = the Windows default device
        public string Name = "";       // empty = the computer name
        public uint RoomId;            // stable id of this output as a room; 0 = not made yet
        public int Volume = 100;       // percent
        public bool Muted;
        public int TrimMs;             // -300..300
        public bool Enabled = true;

        public const int MaxTrim = 300;

        // "Output<N>=enabled|deviceId|roomId|volume|muted|trim|name"; the name goes last, it may hold any character
        internal string Serialize() =>
            (Enabled ? "1" : "0") + "|" + DeviceId.Replace('|', '_') + "|" + RoomId.ToString(CultureInfo.InvariantCulture) + "|"
            + Volume.ToString(CultureInfo.InvariantCulture) + "|" + (Muted ? "1" : "0") + "|" + TrimMs.ToString(CultureInfo.InvariantCulture)
            + "|" + Name.Replace('\r', ' ').Replace('\n', ' ');

        internal static OutputSetting Parse(string v)
        {
            var p = v.Split(OutputSeparator, 7);
            if (p.Length < 7) return null;
            var o = new OutputSetting { Enabled = p[0] == "1", DeviceId = p[1] };
            if (uint.TryParse(p[2], NumberStyles.None, CultureInfo.InvariantCulture, out uint rid)) o.RoomId = rid;
            o.Volume = Settings.Int(p[3], 100, 0, 100);
            o.Muted = p[4] == "1";
            o.TrimMs = Settings.Int(p[5], 0, -MaxTrim, MaxTrim);
            o.Name = p[6].Length > 32 ? p[6].Substring(0, 32) : p[6];
            return o;
        }
    }

    /// <summary>User settings in %AppData%\WireSnd\settings.ini (key=value lines).</summary>
    sealed class Settings
    {
        public bool Source, Sink;
        public string CaptureId = "";                  // empty = the Windows default device
        public string CaptureMode = "device";          // "device" = loopback of an output device, "process" = all sound except WireSnd
        public string SourceIp = "";                   // empty = find the source automatically
        public string LastSourceIp = "";               // the last source that was found: asked first next time
        public int Bitrate = 160_000;
        public bool DelayAuto = true;
        public int DelayMs = DelayPolicy.DefaultDelayMs;
        /// <summary>The outputs of this PC; never empty. The first one is the main output (it cannot be removed).</summary>
        public List<OutputSetting> Outputs = new List<OutputSetting> { new OutputSetting() };
        // network players (AirPlay, DLNA, Bluetooth): everything is off until the user turns it on
        public bool InputsEnabled, InputAirPlay = true, InputDlna = true, InputBluetooth, InputOnlyAllowed = true;
        bool loadFailed;   // the file exists but could not be read: it is not overwritten with defaults (the rules live there)
        /// <summary>True: the file could not be read, and nothing is saved until the program is restarted.</summary>
        public bool SavingDisabled => loadFailed;
        /// <summary>Where the values of this run came from.</summary>
        public SettingsSource LoadedFrom { get; private set; } = SettingsSource.Missing;
        public string InputName = "", InputOutputId = "";
        public List<string> InputRules = new List<string>();   // "A|id|name" allowed, "B|id|name" blocked
        public bool FirewallAsked;                     // the UAC prompt for the firewall rule is shown once
        public string FirewallPath = "";               // the path of the program at that prompt; asked again after a move
        public bool CloseToTray = true;                // the close button hides the window; "Выход" in the tray menu quits
        public bool TrayHintShown;                     // the "still running in the tray" balloon is shown once
        public bool CinemaHintShown;                   // the "press Play" balloon after a start in the tray is shown once
        public bool CinemaAutoPlay;                    // Home Cinema plays as soon as the program starts
        public bool DarkTheme, CinemaMode, ResumeSource, ResumeSink;
        public int LastPage, CinemaDb = -20, CinemaTestDb = -36;
        public bool LegacyUi;                          // the classic window without styling; false = the modern one
        public bool WizardDone;                        // the first-run wizard was finished or skipped
        public bool PlayersAdvanced;                   // the section "Дополнительно" of the page "Плееры" is expanded
        public string Language = L.Auto;               // "auto" (the display language of Windows) or en, ru, uk, es, de
        /// <summary>Pass phrase of the group (plain in memory; on disk only under DPAPI of the current user). "" = none.</summary>
        public string GroupKey => storedKey.Value;
        public bool GroupKeyUnreadable => storedKey.Unreadable;
        readonly StoredGroupKey storedKey = new StoredGroupKey();

        // the first output under the names of the single-output version
        public string OutputId { get => Outputs[0].DeviceId; set => Outputs[0].DeviceId = value ?? ""; }
        public uint RoomId { get => Outputs[0].RoomId; set => Outputs[0].RoomId = value; }
        public string RoomName { get => Outputs[0].Name; set => Outputs[0].Name = value ?? ""; }
        public int Volume { get => Outputs[0].Volume; set => Outputs[0].Volume = value; }
        public bool Muted { get => Outputs[0].Muted; set => Outputs[0].Muted = value; }
        public int TrimMs { get => Outputs[0].TrimMs; set => Outputs[0].TrimMs = value; }

        const int MaxOutputs = 8;
        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("WireSnd.GroupKey.v1");

        static string FilePath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WireSnd", "settings.ini");

        public static Settings Load()
        {
            var s = new Settings();
            var source = SettingsSource.Missing;
            try
            {
                source = SettingsFile.Read(FilePath, out var lines);
                s.LoadedFrom = source;
                if (source == SettingsSource.Missing) { s.EnsureRoomIds(); return s; }
                if (source == SettingsSource.Damaged)
                {
                    // Nothing to recover. The defaults keep every role and the players off; the file stays for inspection.
                    s.loadFailed = !SettingsFile.SetAside(FilePath);
                    s.EnsureRoomIds();
                    return s;
                }
                var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var access = InputGate.ReadAccessSettings(lines);
                s.InputOnlyAllowed = access.OnlyAllowed;
                s.InputRules = access.Rules;
                foreach (var line in lines)
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0) d[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }
                string v;
                if (d.TryGetValue("InputsEnabled", out v)) s.InputsEnabled = v == "1";
                if (d.TryGetValue("InputAirPlay", out v)) s.InputAirPlay = v == "1";
                if (d.TryGetValue("InputDlna", out v)) s.InputDlna = v == "1";
                if (d.TryGetValue("InputBluetooth", out v)) s.InputBluetooth = v == "1";
                if (d.TryGetValue("InputName", out v)) s.InputName = v;
                if (d.TryGetValue("InputOutputId", out v)) s.InputOutputId = v;
                if (d.TryGetValue("Source", out v)) s.Source = v == "1";
                if (d.TryGetValue("Sink", out v)) s.Sink = v == "1";
                if (d.TryGetValue("CaptureId", out v)) s.CaptureId = v;
                if (d.TryGetValue("CaptureMode", out v)) s.CaptureMode = v == "process" ? "process" : "device";
                if (d.TryGetValue("SourceIp", out v)) s.SourceIp = v;
                if (d.TryGetValue("LastSourceIp", out v)) s.LastSourceIp = v;
                if (d.TryGetValue("Bitrate", out v)) s.Bitrate = Int(v, s.Bitrate, 64_000, 320_000);
                if (d.TryGetValue("DelayAuto", out v)) s.DelayAuto = v == "1";
                if (d.TryGetValue("DelayMs", out v)) s.DelayMs = Int(v, s.DelayMs, DelayPolicy.MinDelayMs, DelayPolicy.MaxDelayMs);
                if (d.TryGetValue("FirewallAsked", out v)) s.FirewallAsked = v == "1";
                if (d.TryGetValue("FirewallPath", out v)) s.FirewallPath = v;
                if (d.TryGetValue("CloseToTray", out v)) s.CloseToTray = v == "1";
                if (d.TryGetValue("TrayHintShown", out v)) s.TrayHintShown = v == "1";
                if (d.TryGetValue("CinemaHintShown", out v)) s.CinemaHintShown = v == "1";
                if (d.TryGetValue("DarkTheme", out v)) s.DarkTheme = v == "1";
                if (d.TryGetValue("CinemaMode", out v)) s.CinemaMode = v == "1";
                if (d.TryGetValue("CinemaAutoPlay", out v)) s.CinemaAutoPlay = v == "1";
                if (d.TryGetValue("ResumeSource", out v)) s.ResumeSource = v == "1";
                if (d.TryGetValue("ResumeSink", out v)) s.ResumeSink = v == "1";
                if (d.TryGetValue("LastPage", out v)) s.LastPage = Int(v, 0, 0, 6);
                if (d.TryGetValue("CinemaDb", out v)) s.CinemaDb = Int(v, -20, -60, 0);
                if (d.TryGetValue("CinemaTestDb", out v)) s.CinemaTestDb = Int(v, -36, -60, -12);
                if (d.TryGetValue("LegacyUi", out v)) s.LegacyUi = v == "1";
                if (d.TryGetValue("WizardDone", out v)) s.WizardDone = v == "1";
                if (d.TryGetValue("PlayersAdvanced", out v)) s.PlayersAdvanced = v == "1";
                if (d.TryGetValue("Language", out v)) s.Language = L.Normalize(v);
                s.storedKey.LoadSettings(lines, encoded =>
                    Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(encoded), Entropy, DataProtectionScope.CurrentUser)));

                // the outputs: OutputN lines, or (an older file) the single output made of the old fields
                var outs = new List<OutputSetting>();
                for (int i = 0; i < MaxOutputs && d.TryGetValue("Output" + i.ToString(CultureInfo.InvariantCulture), out v); i++)
                {
                    var o = OutputSetting.Parse(v);
                    if (o != null) outs.Add(o);
                }
                if (outs.Count > 0) s.Outputs = outs;
                else
                {
                    var o = s.Outputs[0];
                    if (d.TryGetValue("OutputId", out v)) o.DeviceId = v;
                    if (d.TryGetValue("TrimMs", out v)) o.TrimMs = Int(v, 0, -OutputSetting.MaxTrim, OutputSetting.MaxTrim);
                    if (d.TryGetValue("RoomId", out v) && uint.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out uint rid)) o.RoomId = rid;
                    if (d.TryGetValue("RoomName", out v)) o.Name = v.Length > 32 ? v.Substring(0, 32) : v;
                    if (d.TryGetValue("Volume", out v)) o.Volume = Int(v, 100, 0, 100);
                    if (d.TryGetValue("Muted", out v)) o.Muted = v == "1";
                }
            }
            catch (IOException) { s = new Settings { loadFailed = true }; }
            catch (UnauthorizedAccessException) { s = new Settings { loadFailed = true }; }
            // the backup is one save behind and may lack the latest block: players stay off and every device is asked for again
            bool recovered = source == SettingsSource.Backup;
            if (recovered)
            {
                s.InputsEnabled = false;
                s.InputOnlyAllowed = true;
                s.InputRules = SettingsFile.BlocksOnly(s.InputRules);
            }
            if (s.EnsureRoomIds() || recovered) s.Save();
            return s;
        }

        /// <summary>Every output has an id of its own, no two alike. true: something was made up.</summary>
        bool EnsureRoomIds()
        {
            bool changed = false;
            var seen = new HashSet<uint>();
            foreach (var o in Outputs)
            {
                if (o.RoomId == 0 || !seen.Add(o.RoomId))
                {
                    do o.RoomId = NewRoomId(); while (!seen.Add(o.RoomId));
                    changed = true;
                }
            }
            return changed;
        }

        public static uint NewRoomId()
        {
            var b = Guid.NewGuid().ToByteArray();
            uint v = BitConverter.ToUInt32(b, 0) ^ BitConverter.ToUInt32(b, 8);
            return v == 0 ? 1u : v;
        }

        internal static int Int(string v, int def, int min, int max) =>
            int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? Math.Max(min, Math.Min(max, n)) : def;

        public bool TrySetGroupKey(string value, bool confirmReset) =>
            storedKey.TryChange(value, confirmReset, plain =>
                Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser)),
                encoded =>
                {
                    if (!TrySave(new[] { encoded })) return false;
                    SettingsFile.RefreshBackup(FilePath);   // the old key must not come back from the backup
                    return true;
                });

        public bool Save() => TrySave(storedKey.EncodedValues);

        /// <summary>For values that change many times a second (a volume slider): the file is written once they rest.</summary>
        public void SaveSoon() => settled.Start();
        public void SaveIfDue() { if (settled.Take()) Save(); }
        readonly SettledSave settled = new SettledSave();

        bool TrySave(IReadOnlyList<string> encodedKeys)
        {
            settled.Cancel();   // everything pending is in this write
            if (loadFailed) return false;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                var first = Outputs[0];
                var lines = new List<string>();
                // A truncated file must not enable a role before the protected key is present.
                foreach (var encoded in encodedKeys) lines.Add("GroupKeyDpapi=" + encoded);
                lines.AddRange(new[]
                {
                    "Source=" + (Source ? "1" : "0"),
                    "Sink=" + (Sink ? "1" : "0"),
                    "CaptureId=" + CaptureId,
                    "CaptureMode=" + CaptureMode,
                    "SourceIp=" + SourceIp,
                    "LastSourceIp=" + LastSourceIp,
                    "Bitrate=" + Bitrate.ToString(CultureInfo.InvariantCulture),
                    "DelayAuto=" + (DelayAuto ? "1" : "0"),
                    "DelayMs=" + DelayMs.ToString(CultureInfo.InvariantCulture),
                    "FirewallAsked=" + (FirewallAsked ? "1" : "0"),
                    "FirewallPath=" + FirewallPath,
                    "CloseToTray=" + (CloseToTray ? "1" : "0"),
                    "TrayHintShown=" + (TrayHintShown ? "1" : "0"),
                    "CinemaHintShown=" + (CinemaHintShown ? "1" : "0"),
                    "DarkTheme=" + (DarkTheme ? "1" : "0"),
                    "CinemaMode=" + (CinemaMode ? "1" : "0"),
                    "CinemaAutoPlay=" + (CinemaAutoPlay ? "1" : "0"),
                    "ResumeSource=" + (ResumeSource ? "1" : "0"),
                    "ResumeSink=" + (ResumeSink ? "1" : "0"),
                    "LastPage=" + LastPage.ToString(CultureInfo.InvariantCulture),
                    "CinemaDb=" + CinemaDb.ToString(CultureInfo.InvariantCulture),
                    "CinemaTestDb=" + CinemaTestDb.ToString(CultureInfo.InvariantCulture),
                    "LegacyUi=" + (LegacyUi ? "1" : "0"),
                    "WizardDone=" + (WizardDone ? "1" : "0"),
                    "PlayersAdvanced=" + (PlayersAdvanced ? "1" : "0"),
                    "Language=" + Language,
                });
                for (int i = 0; i < Outputs.Count; i++)
                    lines.Add("Output" + i.ToString(CultureInfo.InvariantCulture) + "=" + Outputs[i].Serialize());
                // the first output once more under the old names: an older version of the program finds its room there
                lines.Add("OutputId=" + first.DeviceId);
                lines.Add("TrimMs=" + Math.Max(-100, Math.Min(100, first.TrimMs)).ToString(CultureInfo.InvariantCulture));
                lines.Add("RoomId=" + first.RoomId.ToString(CultureInfo.InvariantCulture));
                lines.Add("RoomName=" + first.Name.Replace('\r', ' ').Replace('\n', ' '));
                lines.Add("Volume=" + first.Volume.ToString(CultureInfo.InvariantCulture));
                lines.Add("Muted=" + (first.Muted ? "1" : "0"));
                lines.Add("InputsEnabled=" + (InputsEnabled ? "1" : "0"));
                lines.Add("InputAirPlay=" + (InputAirPlay ? "1" : "0"));
                lines.Add("InputDlna=" + (InputDlna ? "1" : "0"));
                lines.Add("InputBluetooth=" + (InputBluetooth ? "1" : "0"));
                lines.Add("InputName=" + InputName.Replace('\r', ' ').Replace('\n', ' '));
                lines.Add("InputOutputId=" + InputOutputId);
                InputGate.AppendAccessSettings(lines, InputOnlyAllowed, InputRules);
                SettingsFile.Write(FilePath, lines);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
}
