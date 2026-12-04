using System;
using System.Drawing;
using System.Globalization;
using System.Net;
using System.Diagnostics;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Windows.Forms;
using WireSnd.App.WinForms.Ui;
using WireSnd.Core.Profiling;
using WireSnd.Core.Session;
using WireSnd.Platform.Windows;

namespace WireSnd.App.WinForms
{
    sealed partial class MainForm : Form
    {
        sealed class DeviceChoice
        {
            public string Id;     // null = whatever Windows has as the default output
            public string Text;
            public override string ToString() => Text;
        }

        sealed class BitrateChoice
        {
            public int Bitrate;
            public string Text;
            public override string ToString() => Text;
        }

        static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

        readonly CheckBox chkSource, chkSink;   // toggles, made in the constructor (NewToggle)
        readonly ComboBox cmbCapture = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 340 };
        readonly ComboBox cmbBitrate = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 340 };
        readonly CheckBox chkDelayAuto = new CheckBox { Text = "Авто", AutoSize = true, Margin = new Padding(3, 5, 8, 3) };
        readonly NumericUpDown numDelay = new NumericUpDown { Minimum = DelayPolicy.MinDelayMs, Maximum = DelayPolicy.MaxDelayMs, Value = DelayPolicy.DefaultDelayMs, Increment = 10, Width = 70 };
        readonly Label lblDelayHint = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(8, 6, 3, 3) };

        readonly ComboBox cmbOutput = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 340 };
        readonly TextBox txtSource = new TextBox { Width = 140 };
        readonly NumericUpDown numTrim = new NumericUpDown { Minimum = -OutputSetting.MaxTrim, Maximum = OutputSetting.MaxTrim, Value = 0, Width = 70 };
        readonly ComboBox cmbCaptureMode = new ComboBox { Name = "cmbCaptureMode", DropDownStyle = ComboBoxStyle.DropDownList, Width = 340 };
        readonly Label lblCaptureHint = new Label { Name = "lblCaptureHint", AutoSize = true, ForeColor = SystemColors.GrayText, Visible = false };
        readonly LevelMeter meterCapture = new LevelMeter { Name = "meterCapture", Width = 200, Height = 12 };
        readonly Button btnCalibrate = new Button { Text = "Калибровка сети", AutoSize = true, Enabled = false };
        readonly Label lblSinkDelay = new Label { AutoSize = true, Margin = new Padding(8, 8, 3, 3) };

        readonly Label lblHint = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(600, 0), Margin = new Padding(6, 6, 6, 0) };
        readonly Label lblWarn = new Label { AutoSize = true, ForeColor = Color.Firebrick, MaximumSize = new Size(600, 0), Margin = new Padding(6, 6, 6, 0) };
        readonly Label lblStatus = new Label { Dock = DockStyle.Fill, Font = new Font("Consolas", 9f) };
        readonly TextBox log = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, BackColor = SystemColors.Window };
        readonly Button btnOpenLogs = new Button { Name = "btnOpenLogs", Text = "Открыть папку журналов", AutoSize = true };
        readonly Button btnCopyLog = new Button { Name = "btnCopyLog", Text = "Скопировать журнал", AutoSize = true };
        readonly Timer timer = new Timer { Interval = 250 };

        readonly Settings settings = Settings.Load();
        SourceNode source;
        bool loading, calibrating;
        string openedDefaultId, calibratedFor;   // calibratedFor: the source (address) the automatic calibration ran for
        long nextDeviceCheckMs;
        long lastBytes;
        DateTime lastBytesAt;
        double sentKbps;

        public MainForm(bool manageFirewall, bool startHidden)
        {
            this.startHidden = startHidden;
            Text = "WireSnd — синхронный звук по сети";
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(880, 600);   // design units: the first layout pass scales them to the DPI
            MinimumSize = new Size(720, 540);
            chkSource = NewToggle("Транслировать звук этого ПК", "chkSource");
            chkSink = NewToggle("Принимать и воспроизводить звук", "chkSink");
            chkAutostart = NewToggle("Запускать вместе с Windows", "chkAutostart");
            chkCloseToTray = NewToggle("Закрывать в трей", "chkCloseToTray");
            chkLegacyUi = NewToggle("Классический вид (без оформления)", "chkLegacyUi");
            InitNames();

            loading = true;
            cmbBitrate.Items.AddRange(new object[]
            {
                new BitrateChoice { Bitrate = 96_000, Text = "Экономное — 96 кбит/с (слабый Wi-Fi)" },
                new BitrateChoice { Bitrate = 128_000, Text = "Хорошее — 128 кбит/с" },
                new BitrateChoice { Bitrate = 160_000, Text = "Высокое — 160 кбит/с" },
                new BitrateChoice { Bitrate = 256_000, Text = "Максимальное — 256 кбит/с" },
            });
            cmbBitrate.SelectedIndex = 2;
            foreach (BitrateChoice b in cmbBitrate.Items) if (b.Bitrate == settings.Bitrate) cmbBitrate.SelectedItem = b;
            cmbCaptureMode.Items.Add(new CaptureModeChoice { Mode = ModeDevice, Text = "Устройство вывода (обычный)" });
            cmbCaptureMode.Items.Add(new CaptureModeChoice
            {
                Mode = ModeProcess, Supported = WasapiProcessLoopbackCapture.IsSupported,
                Text = "Весь звук ПК, кроме WireSnd — один выход, без петли" + (WasapiProcessLoopbackCapture.IsSupported ? "" : " (недоступно: нужна Windows 10 2004+)"),
            });
            cmbCaptureMode.SelectedIndex = settings.CaptureMode == ModeProcess && WasapiProcessLoopbackCapture.IsSupported ? 1 : 0;
            if (cmbCaptureMode.SelectedIndex == 0) settings.CaptureMode = ModeDevice;
            LoadDevices();
            txtSource.Text = settings.SourceIp;
            chkDelayAuto.Checked = settings.DelayAuto;
            numDelay.Value = settings.DelayMs;
            chkSource.Checked = settings.Source;
            chkSink.Checked = settings.Sink;
            InitOutputs();
            InitGroup();
            InitRooms();
            UpdateCaptureUi();
            InitTray();
            InitPlayers();
            InitWizard();
            InitView();
            ApplyView();   // the layout only places the controls made above
            WriteHeader();
            loading = false;

            chkSource.CheckedChanged += (s, e) => ApplyRoles();
            chkSink.CheckedChanged += (s, e) => ApplyRoles();
            cmbCapture.SelectionChangeCommitted += (s, e) => CaptureDeviceSelected();
            cmbCaptureMode.SelectionChangeCommitted += (s, e) => CaptureModeSelected();
            cmbBitrate.SelectionChangeCommitted += (s, e) => ApplyRoles();
            txtSource.Leave += (s, e) => { if (txtSource.Text.Trim() != settings.SourceIp) ApplyRoles(); };
            txtSource.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; ApplyRoles(); } };
            chkDelayAuto.CheckedChanged += (s, e) => DelayChanged();
            numDelay.ValueChanged += (s, e) => DelayChanged();
            btnOpenLogs.Click += (s, e) => OpenLogFolder();
            btnCopyLog.Click += (s, e) => CopyLog();
            btnCalibrate.Click += (s, e) => Calibrate(5000);
            timer.Tick += (s, e) => Tick();
            timer.Start();
            FormClosing += (s, e) =>
            {
                if (CloseGoesToTray(e)) { e.Cancel = true; HideToTray(); return; }
                timer.Stop(); flyTimer.Stop(); SaveSettings(); StopAll(); RemoveTray(); DisposePlayers();
            };
            // started in the tray, the nodes are already running and this fires when the window is first opened:
            // the firewall question (UAC) never comes up without a window
            Shown += (s, e) =>
            {
                if (WizardWanted) RunWizard();   // the first start: a few questions instead of a page of switches
                if (manageFirewall) CheckFirewall();
                if (!rolesStarted) ApplyRoles();
            };
        }

        /// <summary>Asks for the inbound rule once (one UAC prompt); after that only reminds in the log.</summary>
        void CheckFirewall()
        {
            if (Firewall.RuleExists()) return;
            if (!settings.FirewallAsked)
            {
                settings.FirewallAsked = true;
                settings.Save();
                Firewall.EnsureRules();
                if (Firewall.RuleExists()) return;
            }
            Log("В брандмауэре Windows нет правила для WireSnd. Если другие ПК не находят этот или калибровка не проходит — " +
                "разрешите входящие UDP 47000–47002.");
        }

        /// <param name="keepMissing">
        /// a saved device that is not in the list now (unplugged) stays selected as a placeholder: the choice is not
        /// silently replaced by "default" and the program waits for that device
        /// </param>
        static void Select(ComboBox cmb, string id, bool keepMissing = false)
        {
            cmb.SelectedIndex = 0;
            if (string.IsNullOrEmpty(id)) return;
            foreach (DeviceChoice c in cmb.Items) if (c.Id == id) { cmb.SelectedItem = c; return; }
            if (!keepMissing) return;
            var missing = new DeviceChoice { Id = id, Text = "Выбранное устройство отключено (программа ждёт его)" };
            cmb.Items.Add(missing);
            cmb.SelectedItem = missing;
        }

        static string SelectedId(ComboBox cmb) => (cmb.SelectedItem as DeviceChoice)?.Id;

        void SaveSettings()
        {
            settings.Source = chkSource.Checked;
            settings.Sink = chkSink.Checked;
            settings.CaptureId = SelectedId(cmbCapture) ?? "";
            SyncOutputSettings();
            settings.SourceIp = txtSource.Text.Trim();
            settings.Bitrate = (cmbBitrate.SelectedItem as BitrateChoice)?.Bitrate ?? 160_000;
            settings.DelayAuto = chkDelayAuto.Checked;
            if (!chkDelayAuto.Checked) settings.DelayMs = (int)numDelay.Value;
            settings.Save();
        }

        void DelayChanged()
        {
            if (loading) return;
            numDelay.Enabled = !chkDelayAuto.Checked;
            if (source != null)
            {
                if (!chkDelayAuto.Checked) source.ManualDelayMs = (int)numDelay.Value;
                source.DelayAuto = chkDelayAuto.Checked;
            }
            SaveSettings();
        }

        void UpdateControls()
        {
            bool src = chkSource.Checked;
            cmbBitrate.Enabled = src;
            chkDelayAuto.Enabled = src;
            numDelay.Enabled = src && !chkDelayAuto.Checked;
            txtSource.Enabled = chkSink.Checked && !src;
            btnAddOutput.Enabled = outputs.Count < MaxOutputs;
            UpdateCaptureUi();

            if (src && chkSink.Checked)
                lblHint.Text = "Чтобы на этом ПК не было эха, программы должны играть в одно устройство (с него идёт захват), а WireSnd — выводить в другое. " +
                               "Подойдёт любой свободный выход (HDMI, цифровой, вторая звуковая карта), выбранный в Windows устройством по умолчанию; виртуальный кабель не нужен.";
            else if (src)
                lblHint.Text = "Колонки этого ПК играют звук как обычно, без задержки. Чтобы они молчали («радиостанция»), выключите звук на устройстве захвата: " +
                               "трансляция при этом обычно продолжается.";
            else if (chkSink.Checked)
                lblHint.Text = "Задержку задаёт источник — она одинакова на всех ПК, поэтому звук в комнатах совпадает. «Калибровка сети» измеряет связь с источником и сообщает ему, какая задержка нужна этому ПК.";
            else
                lblHint.Text = "Включите трансляцию на ПК, звук которого нужно разнести по комнатам, и приём — на остальных (и на нём самом, если он тоже должен играть синхронно).";
        }

        void Tick()
        {
            long now = NowMs;
            DrainLog(now);
            UpdateRecovery(now);
            CheckDefaultDevice(now);

            SyncDelayFromSource();
            lblDelayHint.Text = source == null ? ""
                : source.WantedBySinks > 0 ? "приёмникам нужно " + source.WantedBySinks + " мс"
                : chkDelayAuto.Checked ? "ждёт измерений приёмников" : "";
            meterCapture.SetLevelDb(source != null ? source.LevelDb : -90);

            var net = NetSink();
            btnCalibrate.Enabled = net != null && net.Source != null && net.Clock.Valid && !calibrating;
            lblSinkDelay.Text = AnySink() == null ? ""
                : net == null ? "не используется: звук идёт напрямую"
                : net.SourceDelayMs == 0 ? "источник не найден"
                : "задержка " + net.SourceDelayMs + " мс (" + (net.SourceDelayAuto ? "авто" : "задана на источнике") + ")"
                  + (net.CalibratedDelayMs > 0 ? ", этому ПК нужно " + Math.Max(net.CalibratedDelayMs, net.LiveDelayMs) + " мс" : "");

            // the first measurement happens by itself, as soon as the source is found
            string srcKey = net?.Source?.ToString();
            if (net != null && srcKey != null && srcKey != calibratedFor && btnCalibrate.Enabled)
            {
                calibratedFor = srcKey;   // once per connection to a source, not after every recovery of an output
                Calibrate(3000);
            }
            UpdateOutputs();
            UpdateGroupInfo();
            UpdateRooms();
            LogStatsAndFormats(now);
            UpdateStatus(DateTime.UtcNow);
            UpdateStateSummary(now);
            UpdateStatusBar();
            UpdatePlayers();
            UpdateTrayText();
        }

        void Calibrate(int durationMs)
        {
            var s = NetSink();   // one sink measures; the others of this process take the result from the shared group
            if (s == null || calibrating) return;
            calibrating = true;
            btnCalibrate.Enabled = false;
            Log("Калибровка: измеряю сеть до источника, " + durationMs / 1000 + " с…");
            Task.Run(() =>
            {
                ProfileReport report = null;
                string error = null;
                try { report = s.Calibrate(durationMs); }
                catch (Exception ex) { error = ex.Message; }
                try { BeginInvoke(new Action(() => CalibrationDone(s, report, error))); }
                catch (InvalidOperationException) { }   // the window is gone
            });
        }

        void CalibrationDone(SinkNode s, ProfileReport r, string error)
        {
            calibrating = false;
            if (!IsMine(s)) return;   // roles were restarted meanwhile
            if (r == null) { Log("Калибровка не удалась: " + error); return; }
            Log(string.Format(Ru,
                "Калибровка: пинг {0:0.0} мс (P95 {1:0.0}), джиттер {2:0.0} мс (макс. {3:0.0}), потери {4:0.##}%{5}.",
                r.RttP50Ms, r.RttP95Ms, r.VarP99Ms, r.VarMaxMs, r.LossPct,
                r.MaxBurst > 1 ? ", серии до " + r.MaxBurst + " пакетов" : ""));
            Log("Рекомендуемая задержка для этого ПК: " + r.RecommendedDelayMs + " мс. " +
                (s.SourceDelayAuto
                    ? "Источник в режиме «Авто» применит наибольшую из рекомендаций своих приёмников."
                    : "На источнике задержка задана вручную — измените её там или включите «Авто»."));
            Log("Вывод: " + r.Verdict);
        }

        bool IsMine(SinkNode s) { foreach (var r in outputs) if (r.Sink == s) return true; return false; }

        void UpdateStatus(DateTime now)
        {
            string text = "";
            if (source != null)
            {
                double sec = (now - lastBytesAt).TotalSeconds;
                if (sec >= 1)
                {
                    long bytes = source.BytesSent;
                    sentKbps = lastBytesAt == default(DateTime) ? 0 : (bytes - lastBytes) * 8 / 1000.0 / sec;
                    lastBytes = bytes;
                    lastBytesAt = now;
                }
                long frames = Math.Max(1, source.FramesSent);
                text += string.Format(Ru, "Трансляция: приёмников {0} · в сеть {1:0} кбит/с · копий в пакете {2} · повторов {3} · тишина {4:0}% · уровень {5} дБ\r\n",
                    source.SinkCount, sentKbps, source.RedDepth, source.Retransmits, 100.0 * source.SilentFrames / frames, source.LevelDb);
            }
            bool many = outputs.Count > 1;
            foreach (var r in outputs)
            {
                var sink = r.Sink;
                if (sink == null) continue;
                string tag = many ? Quoted(r) + " " : "";
                var p = sink.Playout;
                text += string.Format(Ru, "Приём {0}: {1} · буфер {2:0} мс · ошибка {3:+0.00;-0.00} мс · подстройка {4:+0;-0} ppm · скачков {5} · уровень {6} дБ\r\n",
                    tag, p.Playing ? "играет" : "ждёт", p.BufferedMs, p.ErrorMs, p.RatePpm, p.Resyncs, sink.LevelDb);
            }
            var net = NetSink();
            if (net != null)
            {
                var c = net.Clock;
                text += string.Format(Ru, "Сеть: потери {0:0.0}% · восстановлено {1} + {2} (копии + повторы) · не успело {3} · пропущено кадров {4}\r\n",
                    net.LossPermille / 10.0, net.RedRecovered, net.RtxRecovered, net.Late, net.ConcealedFrames);
                text += string.Format(Ru, "Источник: {0} {1} · часы {2} · RTT {3:0.0} мс · расхождение часов {4:+0.0;-0.0} ppm",
                    net.Source?.Address.ToString() ?? "не найден", net.SourceName, c.Valid ? (c.Converged ? "синхронны" : "грубо") : "нет",
                    c.RttP50Ns / 1e6, c.SkewPpm);
                if (net.Source != null && net.SourceFoundBy != SourceOrigin.None) text += " · найден " + OriginText(net.SourceFoundBy);
                string k = KeyStateText(net.GroupKeyState);
                if (k.Length > 0) text += "\r\nКлюч связки: " + k;
            }
            if (text.Length == 0) text = "Остановлено.";
            lblStatus.Text = text;
        }

        void StopAll()
        {
            // the sinks first: they own the outputs; then the source, which owns the capture
            StopAllOutputs();
            source?.Dispose();
            source = null;
            curCapture = null;
            lastBytesAt = default(DateTime);
            sentKbps = 0;
        }
    }
}
