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
        sealed class Position
        {
            public SpeakerPosition Target;
            public int Device => Target.DeviceIndex;
            public int Channel => Target.Channel;
            public string Role => Target.Role;
            public string Name;
            public ChannelTrim Edit;
            public override string ToString() => L.T("hc.physical", Role, Channel + 1, Device + 1, Name);
        }

        readonly ComboBox speaker = new ComboBox { Width = 244, DropDownStyle = ComboBoxStyle.DropDownList };
        readonly Ui.LevelMeter selectedMeter = new Ui.LevelMeter { Width = 244, Height = 9 };
        readonly Label pathText = new Label { AutoSize = true, Tag = "bold" };
        readonly Label speakerStatus = new Label { AutoSize = true, Tag = "warning" };
        readonly FlowLayoutPanel strip = Column(), tuning = Column(), devicesBox = Column();
        readonly CheckBox trimMute = new CheckBox { AutoSize = true };
        readonly CheckBox perChannel = new CheckBox { AutoSize = true };
        readonly CheckBox devicesOpen = new CheckBox { AutoSize = true, Tag = "bold" };
        readonly CheckBox delaysOpen = new CheckBox { AutoSize = true, Tag = "bold" };
        readonly Button solo = new Button { AutoSize = true };
        readonly Button applyTrim = new Button { AutoSize = true };
        readonly NumericUpDown trimGain = Number(-60, 6), trimDelay = Number(0, 2000);
        readonly NumericUpDown dialogLevel = Number(-24, 6), subLevel = Number(-24, 6), surroundLevel = Number(-24, 6);
        readonly NumericUpDown expansion = Number(0, 100);
        readonly Dictionary<string, Label> fields = new Dictionary<string, Label>();
        readonly List<Position> positions = new List<Position>();
        SpeakerSelection selection;
        SpeakerLevel[] readings = Array.Empty<SpeakerLevel>();
        SpeakerPosition remembered;
        bool editing;
        string roomName;
        Position Choice => speaker.SelectedItem as Position;

        static NumericUpDown Number(int min, int max) => new NumericUpDown
        {
            Width = 80, Minimum = min, Maximum = max, DecimalPlaces = max == 100 ? 0 : 1,
            Increment = max == 100 ? 5 : 0.5m
        };

        FlowLayoutPanel Field(string key, Control value)
        {
            var label = fields[key] = new Label { AutoSize = true, Anchor = AnchorStyles.Left };
            return Row(label, value);
        }

        void InitMixer()
        {
            strip.Controls.AddRange(new Control[] { speaker, selectedMeter, speakerStatus,
                Field("hc.trim", trimGain), Field("hc.extraDelay", trimDelay), trimMute, Row(solo, applyTrim) });
            tuning.Controls.AddRange(new Control[] { Row(Field("hc.dialog", dialogLevel), Field("hc.sub", subLevel)),
                Row(Field("hc.surround", surroundLevel), Field("hc.expand", expansion)) });
            var apply = new Button { AutoSize = true };
            tuning.Controls.Add(apply);
            apply.Click += (s, e) => ApplyMix();
            devicesOpen.CheckedChanged += (s, e) => devicesBox.Visible = step == 0 && devicesOpen.Checked;
            delaysOpen.CheckedChanged += (s, e) => delays.Visible = step == 4 || step == 0 && delaysOpen.Checked;
            map.Picked += index => speaker.SelectedIndex = index;
            speaker.SelectedIndexChanged += (s, e) => ChooseSpeaker();
            trimGain.ValueChanged += (s, e) => { if (!editing && Choice != null) Choice.Edit.GainDb = (double)trimGain.Value; };
            trimDelay.ValueChanged += (s, e) => { if (!editing && Choice != null) Choice.Edit.DelayMs = (double)trimDelay.Value; };
            trimMute.CheckedChanged += (s, e) => { if (!editing && Choice != null) Choice.Edit.Muted = trimMute.Checked; };
            applyTrim.Click += (s, e) => ApplyMix();
            solo.Click += (s, e) =>
            {
                if (!Running) { Status(L.T("hc.testNeedsRun")); return; }
                if (Choice == null || calibration != null || chkMute.Checked || !selected) return;
                runtime.Test = runtime.Test == null ? new ChannelTest(profile.Hardware, 48000, Math.Min(-30, Volume),
                    device: Choice.Device, channel: Choice.Channel) : null;
                ShowTest();
                ApplyTexts();
            };
            Resize += (s, e) => FitCinema();
        }

        static void FitRows(Control parent, int width)
        {
            foreach (Control c in parent.Controls)
                if (c is FlowLayoutPanel panel)
                {
                    if (panel.FlowDirection == FlowDirection.LeftToRight && panel.MaximumSize.Width != width)
                        panel.MaximumSize = new Size(width, 0);
                    FitRows(panel, width);
                }
        }

        bool fitPending;

        void FitCinema()
        {
            if (ClientSize.Width < 1 || map == null) return;
            fitPending = Choosing(this);
            if (fitPending) return;
            int available = CinemaRefresh.AvailableWidth(ClientSize.Width, VerticalScroll.Visible, SystemInformation.VerticalScrollBarWidth);
            int w = Math.Max(ScaleWidth(300), Math.Min(ScaleWidth(740), available - ScaleWidth(68)));
            FitRows(root, w);
            speakerStatus.MaximumSize = new Size(ScaleWidth(244), 0);
            pathText.MaximumSize = hints.MaximumSize = new Size(w, 0);
            txtStatus.Width = w;
            lblTest.Size = new Size(w - lblTest.Margin.Horizontal, lblTest.Font.Height + ScaleWidth(6));
            map.Width = w >= ScaleWidth(615) ? w - ScaleWidth(279) : Math.Min(w - ScaleWidth(8), ScaleWidth(465));
            map.Height = ScaleWidth(244);
            if (map.Parent != null) map.Parent.MaximumSize = new Size(w, 0);
            foreach (Control c in outputsPanel.Controls)
                if (c is FlowLayoutPanel) c.MaximumSize = new Size(w, 0);
        }

        void MixerTexts()
        {
            foreach (var entry in fields)
            {
                entry.Value.Text = L.T(entry.Key);
                entry.Value.Parent.Controls[1].AccessibleName = entry.Value.Text;
            }
            speaker.AccessibleName = selectedMeter.AccessibleName = L.T("hc.speaker");
            perChannel.Text = L.T("hc.perChannel");
            perChannel.Enabled = calibration == null;
            trimMute.Text = L.T("hc.silent");
            devicesOpen.Text = L.T("hc.devicesLevels");
            delaysOpen.Text = L.T("hc.measure");
            solo.Text = L.T(runtime?.Test is ChannelTest ? "hc.testStop" : "hc.solo");
            applyTrim.Text = tuning.Controls[tuning.Controls.Count - 1].Text = L.T("hc.applyMix");
            bool normal = step == 0 && profile.Hardware.Devices.Count > 0;
            pathText.Visible = strip.Visible = tuning.Visible = devicesOpen.Visible = delaysOpen.Visible = normal;
            devicesBox.Visible = normal && devicesOpen.Checked;
            delays.Visible = step == 4 || normal && delaysOpen.Checked;
            tuning.Enabled = normal && calibration == null && !waitingForDevice && !Starting;
            strip.Enabled = tuning.Enabled;
            UpdateSpeakerControls();
            if (runtime?.Test == null) map.Highlight(-1);
            if (!Choosing(this)) UpdatePath();
        }

        static string SourceText(ChannelLayout layout)
        {
            string name = layout.Equals(ChannelLayout.Mono) ? "1.0" : layout.Equals(ChannelLayout.Stereo) ? "2.0" :
                layout.Equals(ChannelLayout.Quad) ? "4.0" :
                layout.Equals(ChannelLayout.Surround51Side) || layout.Equals(ChannelLayout.Surround51Back) ? "5.1" : layout.Name;
            return layout.MaskReported ? name : L.T("hc.estimated", name);
        }

        void UpdatePath()
        {
            if (roomName == null || step != 0) return;
            var rt = runtime;
            string source = rt == null ? L.T(CinemaRefresh.Busy(Starting, waitingForDevice) ? "in.starting" : "hc.stopped") : SourceText(rt.SourceLayout);
            string process = rt?.Engine.StereoInNativeSource == true ? L.T("hc.detectedStereo") + " · " + cmbPreset.Text : cmbPreset.Text;
            string room = roomName.Length == 0 ? L.T("hc.setup.custom") : roomName;
            pathText.Text = source + "   →   " + process + "   →   " + room + " · " + L.T("hc.assigned", positions.Count);
        }

        Action SnapshotMix()
        {
            var edits = positions.ToArray();
            decimal dialog = dialogLevel.Value, bass = subLevel.Value, surround = surroundLevel.Value, fill = expansion.Value;
            return () =>
            {
                foreach (var p in edits)
                {
                    int index = selection.Find(p.Target.DeviceKey, p.Channel);
                    if (index >= 0) positions[index].Edit = p.Edit;
                }
                dialogLevel.Value = dialog;
                subLevel.Value = bass;
                surroundLevel.Value = surround;
                expansion.Value = fill;
                ChooseSpeaker();
            };
        }

        void LoadMix()
        {
            var hw = profile.Hardware;
            roomName = RoomLayout.Describe(profile) ?? "";
            selection = SpeakerSelection.Build(profile);
            readings = new SpeakerLevel[selection.Positions.Count];
            map.SetLayout(selection);
            speaker.Items.Clear();
            positions.Clear();
            foreach (var target in selection.Positions)
            {
                var dev = hw.Devices[target.DeviceIndex];
                int c = target.Channel;
                positions.Add(new Position { Target = target, Name = dev.Name,
                    Edit = c < dev.Trims.Count ? dev.Trims[c].Clone() : new ChannelTrim() });
            }
            speaker.Items.AddRange(positions.ToArray());
            if (step == 0 && positions.Count > 0)
                speaker.SelectedIndex = remembered == null ? 0 : selection.Find(remembered.DeviceKey, remembered.Channel);
            ChooseSpeaker();
            dialogLevel.Value = (decimal)hw.DialogDb;
            subLevel.Value = (decimal)hw.BassDb;
            surroundLevel.Value = (decimal)hw.SurroundDb;
            expansion.Value = hw.SurroundFill;
            subLevel.Enabled = positions.Any(p => p.Role == "LFE") || profile.Bass == null || profile.Bass.Destinations.Count > 0;
            dialogLevel.Enabled = positions.Any(p => p.Role == "FC");
            expansion.Enabled = positions.Any(p => p.Role == "SL" || p.Role == "SR") && positions.Any(p => p.Role == "BL" || p.Role == "BR");
            FitCinema();
        }

        void UpdateSpeakerControls()
        {
            bool chosen = Choice != null;
            trimGain.Enabled = trimDelay.Enabled = trimMute.Enabled = applyTrim.Enabled = chosen;
            solo.Enabled = selected && !chkMute.Checked && chosen;
            map.AccessibleName = chosen ? L.T("hc.speaker") + " · " + Choice : L.T("hc.speaker");
            if (!chosen)
            {
                selectedMeter.SetLevelDb(-90);
                speakerStatus.Text = L.T("hc.pickChannel");
            }
        }

        void ChooseSpeaker()
        {
            UpdateSpeakerControls();
            map.SelectChannel(speaker.SelectedIndex);
            if (Choice == null) return;
            if (step == 0) remembered = Choice.Target;
            editing = true;
            trimGain.Value = (decimal)Choice.Edit.GainDb;
            trimDelay.Value = (decimal)Choice.Edit.DelayMs;
            trimMute.Checked = Choice.Edit.Muted;
            editing = false;
        }

        void ApplyMix()
        {
            if (step != 0 || calibration != null || waitingForDevice) return;
            var hw = profile.Hardware;
            foreach (var p in positions)
            {
                var device = hw.Devices[p.Device];
                device.Trim(p.Channel);
                device.Trims[p.Channel] = p.Edit.Clone();
            }
            hw.DialogDb = (double)dialogLevel.Value;
            hw.BassDb = (double)subLevel.Value;
            hw.SurroundDb = (double)surroundLevel.Value;
            hw.SurroundFill = (int)expansion.Value;
            Save();
            if (Running) { StopRuntime(null); StartRuntime(); }
            else Status(L.T("hc.router.applied"));
        }

        void MonitorSpeakers(bool choosing)
        {
            Array.Clear(readings, 0, readings.Length);
            bool testing = runtime?.Test != null;
            for (int i = 0; i < positions.Count; i++)
            {
                var p = positions[i];
                var d = profile.Hardware.Devices[p.Device];
                bool mute = !testing && p.Channel < d.Trims.Count && d.Trims[p.Channel].Muted;
                bool missing = !(cmbOutputs[p.Device].SelectedItem is AudioDeviceInfo);
                int db = runtime?.TakeChannelDb(p.Device, p.Channel) ?? -90;
                if (Choice == p && step == 0)
                {
                    if (missing || mute) db = -90;
                    selectedMeter.SetLevelDb(db);
                    if (!choosing) speakerStatus.Text = missing ? L.T("hc.unavailable") : mute ? L.T("common.mute") :
                        db > -90 ? db + " dBFS" : "—";
                }
                readings[i].Observe(db, mute, missing);
            }
            map.UpdateLevels(readings);
            if (step == 0 && !choosing) UpdatePath();
        }
    }
}
