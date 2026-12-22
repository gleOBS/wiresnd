using System;
using System.Globalization;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;
using Microsoft.Win32;
using WireSnd.Core.Session;

namespace WireSnd.App.WinForms
{
    // The journal: the window (txtLog) and the file (AppLog) get the same lines; identical consecutive messages are folded;
    // the once-a-minute statistics and the start header go to the file only.
    sealed partial class MainForm
    {
        const long StatsEveryMs = 60_000;

        readonly Core.JournalHistory history = new Core.JournalHistory();
        readonly Label searchLabel = new Label { AutoSize = true };
        readonly TextBox searchLog = new TextBox { MaxLength = 128 };
        readonly CheckBox errorsOnly = new CheckBox { AutoSize = true };
        readonly Button clearLog = new Button { AutoSize = true }, exportSummary = new Button { AutoSize = true };

        void RenderHistory()
        {
            log.Text = string.Join(Environment.NewLine, history.Filter(searchLog.Text, errorsOnly.Checked));
            if (log.TextLength > 0) log.AppendText(Environment.NewLine);
        }

        void ExportSummary()
        {
            using (var dlg = new SaveFileDialog { FileName = "WireSnd.txt", DefaultExt = "txt" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    var sink = NetSink();
                    File.WriteAllText(dlg.FileName, history.Diagnostics(typeof(MainForm).Assembly.GetName().Version,
                        settings.CinemaMode, settings.CinemaMode ? homeCinema.OutputCount : outputs.Count,
                        sink?.SourceDelayMs, sink?.LossPermille));
                }
                catch (Exception ex) { LogError(L.T("log.exportFailed", ex.Message)); }
            }
        }

        void LogError(string m) => Log("! " + m);

        readonly object logGate = new object();
        readonly LogCollapser collapser = new LogCollapser();
        readonly List<string> uiLines = new List<string>();
        bool uiDrainPosted;
        long nextStatsMs = NowMs + StatsEveryMs;   // the first line a minute after the start
        object fmtLoggedCapture;

        /// <summary>Any thread.</summary>
        void Log(string m)
        {
            lock (logGate)
            {
                foreach (var line in collapser.Add(m, NowMs))
                {
                    AppLog.Write(line);
                    uiLines.Add((line.StartsWith("! ", StringComparison.Ordinal) ? "! " : "") +
                        DateTime.Now.ToString("HH:mm:ss ", L.Culture) + (line.StartsWith("! ", StringComparison.Ordinal) ? line.Substring(2) : line));
                }
                if (uiDrainPosted) return;
                if (IsDisposed || !IsHandleCreated) return;   // drained by the timer once there is a window
                uiDrainPosted = true;
            }
            try { BeginInvoke(new Action(() => DrainLog(NowMs))); }
            catch (InvalidOperationException) { lock (logGate) uiDrainPosted = false; }
        }

        /// <summary>For the error handlers of Program (any thread).</summary>
        public void LogAny(string m) => LogError(m);

        /// <summary>UI thread: lines into the window; the summary of a message that has stopped repeating.</summary>
        void DrainLog(long now)
        {
            string[] lines;
            lock (logGate)
            {
                string summary = collapser.Idle(now, 3000);
                if (summary != null)
                {
                    AppLog.Write(summary);
                    uiLines.Add(DateTime.Now.ToString("HH:mm:ss ", L.Culture) + summary);
                }
                uiDrainPosted = false;
                if (uiLines.Count == 0) return;
                lines = uiLines.ToArray();
                uiLines.Clear();
            }
            bool refresh = errorsOnly.Checked || searchLog.TextLength != 0;
            foreach (var line in lines) refresh |= history.Add(line);
            if (refresh) RenderHistory();
            else log.AppendText(string.Join(Environment.NewLine, lines) + Environment.NewLine);
        }

        static string WindowsName()
        {
            string name = Environment.OSVersion.ToString();
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    string product = k?.GetValue("ProductName") as string, build = k?.GetValue("CurrentBuild") as string,
                        ver = (k?.GetValue("DisplayVersion") ?? k?.GetValue("ReleaseId")) as string;
                    if (!string.IsNullOrEmpty(product))
                        name = product + (ver != null ? " " + ver : "") + (build != null ? L.T("log.build", build) : "");
                }
            }
            catch (Exception) { }
            return L.T("log.os", name, Environment.Is64BitOperatingSystem ? 64 : 32, Environment.Is64BitProcess ? 64 : 32);
        }

        /// <summary>The start header of the log file.</summary>
        void WriteHeader()
        {
            AppLog.Write(L.T("log.start", AppVersion));
            AppLog.Write(L.T("log.pc", Environment.MachineName, WindowsName(), L.T(settings.LegacyUi ? "log.viewClassic" : "log.viewModern")));
            AppLog.Write(L.T("log.roles", L.T(settings.Source ? "log.on" : "log.off"), L.T(settings.Sink ? "log.on" : "log.off"), settings.CaptureMode));
            foreach (var o in settings.Outputs)
                AppLog.Write(L.T("log.output", o.Name.Length > 0 ? o.Name : Environment.MachineName, o.RoomId.ToString("X8", CultureInfo.InvariantCulture),
                    L.T(o.Enabled ? "log.on" : "log.off"), o.DeviceId.Length > 0 ? o.DeviceId : L.T("log.default"),
                    o.TrimMs, o.Volume, o.Muted ? L.T("log.mutedSuffix") : ""));
            AppLog.Write(L.T("log.capDevice", cmbCapture.SelectedItem));
            AppLog.Write(L.T("log.formatsNote"));
        }

        /// <summary>The formats once the devices are open; every minute the statistics (file only).</summary>
        void LogStatsAndFormats(long now)
        {
            var cap = curCapture;
            string capFmt = FormatOf(cap);
            if (cap != null && cap != fmtLoggedCapture && capFmt != null && !capFailing)
            {
                fmtLoggedCapture = cap;
                Log(L.T("log.capFmt", capFmt));
            }
            foreach (var r in outputs)
            {
                var rend = r.Render;
                if (rend != null && rend != r.FmtLogged && rend.FormatDescription != null && !r.Failing)
                {
                    r.FmtLogged = rend;
                    Log(L.T("log.outFmt", Quoted(r), rend.FormatDescription, rend.BufferFrames));
                }
            }

            if (now < nextStatsMs) return;
            nextStatsMs = now + StatsEveryMs;
            var src = source;
            if (src != null)
            {
                var st = src.Snapshot();
                AppLog.Write(L.T("log.statSource",
                    st.SinkCount, st.DelayMs, st.WantedBySinks, st.RedDepth, st.Retransmits, 100.0 * st.SilentFrames / Math.Max(1, st.FramesSent), sentKbps, st.LevelDb));
            }
            foreach (var r in outputs)
            {
                var snk = r.Sink;
                if (snk == null) continue;
                var st = snk.Snapshot();
                AppLog.Write(L.T("log.statSink",
                    st.ErrorMs, st.RatePpm, st.BufferedMs, st.Resyncs, st.LossPermille / 10.0, st.RedRecovered, st.RtxRecovered, st.Late,
                    st.ConcealedFrames, st.SourceDelayMs, st.RttMs, st.SkewPpm,
                    st.ClockValid ? L.T(st.ClockConverged ? "stat.clockSync" : "stat.clockRough") : L.T("stat.clockNone"), st.Packets,
                    L.T(st.Playing ? "stat.playing" : "stat.waiting"), L.T(st.HasOutput ? "log.present" : "log.absent"), NameOf(r), snk.TrimMs, snk.EffectiveTrimMs, st.LevelDb));
            }
        }

        void OpenLogFolder()
        {
            try
            {
                Directory.CreateDirectory(AppLog.Folder);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + AppLog.Folder + "\"") { UseShellExecute = true });
            }
            catch (Exception ex) { LogError(L.T("log.openFail", ex.Message)); }
        }

        void CopyLog()
        {
            try
            {
                if (log.TextLength == 0) return;
                Clipboard.SetText(log.Text);
            }
            catch (Exception ex) { LogError(L.T("log.copyFail", ex.Message)); }
        }
    }
}
