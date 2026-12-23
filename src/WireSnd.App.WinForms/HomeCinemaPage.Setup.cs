using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using WireSnd.Core.HomeCinema;
using WireSnd.Core.Localization;
using WireSnd.Platform.Windows;

namespace WireSnd.App.WinForms
{
    sealed partial class HomeCinemaPage
    {
        readonly Button setup = new Button { AutoSize = true }, refresh = new Button { AutoSize = true };
        readonly FlowLayoutPanel wizard = Column(), contents = Column(), tests = Column(), delays = Column();
        readonly Button back = new Button { AutoSize = true }, next = new Button { AutoSize = true, Tag = "primary" }, cancel = new Button { AutoSize = true };
        readonly Label heading = new Label { AutoSize = true, Tag = "bold" };
        readonly Ui.SpeakerMap map = new Ui.SpeakerMap();
        CheckedListBox choices;
        ComboBox sourceChoice;
        HardwareProfile draft;
        HomeCinemaProfile original, setupBase;
        DeviceSelection originalEndpoints;
        int step;

        void InitSetup()
        {
            wizard.Controls.AddRange(new Control[] { heading, contents, Row(back, next, cancel) });
            setup.Click += (s, e) => BeginSetup();
            refresh.Click += (s, e) => ReloadEndpoints(rebuilding: false);
            cancel.Click += (s, e) => CloseSetup(false);
            next.Click += (s, e) => MoveStep(1);
            back.Click += (s, e) => MoveStep(-1);
        }

        void BeginSetup()
        {
            if (Active || !selected || step != 0) return;
            FlushSave();
            delayTimer.Stop();
            original = profile;
            originalEndpoints = endpoints;
            setupBase = endpoints.Preview(original);
            for (int i = 0; i < cmbOutputs.Count; i++)
                if (cmbOutputs[i].SelectedItem is AudioDeviceInfo output && output.Id == setupBase.Hardware.Devices[i].EndpointId)
                    setupBase.Hardware.Devices[i].Name = output.Name;
            draft = setupBase.Hardware.Clone();
            ShowStep(1);
        }

        void CloseSetup(bool commit)
        {
            if (step == 0) return;
            if (Active) StopRuntime(null);
            // Measuring in the wizard replaced the delays of the saved profile; keep those for the way back.
            string earlier = commit && !protectOriginal && DelayChange.HasDelays(original.Hardware) &&
                DelayChange.Differ(original.Hardware, profile.Hardware) ? ProfileJson.Write(original) : null;
            if (!commit) profile = original;
            else { router?.Dispose(); router = null; }
            original = setupBase = null;
            draft = null;
            step = 0;
            if (earlier != null) KeepEarlier(earlier);
            if (commit)
            {
                BassManagement.ShareBassWithRears(profile);
                protectOriginal = false;
                Status(L.T("hc.saved", L.T("hc.start")));
                Save();
            }
            else Status(L.T("hc.stopped"));
            ClearControls(contents);
            BuildDeviceControls(commit ? null : originalEndpoints);
            originalEndpoints = null;
            ApplyTexts();
            style(this);
            AutoScrollPosition = Point.Empty;
        }

        static void ClearControls(Control parent)
        {
            while (parent.Controls.Count != 0) parent.Controls[0].Dispose();
        }

        void MoveStep(int direction)
        {
            if (calibration != null) return;
            if (Active) StopRuntime(null);
            if (direction > 0)
            {
                if (step == 1 && !ReadSelection()) return;
                if (step == 2 && !PrepareDraft()) return;
                if (step == 5) { CloseSetup(true); return; }
            }
            if (step == 3 && direction < 0)
            {
                // Keep measured and manual delays when returning to the assignments page.
                // Legacy previews may have empty assignments even when the draft has labels.
                for (int i = 0; i < draft.Devices.Count; i++)
                {
                    var preview = profile.Hardware.Devices[i];
                    draft.Devices[i].LatencyMs = preview.LatencyMs;
                    draft.Devices[i].Trims = preview.Clone().Trims;
                }
            }
            ShowStep(step + direction);
        }

        void ShowStep(int number)
        {
            step = number;
            Status("");
            ClearControls(contents);
            if (step == 1)
            {
                sourceChoice = null;
                choices = null;
                try
                {
                    var devices = WasapiDevices.RenderDevices();
                    sourceChoice = new ComboBox { Width = ScaleWidth(480), DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = L.T("hc.capture") };
                    Fill(sourceChoice, devices, draft.CaptureEndpointId);
                    if (string.IsNullOrEmpty(draft.CaptureEndpointId))
                        sourceChoice.SelectedItem = devices.FirstOrDefault(x => x.IsDefault);
                    choices = new CheckedListBox { Width = ScaleWidth(480), Height = ScaleWidth(155), CheckOnClick = true,
                        HorizontalScrollbar = true, AccessibleName = L.T("wiz.t.outputs") };
                    // Existing order determines the master device.
                    foreach (var d in devices.OrderBy(x =>
                        draft.Devices.FindIndex(y => y.EndpointId == x.Id) < 0 ? int.MaxValue : draft.Devices.FindIndex(y => y.EndpointId == x.Id)))
                        choices.Items.Add(d, draft.Devices.Any(x => x.EndpointId == d.Id));
                    contents.Controls.AddRange(new Control[] { Caption(L.T("hc.capture")), sourceChoice, Caption(L.T("wiz.t.outputs")), choices });
                }
                catch (Exception e) { Status(DeviceError(e)); }
            }
            if (step == 2) BuildAssignments();
            if (step == 3 || step == 4) BuildDeviceControls();
            if (step == 3 && profile.Hardware.Devices.Count != 0)
            {
                var verified = new CheckBox { AutoSize = true, Text = L.T("hc.confirmChannels"),
                    Checked = profile.Hardware.Devices.All(x => x.Verified) };
                verified.CheckedChanged += (s, e) =>
                {
                    foreach (var device in profile.Hardware.Devices.Concat(draft.Devices)) device.Verified = verified.Checked;
                };
                contents.Controls.Add(verified);
            }
            if (step == 5)
                foreach (var d in profile.Hardware.Devices)
                    contents.Controls.Add(Caption(d.Name + "   " + string.Join(" · ", Speakers.Describe(profile, d)) + "   " + d.LatencyMs + " ms"));
            ApplyTexts();
            style(this);
            FitCinema();
            AutoScrollPosition = Point.Empty;
        }

        int ScaleWidth(int value) => value * DeviceDpi / 96;
        Label Caption(string text) => new Label { AutoSize = true, MaximumSize = new Size(ScaleWidth(620), 0), Text = text };

        bool ReadSelection()
        {
            if (!(sourceChoice?.SelectedItem is AudioDeviceInfo source) || choices == null || choices.CheckedItems.Count == 0)
            { Status(L.T("hc.noDevice")); return false; }
            var hardware = draft.Clone();
            hardware.Devices.Clear();
            hardware.CaptureEndpointId = source.Id;
            try
            {
                foreach (AudioDeviceInfo info in choices.CheckedItems)
                {
                    if (source.Id == info.Id) { Status(L.T("hc.loopback")); return false; }
                    int count = WasapiMultichannelLoopbackCapture.OutputFormat(info.Id, out uint mask);
                    var roles = Speakers.Suggest(mask, count, out _);
                    var old = draft.Devices.FirstOrDefault(d => d.EndpointId == info.Id && d.Channels == count);
                    bool unchanged = old != null && !RoomLayout.FormatChanged(old, count, mask);
                    if (unchanged) roles = Speakers.Describe(original, old);
                    hardware.Devices.Add(new OutputDevice
                    {
                        Name = info.Name, EndpointId = info.Id, Key = old?.Key ?? Guid.NewGuid().ToString("N"),
                        Trims = old?.Clone().Trims ?? new List<ChannelTrim>(),
                        Channels = count, Assignments = roles, LatencyMs = old?.LatencyMs ?? 0, ReportedMask = DeviceSelection.KnownMask(old, mask),
                        Verified = unchanged && old.Verified && old.ReportedMask != 0
                    });
                }
            }
            catch (Exception e) { Status(DeviceError(e)); return false; }
            draft = hardware;
            return true;
        }

        void BuildAssignments()
        {
            var updates = new List<Action>();
            var layout = new ComboBox { Width = ScaleWidth(120), DropDownStyle = ComboBoxStyle.DropDownList,
                AccessibleName = L.T("hc.roomLayout") };
            foreach (var name in RoomLayout.Offered(draft)) layout.Items.Add(name);
            if (layout.Items.Count > 0)
            {
                layout.SelectionChangeCommitted += (s, e) =>
                {
                    RoomLayout.Assign(draft, (string)layout.SelectedItem);
                    // Programmatic selection does not fire SelectionChangeCommitted.
                    foreach (var update in updates) update();
                };
                layout.SelectedItem = RoomLayout.Describe(new HomeCinemaProfile { Hardware = draft });
                contents.Controls.Add(Row(Caption(L.T("hc.roomLayout")), layout));
            }
            else { layout.Dispose(); layout = null; }
            foreach (var d in draft.Devices) updates.Add(AddLayout(d, layout));
        }

        Action AddLayout(OutputDevice device, ComboBox layout)
        {
            var scheme = new ComboBox { Width = ScaleWidth(185), DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = device.Name };
            var schemes = new List<SpeakerScheme>();
            string[] titles = { "2.0", "2.1", "4.0", "5.1", "7.1", L.T("hc.setup.center"), L.T("hc.setup.rear"),
                L.T("hc.setup.pair"), L.T("hc.setup.custom") };
            foreach (SpeakerScheme item in Enum.GetValues(typeof(SpeakerScheme)))
            {
                if (!Speakers.Fits(item, device.Channels)) continue;
                scheme.Items.Add(titles[(int)item]);
                schemes.Add(item);
            }
            var fields = Row();
            fields.MaximumSize = new Size(ScaleWidth(620), 0);
            var controls = new List<ComboBox>();
            var oneSpeakerNote = Caption(L.T("hc.oneSpeaker"));
            oneSpeakerNote.Tag = "warning";
            void Check() => oneSpeakerNote.Visible = Speakers.CenterOnOneSpeaker(device.Assignments);
            for (int c = 0; c < device.Channels; c++)
            {
                int channel = c;
                var role = new ComboBox { Width = ScaleWidth(65), DropDownStyle = ComboBoxStyle.DropDownList,
                    AccessibleName = device.Name + " " + (c + 1) };
                role.Items.AddRange(Speakers.Roles);
                role.SelectionChangeCommitted += (s, e) =>
                {
                    device.Verified = false;
                    if (layout != null) layout.SelectedIndex = -1;
                    device.Assignments[channel] = (string)role.SelectedItem;
                    scheme.SelectedIndex = schemes.IndexOf(SpeakerScheme.Custom);
                    Check();
                };
                controls.Add(role);
                fields.Controls.Add(Row(Caption((c + 1).ToString(L.Culture)), role));
            }
            void SyncAssignments()
            {
                int match = schemes.FindIndex(x => RoomLayout.ForDevice(device, x).SequenceEqual(device.Assignments));
                scheme.SelectedIndex = match < 0 ? schemes.IndexOf(SpeakerScheme.Custom) : match;
                for (int c = 0; c < controls.Count; c++) controls[c].SelectedItem = device.Assignments[c];
                Check();
            }
            SyncAssignments();
            scheme.SelectionChangeCommitted += (s, e) =>
            {
                var chosen = schemes[scheme.SelectedIndex];
                if (chosen == SpeakerScheme.Custom) return;
                device.Verified = false;
                if (layout != null) layout.SelectedIndex = -1;
                device.Assignments = RoomLayout.ForDevice(device, chosen);
                for (int c = 0; c < controls.Count; c++) controls[c].SelectedItem = device.Assignments[c];
                Check();
            };
            contents.Controls.Add(Caption(device.Name));
            contents.Controls.Add(scheme);
            Speakers.Suggest((uint)device.ReportedMask, device.Channels, out bool maskKnown);
            if (!maskKnown) contents.Controls.Add(Caption(L.T("hc.setup.guess")));
            contents.Controls.Add(fields);
            contents.Controls.Add(oneSpeakerNote);
            return SyncAssignments;
        }

        bool PrepareDraft()
        {
            var error = Speakers.Validate(draft);
            if (error != SetupError.None)
            {
                Status(L.T(error == SetupError.TooLarge ? "hc.setup.limit" : error == SetupError.Duplicate ? "hc.sameOutput" : "hc.setup.bad"));
                return false;
            }
            bool changed = !Speakers.SameAssignments(setupBase, draft);
            if (changed && original.Hardware.Devices.Count != 0 &&
                MessageBox.Show(this, L.T("hc.setup.replace"), L.T("hc.setup"), MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return false;
            try
            {
                var candidate = Speakers.Build(draft, setupBase);
                _ = new HomeCinemaEngine(candidate, 48000, ChannelLayout.Stereo);
                profile = candidate;
                return true;
            }
            catch (Exception e) { Status(DeviceError(e)); return false; }
        }

        void SetupTexts()
        {
            setup.Text = L.T("hc.setup");
            refresh.Text = L.T("hc.refresh");
            bool normal = step == 0;
            lblNote.Visible = !selected || !normal;
            setup.Enabled = selected && !Active && normal;
            setup.Visible = refresh.Visible = normal;
            refresh.Enabled = !Active;
            cmbCapture.Enabled = !Active;
            bool busy = CinemaRefresh.Busy(Starting, waitingForDevice);
            cmbMic.Enabled = !busy && calibration == null;
            foreach (var combo in cmbOutputs) combo.Enabled = !Active;
            btnStart.Enabled = selected && normal;
            btnStart.Parent.Visible = normal;
            bool configured = profile.Hardware.Devices.Count > 0;
            btnSave.Enabled = btnRouter.Enabled = configured;
            modeMusic.Enabled = modeSurround.Enabled = chkNight.Enabled = CanChangeSound;
            advanced.Enabled = !busy && calibration == null;
            foreach (var num in numLatency) num.Enabled = !busy && calibration == null;
            wizard.Visible = !normal;
            input.Visible = hints.Visible = lblCapture.Visible = cmbCapture.Visible = outputsPanel.Visible = more.Visible = normal;
            advanced.Visible = normal && more.Checked;
            tests.Visible = normal && configured || step == 3;
            delays.Visible = normal && configured && delaysOpen.Checked || step == 4;
            btnTest.Enabled = !busy && selected && trial == null && calibration == null && !chkMute.Checked;
            btnMeasure.Enabled = !busy && selected && trial == null && !(runtime?.Test is ChannelTest) && !chkMute.Checked;
            btnMeasure.Text = L.T(calibration != null ? "common.cancel" : "hc.measure");
            if (normal) return;
            heading.MaximumSize = new Size(ScaleWidth(600), 0);
            back.Text = L.T("wiz.back");
            cancel.Text = L.T("common.cancel");
            back.Enabled = step > 1 && calibration == null;
            next.Enabled = calibration == null;
            next.Text = L.T(step == 5 ? "wiz.done" : "wiz.next");
            string[] labels = { "", "hc.setup.devices", "hc.setup.roles", "hc.setup.test", "hc.measure", "hc.setup.ready" };
            heading.Text = step + " / 5   " + L.T(labels[step]);
        }
    }
}
