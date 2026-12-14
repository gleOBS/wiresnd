using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using WireSnd.Core.Audio;
using WireSnd.Core.HomeCinema;
using WireSnd.Core.Localization;
using WireSnd.Platform.Windows;

namespace WireSnd.App.WinForms
{
    /// <summary>
    /// Minimal Home Cinema window (§24 stage 6): source, one output device per profile device, preset, start/stop,
    /// volume, mute, profile load/save. The profile lives in %AppData%\WireSnd\homecinema.json.
    /// Not verified on a device yet.
    /// </summary>
    sealed class HomeCinemaForm : Form
    {
        static string ProfilePath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WireSnd", "homecinema.json");

        readonly Func<bool> multiroomBusy;
        HomeCinemaProfile profile;
        HomeCinemaRuntime runtime;
        readonly ComboBox cmbCapture = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 320 };
        readonly List<ComboBox> cmbOutputs = new List<ComboBox>();
        readonly List<Label> lblOutputs = new List<Label>();
        readonly ComboBox cmbPreset = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 320 };
        readonly Button btnStart = new Button { AutoSize = true };
        readonly TrackBar trkVolume = new TrackBar { Minimum = -60, Maximum = 0, TickFrequency = 6, Width = 320, Value = -20 };
        readonly CheckBox chkMute = new CheckBox { AutoSize = true };
        readonly Button btnTest = new Button { AutoSize = true }, btnNext = new Button { AutoSize = true, Enabled = false };
        readonly Label lblTest = new Label { AutoSize = true };
        readonly Timer testTimer = new Timer { Interval = 200 };
        readonly Button btnLoad = new Button { AutoSize = true }, btnSave = new Button { AutoSize = true };
        readonly Label lblCapture = new Label { AutoSize = true }, lblPreset = new Label { AutoSize = true }, lblVolume = new Label { AutoSize = true };
        readonly Label lblNote = new Label { AutoSize = true, ForeColor = Ui.Theme.Warn, MaximumSize = new Size(560, 0) };
        readonly TextBox txtStatus = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Width = 560, Height = 120 };
        readonly FlowLayoutPanel outputsPanel = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };

        public bool Running => runtime != null;

        public HomeCinemaForm(Func<bool> multiroomBusy)
        {
            this.multiroomBusy = multiroomBusy ?? (() => false);
            Font = SystemFonts.MessageBoxFont;
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(12);
            Icon = AppIcon.Window;

            var root = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Dock = DockStyle.Fill };
            var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false };
            buttons.Controls.AddRange(new Control[] { btnStart, btnLoad, btnSave });
            var vol = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false };
            vol.Controls.AddRange(new Control[] { trkVolume, chkMute });
            var testRow = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false };
            testRow.Controls.AddRange(new Control[] { btnTest, btnNext, lblTest });
            root.Controls.AddRange(new Control[]
            {
                lblNote, lblCapture, cmbCapture, outputsPanel, lblPreset, cmbPreset, lblVolume, vol, buttons, testRow, txtStatus,
            });
            Controls.Add(root);

            btnStart.Click += (s, e) => { if (Running) StopRuntime(L.T("hc.stopped")); else StartRuntime(); };
            trkVolume.ValueChanged += (s, e) => runtime?.Engine.SetVolumeDb(trkVolume.Value);
            chkMute.CheckedChanged += (s, e) => runtime?.Engine.SetMute(chkMute.Checked);
            cmbPreset.SelectionChangeCommitted += (s, e) => ChangePreset();
            btnLoad.Click += (s, e) => LoadFromFile();
            btnTest.Click += (s, e) => ToggleTest();
            btnNext.Click += (s, e) => runtime?.Test?.Next();
            testTimer.Tick += (s, e) => ShowTest();
            btnSave.Click += (s, e) => SaveToFile();
            FormClosing += (s, e) => { if (Running) { e.Cancel = e.CloseReason == CloseReason.UserClosing; Hide(); } };

            profile = LoadSaved(out string loadNote) ?? DefaultProfiles.OwnerSetup();
            BuildDeviceControls();
            foreach (var p in FactoryPresets.All()) cmbPreset.Items.Add(new PresetItem(p));
            SelectPreset();
            ApplyTexts();
            if (loadNote != null) Status(loadNote);
        }

        sealed class PresetItem
        {
            public readonly SoundPreset Preset;
            public PresetItem(SoundPreset p) { Preset = p; }
            public override string ToString() => string.IsNullOrEmpty(Preset.Name) ? Preset.Id : Preset.Name;
        }

        public void ApplyTexts()
        {
            Text = L.T("hc.title");
            lblNote.Text = L.T("hc.notVerified");
            lblCapture.Text = L.T("hc.capture");
            lblPreset.Text = L.T("hc.preset");
            lblVolume.Text = L.T("hc.volume");
            chkMute.Text = L.T("hc.mute");
            btnStart.Text = L.T(Running ? "hc.stop" : "hc.start");
            btnLoad.Text = L.T("hc.load");
            btnTest.Text = L.T(runtime?.Test != null ? "hc.testStop" : "hc.testStart");
            btnNext.Text = L.T("hc.testNext");
            btnSave.Text = L.T("hc.save");
            for (int i = 0; i < lblOutputs.Count; i++)
                lblOutputs[i].Text = L.T("hc.output", profile.Hardware.Devices[i].Name, profile.Hardware.Devices[i].Channels);
        }

        void BuildDeviceControls()
        {
            List<AudioDeviceInfo> devices;
            try { devices = WasapiDevices.RenderDevices(); }
            catch (Exception e) { devices = new List<AudioDeviceInfo>(); Status(L.T("hc.failed", e.Message)); }
            Fill(cmbCapture, devices, profile.Hardware.CaptureEndpointId);
            outputsPanel.Controls.Clear();
            cmbOutputs.Clear();
            lblOutputs.Clear();
            foreach (var d in profile.Hardware.Devices)
            {
                var lbl = new Label { AutoSize = true };
                var cmb = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 320 };
                Fill(cmb, devices, d.EndpointId);
                lblOutputs.Add(lbl);
                cmbOutputs.Add(cmb);
                outputsPanel.Controls.Add(lbl);
                outputsPanel.Controls.Add(cmb);
            }
        }

        static void Fill(ComboBox cmb, List<AudioDeviceInfo> devices, string selectedId)
        {
            cmb.Items.Clear();
            foreach (var d in devices) cmb.Items.Add(d);
            cmb.SelectedItem = devices.FirstOrDefault(d => d.Id == selectedId);
        }

        void SelectPreset()
        {
            foreach (PresetItem p in cmbPreset.Items)
                if (p.Preset.Id == profile.Sound?.Id) { cmbPreset.SelectedItem = p; return; }
            if (cmbPreset.Items.Count > 0) cmbPreset.SelectedIndex = 0;
        }

        void ChangePreset()
        {
            if (!(cmbPreset.SelectedItem is PresetItem item)) return;
            profile.Sound = item.Preset.Clone();
            Save();
            if (Running) { StopRuntime(null); StartRuntime(); }   // the engine takes the preset when it is made
        }

        void StartRuntime()
        {
            if (multiroomBusy()) { Status(L.T("hc.multiroomBusy")); return; }
            var capture = cmbCapture.SelectedItem as AudioDeviceInfo;
            var outs = cmbOutputs.Select(c => c.SelectedItem as AudioDeviceInfo).ToList();
            if (capture == null || outs.Any(o => o == null)) { Status(L.T("hc.noDevice")); return; }
            if (outs.Any(o => o.Id == capture.Id)) { Status(L.T("hc.loopback")); return; }
            if (outs.Select(o => o.Id).Distinct().Count() != outs.Count) { Status(L.T("hc.sameOutput")); return; }
            profile.Hardware.CaptureEndpointId = capture.Id;
            for (int i = 0; i < outs.Count; i++) profile.Hardware.Devices[i].EndpointId = outs[i].Id;
            Save();

            var made = new List<IMultichannelOutput>();
            IAudioCapture cap = null;
            try
            {
                foreach (var o in outs) made.Add(new WasapiMultichannelRender(o.Id));
                cap = new WasapiLoopbackCapture(capture.Id);
                runtime = new HomeCinemaRuntime(profile, cap, made);
                runtime.Failed += e => BeginInvokeSafe(() => StopRuntime(L.T("hc.failed", e.Message)));
                runtime.Engine.SetVolumeDb(trkVolume.Value);
                runtime.Engine.SetMute(chkMute.Checked);
                runtime.Start();
            }
            catch (Exception e)
            {
                if (runtime != null) runtime.Dispose();
                else { cap?.Dispose(); foreach (var m in made) m.Dispose(); }
                runtime = null;
                Status(L.T("hc.failed", e.Message));
                ApplyTexts();
                return;
            }
            var lines = new List<string> { L.T("hc.running", Math.Round(made[0].ReportedLatencyMs + 2 * 30)) };
            lines.AddRange(runtime.Engine.Warnings);
            Status(string.Join(Environment.NewLine, lines));
            AppLog.Write("Home Cinema started: " + string.Join(", ", made.Select(m => m.DeviceId + " " + m.Channels + "ch " + m.SampleRate + "Hz")));
            ApplyTexts();
        }

        /// <summary>Pink-noise bursts at −20 dBFS, one channel at a time, to check which speaker is which (§19).</summary>
        void ToggleTest()
        {
            if (!Running) { Status(L.T("hc.testNeedsRun")); return; }
            if (runtime.Test != null) { runtime.Test = null; }
            else runtime.Test = new ChannelTest(profile.Hardware, 48000);
            ShowTest();
            ApplyTexts();
        }

        void ShowTest()
        {
            var t = runtime?.Test;
            if (t != null && t.Done) { runtime.Test = null; t = null; ApplyTexts(); }
            testTimer.Enabled = t != null;
            btnNext.Enabled = t != null;
            if (t == null) { lblTest.Text = ""; return; }
            var (d, c) = t.Current;
            var dev = profile.Hardware.Devices[d];
            string chName = c < dev.ChannelNames.Count ? dev.ChannelNames[c] : (c + 1).ToString();
            lblTest.Text = L.T("hc.testNow", dev.Name, chName);
        }

        void StopRuntime(string message)
        {
            var r = runtime;
            runtime = null;
            if (r != null)
            {
                try { r.Dispose(); } catch (Exception e) { AppLog.Write("Home Cinema stop: " + e.Message); }
                AppLog.Write("Home Cinema stopped" + (message != null ? ": " + message : ""));
            }
            if (message != null) Status(message);
            ShowTest();
            ApplyTexts();
        }

        /// <summary>Called by the main window when it closes for real.</summary>
        public void Shutdown() => StopRuntime(null);

        void BeginInvokeSafe(Action a)
        {
            if (IsDisposed) return;
            try { BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        void Status(string text) => txtStatus.Text = text;

        static HomeCinemaProfile LoadSaved(out string note)
        {
            note = null;
            try
            {
                if (!File.Exists(ProfilePath)) return null;
                var r = ProfileJson.Read(File.ReadAllText(ProfilePath));
                if (r.Profile == null) { note = L.T("hc.importErrors", string.Join(Environment.NewLine, r.Errors)); return null; }
                if (r.Warnings.Count > 0) note = string.Join(Environment.NewLine, r.Warnings);
                return r.Profile;
            }
            catch (Exception e) { note = L.T("hc.failed", e.Message); return null; }
        }

        void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ProfilePath));
                File.WriteAllText(ProfilePath, ProfileJson.Write(profile));
            }
            catch (Exception e) { Status(L.T("hc.failed", e.Message)); }
        }

        void LoadFromFile()
        {
            if (Running) StopRuntime(null);
            using (var dlg = new OpenFileDialog { Filter = "JSON (*.json)|*.json" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                ProfileImport r;
                try { r = ProfileJson.Read(File.ReadAllText(dlg.FileName)); }
                catch (Exception e) { Status(L.T("hc.failed", e.Message)); return; }
                if (r.Profile == null) { Status(L.T("hc.importErrors", string.Join(Environment.NewLine, r.Errors))); return; }
                profile = r.Profile;
                BuildDeviceControls();
                SelectPreset();
                ApplyTexts();
                Save();
                Status(string.Join(Environment.NewLine, r.Warnings));
            }
        }

        void SaveToFile()
        {
            using (var dlg = new SaveFileDialog { Filter = "JSON (*.json)|*.json", FileName = "homecinema.json" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                try { File.WriteAllText(dlg.FileName, ProfileJson.Write(profile)); }
                catch (Exception e) { Status(L.T("hc.failed", e.Message)); }
            }
        }
    }
}
