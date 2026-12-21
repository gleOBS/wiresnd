using System;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Net;
using System.Windows.Forms;
using WireSnd.App.WinForms.Ui;
using WireSnd.Core.Session;
using WireSnd.Platform.Windows;

namespace WireSnd.App.WinForms
{
    // The outputs of this PC: every output is a device with its own sink (a room of its own: name, volume, mute, trim).
    // A row of the page "Приём" holds the controls and the run state of one output. Adding, removing, switching the
    // device of one output touches only that output (AttachLocal/DetachLocal, SetOutput); the source and the others go on.
    sealed partial class MainForm
    {
        const int MaxOutputs = 8;

        sealed class OutputRow
        {
            public int Key;                       // n of the control names
            public OutputSetting Cfg;
            public TableLayoutPanel Panel;
            public ComboBox Device;
            public TextBox Name;
            public TrackBar Volume;
            public Label Percent, State, LblName, LblVolume, LblTrim;
            public CheckBox Mute, Enabled;
            public NumericUpDown Trim;
            public Button Remove;
            public LevelMeter Meter;
            // run state (UI thread only)
            public SinkNode Sink;
            public WasapiRender Render, TryRender;
            public bool Failing, Looped;
            public long FailStartMs, NextTryMs, TryStartMs;
            public int Attempt;
            public object FmtLogged;
            public long UserAtMs = long.MinValue / 2;
            public string DeviceId => (Device.SelectedItem as DeviceChoice)?.Id;   // null = the default device
        }

        readonly List<OutputRow> outputs = new List<OutputRow>();
        readonly TableLayoutPanel outputsPanel = new TableLayoutPanel
        {
            Name = "outputsPanel", ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty,
        };
        readonly Button btnAddOutput = new Button { Name = "btnAddOutput", AutoSize = true };
        readonly Label lblOutputsNote = new Label { Name = "lblOutputsNote", AutoSize = true, ForeColor = Color.Firebrick, Visible = false };
        List<AudioDeviceInfo> deviceList = new List<AudioDeviceInfo>();
        SinkGroup netGroup = new SinkGroup();
        bool sinkActive;               // the sinks are wanted and the roles were started
        long outputsNoteUntilMs;
        int nextRowKey;

        /// <summary>Pixels for controls made now: design units while the form is not shown yet (it scales them), device pixels after.</summary>
        int R(int v) => IsHandleCreated ? Dp(v) : v;

        void LoadDevices()
        {
            cmbCapture.Items.Add(new DeviceChoice());
            try
            {
                deviceList = WasapiDevices.RenderDevices();
                foreach (var d in deviceList) cmbCapture.Items.Add(new DeviceChoice { Id = d.Id, Text = d.ToString() });
            }
            catch (Exception ex) { LogError(L.T("dev.listFail", ex.Message)); }
            Select(cmbCapture, settings.CaptureId, true);
            cmbCapture.DropDown += (s, e) => RefreshDevices();
        }

        /// <summary>A device plugged in since the start can be chosen. A failure keeps the old list.</summary>
        void RefreshDevices()
        {
            try { deviceList = WasapiDevices.RenderDevices(); }
            catch (Exception ex) { AppLog.Write("RefreshDevices: " + ex); return; }
            bool was = loading;
            loading = true;
            try
            {
                RefillDevices(cmbCapture, SelectedId(cmbCapture));
                foreach (var r in outputs) RefillDevices(r.Device, r.DeviceId);
                playersSyncing = true;
                try { if (inputs != null) RefillDevices(cmbInputOutput, inputs.OutputId); }
                finally { playersSyncing = false; }
            }
            finally { loading = was; }
        }

        /// <summary>Leaves an unchanged combo box alone, so it does not flicker.</summary>
        void RefillDevices(ComboBox cmb, string selectedId)
        {
            var current = new List<(string Id, string Text)>();
            foreach (DeviceChoice c in cmb.Items) current.Add((c.Id, c.Text));
            var devices = new List<(string Id, string Text)>();
            foreach (var d in deviceList) devices.Add((d.Id, d.ToString()));
            var wanted = DeviceList.Items(devices, selectedId, L.T("dev.missing"));
            if (current.SequenceEqual(wanted)) return;
            cmb.BeginUpdate();
            try
            {
                cmb.Items.Clear();
                foreach (var item in wanted) cmb.Items.Add(new DeviceChoice { Id = item.Id, Text = item.Text });
                Select(cmb, selectedId, true);
            }
            finally { cmb.EndUpdate(); }
        }

        void FillDevices(ComboBox cmb, string selectedId)
        {
            cmb.Items.Add(new DeviceChoice());
            foreach (var d in deviceList) cmb.Items.Add(new DeviceChoice { Id = d.Id, Text = d.ToString() });
            Select(cmb, selectedId, true);
        }

        /// <summary>Call once from the constructor with <c>loading</c> set.</summary>
        void InitOutputs()
        {
            foreach (var cfg in settings.Outputs) AddRow(cfg);
            btnAddOutput.Click += (s, e) => AddOutput();
            outputsPanel.Resize += (s, e) => { foreach (var r in outputs) FitRow(r); };
        }

        string NameOf(OutputRow r)
        {
            string t = r.Name.Text.Trim();
            if (t.Length > 0) return t;
            return DefaultName(outputs.IndexOf(r));
        }

        static string DefaultName(int index)
        {
            string n = index <= 0 ? Environment.MachineName : Environment.MachineName + " " + (index + 1);
            return n.Length > 32 ? n.Substring(n.Length - 32) : n;
        }

        string Quoted(OutputRow r) => L.T("quote", NameOf(r));

        OutputRow AddRow(OutputSetting cfg)
        {
            int key = nextRowKey++;
            bool first = key == 0;
            string n = "_" + key;
            var r = new OutputRow { Key = key, Cfg = cfg };
            r.Device = first ? cmbOutput : new ComboBox { Name = "cmbOutput" + n, DropDownStyle = ComboBoxStyle.DropDownList };
            r.Name = first ? txtRoom : new TextBox { Name = "txtOutputName" + n, MaxLength = 32 };
            r.Volume = first ? trkVolume : NewVolumeBar(200);
            r.Volume.Name = first ? "trkVolume" : "trkOutputVolume" + n;
            r.Percent = first ? lblVolume : new Label { Name = "lblOutputVolume" + n };
            r.Mute = first ? chkMute : new CheckBox { Name = "chkOutputMute" + n };
            r.Trim = first ? numTrim : new NumericUpDown { Name = "numOutputTrim" + n };
            r.Enabled = new CheckBox { Name = "chkOutputEnabled" + n, AutoSize = true };
            r.Remove = new Button { Name = "btnRemoveOutput" + n, AutoSize = true, Visible = !first };
            r.State = new Label { Name = "lblOutputState" + n, AutoSize = true, ForeColor = SystemColors.GrayText };
            r.Meter = new LevelMeter { Name = "meterOutput" + n, Width = R(100), Height = R(10), Modern = modernView };

            FillDevices(r.Device, cfg.DeviceId);
            r.Name.Text = cfg.Name.Length > 0 ? cfg.Name : (first ? Environment.MachineName : "");
            if (!first && cfg.Name.Length == 0) r.Name.Text = DefaultName(outputs.Count);
            r.Volume.Value = Math.Max(0, Math.Min(100, cfg.Volume));
            r.Percent.Text = r.Volume.Value + " %";
            r.Mute.Checked = cfg.Muted;
            r.Trim.Minimum = -OutputSetting.MaxTrim;
            r.Trim.Maximum = OutputSetting.MaxTrim;
            r.Trim.Value = Math.Max(-OutputSetting.MaxTrim, Math.Min(OutputSetting.MaxTrim, cfg.TrimMs));
            r.Enabled.Checked = cfg.Enabled;

            // layout: combo + remove / name + enabled / volume / trim + level / state
            var p = new TableLayoutPanel
            {
                Name = "outputRow" + n, Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, RowCount = 5,
                Margin = Padding.Empty, Padding = new Padding(0, R(8), 0, R(8)),
            };
            p.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            p.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            r.Panel = p;
            r.Device.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            r.Device.Margin = new Padding(0, 0, R(8), R(6));
            r.Remove.Anchor = AnchorStyles.Right;
            r.Remove.Margin = new Padding(0, 0, 0, R(6));
            p.Controls.Add(r.Device, 0, 0);
            p.Controls.Add(r.Remove, 1, 0);
            if (first) p.SetColumnSpan(r.Device, 2);

            r.Name.Width = R(170);
            r.Name.Margin = new Padding(0, R(2), R(12), 0);
            r.Enabled.Margin = new Padding(0, R(3), 0, 0);
            r.LblName = new Label { AutoSize = true, Margin = new Padding(0, R(5), R(6), 0) };
            p.Controls.Add(MakeLine(r.LblName, r.Name, r.Enabled), 0, 1);

            r.Volume.Width = R(180);
            r.Volume.Height = R(28);
            r.Volume.Margin = Padding.Empty;
            r.Percent.AutoSize = true;
            r.Percent.MinimumSize = new Size(R(44), 0);
            r.Percent.Margin = new Padding(R(6), R(6), R(8), 0);
            r.Mute.AutoSize = true;
            r.Mute.Margin = new Padding(0, R(4), 0, 0);
            r.LblVolume = new Label { AutoSize = true, Margin = new Padding(0, R(6), R(8), 0) };
            p.Controls.Add(MakeLine(r.LblVolume, r.Volume, r.Percent, r.Mute), 0, 2);

            r.Trim.Width = R(70);
            r.Trim.Margin = new Padding(0, 0, R(16), 0);
            r.Meter.Margin = new Padding(0, R(5), 0, 0);
            r.LblTrim = new Label { AutoSize = true, Margin = new Padding(0, R(5), R(6), 0) };
            p.Controls.Add(MakeLine(r.LblTrim, r.Trim, r.Meter), 0, 3);
            ApplyRowTexts(r);

            r.State.Margin = new Padding(0, R(4), 0, 0);
            r.State.Anchor = AnchorStyles.Left;
            p.Controls.Add(r.State, 0, 4);
            p.SetColumnSpan(r.State, 2);
            foreach (Control c in p.Controls) if (c is FlowLayoutPanel) p.SetColumnSpan(c, 2);
            p.Paint += (s, e) =>
            {
                if (!modernView) return;
                using (var pen = new Pen(Theme.Divider)) e.Graphics.DrawLine(pen, 0, p.Height - 1, p.Width, p.Height - 1);
            };
            p.Name = "outputRow" + n;

            r.Device.DropDown += (s, e) => RefreshDevices();
            r.Device.SelectionChangeCommitted += (s, e) => OutputDeviceSelected(r);
            r.Name.Leave += (s, e) => OutputNameChanged(r);
            r.Name.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; OutputNameChanged(r); } };
            r.Volume.ValueChanged += (s, e) => OutputVolumeChanged(r);
            r.Mute.CheckedChanged += (s, e) => OutputVolumeChanged(r);
            r.Trim.ValueChanged += (s, e) => OutputTrimChanged(r);
            r.Enabled.CheckedChanged += (s, e) => OutputEnabledChanged(r);
            r.Remove.Click += (s, e) => RemoveOutput(r);

            outputs.Add(r);
            AlignRowLabels();
            outputsPanel.Controls.Add(p);
            return r;
        }

        /// <summary>A line of controls that does not wrap.</summary>
        static FlowLayoutPanel MakeLine(params Control[] cs)
        {
            var f = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty, Anchor = AnchorStyles.Left };
            foreach (var c in cs) if (c != null) f.Controls.Add(c);
            return f;
        }

        void FitRow(OutputRow r)
        {
            int w = Math.Max(Dp(160), outputsPanel.ClientSize.Width - Dp(8));
            if (r.State.MaximumSize.Width != w) r.State.MaximumSize = new Size(w, 0);
        }

        void Note(string text)
        {
            lblOutputsNote.Text = text;
            lblOutputsNote.Visible = text.Length > 0;
            outputsNoteUntilMs = NowMs + 8000;
            if (text.Length > 0) Log(text);
        }

        static string ResolveId(string id) => id ?? WasapiDevices.DefaultRenderId() ?? "";

        OutputRow DeviceTakenBy(OutputRow except, string id)
        {
            string res = ResolveId(id);
            foreach (var o in outputs)
                if (o != except && ResolveId(o.DeviceId) == res) return o;
            return null;
        }

        void AddOutput()
        {
            if (loading) return;
            if (outputs.Count >= MaxOutputs) { Note(L.T("out.noMore", MaxOutputs)); return; }
            RefreshDevices();
            AudioDeviceInfo pick = null;
            foreach (var d in deviceList)
                if (DeviceTakenBy(null, d.Id) == null) { pick = d; break; }
            if (pick == null) { Note(L.T("out.noFree")); return; }
            AddOutputCore(pick.Id, DefaultName(outputs.Count), pick.ToString());
        }

        /// <summary>A new output on <paramref name="deviceId"/> (null/empty = the default device); the caller has checked the limit and the device.</summary>
        OutputRow AddOutputCore(string deviceId, string name, string deviceText)
        {
            uint id;
            var used = new HashSet<uint>();
            foreach (var o in settings.Outputs) used.Add(o.RoomId);
            do id = Settings.NewRoomId(); while (!used.Add(id));
            var cfg = new OutputSetting { DeviceId = deviceId ?? "", RoomId = id, Name = name };
            settings.Outputs.Add(cfg);
            bool was = loading;
            loading = true;
            OutputRow row;
            try { row = AddRow(cfg); StylePage(row.Panel, modernView); }
            finally { loading = was; }
            FitRow(row);
            SaveSettings();
            Log(L.T("out.addedLog", Quoted(row), deviceText));
            ReconcileOutputs();
            UpdateOutputButtons();
            return row;
        }

        void RemoveOutput(OutputRow r)
        {
            if (loading || r.Key == 0 || outputs.Count <= 1) return;
            StopOutput(r);
            Log(L.T("out.removedLog", Quoted(r)));
            outputs.Remove(r);
            settings.Outputs.Remove(r.Cfg);
            outputsPanel.Controls.Remove(r.Panel);
            r.Panel.Dispose();
            SaveSettings();
            UpdateOutputButtons();
            RefreshWarn();
        }

        void UpdateOutputButtons()
        {
            btnAddOutput.Enabled = outputs.Count < MaxOutputs;
        }

        void OutputDeviceSelected(OutputRow r)
        {
            if (loading) return;
            string id = r.DeviceId;
            var other = DeviceTakenBy(r, id);
            if (other != null)
            {
                Select(r.Device, r.Cfg.DeviceId, true);
                Note(L.T("out.devTaken", Quoted(other)));
                return;
            }
            r.Cfg.DeviceId = id ?? "";
            SaveSettings();
            if (r.Sink != null && !IsLoop(r)) OpenOutput(r, id);
            ReconcileOutputs();
        }

        void OutputNameChanged(OutputRow r)
        {
            if (loading) return;
            string n = r.Name.Text.Trim();
            if (n == r.Cfg.Name) return;
            SaveSettings();
            if (r.Sink != null) r.Sink.Name = NameOf(r);
        }

        void OutputVolumeChanged(OutputRow r)
        {
            r.Percent.Text = r.Volume.Value + " %";
            if (loading || roomsSyncing) return;
            r.UserAtMs = NowMs;
            r.Sink?.SetVolume(r.Volume.Value * 10, r.Mute.Checked);
            SaveSettings(soon: true);
        }

        void OutputTrimChanged(OutputRow r)
        {
            if (loading || roomsSyncing) return;
            r.UserAtMs = NowMs;
            if (r.Sink != null) r.Sink.TrimMs = (int)r.Trim.Value;
            SaveSettings(soon: true);
        }

        void OutputEnabledChanged(OutputRow r)
        {
            if (loading) return;
            SaveSettings();
            ReconcileOutputs();
        }

        /// <summary>The settings of the outputs follow their controls.</summary>
        void SyncOutputSettings()
        {
            foreach (var r in outputs)
            {
                var c = r.Cfg;
                c.DeviceId = r.DeviceId ?? "";
                c.Name = r.Name.Text.Trim();
                c.Volume = r.Volume.Value;
                c.Muted = r.Mute.Checked;
                c.TrimMs = (int)r.Trim.Value;
                c.Enabled = r.Enabled.Checked;
            }
        }

        // ---- running ------------------------------------------------------------------------------------------

        /// <summary>Capture and output are the same device: the delayed sound would feed back into the stream.</summary>
        bool IsLoop(OutputRow r)
        {
            if (source == null || settings.CaptureMode == "process") return false;
            string def = openedDefaultId ?? WasapiDevices.DefaultRenderId();
            return (SelectedId(cmbCapture) ?? def) == (r.DeviceId ?? def);
        }

        /// <summary>Starts and stops single outputs to match the wishes; the others are not touched.</summary>
        void ReconcileOutputs()
        {
            if (loading) return;
            foreach (var r in outputs.ToArray())
            {
                bool loop = sinkActive && r.Cfg.Enabled && IsLoop(r);
                r.Looped = loop;
                bool want = sinkActive && r.Enabled.Checked && !loop;
                if (want && r.Sink == null) StartOutput(r);
                else if (!want && r.Sink != null) StopOutput(r);
            }
            RefreshWarn();
        }

        void RefreshWarn()
        {
            var lines = new List<string>();
            foreach (var r in outputs)
                if (r.Looped)
                    lines.Add(L.T("out.loopWarn", Quoted(r)));
            string t = string.Join("\r\n", lines);
            if (lblWarn.Text != t) lblWarn.Text = t;
        }

        IPAddress ManualIp(bool log)
        {
            string ip = txtSource.Text.Trim();
            if (ip.Length == 0) return null;
            if (IPAddress.TryParse(ip, out var manual)) return manual;
            if (log) LogError(L.T("ip.invalid", ip));
            return null;
        }

        void StartOutput(OutputRow r)
        {
            SinkNode s = null;
            try
            {
                var render = NewRender(r, r.DeviceId);
                r.Render = render;
                r.TryRender = r.Failing ? render : null;
                r.TryStartMs = NowMs;
                if (source != null) s = SinkNode.Local(render);
                else
                {
                    s = SinkNode.Network(render, ManualIp(false));
                    s.Group = netGroup;
                    s.GroupKey = settings.GroupKey;
                    var hints = new List<IPAddress>();
                    var manual = ManualIp(false);
                    if (manual != null) hints.Add(manual);
                    if (IPAddress.TryParse(settings.LastSourceIp, out var last)) hints.Add(last);
                    if (hints.Count > 0) s.SetSourceHints(hints);
                }
                r.Sink = s;
                s.Log += m => { if (!(r.Failing && m.StartsWith(L.T("sink.outPrefix"), StringComparison.Ordinal))) Log((outputs.Count > 1 ? "[" + NameOf(r) + "] " : "") + m); };
                SetupSinkRoom(r, s);
                if (source != null) source.AttachLocal(s);
                s.Start();
                Log(L.T("out.recvLog", Quoted(r), L.T(s.IsLocal ? "out.directLog" : "out.searching")));
            }
            catch (Exception ex)
            {
                LogError(L.T("out.startFail", Quoted(r), ex.Message));
                r.Sink = null;
                r.Render = null;
                if (s != null) { try { source?.DetachLocal(s); s.Dispose(); } catch (Exception) { } }
            }
        }

        void StopOutput(OutputRow r)
        {
            var s = r.Sink;
            r.Sink = null;
            r.Render = null;
            r.TryRender = null;
            r.Failing = false;
            r.Attempt = 0;
            if (s == null) return;
            try
            {
                if (s.IsLocal) source?.DetachLocal(s);
                s.Dispose();
            }
            catch (Exception ex) { AppLog.Write("StopOutput: " + ex); }
        }

        void StopAllOutputs()
        {
            foreach (var r in outputs) StopOutput(r);
            sinkActive = false;
        }

        SinkNode NetSink()
        {
            foreach (var r in outputs) if (r.Sink != null && !r.Sink.IsLocal) return r.Sink;
            return null;
        }

        SinkNode AnySink()
        {
            foreach (var r in outputs) if (r.Sink != null) return r.Sink;
            return null;
        }

        /// <summary>The sink that sees the group: a local one, or a network one that has found the source.</summary>
        SinkNode GroupSink()
        {
            foreach (var r in outputs) if (r.Sink != null && (r.Sink.IsLocal || r.Sink.Source != null)) return r.Sink;
            return null;
        }

        bool AnySinkRunning => AnySink() != null;

        // ---- the room of each output ---------------------------------------------------------------------------

        void SetupSinkRoom(OutputRow r, SinkNode s)
        {
            s.RoomId = r.Cfg.RoomId;
            s.Name = NameOf(r);
            s.SetVolume(r.Volume.Value * 10, r.Mute.Checked);
            s.TrimMs = (int)r.Trim.Value;
            s.RoomChanged += (permille, muted, trim) => PostUi(() => { if (r.Sink == s) SyncOwnRoom(r); });
            s.SourceFound += (ep, origin) => PostUi(() => SourceFoundAt(r, s, ep, origin));
        }

        /// <summary>
        /// The room of an output is held by its sink; whoever changed it (this page, the list of rooms, another PC), the
        /// controls of the page "Приём" and settings.ini follow. A control the user holds is left alone.
        /// </summary>
        void SyncOwnRoom(OutputRow r)
        {
            var s = r.Sink;
            if (s == null || loading) return;
            if (r.Volume.Capture || r.Trim.ContainsFocus || NowMs - r.UserAtMs < 700) return;
            int pm = s.VolumePermille, trim = s.TrimMs;
            bool muted = s.Muted;
            int v = Math.Max(0, Math.Min(100, (pm + 5) / 10));
            roomsSyncing = true;
            try
            {
                if (r.Volume.Value != v) r.Volume.Value = v;
                if (r.Mute.Checked != muted) r.Mute.Checked = muted;
                int t = Math.Max(-OutputSetting.MaxTrim, Math.Min(OutputSetting.MaxTrim, trim));
                if (r.Trim.Value != t) r.Trim.Value = t;
            }
            finally { roomsSyncing = false; }
            r.Percent.Text = r.Volume.Value + " %";
            var c = r.Cfg;
            if (c.Volume != v || c.Muted != muted || c.TrimMs != trim)
            {
                c.Volume = v; c.Muted = muted; c.TrimMs = trim;
                settings.SaveSoon();
            }
        }

        /// <summary>Four times a second: the state line, the level and the values of every output.</summary>
        void UpdateOutputs()
        {
            if (outputsNoteUntilMs != 0 && NowMs > outputsNoteUntilMs) { outputsNoteUntilMs = 0; lblOutputsNote.Text = ""; lblOutputsNote.Visible = false; }
            foreach (var r in outputs)
            {
                SyncOwnRoom(r);
                var s = r.Sink;
                r.Meter.SetLevelDb(s != null ? s.LevelDb : -90);
                string t = OutputState(r);
                if (r.State.Text != t) r.State.Text = t;
            }
        }

        string OutputState(OutputRow r)
        {
            if (!r.Enabled.Checked) return L.T("out.st.off");
            if (r.Looped) return L.T("out.st.loop");
            var s = r.Sink;
            if (s == null) return L.T(chkSink.Checked ? "out.st.starting" : "out.st.recvOff");
            if (r.Failing) return L.T(DeviceAvailable(r.DeviceId) ? "out.st.opening" : "out.st.waitDev");
            string st = s.Playout.Playing ? L.T("stat.playing") : s.IsLocal ? L.T("out.st.waitSound") : s.Source == null ? L.T("out.st.waitSource") : L.T("out.st.waitSound");
            if (s.IsLocal) st += L.T("out.st.thisPc");
            return st;
        }

        // ---- the rooms list: own outputs ------------------------------------------------------------------------

        OutputRow RowOfRoom(uint roomId)
        {
            foreach (var r in outputs) if (r.Cfg.RoomId == roomId) return r;
            return null;
        }
    }
}
