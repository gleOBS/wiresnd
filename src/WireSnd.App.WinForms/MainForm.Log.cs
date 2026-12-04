using System;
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
                    uiLines.Add(DateTime.Now.ToString("HH:mm:ss ") + line);
                }
                if (uiDrainPosted) return;
                if (IsDisposed || !IsHandleCreated) return;   // drained by the timer once there is a window
                uiDrainPosted = true;
            }
            try { BeginInvoke(new Action(() => DrainLog(NowMs))); }
            catch (InvalidOperationException) { lock (logGate) uiDrainPosted = false; }
        }

        /// <summary>For the error handlers of Program (any thread).</summary>
        public void LogAny(string m) => Log(m);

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
                    uiLines.Add(DateTime.Now.ToString("HH:mm:ss ") + summary);
                }
                uiDrainPosted = false;
                if (uiLines.Count == 0) return;
                lines = uiLines.ToArray();
                uiLines.Clear();
            }
            if (log.TextLength > 200_000) log.Clear();
            log.AppendText(string.Join(Environment.NewLine, lines) + Environment.NewLine);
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
                        name = product + (ver != null ? " " + ver : "") + (build != null ? " (сборка " + build + ")" : "");
                }
            }
            catch (Exception) { }
            return name + (Environment.Is64BitOperatingSystem ? ", 64 бита" : ", 32 бита") + ", процесс " + (Environment.Is64BitProcess ? "64" : "32") + " бита";
        }

        /// <summary>The start header of the log file.</summary>
        void WriteHeader()
        {
            AppLog.Write("===== WireSnd " + AppVersion + ": запуск =====");
            AppLog.Write("ПК: " + Environment.MachineName + "; Windows: " + WindowsName() + "; вид окна: " + (settings.LegacyUi ? "классический" : "современный"));
            AppLog.Write("Роли: трансляция " + (settings.Source ? "вкл." : "выкл.") + ", приём " + (settings.Sink ? "вкл." : "выкл.")
                + "; режим захвата: " + settings.CaptureMode);
            foreach (var o in settings.Outputs)
                AppLog.Write("Выход «" + (o.Name.Length > 0 ? o.Name : Environment.MachineName) + "» (RoomId " + o.RoomId.ToString("X8") + "): "
                    + (o.Enabled ? "вкл." : "выкл.") + ", устройство " + (o.DeviceId.Length > 0 ? o.DeviceId : "по умолчанию")
                    + ", поправка " + o.TrimMs + " мс, громкость " + o.Volume + " %" + (o.Muted ? " (без звука)" : ""));
            AppLog.Write("Устройство захвата: " + cmbCapture.SelectedItem);
            AppLog.Write("Форматы устройств записываются при открытии устройства.");
        }

        /// <summary>The formats once the devices are open; every minute the statistics (file only).</summary>
        void LogStatsAndFormats(long now)
        {
            var cap = curCapture;
            string capFmt = FormatOf(cap);
            if (cap != null && cap != fmtLoggedCapture && capFmt != null && !capFailing)
            {
                fmtLoggedCapture = cap;
                Log("Формат захвата: " + capFmt);
            }
            foreach (var r in outputs)
            {
                var rend = r.Render;
                if (rend != null && rend != r.FmtLogged && rend.FormatDescription != null && !r.Failing)
                {
                    r.FmtLogged = rend;
                    Log("Формат вывода " + Quoted(r) + ": " + rend.FormatDescription + ", буфер " + rend.BufferFrames + " кадров");
                }
            }

            if (now < nextStatsMs) return;
            nextStatsMs = now + StatsEveryMs;
            var src = source;
            if (src != null)
            {
                var st = src.Snapshot();
                AppLog.Write(string.Format(Ru, "Статистика, трансляция: приёмников {0}, общая задержка {1} мс, запрошено приёмниками {2} мс, глубина копий {3}, повторов {4}, тишина {5:0}%, {6:0} кбит/с",
                    st.SinkCount, st.DelayMs, st.WantedBySinks, st.RedDepth, st.Retransmits, 100.0 * st.SilentFrames / Math.Max(1, st.FramesSent), sentKbps) + ", уровень " + st.LevelDb + " дБ");
            }
            foreach (var r in outputs)
            {
                var snk = r.Sink;
                if (snk == null) continue;
                var st = snk.Snapshot();
                AppLog.Write(string.Format(Ru, "Статистика, приём «{16}»: ошибка {0:+0.00;-0.00} мс, подстройка {1:+0;-0;0} ppm, буфер {2:0} мс, скачков {3}, потери {4:0.0}%, " +
                    "восстановлено копиями {5} / повторами {6}, опоздало {7}, пропущено кадров {8}, задержка {9} мс, RTT {10:0.0} мс, расхождение часов {11:+0.0;-0.0;0.0} ppm, " +
                    "часы: {12}, пакетов {13}, {14}, вывод {15}, поправка {17} (действует {18}) мс, уровень {19} дБ",
                    st.ErrorMs, st.RatePpm, st.BufferedMs, st.Resyncs, st.LossPermille / 10.0, st.RedRecovered, st.RtxRecovered, st.Late,
                    st.ConcealedFrames, st.SourceDelayMs, st.RttMs, st.SkewPpm,
                    st.ClockValid ? (st.ClockConverged ? "синхронны" : "грубо") : "нет", st.Packets,
                    st.Playing ? "играет" : "ждёт", st.HasOutput ? "есть" : "нет", NameOf(r), snk.TrimMs, snk.EffectiveTrimMs, st.LevelDb));
            }
        }

        void OpenLogFolder()
        {
            try
            {
                Directory.CreateDirectory(AppLog.Folder);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + AppLog.Folder + "\"") { UseShellExecute = true });
            }
            catch (Exception ex) { Log("Не удалось открыть папку журналов: " + ex.Message); }
        }

        void CopyLog()
        {
            try
            {
                if (log.TextLength == 0) return;
                Clipboard.SetText(log.Text);
            }
            catch (Exception ex) { Log("Не удалось скопировать журнал: " + ex.Message); }
        }
    }
}
