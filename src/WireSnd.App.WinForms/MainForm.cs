using System;
using WireSnd.Core.Localization;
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
            public string Text;   // null on the "default device" entry: its text follows the language
            public override string ToString() => Id == null && Text == null ? L.T("dev.default") : Text;
        }

        sealed class BitrateChoice
        {
            public int Bitrate;
            public string Text => L.T("bitrate." + Bitrate);
            public override string ToString() => Text;
        }

        readonly CheckBox chkSource, chkSink;   // toggles, made in the constructor (NewToggle)
        readonly ComboBox cmbCapture = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 340 };
        readonly ComboBox cmbBitrate = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 340 };
        readonly CheckBox chkDelayAuto = new CheckBox { AutoSize = true, Margin = new Padding(3, 5, 8, 3) };
        readonly NumericUpDown numDelay = new NumericUpDown { Minimum = DelayPolicy.MinDelayMs, Maximum = DelayPolicy.MaxDelayMs, Value = DelayPolicy.DefaultDelayMs, Increment = 10, Width = 70 };
        readonly Label lblDelayHint = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(8, 6, 3, 3) };

        readonly ComboBox cmbOutput = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 340 };
        readonly TextBox txtSource = new TextBox { Width = 140 };
        readonly NumericUpDown numTrim = new NumericUpDown { Minimum = -OutputSetting.MaxTrim, Maximum = OutputSetting.MaxTrim, Value = 0, Width = 70 };
        readonly ComboBox cmbCaptureMode = new ComboBox { Name = "cmbCaptureMode", DropDownStyle = ComboBoxStyle.DropDownList, Width = 340 };
        readonly Label lblCaptureHint = new Label { Name = "lblCaptureHint", AutoSize = true, ForeColor = SystemColors.GrayText, Visible = false };
        readonly LevelMeter meterCapture = new LevelMeter { Name = "meterCapture", Width = 200, Height = 12 };
        readonly Button btnCalibrate = new Button { AutoSize = true, Enabled = false };
        readonly Label lblSinkDelay = new Label { AutoSize = true, Margin = new Padding(8, 8, 3, 3) };

        readonly Label lblHint = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(600, 0), Margin = new Padding(6, 6, 6, 0) };
        readonly Label lblWarn = new Label { AutoSize = true, ForeColor = Color.Firebrick, MaximumSize = new Size(600, 0), Margin = new Padding(6, 6, 6, 0) };
        readonly Label lblStatus = new Label { Dock = DockStyle.Fill, Font = new Font("Consolas", 9f) };
        readonly TextBox log = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, BackColor = SystemColors.Window };
        readonly Button btnOpenLogs = new Button { Name = "btnOpenLogs", AutoSize = true };
        readonly Button btnCopyLog = new Button { Name = "btnCopyLog", AutoSize = true };
        readonly Timer timer = new Timer { Interval = 250 };

        readonly Settings settings = LoadSettings();

        /// <summary>The settings, and the language they choose is in effect before any text is made.</summary>
        static Settings LoadSettings()
        {
            var s = Settings.Load();
            L.Use(s.Language);
            return s;
        }
        /// <summary>Defaults or an older copy in place of the user's settings must not pass without a word.</summary>
        void ReportSettingsLoad()
        {
            if (settings.SavingDisabled) LogError(L.T("set.unreadable"));
            else if (settings.LoadedFrom == SettingsSource.Damaged) LogError(L.T("set.damaged"));
            else if (settings.LoadedFrom == SettingsSource.Backup) LogError(L.T("set.recovered"));
        }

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
            Text = L.T("app.title");
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(1060, 720);   // design units: the first layout pass scales them to the DPI
            MinimumSize = new Size(720, 540);
            chkSource = NewToggle("", "chkSource");
            chkSink = NewToggle("", "chkSink");
            chkAutostart = NewToggle("", "chkAutostart");
            chkCloseToTray = NewToggle("", "chkCloseToTray");
            Theme.Dark = settings.DarkTheme && !settings.LegacyUi;
            chkDark = NewToggle("", "chkDark");
            chkDark.Checked = settings.DarkTheme;
            chkDark.CheckedChanged += (s, e) =>
            {
                if (loading) return;
                settings.DarkTheme = chkDark.Checked;
                settings.Save();
                BeginInvoke(new Action(() => { ApplyView(); chkDark.Focus(); }));
            };
            chkLegacyUi = NewToggle("", "chkLegacyUi");
            InitNames();

            loading = true;
            cmbBitrate.Items.AddRange(new object[]
            {
                new BitrateChoice { Bitrate = 96_000 },
                new BitrateChoice { Bitrate = 128_000 },
                new BitrateChoice { Bitrate = 160_000 },
                new BitrateChoice { Bitrate = 256_000 },
            });
            cmbBitrate.SelectedIndex = 2;
            foreach (BitrateChoice b in cmbBitrate.Items) if (b.Bitrate == settings.Bitrate) cmbBitrate.SelectedItem = b;
            cmbCaptureMode.Items.Add(new CaptureModeChoice { Mode = ModeDevice });
            cmbCaptureMode.Items.Add(new CaptureModeChoice
            {
                Mode = ModeProcess, Supported = WasapiProcessLoopbackCapture.IsSupported,
            });
            cmbCaptureMode.SelectedIndex = settings.CaptureMode == ModeProcess && WasapiProcessLoopbackCapture.IsSupported ? 1 : 0;
            if (cmbCaptureMode.SelectedIndex == 0) settings.CaptureMode = ModeDevice;
            LoadDevices();
            txtSource.Text = settings.SourceIp;
            chkDelayAuto.Checked = settings.DelayAuto;
            numDelay.Value = settings.DelayMs;
            pageIndex = settings.LastPage;
            chkSource.Checked = !settings.CinemaMode && settings.Source;
            chkSink.Checked = !settings.CinemaMode && settings.Sink;
            InitOutputs();
            ReportSettingsLoad();
            InitGroup();
            InitRooms();
            UpdateCaptureUi();
            InitTray();
            InitPlayers();
            InitWizard();
            InitLanguage();
            homeCinema = new HomeCinemaPage(this, () => !CanPlayCinema(), settings, c => StylePage(c, modernView), Log);
            homeCinema.Alert += CinemaAlert;
            InitView();
            ApplyTexts();   // every text of the shared controls; the layout below only places them
            ApplyView();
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
            searchLog.TextChanged += (s, e) => RenderHistory();
            errorsOnly.CheckedChanged += (s, e) => RenderHistory();
            clearLog.Click += (s, e) => { DrainLog(NowMs); history.Clear(); log.Clear(); };
            exportSummary.Click += (s, e) => ExportSummary();
            btnCopyLog.Click += (s, e) => CopyLog();
            btnCalibrate.Click += (s, e) => Calibrate(5000);
            timer.Tick += (s, e) => Tick();
            timer.Start();
            FormClosing += (s, e) =>
            {
                if (CloseGoesToTray(e)) { e.Cancel = true; HideToTray(); return; }
                timer.Stop(); flyTimer.Stop(); ApplyTypedFields(); SaveSettings(); homeCinema?.Shutdown(); homeCinema?.Dispose(); StopAll(); RemoveTray(); DisposePlayers();
            };
            // started in the tray, the nodes are already running and this fires when the window is first opened:
            // the firewall question (UAC) never comes up without a window
            Shown += (s, e) =>
            {
                if (!settings.CinemaMode && WizardWanted) RunWizard();   // the first start: a few questions instead of a page of switches
                if (IsDisposed || Disposing) return;   // Exit in the tray while the wizard was open
                if (manageFirewall) CheckFirewall();
                if (rolesStarted) return;
                ApplyRoles();
                PlayCinemaAtLaunch();
            };
        }

        /// <summary>
        /// Asks for the inbound rule once (one UAC prompt), and once more after the program was moved; otherwise only
        /// reminds in the log.
        /// </summary>
        void CheckFirewall()
        {
            var state = Firewall.State();
            if (state == FirewallState.Current) return;
            string path = Application.ExecutablePath;
            if (FirewallPolicy.ShouldAsk(settings.FirewallAsked, settings.FirewallPath, path, state))
            {
                settings.FirewallAsked = true;
                settings.FirewallPath = path;
                if (settings.Save())   // a prompt that cannot be remembered would come back at every start
                {
                    Firewall.EnsureRules();
                    if (Firewall.State() == FirewallState.Current) return;
                }
            }
            Log(L.T("fw.missing"));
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
            var missing = new DeviceChoice { Id = id, Text = L.T("dev.missing") };
            cmb.Items.Add(missing);
            cmb.SelectedItem = missing;
        }

        static string SelectedId(ComboBox cmb) => (cmb.SelectedItem as DeviceChoice)?.Id;

        void SaveSettings(bool soon = false)
        {
            settings.Source = chkSource.Checked;
            settings.Sink = chkSink.Checked;
            settings.CaptureId = SelectedId(cmbCapture) ?? "";
            SyncOutputSettings();
            settings.SourceIp = txtSource.Text.Trim();
            settings.Bitrate = (cmbBitrate.SelectedItem as BitrateChoice)?.Bitrate ?? 160_000;
            settings.DelayAuto = chkDelayAuto.Checked;
            if (!chkDelayAuto.Checked) settings.DelayMs = (int)numDelay.Value;
            if (soon) settings.SaveSoon();
            else settings.Save();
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
                lblHint.Text = L.T("hint.both");
            else if (src)
                lblHint.Text = L.T("hint.source");
            else if (chkSink.Checked)
                lblHint.Text = L.T("hint.sink");
            else
                lblHint.Text = L.T("hint.none");
        }

        void Tick()
        {
            long now = NowMs;
            DrainLog(now);
            settings.SaveIfDue();
            homeCinema.UpdateLevels(now);
            UpdateRecovery(now);
            CheckDefaultDevice(now);

            SyncDelayFromSource();
            lblDelayHint.Text = source == null ? ""
                : source.WantedBySinks > 0 ? L.T("delay.sinksNeed", source.WantedBySinks)
                : chkDelayAuto.Checked ? L.T("delay.waitMeasure") : "";
            meterCapture.SetLevelDb(source != null ? source.LevelDb : -90);

            sourceSignal.Text = source == null ? L.T("st.stopped") : source.LevelDb <= -90 ? "—" : source.LevelDb + " dBFS";
            var net = NetSink();
            receiveHealth.Text = net == null ? (AnySink() == null ? L.T("st.stopped") : L.T("st.direct")) :
                net.Source == null ? L.T("st.waitSource") :
                L.T("section.receive", L.T(!net.Clock.Valid ? "stat.clockNone" : net.Clock.Converged ? "stat.clockSync" : "stat.clockRough"),
                    net.SourceDelayMs, net.LossPermille / 10.0);
            btnCalibrate.Enabled = net != null && net.Source != null && net.Clock.Valid && !calibrating;
            lblSinkDelay.Text = AnySink() == null ? ""
                : net == null ? L.T("sinkdelay.direct")
                : net.SourceDelayMs == 0 ? L.T("sinkdelay.noSource")
                : L.T("sinkdelay.value", net.SourceDelayMs, net.SourceDelayAuto ? L.T("sinkdelay.auto") : L.T("sinkdelay.manual"))
                  + (net.CalibratedDelayMs > 0 ? L.T("sinkdelay.needs", Math.Max(net.CalibratedDelayMs, net.LiveDelayMs)) : "");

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
            Log(L.T("cal.start", durationMs / 1000));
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

        // the source's clock did not answer: there is no round trip to show
        static object Known(double ms) => double.IsNaN(ms) ? "—" : (object)ms;

        void CalibrationDone(SinkNode s, ProfileReport r, string error)
        {
            calibrating = false;
            if (!IsMine(s)) return;   // roles were restarted meanwhile
            if (r == null) { LogError(L.T("cal.fail", error)); return; }
            Log(L.T("cal.result",
                Known(r.RttP50Ms), Known(r.RttP95Ms), r.VarP99Ms, r.VarMaxMs, r.LossPct,
                r.MaxBurst > 1 ? L.T("cal.bursts", r.MaxBurst) : ""));
            Log(L.T("cal.recommended", r.RecommendedDelayMs, L.T(s.SourceDelayAuto ? "cal.autoNote" : "cal.manualNote")));
            Log(L.T("cal.verdict", r.Verdict));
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
                text += L.T("stat.source",
                    source.SinkCount, sentKbps, source.RedDepth, source.Retransmits, 100.0 * source.SilentFrames / frames, source.LevelDb);
            }
            bool many = outputs.Count > 1;
            foreach (var r in outputs)
            {
                var sink = r.Sink;
                if (sink == null) continue;
                string tag = many ? Quoted(r) + " " : "";
                var p = sink.Playout;
                text += L.T("stat.sink",
                    tag, L.T(p.Playing ? "stat.playing" : "stat.waiting"), p.BufferedMs, p.ErrorMs, p.RatePpm, p.Resyncs, sink.LevelDb);
            }
            var net = NetSink();
            if (net != null)
            {
                var c = net.Clock;
                text += L.T("stat.net",
                    net.LossPermille / 10.0, net.RedRecovered, net.RtxRecovered, net.Late, net.ConcealedFrames);
                text += L.T("stat.source2",
                    net.Source?.Address.ToString() ?? L.T("stat.notFound"), net.SourceName, c.Valid ? L.T(c.Converged ? "stat.clockSync" : "stat.clockRough") : L.T("stat.clockNone"),
                    c.RttP50Ns / 1e6, c.SkewPpm);
                if (net.Source != null && net.SourceFoundBy != SourceOrigin.None) text += L.T("stat.foundBy", OriginText(net.SourceFoundBy));
                string k = KeyStateText(net.GroupKeyState);
                if (k.Length > 0) text += L.T("stat.keyLine", k);
            }
            if (text.Length == 0) text = L.T("stat.stopped");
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
