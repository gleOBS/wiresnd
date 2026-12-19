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
        readonly List<NumericUpDown> numLatency = new List<NumericUpDown>();
        readonly List<Label> lblLatency = new List<Label>();
        readonly Button btnProbe = new Button { AutoSize = true }, btnRouter = new Button { AutoSize = true };
        RouterForm router;
        readonly ComboBox cmbPreset = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 320 };
        readonly CheckBox chkAllPresets = new CheckBox { AutoSize = true };
        readonly Button btnStart = new Button { AutoSize = true };
        readonly TrackBar trkVolume = new TrackBar { Minimum = -60, Maximum = 0, TickFrequency = 6, Width = 320, Value = -20 };
        readonly CheckBox chkMute = new CheckBox { AutoSize = true };
        readonly Button btnTest = new Button { AutoSize = true }, btnNext = new Button { AutoSize = true, Enabled = false };
        readonly Label lblTest = new Label { AutoSize = true };
        readonly Label lblMic = new Label { AutoSize = true };
        readonly ComboBox cmbMic = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 320 };
        readonly Button btnMeasure = new Button { AutoSize = true };
        readonly Timer measureTimer = new Timer { Interval = 250 };
        LatencyCalibration calibration;
        IAudioCapture micCapture;
        DateTime measureDoneAt;
        bool settingLatency;
        readonly Timer testTimer = new Timer { Interval = 200 };
        readonly Button btnLoad = new Button { AutoSize = true }, btnSave = new Button { AutoSize = true };
        readonly Label lblCapture = new Label { AutoSize = true }, lblPreset = new Label { AutoSize = true }, lblVolume = new Label { AutoSize = true };
        readonly Label lblNote = new Label { AutoSize = true, ForeColor = Ui.Theme.Warn, MaximumSize = new Size(560, 0) };
        readonly TextBox txtStatus = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Width = 560, Height = 120 };
        readonly FlowLayoutPanel outputsPanel = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };

        /// <summary>After a running cinema lost a device (format changed, screen with HDMI audio off): tries to start again until
        /// it works or the user stops it.</summary>
        readonly Timer retryTimer = new Timer { Interval = 2000 };
        bool waitingForDevice, opened;

        public bool Running => runtime != null;
        /// <summary>Running, or waiting for a lost device to come back.</summary>
        public bool Active => Running || waitingForDevice;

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
            buttons.Controls.AddRange(new Control[] { btnStart, btnRouter, btnLoad, btnSave, btnProbe });
            var vol = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false };
            vol.Controls.AddRange(new Control[] { trkVolume, chkMute });
            var testRow = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false };
            testRow.Controls.AddRange(new Control[] { btnTest, btnNext, lblTest });
            var micRow = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false };
            micRow.Controls.AddRange(new Control[] { cmbMic, btnMeasure });
            root.Controls.AddRange(new Control[]
            {
                lblNote, lblCapture, cmbCapture, outputsPanel, lblPreset, cmbPreset, lblVolume, vol, buttons, testRow, lblMic, micRow, txtStatus,
            });
            Controls.Add(root);
            var presetRow = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false };
            int at = root.Controls.GetChildIndex(cmbPreset);
            presetRow.Controls.AddRange(new Control[] { cmbPreset, chkAllPresets });
            root.Controls.Add(presetRow);
            root.Controls.SetChildIndex(presetRow, at);

            btnStart.Click += (s, e) => { if (Active) StopRuntime(L.T("hc.stopped")); else StartRuntime(); };
            retryTimer.Tick += (s, e) => Retry();
            trkVolume.ValueChanged += (s, e) => runtime?.Engine.SetVolumeDb(trkVolume.Value);
            chkMute.CheckedChanged += (s, e) => runtime?.Engine.SetMute(chkMute.Checked);
            cmbPreset.SelectionChangeCommitted += (s, e) => ChangePreset();
            btnLoad.Click += (s, e) => LoadFromFile();
            btnTest.Click += (s, e) => ToggleTest();
            btnProbe.Click += (s, e) => Probe();
            btnRouter.Click += (s, e) => ShowRouter();
            btnMeasure.Click += (s, e) => StartMeasurement();
            measureTimer.Tick += (s, e) => PollMeasurement();
            btnNext.Click += (s, e) => (runtime?.Test as ChannelTest)?.Next();
            testTimer.Tick += (s, e) => ShowTest();
            btnSave.Click += (s, e) => SaveToFile();
            FormClosing += (s, e) => { if (Active) { e.Cancel = e.CloseReason == CloseReason.UserClosing; Hide(); } };

            profile = LoadSaved(out string loadNote) ?? DefaultProfiles.OwnerSetup();
            BuildDeviceControls();
            SelectPreset();
            chkAllPresets.CheckedChanged += (s, e) => FillPresets();
            ApplyTexts();
            if (loadNote != null) Status(loadNote);
        }

        sealed class PresetItem
        {
            public readonly SoundPreset Preset;
            public PresetItem(SoundPreset p) { Preset = p; }
            public override string ToString()
            {
                switch (Preset.Id)
                {
                    case FactoryPresets.Universal: return L.T("hc.preset.universal");
                    case "night": return L.T("hc.preset.night");
                    case FactoryPresets.StereoAll: return L.T("hc.preset.stereo-all");
                    default: return string.IsNullOrEmpty(Preset.Name) ? Preset.Id : Preset.Name;
                }
            }
        }

        public void ApplyTexts()
        {
            Text = L.T("hc.title");
            lblNote.Text = L.T("hc.notVerified");
            lblCapture.Text = L.T("hc.capture");
            lblPreset.Text = L.T("hc.preset");
            chkAllPresets.Text = L.T("hc.presetAll");
            FillPresets();   // the names are in the language of the window
            lblVolume.Text = L.T("hc.volume");
            chkMute.Text = L.T("hc.mute");
            btnStart.Text = L.T(Active ? "hc.stop" : "hc.start");
            btnLoad.Text = L.T("hc.load");
            btnTest.Text = L.T(runtime?.Test is ChannelTest ? "hc.testStop" : "hc.testStart");
            btnNext.Text = L.T("hc.testNext");
            btnSave.Text = L.T("hc.save");
            btnProbe.Text = L.T("hc.probe");
            btnRouter.Text = L.T("hc.router.open");
            lblMic.Text = L.T("hc.mic");
            btnMeasure.Text = L.T("hc.measure");
            if (router != null && !router.IsDisposed) router.ApplyTexts();
            foreach (var l in lblLatency) l.Text = L.T("hc.latency");
            for (int i = 0; i < lblOutputs.Count; i++)
                lblOutputs[i].Text = L.T("hc.output", profile.Hardware.Devices[i].Name, profile.Hardware.Devices[i].Channels);
        }

        void BuildDeviceControls()
        {
            List<AudioDeviceInfo> devices;
            try { devices = WasapiDevices.RenderDevices(); }
            catch (Exception e) { devices = new List<AudioDeviceInfo>(); Status(L.T("hc.failed", e.Message)); }
            Fill(cmbCapture, devices, profile.Hardware.CaptureEndpointId);
            try
            {
                var mics = WasapiDevices.CaptureDevices();
                Fill(cmbMic, mics, mics.FirstOrDefault(m => m.IsDefault)?.Id);
            }
            catch (Exception e) { Status(L.T("hc.failed", e.Message)); }
            outputsPanel.Controls.Clear();
            cmbOutputs.Clear();
            lblOutputs.Clear();
            numLatency.Clear();
            lblLatency.Clear();
            foreach (var d in profile.Hardware.Devices)
            {
                var lbl = new Label { AutoSize = true };
                var cmb = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 320 };
                Fill(cmb, devices, d.EndpointId);
                // the device's own delay (TV processing, Bluetooth…): the engine delays the other devices to match it
                var num = new NumericUpDown { Minimum = 0, Maximum = 500, DecimalPlaces = 0, Width = 70,
                    Value = (decimal)Math.Max(0, Math.Min(500, d.LatencyMs)) };
                var dev = d;
                num.ValueChanged += (s, e) => ChangeLatency(dev, (double)num.Value);
                var latLbl = new Label { AutoSize = true, Anchor = AnchorStyles.Left };
                var row = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false };
                row.Controls.AddRange(new Control[] { cmb, latLbl, num });
                lblOutputs.Add(lbl);
                cmbOutputs.Add(cmb);
                numLatency.Add(num);
                lblLatency.Add(latLbl);
                outputsPanel.Controls.Add(lbl);
                outputsPanel.Controls.Add(row);
            }
        }

        static void Fill(ComboBox cmb, List<AudioDeviceInfo> devices, string selectedId)
        {
            cmb.Items.Clear();
            foreach (var d in devices) cmb.Items.Add(d);
            cmb.SelectedItem = devices.FirstOrDefault(d => d.Id == selectedId);
        }

        /// <summary>Three presets by default; the special ones only on request, or when the profile uses one.</summary>
        void FillPresets()
        {
            cmbPreset.BeginUpdate();
            cmbPreset.Items.Clear();
            foreach (var p in FactoryPresets.All())
                if (chkAllPresets.Checked || FactoryPresets.Basic.Contains(p.Id)) cmbPreset.Items.Add(new PresetItem(p));
            cmbPreset.EndUpdate();
            foreach (PresetItem p in cmbPreset.Items)
                if (p.Preset.Id == profile.Sound?.Id) { cmbPreset.SelectedItem = p; return; }
        }

        /// <summary>Shows the preset of the profile (the window just opened or a profile was loaded).</summary>
        void SelectPreset()
        {
            if (profile.Sound == null) profile.Sound = FactoryPresets.Get(FactoryPresets.Universal);
            string now = FactoryPresets.ReplacementFor(profile.Sound.Id);
            if (now != null) profile.Sound = FactoryPresets.Get(now);
            if (!FactoryPresets.Basic.Contains(profile.Sound.Id) && FactoryPresets.Get(profile.Sound.Id) != null) chkAllPresets.Checked = true;
            FillPresets();
        }

        void ChangePreset()
        {
            if (!(cmbPreset.SelectedItem is PresetItem item)) return;
            profile.Sound = item.Preset.Clone();
            Save();
            if (Running) { StopRuntime(null); StartRuntime(); }   // the engine takes the preset when it is made
        }

        /// <summary>The engine aligns devices when it is made, so a running runtime is restarted (as for a preset).</summary>
        void ChangeLatency(OutputDevice d, double ms)
        {
            if (settingLatency) return;
            if (Math.Abs(d.LatencyMs - ms) < 0.5) return;
            d.LatencyMs = ms;
            Save();
            if (Running) { StopRuntime(null); StartRuntime(); }
        }

        /// <summary>What Windows reports for each chosen output (§5), also copied to the clipboard for HARDWARE-TESTS.md.</summary>
        void Probe()
        {
            var lines = new List<string>();
            foreach (var c in cmbOutputs)
            {
                if (!(c.SelectedItem is AudioDeviceInfo d)) continue;
                try { lines.Add(WasapiFormatProbe.Probe(d.Id).ToString()); }
                catch (Exception e) { lines.Add(d.Name + ": " + e.Message); }
            }
            if (lines.Count == 0) { Status(L.T("hc.noDevice")); return; }
            string text = string.Join(Environment.NewLine + Environment.NewLine, lines);
            Status(text);
            try { Clipboard.SetText(text); } catch (Exception) { }
            AppLog.Write("Home Cinema format probe:" + Environment.NewLine + text);
        }

        void ShowRouter()
        {
            if (router == null || router.IsDisposed) router = new RouterForm(profile, ApplyRouting);
            router.Show(this);
            router.Activate();
        }

        /// <summary>The router editor checked the graph; a running engine takes it with a crossfade, no restart.</summary>
        string ApplyRouting(RouteGraph g, BassManagementSettings bass)
        {
            profile.Routing = g;
            profile.Bass = bass;
            Save();
            if (!Running) return null;
            try { runtime.Engine.UpdateRouting(g, bass); return null; }
            catch (Exception e) { return L.T("hc.failed", e.Message); }
        }

        /// <summary>
        /// Plays a sweep on the first channel of each device in turn while the chosen microphone records, then sets every
        /// device delay from where the sweeps were heard (LatencyCalibration). Nothing changes unless every device was heard.
        /// </summary>
        void StartMeasurement()
        {
            if (!Running) { Status(L.T("hc.measureNeedsRun")); return; }
            if (calibration != null) return;
            if (!(cmbMic.SelectedItem is AudioDeviceInfo mic)) { Status(L.T("hc.noDevice")); return; }
            try
            {
                var cal = new LatencyCalibration(profile.Hardware, 48000, runtime.BridgeLatencyMs);
                var cap = new WasapiLoopbackCapture(mic.Id, false);
                cap.Data += (b, f, t, fl) => { if (f > 0) cal.Record(b, f, 2); };
                cap.Failed += e => BeginInvokeSafe(() => EndMeasurement(L.T("hc.failed", e.Message)));
                calibration = cal;
                micCapture = cap;
                cap.Start();
                measureDoneAt = DateTime.MinValue;
                measureTimer.Start();
                btnMeasure.Enabled = false;
                Status(L.T("hc.measuring"));
            }
            catch (Exception e) { EndMeasurement(L.T("hc.failed", e.Message)); }
        }

        void PollMeasurement()
        {
            var cal = calibration;
            if (cal == null || !Running) { EndMeasurement(null); return; }
            // the microphone runs a moment before the sweeps start, so that the first one is recorded whole
            if (runtime.Test == null && cal.RecordedFrames > 0 && measureDoneAt == DateTime.MinValue && !cal.Done) { runtime.Test = cal; return; }
            if (!cal.Done) return;
            if (measureDoneAt == DateTime.MinValue) { measureDoneAt = DateTime.UtcNow; return; }
            if (DateTime.UtcNow - measureDoneAt < TimeSpan.FromSeconds(1)) return;   // the slowest device's tail
            runtime.Test = null;
            List<DeviceLatencyResult> results;
            try { results = cal.Analyze(); }
            catch (Exception e) { EndMeasurement(L.T("hc.failed", e.Message)); return; }
            var lines = new List<string>();
            foreach (var r in results)
            {
                string name = profile.Hardware.Devices[r.Device].Name;
                lines.Add(r.Heard ? L.T("hc.measured", name, r.LatencyMs, Math.Round(r.Confidence, 1)) : L.T("hc.notHeard", name));
            }
            if (results.All(r => r.Heard))
            {
                settingLatency = true;
                try
                {
                    foreach (var r in results)
                    {
                        profile.Hardware.Devices[r.Device].LatencyMs = r.LatencyMs;
                        if (r.Device < numLatency.Count) numLatency[r.Device].Value = (decimal)Math.Max(0, Math.Min(500, r.LatencyMs));
                    }
                }
                finally { settingLatency = false; }
                Save();
                lines.Insert(0, L.T("hc.measureApplied"));
            }
            EndMeasurement(string.Join(Environment.NewLine, lines));
            if (results.All(r => r.Heard) && Running) { var keep = txtStatus.Text; StopRuntime(null); StartRuntime(); Status(keep); }
        }

        void EndMeasurement(string message)
        {
            measureTimer.Stop();
            if (runtime != null && runtime.Test is LatencyCalibration) runtime.Test = null;
            var cap = micCapture;
            micCapture = null;
            calibration = null;
            try { cap?.Dispose(); } catch (Exception) { }
            btnMeasure.Enabled = true;
            if (message != null) Status(message);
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
            IMultichannelCapture cap = null;
            try
            {
                foreach (var o in outs) made.Add(new WasapiMultichannelRender(o.Id));
                cap = MakeCapture(capture.Id);
                var rt = runtime = new HomeCinemaRuntime(profile, cap, made);
                opened = false;
                // both devices can fail at once: a late report of the old runtime must not stop the new one
                rt.Failed += e => BeginInvokeSafe(() => { if (runtime == rt) DeviceFailed(L.T("hc.failed", e.Message)); });
                runtime.Engine.SetVolumeDb(trkVolume.Value);
                runtime.Engine.SetMute(chkMute.Checked);
                runtime.Start();
            }
            catch (Exception e)
            {
                if (runtime != null) runtime.Dispose();
                else { cap?.Dispose(); foreach (var m in made) m.Dispose(); }
                runtime = null;
                Status(L.T("hc.failed", e.Message) + (waitingForDevice ? Environment.NewLine + L.T("hc.waitDevice") : ""));
                ApplyTexts();
                return;
            }
            if (made.Any(m => m.SampleRate == 0)) { ApplyTexts(); return; }   // not opened: the reason comes through Failed
            opened = true;
            waitingForDevice = false;
            retryTimer.Stop();
            var lines = new List<string> { L.T("hc.source", runtime.SourceLayout), L.T("hc.running", Math.Round(made[0].ReportedLatencyMs + runtime.BridgeLatencyMs + runtime.Engine.AlignmentDelayMs(0))) };
            for (int d = 0; d < made.Count; d++)
                if (made[d].SampleRate != 0 && made[d].SampleRate != 48000)
                    lines.Add(L.T("hc.converted", profile.Hardware.Devices[d].Name, made[d].SampleRate));
            Status(string.Join(Environment.NewLine, lines));
            if (runtime.Engine.Warnings.Count > 0) AppLog.Write("Home Cinema notes: " + string.Join("; ", runtime.Engine.Warnings));
            AppLog.Write("Home Cinema started: " + string.Join(", ", made.Select(m => m.DeviceId + " " + m.Channels + "ch " + m.SampleRate + "Hz")));
            ApplyTexts();
        }

        /// <summary>A device stopped. If the cinema had been playing, it starts again by itself when the device is back.</summary>
        void DeviceFailed(string message)
        {
            bool wait = opened || waitingForDevice, first = !waitingForDevice;
            StopRuntime(wait ? message + Environment.NewLine + L.T("hc.waitDevice") : message, first);
            if (!wait) return;
            waitingForDevice = true;
            retryTimer.Start();
            ApplyTexts();
        }

        void Retry()
        {
            if (!waitingForDevice || Running) { retryTimer.Stop(); return; }
            if (multiroomBusy()) { StopRuntime(L.T("hc.multiroomBusy")); return; }
            StartRuntime();
        }

        /// <summary>Pink-noise bursts, one channel at a time, to check which speaker is which (§19): at the volume of the
        /// window, but never above −20 dBFS.</summary>
        void ToggleTest()
        {
            if (!Running) { Status(L.T("hc.testNeedsRun")); return; }
            if (runtime.Test != null) { runtime.Test = null; }
            else runtime.Test = new ChannelTest(profile.Hardware, 48000, Math.Min(-20, trkVolume.Value));
            ShowTest();
            ApplyTexts();
        }

        void ShowTest()
        {
            var t = runtime?.Test as ChannelTest;
            if (t != null && t.Done) { runtime.Test = null; t = null; ApplyTexts(); }
            testTimer.Enabled = t != null;
            btnNext.Enabled = t != null;
            if (t == null) { lblTest.Text = ""; return; }
            var (d, c) = t.Current;
            if (d < 0) return; // the last burst may have ended since the timer checked Done
            var dev = profile.Hardware.Devices[d];
            string chName = c < dev.ChannelNames.Count ? dev.ChannelNames[c] : (c + 1).ToString();
            lblTest.Text = L.T("hc.testNow", dev.Name, chName);
        }

        /// <summary>
        /// A source with more than two channels is captured as it is (5.1/7.1 stay 5.1/7.1; the runtime converts its rate
        /// if needed); a stereo or mono source goes through the existing stereo capture.
        /// </summary>
        static IMultichannelCapture MakeCapture(string id)
        {
            if (WasapiMultichannelLoopbackCapture.MixChannels(id) > 2)
                return new WasapiMultichannelLoopbackCapture(id);
            return new StereoCaptureAdapter(new WasapiLoopbackCapture(id));
        }

        void StopRuntime(string message, bool log = true)
        {
            waitingForDevice = false;
            retryTimer.Stop();
            if (calibration != null) EndMeasurement(null);
            var r = runtime;
            runtime = null;
            if (r != null)
            {
                try { r.Dispose(); } catch (Exception e) { AppLog.Write("Home Cinema stop: " + e.Message); }
                if (log) AppLog.Write("Home Cinema stopped" + (message != null ? ": " + message : ""));
            }
            if (message != null) Status(message);
            ShowTest();
            ApplyTexts();
        }

        /// <summary>Called by the main window when it closes for real.</summary>
        public void Shutdown() => StopRuntime(null);

        /// <summary>Stops with a reason shown in the window (Multiroom was turned on).</summary>
        public void Stop(string reason) => StopRuntime(reason);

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
            if (Active) StopRuntime(null);
            using (var dlg = new OpenFileDialog { Filter = "JSON (*.json)|*.json" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                ProfileImport r;
                try { r = ProfileJson.Read(File.ReadAllText(dlg.FileName)); }
                catch (Exception e) { Status(L.T("hc.failed", e.Message)); return; }
                if (r.Profile == null) { Status(L.T("hc.importErrors", string.Join(Environment.NewLine, r.Errors))); return; }
                profile = r.Profile;
                if (router != null && !router.IsDisposed) router.Close();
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
