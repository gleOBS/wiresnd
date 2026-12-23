using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace WireSnd.App.WinForms
{
    enum SettingsSource { Missing, Main, Backup, Damaged }

    /// <summary>
    /// The settings file on disk, safe against a power cut: written through to the disk, and the previous good copy is
    /// kept as .bak. Unreadable files throw (IOException, UnauthorizedAccessException); the caller must not overwrite them.
    /// </summary>
    static class SettingsFile
    {
        static readonly HashSet<string> Keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "GroupKeyDpapi", "Source", "Sink", "CaptureId", "CaptureMode", "SourceIp", "LastSourceIp", "Bitrate",
            "DelayAuto", "DelayMs", "FirewallAsked", "FirewallPath", "CloseToTray", "TrayHintShown", "CinemaHintShown", "DarkTheme", "CinemaMode",
            "CinemaAutoPlay",
            "ResumeSource", "ResumeSink", "LastPage", "CinemaDb", "CinemaTestDb", "LegacyUi", "WizardDone", "PlayersAdvanced", "Language",
            "OutputId", "TrimMs", "RoomId", "RoomName", "Volume", "Muted", "InputsEnabled", "InputAirPlay", "InputDlna",
            "InputBluetooth", "InputName", "InputOutputId", "InputOnlyAllowed", "InputRuleCount",
        };

        public static string BackupPath(string path) => path + ".bak";

        /// <summary>Empty, zero-filled or without a single known "key=value" line.</summary>
        public static bool IsDamaged(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Any(c => c == '\0')) return true;
            foreach (var line in Lines(text))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim();
                if (Keys.Contains(key) || Numbered(key, "Output") || Numbered(key, "InputRule")) return false;
            }
            return true;
        }

        static bool Numbered(string key, string prefix) =>
            key.Length > prefix.Length && key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && char.IsDigit(key[prefix.Length]);

        static string[] Lines(string text)
        {
            var lines = new List<string>();
            using (var r = new StringReader(text))
            {
                string line;
                while ((line = r.ReadLine()) != null) lines.Add(line);
            }
            return lines.ToArray();
        }

        public static SettingsSource Read(string path, out string[] lines)
        {
            lines = Array.Empty<string>();
            bool main = File.Exists(path);
            if (main)
            {
                string text = File.ReadAllText(path, Encoding.UTF8);
                if (!IsDamaged(text)) { lines = Lines(text); return SettingsSource.Main; }
            }
            if (File.Exists(BackupPath(path)))
            {
                string text = File.ReadAllText(BackupPath(path), Encoding.UTF8);
                if (!IsDamaged(text)) { lines = Lines(text); return SettingsSource.Backup; }
            }
            return main ? SettingsSource.Damaged : SettingsSource.Missing;
        }

        /// <summary>Whole file or nothing: a half-written file would lose the block rules.</summary>
        public static void Write(string path, IEnumerable<string> lines)
        {
            string tmp = path + ".tmp";
            try
            {
                using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(file, Encoding.UTF8))
                {
                    foreach (var line in lines) writer.WriteLine(line);
                    writer.Flush();
                    file.Flush(true);
                }
                Put(tmp, path, IsGood(path) ? BackupPath(path) : null);   // a damaged file never replaces a good backup
            }
            catch (Exception)
            {
                Delete(tmp);   // no half-written leftovers
                throw;
            }
        }

        /// <summary>
        /// Makes the backup the same as the file, so that a value just removed cannot come back from it. If that fails the
        /// old backup is deleted. Never throws.
        /// </summary>
        public static void RefreshBackup(string path)
        {
            string tmp = BackupPath(path) + ".tmp";
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(true);
                }
                Put(tmp, BackupPath(path), null);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Delete(tmp);
                Delete(BackupPath(path));
            }
        }

        /// <summary>The access rules that are safe to take from an older copy: blocks stay, permissions do not.</summary>
        public static List<string> BlocksOnly(List<string> rules) =>
            rules.FindAll(r => r.StartsWith("B|", StringComparison.Ordinal));

        /// <summary>Renames a damaged file, so that settings can be saved again.</summary>
        public static bool SetAside(string path)
        {
            try
            {
                string damaged = path + ".damaged";
                File.Delete(damaged);
                File.Move(path, damaged);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return false; }
        }

        static bool IsGood(string path)
        {
            try { return File.Exists(path) && !IsDamaged(File.ReadAllText(path, Encoding.UTF8)); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return false; }
        }

        static void Put(string tmp, string path, string backup)
        {
            if (!File.Exists(path)) { File.Move(tmp, path); return; }
            if (backup != null)
            {
                try { File.Replace(tmp, path, backup); return; }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }   // no backup, still save
                // a failed Replace can leave the old file under the backup name only
                if (!File.Exists(path)) { File.Move(tmp, path); return; }
            }
            File.Replace(tmp, path, null);
        }

        static void Delete(string path)
        {
            try { File.Delete(path); }
            catch (Exception) { }
        }
    }

    /// <summary>One write after a run of changes: due when nothing has changed for a while. UI thread only.</summary>
    sealed class SettledSave
    {
        readonly Func<long> nowMs;
        readonly long quietMs;
        long since = -1;

        public SettledSave(Func<long> nowMs = null, long quietMs = 500)
        {
            this.nowMs = nowMs ?? (() => System.Diagnostics.Stopwatch.GetTimestamp() * 1000 / System.Diagnostics.Stopwatch.Frequency);
            this.quietMs = quietMs;
        }

        public void Start() => since = nowMs();
        public void Cancel() => since = -1;

        public bool Take()
        {
            if (since < 0 || nowMs() - since < quietMs) return false;
            since = -1;
            return true;
        }
    }
}
