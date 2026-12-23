using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using WireSnd.Core.HomeCinema;
using WireSnd.Core.Localization;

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
            public string Side;   // a key: left or right speaker of a pair, else null
            public override string ToString() => L.T("hc.physical", Side == null ? Role : Role + " · " + L.T(Side), Channel + 1, Device + 1, Name);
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
        readonly Label trimName = new Label { AutoSize = true, Anchor = AnchorStyles.Left };
        Ui.DbSlider trimGain, dialog, bassLevel, surroundLevel;
        // "Sound": the three levels of the whole room.
        readonly Label soundTitle = new Label { AutoSize = true, Tag = "bold" };
        readonly TableLayoutPanel soundGrid = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 3 };
        readonly List<Label> soundNames = new List<Label>(), soundHints = new List<Label>();
        readonly Button resetMix = new Button { AutoSize = true };
        // A slider moves many times a second; the file is written once it rests.
        readonly Timer saveTimer = new Timer { Interval = 500 };
        readonly RadioButton sideLeft = new RadioButton { AutoSize = true }, sideBoth = new RadioButton { AutoSize = true },
            sideRight = new RadioButton { AutoSize = true };
        readonly FlowLayoutPanel sides = Row();
        readonly Label oneSpeaker = new Label { AutoSize = true, Tag = "warning" };
        readonly Button bothSpeakers = new Button { AutoSize = true };
        readonly List<Position> positions = new List<Position>();
        SpeakerSelection selection;
        SpeakerLevel[] readings = Array.Empty<SpeakerLevel>();
        SpeakerPosition remembered;
        readonly CinemaChannelChoice channelChoice = new CinemaChannelChoice();
        int rememberedOther = -1;
        bool editing;
        string roomName;
        Position Choice => channelChoice.Index < 0 ? null : positions[channelChoice.Index];

        static NumericUpDown Number(int min, int max) => new NumericUpDown
        {
            Width = 80, Minimum = min, Maximum = max, DecimalPlaces = 1, Increment = 0.5m
        };

        void InitMixer()
        {
            trimGain = new Ui.DbSlider(-24, 6, db => { EditChosen(t => t.GainDb = db); SpeakerTexts(); MixEdited(); });
            trimGain.Bar.Width = 244;
            sides.Controls.AddRange(new Control[] { sideLeft, sideBoth, sideRight });
            strip.Controls.AddRange(new Control[] { speaker, sides, oneSpeaker, bothSpeakers, selectedMeter, speakerStatus,
                Row(trimName, trimGain.Value), trimGain.Bar, trimMute, solo });
            dialog = new Ui.DbSlider(-12, 6, db => { profile.Hardware.DialogDb = db; MixEdited(); });
            bassLevel = new Ui.DbSlider(-12, 6, db => { profile.Hardware.BassDb = db; MixEdited(); });
            surroundLevel = new Ui.DbSlider(-12, 6, db => { profile.Hardware.SurroundDb = db; MixEdited(); });
            foreach (var slider in new[] { dialog, bassLevel, surroundLevel }) AddSoundRow(slider);
            tuning.Controls.AddRange(new Control[] { soundTitle, soundGrid, resetMix });
            saveTimer.Tick += (s, e) => Save();
            resetMix.Click += (s, e) =>
            {
                profile.Hardware.DialogDb = profile.Hardware.BassDb = profile.Hardware.SurroundDb = 0;
                ShowSound();
                MixEdited();
            };
            devicesOpen.CheckedChanged += (s, e) => devicesBox.Visible = step == 0 && devicesOpen.Checked;
            delaysOpen.CheckedChanged += (s, e) => delays.Visible = step == 4 || step == 0 && delaysOpen.Checked;
            // the map too takes the TV as a whole; one side is chosen with the Left / Both / Right buttons only
            map.Picked += (index, both) => Pick(index, both || CentrePair(index));
            speaker.SelectedIndexChanged += (s, e) =>
            {
                // Keyboard navigation with the list closed can change the index directly.
                int index = speaker.SelectedIndex;
                if (index >= 0 && index != channelChoice.Index && channelChoice.Select(index, CentrePair(index), speaker.DroppedDown))
                    ChooseSpeaker();
            };
            // the list names one speaker; a centre of two is taken as a whole
            speaker.SelectionChangeCommitted += (s, e) => Pick(speaker.SelectedIndex, CentrePair(speaker.SelectedIndex));
            sideLeft.CheckedChanged += (s, e) => PickSide(sideLeft, false, false);
            sideBoth.CheckedChanged += (s, e) => PickSide(sideBoth, false, true);
            sideRight.CheckedChanged += (s, e) => PickSide(sideRight, true, false);
            bothSpeakers.Click += (s, e) => UseBothSpeakers();
            trimMute.CheckedChanged += (s, e) =>
            {
                if (editing) return;
                EditChosen(t => t.Muted = trimMute.Checked);
                MixEdited();
            };
            solo.Click += (s, e) =>
            {
                if (!Running) { Status(L.T("hc.testNeedsRun")); return; }
                if (Choice == null || calibration != null || chkMute.Checked || !selected) return;
                runtime.Test = runtime.Test == null ? new ChannelTest(profile.Hardware, 48000, Math.Min(-30, Volume),
                    device: Choice.Device, channel: Choice.Channel, secondChannel: Other?.Channel ?? -1) : null;
                ShowTest();
                ApplyTexts();
            };
            Resize += (s, e) => FitCinema();
        }

        void AddSoundRow(Ui.DbSlider slider)
        {
            var name = new Label { AutoSize = true, Anchor = AnchorStyles.Left };
            var hint = new Label { AutoSize = true, Anchor = AnchorStyles.Left, Tag = "hint" };
            int row = soundNames.Count * 2;
            soundGrid.Controls.Add(name, 0, row);
            soundGrid.Controls.Add(slider.Bar, 1, row);
            soundGrid.Controls.Add(slider.Value, 2, row);
            soundGrid.Controls.Add(hint, 1, row + 1);
            soundGrid.SetColumnSpan(hint, 2);
            soundNames.Add(name);
            soundHints.Add(hint);
        }

        /// <summary>A level or mute was edited: the running engine takes it without a restart, the file a moment later.</summary>
        void MixEdited()
        {
            ApplyMix();
            saveTimer.Stop();
            saveTimer.Start();
        }

        void ApplyMix()
        {
            try { runtime?.Engine.UpdateMix(profile.Hardware); }
            catch (Exception e) { journal(e.Message); }
        }

        /// <summary>Writes an edit that still waits for the timer, before the profile is replaced, copied or left.</summary>
        void FlushSave()
        {
            if (saveTimer.Enabled) Save();
        }

        bool CentrePair(int index) => selection?.Pair(index) != null && selection.Positions[index].Role == "FC";

        /// <summary>The other speaker of the pair while both are edited together, else null.</summary>
        Position Other
        {
            get
            {
                if (!channelChoice.Both || !(selection?.Pair(channelChoice.Index) is (int left, int right))) return null;
                return positions[channelChoice.Index == left ? right : left];
            }
        }

        static readonly ChannelTrim Untouched = new ChannelTrim();

        /// <summary>The trim of the profile, to read. A speaker without one gets it only when it is edited.</summary>
        ChannelTrim TrimOf(Position p)
        {
            var trims = profile.Hardware.Devices[p.Device].Trims;
            return p.Channel < trims.Count ? trims[p.Channel] : Untouched;
        }

        ChannelTrim OwnTrim(Position p) => profile.Hardware.Devices[p.Device].Trim(p.Channel);

        void EditChosen(Action<ChannelTrim> change)
        {
            if (editing || step != 0 || Choice == null) return;
            change(OwnTrim(Choice));
            if (Other != null) change(OwnTrim(Other));
        }

        void Pick(int index, bool both)
        {
            if (!channelChoice.Select(index, both)) return;
            speaker.SelectedIndex = index;
            ChooseSpeaker();
        }

        void PickSide(RadioButton button, bool right, bool both)
        {
            if (!editing && button.Checked && selection.Pair(channelChoice.Index) is (int l, int r)) Pick(right ? r : l, both);
        }

        bool CenterOnOneSpeaker => Choice != null &&
            Speakers.CenterOnOneSpeaker(Speakers.Describe(profile, profile.Hardware.Devices[Choice.Device]));

        /// <summary>The "5.1" layout gave the second speaker of a TV to the subwoofer: give it back to the centre.</summary>
        void UseBothSpeakers()
        {
            if (step != 0 || calibration != null || !CenterOnOneSpeaker) return;
            if (MessageBox.Show(this, L.T("hc.bothSpeakersConfirm"), bothSpeakers.Text, MessageBoxButtons.YesNo,
                MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            HomeCinemaProfile changed;
            try
            {
                changed = Speakers.CenterOnBothSpeakers(profile, Choice.Device);
                BassManagement.ShareBassWithRears(changed);
                _ = new HomeCinemaEngine(changed, 48000, ChannelLayout.Stereo);
            }
            catch (Exception e) { Status(DeviceError(e)); return; }
            bool restart = Active;
            if (restart) StopRuntime(null);
            FlushSave();
            var target = Choice;
            profile = changed;
            router?.Dispose();
            router = null;
            BuildDeviceControls(endpoints);   // devices chosen but not started yet stay chosen
            Pick(selection.Find(target.Target.DeviceKey, 0), true);
            ApplyTexts();
            style(this);
            Save();
            if (restart) StartRuntime();
            else Status(L.T("hc.router.applied"));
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
            speakerStatus.MaximumSize = oneSpeaker.MaximumSize = new Size(ScaleWidth(244), 0);
            pathText.MaximumSize = hints.MaximumSize = new Size(w, 0);
            txtStatus.Width = w;
            lblTest.Size = new Size(w - lblTest.Margin.Horizontal, lblTest.Font.Height + ScaleWidth(6));
            map.Width = w >= ScaleWidth(615) ? w - ScaleWidth(279) : Math.Min(w - ScaleWidth(8), ScaleWidth(465));
            map.Height = ScaleWidth(244);
            trimGain.Bar.Width = ScaleWidth(244);
            trimGain.Bar.Height = ScaleWidth(30);
            trkVolume.Width = Math.Min(ScaleWidth(320), w);
            FitSound(w);
            lblTrimDelay.MaximumSize = new Size(w, 0);
            if (map.Parent != null) map.Parent.MaximumSize = new Size(w, 0);
            foreach (Control c in outputsPanel.Controls)
                if (c is FlowLayoutPanel) c.MaximumSize = new Size(w, 0);
        }

        void FitSound(int w)
        {
            int names = soundNames.Count == 0 ? 0 : soundNames.Max(x => x.PreferredWidth);
            int value = ScaleWidth(72), gap = ScaleWidth(12);
            int bar = Math.Max(ScaleWidth(120), Math.Min(ScaleWidth(320), w - names - value - 2 * gap));
            foreach (var slider in new[] { dialog, bassLevel, surroundLevel })
            {
                slider.Bar.Size = new Size(bar, ScaleWidth(30));
                slider.Bar.Margin = Padding.Empty;
                slider.Value.MinimumSize = new Size(value, 0);
            }
            foreach (var name in soundNames) name.Margin = new Padding(0, 0, gap, 0);
            foreach (var hint in soundHints)
            {
                hint.MaximumSize = new Size(bar + value - ScaleWidth(8), 0);
                hint.Margin = new Padding(ScaleWidth(8), 0, 0, ScaleWidth(10));
            }
            soundTitle.Margin = new Padding(3, ScaleWidth(14), 3, ScaleWidth(6));
            foreach (var header in new[] { devicesOpen, delaysOpen, more }) header.Margin = new Padding(3, ScaleWidth(12), 3, ScaleWidth(3));
        }

        void SpeakerTexts()
        {
            trimName.Text = trimGain.Bar.AccessibleName = L.T("hc.trim");
            trimMute.Text = L.T(Other != null ? "hc.silentBoth" : "hc.silent");
            if (Choice == null)
            {
                trimGain.Value.Text = "";
                lblTrimDelay.Text = L.T("hc.pickChannel");
                return;
            }
            double gain = TrimOf(Choice).GainDb;
            var other = Other;
            // the two of a pair may differ: both are shown, the left one first
            if (other != null && TrimOf(other).GainDb != gain)
            {
                bool leftFirst = Choice.Side == "hc.side.left";
                trimGain.Value.Text = Ui.DbSlider.Format(TrimOf(leftFirst ? Choice : other).GainDb) + " / " +
                    Ui.DbSlider.Format(TrimOf(leftFirst ? other : Choice).GainDb);
            }
            else trimGain.Value.Text = Ui.DbSlider.Format(gain);
            string name = Choice.Role + (Choice.Side == null ? "" : " · " + L.T(other != null ? "hc.side.both" : Choice.Side)) + " · " + Choice.Name;
            lblTrimDelay.Text = trimDelay.AccessibleName = L.T("hc.extraDelay", name);
        }

        void ShowSound()
        {
            var hw = profile.Hardware;
            dialog.Show(hw.DialogDb);
            bassLevel.Show(hw.BassDb);
            surroundLevel.Show(hw.SurroundDb);
        }

        void EnableSound()
        {
            dialog.Bar.Enabled = positions.Any(p => p.Role == "FC");
            bassLevel.Bar.Enabled = positions.Any(p => p.Role == "LFE") || profile.Bass == null || profile.Bass.Destinations.Count > 0;
        }

        void MixerTexts()
        {
            soundTitle.Text = L.T("hc.sound");
            string[] names = { "hc.dialog", "hc.sub", "hc.surround" }, hintKeys = { "hc.voiceHint", "hc.bassHint", "hc.aroundHint" };
            var sliders = new[] { dialog, bassLevel, surroundLevel };
            for (int i = 0; i < sliders.Length; i++)
            {
                soundNames[i].Text = sliders[i].Bar.AccessibleName = L.T(names[i]);
                soundHints[i].Text = sliders[i].Bar.AccessibleDescription = L.T(hintKeys[i]);
            }
            resetMix.Text = L.T("hc.mixReset");
            speaker.AccessibleName = selectedMeter.AccessibleName = L.T("hc.speaker");
            perChannel.Text = L.T("hc.perChannel");
            perChannel.Enabled = calibration == null;
            sideLeft.Text = L.T("hc.side.left");
            sideBoth.Text = L.T("hc.side.both");
            sideRight.Text = L.T("hc.side.right");
            sides.AccessibleName = L.T("hc.speaker");
            oneSpeaker.Text = L.T("hc.oneSpeaker");
            bothSpeakers.Text = L.T("hc.bothSpeakers");
            devicesOpen.Text = L.T("hc.devicesLevels");
            delaysOpen.Text = L.T("hc.measure");
            solo.Text = L.T(runtime?.Test is ChannelTest ? "hc.testStop" : "hc.solo");
            bool normal = step == 0 && profile.Hardware.Devices.Count > 0;
            chkAutoPlay.Visible = pathText.Visible = strip.Visible = tuning.Visible = devicesOpen.Visible = delaysOpen.Visible = normal;
            trimDelayRow.Visible = normal;
            devicesBox.Visible = normal && devicesOpen.Checked;
            delays.Visible = step == 4 || normal && delaysOpen.Checked;
            tuning.Enabled = normal && calibration == null && !waitingForDevice && !Starting;
            strip.Enabled = tuning.Enabled;
            UpdateSpeakerControls();
            SpeakerTexts();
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
            string source = rt == null ? L.T(waitingForDevice ? "hc.waiting" : Starting ? "in.starting" : "hc.stopped") : SourceText(rt.SourceLayout);
            string process = rt?.Engine.StereoInNativeSource == true ? L.T("hc.detectedStereo") + " · " + ModeName : ModeName;
            var content = rt?.Engine.AutoContent;
            if (content != null) process += " · " + L.T(content == StereoContent.Speech ? "hc.auto.speech" : content == StereoContent.Music ? "hc.auto.music" : "hc.auto.mixed");
            string room = roomName.Length == 0 ? L.T("hc.setup.custom") : roomName;
            pathText.Text = source + "   →   " + process + "   →   " + room + " · " + L.T("hc.assigned", positions.Count);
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
                string side = selection.Pair(positions.Count) is (int left, int right) ?
                    positions.Count == left ? "hc.side.left" : "hc.side.right" : null;
                positions.Add(new Position { Target = target, Name = dev.Name, Side = side });
            }
            speaker.Items.AddRange(positions.ToArray());
            if (step == 0)
            {
                channelChoice.Restore(selection, remembered, rememberedOther);
                if (remembered == null && CentrePair(channelChoice.Index)) channelChoice.Select(channelChoice.Index, true);
            }
            else channelChoice.Select(-1, false);
            speaker.SelectedIndex = channelChoice.Index;
            ChooseSpeaker();
            ShowSound();
            EnableSound();
            FitCinema();
        }

        void UpdateSpeakerControls()
        {
            bool chosen = Choice != null;
            trimGain.Bar.Enabled = trimMute.Enabled = chosen;
            trimDelay.Enabled = chosen && step == 0 && calibration == null && !CinemaRefresh.Busy(Starting, waitingForDevice);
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
            map.SelectChannel(channelChoice.Index, Other != null);
            sides.Visible = selection?.Pair(channelChoice.Index) != null;
            oneSpeaker.Visible = bothSpeakers.Visible = step == 0 && CenterOnOneSpeaker;
            if (Choice == null) { SpeakerTexts(); return; }
            if (step == 0)
            {
                remembered = Choice.Target;
                rememberedOther = Other?.Channel ?? -1;
            }
            editing = true;
            sideBoth.Checked = Other != null;
            sideLeft.Checked = Other == null && Choice.Side == "hc.side.left";
            sideRight.Checked = Other == null && Choice.Side == "hc.side.right";
            var trim = TrimOf(Choice);
            trimGain.Show(trim.GainDb);
            trimDelay.Value = (decimal)Math.Max(0, Math.Min(2000, trim.DelayMs));
            trimMute.Checked = trim.Muted && (Other == null || TrimOf(Other).Muted);
            editing = false;
            SpeakerTexts();
        }

        void MonitorSpeakers(bool choosing)
        {
            Array.Clear(readings, 0, readings.Length);
            bool testing = runtime?.Test != null;
            var other = Other;
            string pairText = "";
            int pairDb = -90;
            for (int i = 0; i < positions.Count; i++)
            {
                var p = positions[i];
                var d = profile.Hardware.Devices[p.Device];
                bool mute = !testing && p.Channel < d.Trims.Count && d.Trims[p.Channel].Muted;
                bool missing = !availableOutputs.Contains(endpoints.Output(d));
                int db = runtime?.TakeChannelDb(p.Device, p.Channel) ?? -90;
                if (other != null && step == 0 && (p == Choice || p == other))
                {
                    int shown = missing || mute ? -90 : db;
                    pairDb = Math.Max(pairDb, shown);
                    pairText += (pairText.Length == 0 ? "" : "   ") + L.T(p.Side + ".short") + " " +
                        (missing ? "!" : mute ? "×" : shown > -90 ? shown + " dBFS" : "—");
                }
                else if (Choice == p && step == 0)
                {
                    if (missing || mute) db = -90;
                    selectedMeter.SetLevelDb(db);
                    if (!choosing) speakerStatus.Text = missing ? L.T("hc.unavailable") : mute ? L.T("common.mute") :
                        db > -90 ? db + " dBFS" : "—";
                }
                readings[i].Observe(db, mute, missing);
            }
            if (pairText.Length != 0)
            {
                selectedMeter.SetLevelDb(pairDb);
                if (!choosing) speakerStatus.Text = pairText;
            }
            map.UpdateLevels(readings);
            if (step == 0 && !choosing) UpdatePath();
        }
    }
}
