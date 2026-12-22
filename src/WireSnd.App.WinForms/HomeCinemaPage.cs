using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using System.Threading.Tasks;
using CancellationTokenSource = System.Threading.CancellationTokenSource;
using WireSnd.Core.Audio;
using WireSnd.Core.HomeCinema;
using WireSnd.Core.Localization;
using WireSnd.Platform.Windows;

namespace WireSnd.App.WinForms
{
    sealed partial class HomeCinemaPage : UserControl
    {
        static string ProfilePath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WireSnd", "homecinema.json");

        readonly Control ui;
        readonly Func<bool> multiroomBusy;
        HomeCinemaProfile profile;
        DeviceSelection endpoints;
        sealed class MissingEndpoint
        {
            public override string ToString() => L.T("hc.unavailable");
        }
        HomeCinemaRuntime runtime;
        readonly ComboBox cmbCapture = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 320 };
        readonly List<ComboBox> cmbOutputs = new List<ComboBox>();
        readonly List<Label> lblOutputs = new List<Label>();
        readonly List<NumericUpDown> numLatency = new List<NumericUpDown>();
        readonly List<Label> lblLatency = new List<Label>();
        readonly Button btnProbe = new Button { AutoSize = true }, btnRouter = new Button { AutoSize = true };
        RouterPage router;
        readonly ComboBox cmbPreset = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 320 };
        readonly CheckBox chkAllPresets = new CheckBox { AutoSize = true };
        readonly Button btnStart = new Button { AutoSize = true, Tag = "primary" };
        readonly TrackBar trkVolume = new TrackBar { Minimum = -60, Maximum = 0, TickFrequency = 6, Width = 320, Value = -20 };
        readonly CheckBox chkMute = new CheckBox { AutoSize = true };
        readonly CheckBox chkAutoPlay = new CheckBox { AutoSize = true };
        readonly Button btnTest = new Button { AutoSize = true }, btnNext = new Button { AutoSize = true, Enabled = false };
        readonly Label lblTest = new Label { AutoEllipsis = true, UseMnemonic = false };
        readonly Label lblMic = new Label { AutoSize = true };
        readonly ComboBox cmbMic = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 320 };
        readonly Button btnMeasure = new Button { AutoSize = true };
        readonly Timer measureTimer = new Timer { Interval = 250 };
        LatencyCalibration calibration;
        CancellationTokenSource analysis;
        IAudioCapture micCapture;
        DateTime measureDoneAt;
        bool settingLatency;
        readonly Timer testTimer = new Timer { Interval = 200 };
        readonly Button btnLoad = new Button { AutoSize = true }, btnSave = new Button { AutoSize = true };
        readonly Label lblCapture = new Label { AutoSize = true }, lblPreset = new Label { AutoSize = true }, lblVolume = new Label { AutoSize = true };
        readonly Label lblNote = new Label { AutoSize = true, Tag = "warning", ForeColor = Ui.Theme.Warn, MaximumSize = new Size(560, 0) };
        // Playback and measurement statuses change independently of profile persistence.
        readonly Label saveWarning = new Label { AutoSize = true, Visible = false, Tag = "warning", MaximumSize = new Size(560, 0) };
        readonly TextBox txtStatus = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Width = 560, Height = 120 };
        readonly FlowLayoutPanel outputsPanel = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };

        /// <summary>After a running cinema lost a device (format changed, screen with HDMI audio off): tries to start again until
        /// it works or the user stops it.</summary>
        readonly Timer retryTimer = new Timer { Interval = 2000 };
        bool waitingForDevice, opened, showingStartStatus;

        public bool NeedsSetup => step != 0 || profile.Hardware.Devices.Count == 0;
        public int OutputCount => profile.Hardware.Devices.Count;
        public bool Running => runtime != null;
        public bool WaitingForDevice => waitingForDevice;
        public bool SettingUp => step != 0;
        /// <summary>Running, or waiting for a lost device to come back.</summary>
        public bool Active => Starting || Running || waitingForDevice;

        readonly FlowLayoutPanel root = Column(), advanced = Column();
        readonly CheckBox more = new CheckBox { AutoSize = true, Tag = "bold" };
        readonly Action<Control> style;
        readonly Action<string> journal;
        bool initialized, selected, protectOriginal;
        DateTime measurementDeadline;
        public string Summary => L.T("nav.cinema") + " · " + L.T(waitingForDevice ? "hc.waitDevice" : Starting ? "in.starting" : !Running ? "hc.stopped" : opened ? "in.running" : "in.starting");
        public int Volume { get => trkVolume.Value; set => trkVolume.Value = value; }

        static FlowLayoutPanel Column() => new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink
        };

        static FlowLayoutPanel Row(params Control[] controls)
        {
            var row = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MaximumSize = new Size(700, 0) };
            row.Controls.AddRange(controls);
            return row;
        }

        public void ModeChanged(bool cinema)
        {
            selected = cinema;
            if (!cinema && step != 0) CloseSetup(false);
            SetupTexts();
            lblNote.Text = L.T(cinema ? "hc.notVerified" : "mode.select");
        }

        public void Toggle()
        {
            EnsureDevices();
            if (step != 0) return;
            if (profile.Hardware.Devices.Count == 0) { BeginSetup(); return; }
            if (Active) StopRuntime(L.T("hc.stopped"));
            else StartRuntime();
        }

        /// <summary>Starts with the program. A device that is not there yet (a TV that is off) is waited for, as after a loss.</summary>
        public void PlayAtLaunch()
        {
            EnsureDevices();
            var devices = profile.Hardware.Devices;
            if (Active || step != 0 || devices.Count == 0 || string.IsNullOrEmpty(endpoints.Source) ||
                devices.Any(d => string.IsNullOrEmpty(endpoints.Output(d)))) return;
            StopRuntime(L.T("hc.waitDevice"), log: false, wait: true);
            Retry();
        }

        public void EnsureDevices()
        {
            if (initialized) return;
            initialized = true;
            BuildDeviceControls();
            ApplyTexts();
            style(this);
        }

        public HomeCinemaPage(Control ui, Func<bool> multiroomBusy, Settings settings, Action<Control> style, Action<string> journal)
        {
            this.ui = ui;
            this.style = style;
            this.journal = journal;
            this.multiroomBusy = multiroomBusy;
            VisibleChanged += (s, e) => refreshState.Reset();
            AutoScroll = true;
            AutoScaleMode = AutoScaleMode.Inherit;
            root.Padding = new Padding(16, 0, 16, 20);
            advanced.Controls.AddRange(new Control[] { chkAllPresets, Row(btnRouter, btnLoad, btnSave, btnProbe) });
            advanced.Visible = false;
            more.CheckedChanged += (s, e) => advanced.Visible = more.Checked;
            cmbCapture.SelectionChangeCommitted += (s, e) =>
            {
                if (cmbCapture.SelectedItem is AudioDeviceInfo source) endpoints.Source = source.Id;
                Restore(cmbCapture, endpoints.Source);
            };
            cmbMic.SelectionChangeCommitted += (s, e) =>
            {
                if (cmbMic.SelectedItem is AudioDeviceInfo mic) endpoints.Microphone = mic.Id;
                Restore(cmbMic, endpoints.Microphone);
            };
            InitSetup();
            InitMixer();
            InitLibrary();
            advanced.Controls.Add(tuning);
            advanced.Controls.SetChildIndex(tuning, 0);
            devicesBox.Controls.AddRange(new Control[] { lblCapture, cmbCapture, input, outputsPanel });
            tests.Controls.AddRange(new Control[] { Row(map, strip), Row(btnTest, btnNext), lblTest });
            delays.Controls.AddRange(new Control[] { lblMic, Row(cmbMic, btnMeasure), perChannel });
            txtStatus.Height = 62;
            root.Controls.AddRange(new Control[] { Row(btnStart, setup, refresh), chkAutoPlay, pathText, lblNote,
                Row(cmbPreset, lblVolume), Row(trkVolume, chkMute), saveWarning, hints, wizard, tests, txtStatus,
                devicesOpen, devicesBox, delaysOpen, delays, more, advanced });
            Controls.Add(root);
            Volume = settings.CinemaDb;
            chkAutoPlay.Checked = settings.CinemaAutoPlay;
            chkAutoPlay.CheckedChanged += (s, e) =>
            {
                settings.CinemaAutoPlay = chkAutoPlay.Checked;
                settings.Save();
            };
            btnStart.Click += (s, e) => Toggle();
            retryTimer.Tick += (s, e) => Retry();
            trkVolume.ValueChanged += (s, e) =>
            {
                CancelSignals();
                runtime?.Engine.SetVolumeDb(Volume);
                settings.CinemaDb = Volume;
                settings.SaveSoon();
                ShowVolume();
            };
            chkMute.CheckedChanged += (s, e) =>
            {
                runtime?.Engine.SetMute(chkMute.Checked);
                CancelSignals();
                ApplyTexts();
            };
            cmbPreset.SelectionChangeCommitted += (s, e) => ChangePreset();
            btnLoad.Click += (s, e) => LoadFromFile();
            btnTest.Click += (s, e) => ToggleTest();
            btnProbe.Click += (s, e) => Probe();
            btnRouter.Click += (s, e) => ShowRouter();
            btnMeasure.Click += (s, e) => StartMeasurement();
            measureTimer.Tick += async (s, e) => await PollMeasurementAsync();
            btnNext.Click += (s, e) => (runtime?.Test as ChannelTest)?.Next();
            testTimer.Tick += (s, e) => ShowTest();
            btnSave.Click += (s, e) => SaveToFile();

            profile = LoadSaved(out string loadNote);
            protectOriginal = profile == null && loadNote != null;
            if (profile == null) profile = new HomeCinemaProfile { Sound = FactoryPresets.Get(FactoryPresets.Universal) };
            SelectPreset();
            chkAllPresets.CheckedChanged += (s, e) => FillPresets();
            ApplyTexts();
            if (loadNote != null) Status(loadNote);
            else if (profile.Hardware.Devices.Count == 0) Status(L.T("hc.startSetup"));
        }

        string presetLanguage;

        sealed class PresetItem
        {
            public readonly SoundPreset Preset;
            public PresetItem(SoundPreset p) { Preset = p; }
            public override string ToString()
            {
                switch (Preset.Id)
                {
                    case FactoryPresets.Universal: return L.T("hc.preset.universal");
                    case FactoryPresets.Auto: return L.T("hc.preset.auto");
                    case "night": return L.T("hc.preset.night");
                    case FactoryPresets.StereoAll: return L.T("hc.preset.stereo-all");
                    case "pure-direct": return L.T("hc.preset.direct");
                    case "gaming": return L.T("hc.preset.gaming");
                    case "cinema": return L.T("hc.preset.cinema");
                    case "youtube": return L.T("hc.preset.video");
                    case "music": return L.T("hc.preset.music");
                    case "concert": return L.T("hc.preset.concert");
                    case "voice": return L.T("hc.preset.voice");
                    default: return string.IsNullOrEmpty(Preset.Name) ? Preset.Id ?? "?" : Preset.Name;   // ComboBox fails on null text
                }
            }
        }

        void ShowVolume() => lblVolume.Text = L.T("hc.volume") + " " + Volume + " dB";

        public void TranslateSetup()
        {
            if (step == 1 && sourceChoice != null && choices != null)
            {
                sourceChoice.AccessibleName = L.T("hc.capture");
                choices.AccessibleName = L.T("wiz.t.outputs");
                contents.Controls[0].Text = L.T("hc.capture");
                contents.Controls[2].Text = L.T("wiz.t.outputs");
            }
            if (step == 3 && contents.Controls.Count > 0) contents.Controls[0].Text = L.T("hc.confirmChannels");
            if (step == 2)
            {
                ClearControls(contents);
                BuildAssignments();
                style(contents);
            }
        }

        public void ApplyTexts()
        {
            refreshState.Reset();
            Text = L.T("hc.title");
            ModeChanged(selected);
            more.Text = L.T("pl.advanced");
            lblCapture.Text = cmbCapture.AccessibleName = input.AccessibleName = L.T("hc.capture");
            lblPreset.Text = L.T("hc.preset");
            chkAllPresets.Text = L.T("hc.presetAll");
            bool translated = presetLanguage != L.Language;
            if (translated)
            {
                FillPresets();
                for (int i = 0; i < positions.Count; i++) speaker.Items[i] = positions[i];
                foreach (var combo in cmbOutputs.Concat(new[] { cmbCapture, cmbMic }))
                    if (combo.SelectedItem is MissingEndpoint missing) combo.Items[combo.SelectedIndex] = missing;
            }
            ShowVolume();
            MixerTexts();
            LibraryTexts();
            cmbPreset.AccessibleName = lblPreset.Text;
            trkVolume.AccessibleName = L.T("hc.volume");
            chkMute.Text = L.T("hc.mute");
            chkAutoPlay.Text = L.T("hc.autoPlay");
            btnStart.Text = L.T(Active ? "hc.stop" : "hc.start");
            btnLoad.Text = L.T("hc.load");
            btnTest.Text = L.T(runtime?.Test is ChannelTest ? "hc.testStop" : "hc.testStart");
            btnNext.Text = L.T("hc.testNext");
            btnSave.Text = L.T("hc.save");
            saveWarning.Text = L.T("hc.saveError");
            btnProbe.Text = L.T("hc.probe");
            btnRouter.Text = L.T("hc.router.open");
            lblMic.Text = L.T("hc.mic");
            btnMeasure.Text = L.T(calibration != null ? "common.cancel" : "hc.measure");
            if (translated && router != null && !router.IsDisposed) router.ApplyTexts();
            cmbMic.AccessibleName = lblMic.Text;
            foreach (var l in lblLatency) l.Text = L.T("hc.latency");
            for (int i = 0; i < lblOutputs.Count; i++)
                lblOutputs[i].Text = L.T("hc.output", profile.Hardware.Devices[i].Name, profile.Hardware.Devices[i].Channels);
        }

        void BuildDeviceControls(DeviceSelection restore = null)
        {
            endpoints = restore ?? new DeviceSelection(profile.Hardware) { Microphone = endpoints?.Microphone };
            ClearControls(outputsPanel);
            meters.Clear();
            outputTimes.Clear();
            cmbOutputs.Clear();
            lblOutputs.Clear();
            numLatency.Clear();
            lblLatency.Clear();
            foreach (var d in profile.Hardware.Devices)
            {
                var lbl = Caption("");
                var cmb = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 320 };
                cmb.Width = ScaleWidth(320);
                cmb.AccessibleName = d.Name;
                cmb.SelectionChangeCommitted += (s, e) =>
                {
                    if (cmb.SelectedItem is AudioDeviceInfo output)
                    {
                        try
                        {
                            if (!endpoints.TrySelect(d, output.Id, InspectOutput)) Status(L.T("hc.setup.changed"));
                        }
                        catch (Exception ex) { Status(DeviceError(ex)); }
                    }
                    Restore(cmb, endpoints.Output(d));
                };
                // the device's own delay (TV processing, Bluetooth…): the engine delays the other devices to match it
                var num = new NumericUpDown { Minimum = 0, Maximum = 2000, DecimalPlaces = 1, Width = ScaleWidth(80),
                    Value = (decimal)Math.Max(0, Math.Min(2000, d.LatencyMs)) };
                var dev = d;
                num.ValueChanged += (s, e) => ChangeLatency(dev, (double)num.Value);
                var latLbl = new Label { AutoSize = true, Anchor = AnchorStyles.Left };
                var row = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false };
                row.Controls.AddRange(new Control[] { cmb, latLbl, num });
                row.WrapContents = true;
                row.MaximumSize = new Size(ScaleWidth(680), 0);
                lblOutputs.Add(lbl);
                cmbOutputs.Add(cmb);
                numLatency.Add(num);
                lblLatency.Add(latLbl);
                outputsPanel.Controls.Add(lbl);
                outputsPanel.Controls.Add(row);
                var meter = new Ui.LevelMeter { Width = ScaleWidth(320), Height = ScaleWidth(10), AccessibleName = d.Name };
                meters.Add(meter);
                outputTimes.Add(0);
                outputsPanel.Controls.Add(meter);
            }
            ReloadEndpoints(rebuilding: true);
            LoadMix();
        }

        static (int, uint) InspectOutput(string id)
        {
            int channels = WasapiMultichannelLoopbackCapture.OutputFormat(id, out uint mask);
            return (channels, mask);
        }

        readonly HashSet<string> availableOutputs = new HashSet<string>(StringComparer.Ordinal);

        void ReloadEndpoints(bool rebuilding)
        {
            // Keep existing choices on enumeration failure. A successful empty list
            // really does make every accepted endpoint unavailable.
            List<AudioDeviceInfo> devices = null;
            try { devices = WasapiDevices.RenderDevices(); }
            catch (Exception e) { Status(DeviceError(e)); }
            if (devices != null || rebuilding)
                FillEndpoints(devices ?? new List<AudioDeviceInfo>());
            try
            {
                var mics = WasapiDevices.CaptureDevices();
                if (endpoints.Microphone == null) endpoints.Microphone = mics.FirstOrDefault(m => m.IsDefault)?.Id;
                Fill(cmbMic, mics, endpoints.Microphone);
            }
            catch (Exception e)
            {
                if (rebuilding) Fill(cmbMic, new List<AudioDeviceInfo>(), endpoints.Microphone);
                Status(DeviceError(e));
            }
        }

        void FillEndpoints(List<AudioDeviceInfo> devices)
        {
            availableOutputs.Clear();
            foreach (var device in devices) availableOutputs.Add(device.Id);
            Fill(cmbCapture, devices, endpoints.Source);
            for (int i = 0; i < cmbOutputs.Count; i++)
                Fill(cmbOutputs[i], devices, endpoints.Output(profile.Hardware.Devices[i]));
        }

        bool EndpointMissing => cmbCapture.SelectedItem is MissingEndpoint || cmbOutputs.Any(c => c.SelectedItem is MissingEndpoint);

        static void Fill(ComboBox cmb, List<AudioDeviceInfo> devices, string selectedId)
        {
            cmb.BeginUpdate();
            try
            {
                cmb.Items.Clear();
                cmb.Items.AddRange(devices.ToArray());
                Restore(cmb, selectedId);
            }
            finally { cmb.EndUpdate(); }
        }

        static void Restore(ComboBox cmb, string id)
        {
            var found = DeviceSelection.Resolve(cmb.Items.OfType<AudioDeviceInfo>(), d => d.Id, id);
            int last = cmb.Items.Count - 1;
            bool placeholder = last >= 0 && cmb.Items[last] is MissingEndpoint;
            if (found == null && !string.IsNullOrEmpty(id))
            {
                cmb.SelectedIndex = placeholder ? last : cmb.Items.Add(new MissingEndpoint());
                return;
            }
            if (cmb.SelectedItem != found) cmb.SelectedItem = found;
            if (placeholder) cmb.Items.RemoveAt(last);
        }

        /// <summary>Three presets by default; the special ones only on request, or when the profile uses one.</summary>
        void FillPresets()
        {
            presetLanguage = L.Language;
            cmbPreset.BeginUpdate();
            cmbPreset.Items.Clear();
            foreach (var p in FactoryPresets.All())
                if (chkAllPresets.Checked || FactoryPresets.Basic.Contains(p.Id) || p.Id == profile.Sound?.Id)
                    cmbPreset.Items.Add(new PresetItem(p));
            if (profile.Sound != null && FactoryPresets.Get(profile.Sound.Id) == null)
                cmbPreset.Items.Add(new PresetItem(profile.Sound));
            cmbPreset.EndUpdate();
            foreach (PresetItem p in cmbPreset.Items)
                if (p.Preset.Id == profile.Sound?.Id) { cmbPreset.SelectedItem = p; return; }
        }

        /// <summary>Shows the preset of the profile (the window just opened or a profile was loaded).</summary>
        void SelectPreset()
        {
            if (profile.Sound == null || string.IsNullOrEmpty(profile.Sound.Id))
                profile.Sound = FactoryPresets.Get(FactoryPresets.Universal);   // a profile without a sound section has an empty preset
            // Keep imported preset parameters, including older factory variants.
            if (!FactoryPresets.Basic.Contains(profile.Sound.Id) && FactoryPresets.Get(profile.Sound.Id) != null) chkAllPresets.Checked = true;
            FillPresets();
        }

        void ChangePreset()
        {
            if (!(cmbPreset.SelectedItem is PresetItem item)) return;
            profile.Sound = item.Preset.Clone();
            if (!chkAllPresets.Checked) FillPresets();
            Save();
            DropStaleAttempt();
            if (Running) { StopRuntime(null); StartRuntime(); }   // the engine takes the preset when it is made
        }

        /// <summary>The engine aligns devices when it is made, so a running runtime is restarted (as for a preset).</summary>
        void ChangeLatency(OutputDevice d, double ms)
        {
            if (settingLatency) return;
            if (d.LatencyMs == ms) return;
            d.LatencyMs = ms;
            Save();
            DropStaleAttempt();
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
            try { Clipboard.SetText(text); Status(L.T("hc.probed")); }
            catch (Exception e) { Status(DeviceError(e)); }
            journal(L.T("hc.probe") + Environment.NewLine + text);
        }

        void ShowRouter()
        {
            if (router == null || router.IsDisposed)
            {
                router = new RouterPage(profile, ApplyRouting, journal, style);
                advanced.Controls.Add(router);
                style(router);
            }
            else router.Visible = !router.Visible;
            if (router.Visible) ScrollControlIntoView(router);
        }

        /// <summary>The router editor checked the graph; a running engine takes it with a crossfade, no restart.</summary>
        string ApplyRouting(RouteGraph g, BassManagementSettings bass)
        {
            try { runtime?.Engine.UpdateRouting(g, bass); }
            catch (Exception e) { journal(e.Message); return L.T("hc.router.invalid"); }
            profile.Routing = g;
            profile.Bass = bass;
            rearBass.Value = BassManagement.RearShare(profile);
            UpdateRearBassControl();
            DropStaleAttempt();
            if (profile.Hardware.Devices.Any(d => d.Assignments.Count == 0))
            {
                // Legacy channel roles come from links. Rebind without applying pending edits.
                var restore = SnapshotMix();
                LoadMix();
                restore();
                if (runtime?.Test is ChannelTest) ShowTest();
            }
            Save();
            return null;
        }

        /// <summary>
        /// Plays a sweep on one assigned channel of each device in turn while the chosen microphone records, then sets every
        /// device delay from where the sweeps were heard (LatencyCalibration). Nothing changes unless every device was heard.
        /// </summary>
        void StartMeasurement()
        {
            if (calibration != null) { EndMeasurement(L.T("hc.stopped")); return; }
            if (step == 4 && !Active) { StartRuntime(afterStart: StartMeasurement); return; }
            if (!Running) { if (step == 0) Status(L.T("hc.measureNeedsRun")); return; }
            if (runtime.Test != null || chkMute.Checked) return;
            if (!(cmbMic.SelectedItem is AudioDeviceInfo mic) || mic.Id != endpoints.Microphone) { Status(L.T("hc.noDevice")); return; }
            try
            {
                var cal = new LatencyCalibration(profile.Hardware, 48000, runtime.BridgeLatencyMs, Math.Min(-24, Volume), perChannel: perChannel.Checked);
                var cap = new WasapiLoopbackCapture(mic.Id, false);
                cap.Data += (b, f, t, fl) => cal.Record(b, f, 2, fl);
                cap.Failed += e => BeginInvokeSafe(() => { if (calibration == cal && micCapture == cap) EndMeasurement(DeviceError(e)); });
                calibration = cal;
                micCapture = cap;
                runtime.Test = cal;
                cap.Start();
                measureDoneAt = DateTime.MinValue;
                measureTimer.Start();
                measurementDeadline = DateTime.UtcNow.AddSeconds(5 + cal.TotalFrames / 48000.0);
                ApplyTexts();
                Status(L.T("hc.measuring"));
            }
            catch (Exception e) { EndMeasurement(DeviceError(e)); }
        }

        async Task PollMeasurementAsync()
        {
            if (analysis != null) return;
            var cal = calibration;
            if (cal == null || !Running) { EndMeasurement(null); return; }
            if (cal.Interrupted || DateTime.UtcNow > measurementDeadline) { EndMeasurement(L.T("hc.timeout")); return; }
            if (!cal.Done) return;
            if (measureDoneAt == DateTime.MinValue) { measureDoneAt = DateTime.UtcNow; return; }
            if (DateTime.UtcNow - measureDoneAt < TimeSpan.FromSeconds(1)) return;   // the slowest device's tail
            measureTimer.Stop();
            StopMicrophone();
            if (cal.Interrupted) { EndMeasurement(L.T("hc.timeout")); return; }
            Status(L.T("hc.analyzing"));
            List<DeviceLatencyResult> results;
            using (var pending = new CancellationTokenSource())
            {
                analysis = pending;
                try { results = await Task.Run(() => cal.Analyze(pending.Token), pending.Token); }
                catch (OperationCanceledException) when (pending.IsCancellationRequested) { return; }
                catch (Exception e)
                {
                    if (calibration == cal) EndMeasurement(DeviceError(e));
                    return;
                }
                finally { if (analysis == pending) analysis = null; }
            }
            // Stop, profile replacement or a new measurement may have won the race with the worker.
            if (calibration != cal || !Running || IsDisposed) return;
            var lines = new List<string>();
            foreach (var r in results)
            {
                string name = profile.Hardware.Devices[r.Device].Name + (r.Channel < 0 ? "" : " · " + (r.Channel + 1));
                lines.Add(r.Heard ? L.T("hc.measured", name, r.LatencyMs, Math.Round(r.Confidence, 1)) : L.T("hc.notHeard", name));
            }
            bool applied = cal.Apply(profile.Hardware, results);
            if (applied)
            {
                settingLatency = true;
                try
                {
                    for (int d = 0; d < numLatency.Count; d++)
                        numLatency[d].Value = (decimal)profile.Hardware.Devices[d].LatencyMs;
                    // A measurement only replaces delays. Keep uncommitted levels and mute edits.
                    if (cal.PerChannel)
                    {
                        foreach (var p in positions)
                            p.Edit.DelayMs = profile.Hardware.Devices[p.Device].Trim(p.Channel).DelayMs;
                        ChooseSpeaker();
                    }
                }
                finally { settingLatency = false; }
                Save();
                lines.Insert(0, L.T("hc.measureApplied"));
            }
            else if (cal.SpreadTooLarge(results))
                lines.Insert(0, L.T("hc.measureSpread", LatencyCalibration.MaxChannelSpreadMs));
            EndMeasurement(string.Join(Environment.NewLine, lines));
            if (step == 0 && applied && Running)
            {
                StopRuntime(null);
                StartRuntime(keepMeasurement: true);
            }
        }

        void EndMeasurement(string message)
        {
            measureTimer.Stop();
            if (runtime?.Test is LatencyCalibration) runtime.Test = null;
            analysis?.Cancel();
            analysis = null;
            calibration = null;
            StopMicrophone();
            ApplyTexts();
            if (message != null) Status(message);
        }

        void StopMicrophone()
        {
            var cap = micCapture;
            micCapture = null;
            try { cap?.Dispose(); } catch (Exception e) { journal(e.Message); }
        }

        void CancelSignals()
        {
            if (calibration != null) EndMeasurement(L.T("hc.stopped"));
            if (runtime?.Test is ChannelTest) { runtime.Test = null; ShowTest(); ApplyTexts(); }
        }

        CancellationTokenSource opening;
        bool Starting => opening != null;

        async void StartRuntime(bool keepMeasurement = false, Action afterStart = null)
        {
            if (Running || Starting) return;
            if (multiroomBusy()) { Status(L.T("hc.multiroomBusy")); return; }
            var capture = cmbCapture.SelectedItem as AudioDeviceInfo;
            var outs = cmbOutputs.Select(c => c.SelectedItem as AudioDeviceInfo).ToList();
            if (capture == null || capture.Id != endpoints.Source || outs.Count == 0 ||
                outs.Where((o, i) => o == null || o.Id != endpoints.Output(profile.Hardware.Devices[i])).Any())
            { Refuse("hc.noDevice"); return; }
            if (outs.Any(o => o.Id == capture.Id)) { Refuse("hc.loopback"); return; }
            if (outs.Select(o => o.Id).Distinct().Count() != outs.Count) { Refuse("hc.sameOutput"); return; }

            // Freeze the draft and keep the renderer silent until the UI accepts this exact attempt.
            var snapshot = endpoints.Preview(profile);
            var made = new List<IMultichannelOutput>();
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            HomeCinemaRuntime rt = null;
            IMultichannelCapture cap = null;
            Exception failure = null;
            bool changed = false;
            using (var pending = new CancellationTokenSource())
            {
                opening = pending;
                var token = pending.Token;
                opened = false;
                // A background retry keeps the waiting text until it succeeds or fails.
                if (waitingForDevice) showingStartStatus = true;
                else if (!keepMeasurement) Status(L.T("in.starting"), starting: true);
                ApplyTexts();
                try
                {
                    await Task.Run(async () =>
                    {
                        for (int d = 0; d < outs.Count; d++)
                        {
                            token.ThrowIfCancellationRequested();
                            int count = WasapiMultichannelLoopbackCapture.OutputFormat(outs[d].Id, out uint mask);
                            var device = snapshot.Hardware.Devices[d];
                            if (RoomLayout.FormatChanged(device, count, mask))
                            {
                                changed = true;
                                return;
                            }
                            if (mask != 0) device.ReportedMask = (int)mask;
                        }
                        foreach (var output in outs) made.Add(new WasapiMultichannelRender(output.Id));
                        cap = MakeCapture(capture.Id, () => ready.TrySetResult(true));
                        rt = new HomeCinemaRuntime(snapshot, cap, made) { AuditionOnly = true };
                        rt.Failed += e =>
                        {
                            System.Threading.Interlocked.CompareExchange(ref failure, e, null);
                            ready.TrySetResult(false);
                            BeginInvokeSafe(() => { if (runtime == rt) DeviceFailed(DeviceError(e)); });
                        };
                        rt.Start(token);
                        for (int i = 0; i < made.Count; i++)
                            if (RoomLayout.FormatChanged(snapshot.Hardware.Devices[i], made[i].Channels, made[i].ChannelMask))
                            {
                                changed = true;
                                return;
                            }
                        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                        {
                            timeout.CancelAfter(5000);
                            using (timeout.Token.Register(() => ready.TrySetResult(false)))
                                if (!await ready.Task.ConfigureAwait(false))
                                    throw failure ?? new TimeoutException("WASAPI capture startup timed out");
                        }
                    }, token);
                    if (opening != pending || IsDisposed) return;
                    opening = null;
                    if (changed) { Abort(L.T("hc.setup.changed")); return; }
                    if (multiroomBusy() || !selected) { Abort(L.T("hc.multiroomBusy")); return; }
                    var error = System.Threading.Volatile.Read(ref failure);
                    if (error != null) throw error;
                    runtime = rt;
                    rt.Engine.SetVolumeDb(Volume);
                    rt.Engine.SetMute(chkMute.Checked);
                    rt.AuditionOnly = step != 0;
                    CaptureStarted(capture, outs, made, snapshot.Hardware);
                    afterStart?.Invoke();
                }
                catch (Exception e)
                {
                    if (token.IsCancellationRequested || IsDisposed) return;
                    opening = null;
                    runtime = null;
                    DeviceFailed(DeviceError(e));
                }
                finally
                {
                    if (opening == pending) opening = null;
                    if (rt == null) { cap?.Dispose(); foreach (var m in made) m.Dispose(); }
                    else if (runtime != rt) rt.Dispose();
                }
            }
        }

        void Refuse(string key)
        {
            if (waitingForDevice) StopRuntime(L.T(key));   // waiting cannot repair a wrong choice
            else Status(L.T(key));
            ShowDevices();
        }

        /// <summary>The device pickers are in a collapsed section; a problem with them opens it.</summary>
        void ShowDevices()
        {
            if (step == 0) devicesOpen.Checked = true;
        }

        /// <summary>A start failed, or waiting for a lost device began: the tray tells it while the window is hidden.
        /// Not raised by the retries.</summary>
        public event Action<string> Alert;

        /// <summary>A start attempt ends without a runtime and without retries.</summary>
        void Abort(string reason)
        {
            StopRuntime(reason);
            Alert?.Invoke(reason);
        }

        void CaptureStarted(AudioDeviceInfo capture, List<AudioDeviceInfo> outs, List<IMultichannelOutput> made, HardwareProfile checkedHardware)
        {
            profile.Hardware.CaptureEndpointId = capture.Id;
            for (int i = 0; i < outs.Count; i++)
            {
                var device = profile.Hardware.Devices[i];
                if (device.EndpointId != outs[i].Id) device.Verified = false;
                device.EndpointId = outs[i].Id;
                if (device.Name != outs[i].Name)
                {
                    device.Name = cmbOutputs[i].AccessibleName = meters[i].AccessibleName = outs[i].Name;
                    for (int j = 0; j < positions.Count; j++)
                    {
                        if (positions[j].Device != i) continue;
                        positions[j].Name = device.Name;
                        speaker.Items[j] = positions[j];
                    }
                }
                device.ReportedMask = DeviceSelection.KnownMask(checkedHardware.Devices[i], made[i].ChannelMask);
            }
            if (!waitingForDevice) Save();
            opened = true;
            waitingForDevice = false;
            retryTimer.Stop();
            var lines = new List<string> { L.T("hc.source", runtime.SourceLayout), L.T("hc.running", Math.Round(made[0].ReportedLatencyMs + runtime.BridgeLatencyMs + runtime.Engine.AlignmentDelayMs(0))) };
            for (int d = 0; d < made.Count; d++)
                if (made[d].SampleRate != 0 && made[d].SampleRate != 48000)
                    lines.Add(L.T("hc.converted", profile.Hardware.Devices[d].Name, made[d].SampleRate));
            journal(string.Join(Environment.NewLine, lines));
            // Capture starts asynchronously. Keep the measurement result or any newer status.
            if (showingStartStatus) Status(lines[1]);
            if (runtime.Engine.Warnings.Count > 0) journal(L.T("nav.cinema") + " · " + string.Join("; ", runtime.Engine.Warnings));
            journal(string.Join(", ", made.Select((m, d) => outs[d].Name + " · " + m.Channels + " ch · " + m.SampleRate + " Hz")));
            ApplyTexts();
        }

        /// <summary>A device stopped. If the cinema had been playing, it starts again by itself when the device is back.</summary>
        void DeviceFailed(string message)
        {
            bool wait = opened || waitingForDevice, first = !waitingForDevice;
            StopRuntime(wait ? message + Environment.NewLine + L.T("hc.waitDevice") : message, first, wait);
            if (first) Alert?.Invoke(wait ? L.T("hc.waitDevice") : message);
        }

        void Retry()
        {
            if (Starting) return;
            if (!waitingForDevice || Running) { retryTimer.Stop(); return; }
            if (multiroomBusy()) { StopRuntime(L.T("hc.multiroomBusy")); return; }
            if (Choosing(this)) return;   // the next tick tries again after the list closes
            if (EndpointMissing)
            {
                // The lists were filled while the device was away: it has to be looked for again.
                try { FillEndpoints(WasapiDevices.RenderDevices()); }
                catch (Exception e) { AppLog.Write("Home Cinema devices: " + e.Message); return; }
                if (EndpointMissing) return;
            }
            StartRuntime();
        }

        /// <summary>A background attempt works on a copy of the profile made before this edit, so it must not be accepted.
        /// The retry timer starts a fresh one.</summary>
        void DropStaleAttempt()
        {
            if (!waitingForDevice) return;
            var pending = opening;
            opening = null;
            pending?.Cancel();
        }

        /// <summary>Pink-noise bursts, one channel at a time, to check which speaker is which (§19): at the volume of the
        /// window, but never above −30 dBFS.</summary>
        void ToggleTest()
        {
            if (step == 3 && !Active) { StartRuntime(afterStart: ToggleTest); return; }
            if (!Running) { if (step == 0) Status(L.T("hc.testNeedsRun")); return; }
            if (calibration != null || chkMute.Checked) return;
            if (runtime.Test != null) { runtime.Test = null; }
            else runtime.Test = new ChannelTest(profile.Hardware, 48000, Math.Min(-30, trkVolume.Value));
            ApplyTexts();
            ShowTest();
        }

        void ShowTest()
        {
            var t = runtime?.Test as ChannelTest;
            if (t != null && t.Done) { runtime.Test = null; t = null; ApplyTexts(); }
            testTimer.Enabled = t != null;
            btnNext.Enabled = t != null;
            if (t == null) { map.AccessibleDescription = lblTest.AccessibleName = lblTest.Text = ""; map.Highlight(-1); return; }
            var (d, c) = t.Current;
            if (d < 0) return; // the last burst may have ended since the timer checked Done
            var dev = profile.Hardware.Devices[d];
            string role = Speakers.Describe(profile, dev)[c];
            map.Highlight(selection.At(d, c));
            string chName = (c + 1) + " · " + role;
            lblTest.AccessibleName = lblTest.Text = L.T("hc.testNow", dev.Name, chName, d + 1);
            map.AccessibleDescription = lblTest.Text;
        }

        /// <summary>
        /// A source with more than two channels is captured as it is (5.1/7.1 stay 5.1/7.1; the runtime converts its rate
        /// if needed); a stereo or mono source goes through the existing stereo capture.
        /// </summary>
        static IMultichannelCapture MakeCapture(string id, Action started)
        {
            if (WasapiMultichannelLoopbackCapture.MixChannels(id) > 2)
            {
                var multichannel = new WasapiMultichannelLoopbackCapture(id);
                multichannel.Started += started;
                return multichannel;
            }
            var stereo = new WasapiLoopbackCapture(id);
            stereo.Started += started;
            return new StereoCaptureAdapter(stereo);
        }

        void StopRuntime(string message, bool log = true, bool wait = false)
        {
            lastPoll = runningSince = lastInput = lastOutput = 0;
            for (int i = 0; i < outputTimes.Count; i++) outputTimes[i] = 0;
            var pending = opening;
            opening = null;
            pending?.Cancel();
            // Set before any refresh: a failed retry must not show the stopped state in between.
            waitingForDevice = wait;
            retryTimer.Stop();
            if (wait) retryTimer.Start();
            if (calibration != null) EndMeasurement(null);
            var r = runtime;
            runtime = null;
            if (r != null)
            {
                try { r.Dispose(); } catch (Exception e) { AppLog.Write("Home Cinema stop: " + e.Message); }
                if (log) journal(L.T("nav.cinema") + " · " + (message ?? L.T("hc.stopped")));
            }
            if (message != null) Status(message);
            ShowTest();
            hints.Text = "";
            ApplyTexts();
        }

        /// <summary>Called by the main window when it closes for real.</summary>
        public void Shutdown()
        {
            StopRuntime(null);
            retryTimer.Dispose();
            testTimer.Dispose();
            measureTimer.Dispose();
        }

        /// <summary>Stops with a reason shown in the window (Multiroom was turned on).</summary>
        public void Stop(string reason) => StopRuntime(reason);

        void BeginInvokeSafe(Action a)
        {
            if (IsDisposed) return;
            // The page can be hidden or detached during a tray start or a layout change.
            try { ui.BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        string DeviceError(Exception e)
        {
            journal("! " + L.T("hc.failed", e.Message));
            return L.T("hc.problem");
        }

        void Status(string text, bool starting = false)
        {
            showingStartStatus = starting;
            if (txtStatus.Text != text) txtStatus.Text = text;   // reassigning resets scroll and selection
        }

        HomeCinemaProfile LoadSaved(out string note)
        {
            note = null;
            try
            {
                if (!File.Exists(ProfilePath)) return null;
                var r = ProfileJson.Read(File.ReadAllText(ProfilePath));
                if (r.Profile == null) { journal("! " + L.T("hc.importErrors", string.Join(Environment.NewLine, r.Errors))); note = L.T("hc.invalid"); return null; }
                if (r.Warnings.Count > 0) journal(string.Join(Environment.NewLine, r.Warnings));
                if (!ValidProfile(r.Profile)) { note = L.T("hc.invalid"); return null; }
                return r.Profile;
            }
            catch (Exception e) { note = DeviceError(e); return null; }
        }

        bool ValidProfile(HomeCinemaProfile candidate)
        {
            try { _ = new HomeCinemaEngine(candidate, 48000, ChannelLayout.Stereo); return true; }
            catch (Exception e) { journal(e.Message); return false; }
        }

        void Save()
        {
            if (step != 0 || protectOriginal || profile.Hardware.Devices.Count == 0) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ProfilePath));
                var temp = ProfilePath + ".tmp";
                File.WriteAllText(temp, ProfileJson.Write(profile));
                if (File.Exists(ProfilePath))
                    File.Replace(temp, ProfilePath, File.Exists(ProfilePath + ".bak") ? null : ProfilePath + ".bak");
                else File.Move(temp, ProfilePath);
                saveWarning.Visible = false;
            }
            catch (Exception e) { saveWarning.Visible = true; journal(e.Message); }
        }

        void LoadFromFile()
        {
            using (var dlg = new OpenFileDialog { Filter = "JSON (*.json)|*.json" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                ProfileImport r;
                try { r = ProfileJson.Read(File.ReadAllText(dlg.FileName)); }
                catch (Exception e) { Status(DeviceError(e)); return; }
                UseProfile(r);
            }
        }

        void UseProfile(ProfileImport r)
        {
            if (r.Profile == null || !ValidProfile(r.Profile))
            {
                journal(L.T("hc.importErrors", string.Join(Environment.NewLine, r.Errors)));
                Status(L.T("hc.invalid"));
                return;
            }
            if (profile.Hardware.Devices.Count > 0 && MessageBox.Show(this, L.T("hc.loadConfirm"), L.T("hc.profiles"),
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            if (Active) StopRuntime(null);
            protectOriginal = false;
            profile = r.Profile;
            if (router != null && !router.IsDisposed) router.Dispose();
            BuildDeviceControls();
            SelectPreset();
            ApplyTexts();
            Save();
            if (r.Warnings.Count > 0) journal(string.Join(Environment.NewLine, r.Warnings));
            style(this);
            Status(L.T("hc.router.applied"));
        }

        void SaveToFile()
        {
            using (var dlg = new SaveFileDialog { Filter = "JSON (*.json)|*.json", FileName = "homecinema.json" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                try { File.WriteAllText(dlg.FileName, ProfileJson.Write(profile)); }
                catch (Exception e) { Status(DeviceError(e)); }
            }
        }
    }
}
