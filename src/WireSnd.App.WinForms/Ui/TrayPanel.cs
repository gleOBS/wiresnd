using System;
using WireSnd.Core.Localization;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace WireSnd.App.WinForms.Ui
{
    /// <summary>
    /// The small borderless window that pops up over the tray (like the volume mixer of Windows). Multiroom: what is
    /// playing, the state of the group, the rooms with volume / mute / level. Home Cinema: start, mode, night, volume and
    /// mute, nothing of Multiroom. It closes when it loses the focus, on Esc
    /// and on a second click on the tray icon (the owner decides that by <see cref="ClosedAtMs"/>).
    /// Sizes are device pixels computed from the DPI of the monitor it is shown on.
    /// </summary>
    sealed class TrayPanel : Form
    {
        public const int WidthDp = 390;
        public readonly Button SwitchMode = new Button { AutoSize = true },
            Play = new Button { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Tag = "primary" };
        public readonly Button BtnOpen = new Button { Name = "btnTrayOpen", AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink },
            BtnRooms = new Button { Name = "btnTrayRooms", AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        // Home Cinema decides what is checked, so a click only asks for a change.
        public readonly RadioButton Music = Segment("radioTrayMusic"), Surround = Segment("radioTraySurround");
        public readonly ToggleSwitch Night = new ToggleSwitch { Name = "btnTrayNight", AutoSize = true, AutoCheck = false },
            Mute = new ToggleSwitch { Name = "btnTrayMute", AutoSize = true, AutoCheck = false };
        public readonly TrackBar Volume = new TrackBar { TickStyle = TickStyle.None, AutoSize = false };
        readonly Label level = new Label { AutoSize = true };
        readonly FlowLayoutPanel quick = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty };
        readonly FlowLayoutPanel volumeRow = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty };
        readonly TableLayoutPanel modes = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        bool cinema, setupNeeded;

        static RadioButton Segment(string name) => new RadioButton
        {
            Name = name, Appearance = Appearance.Button, AutoCheck = false, Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter, FlatStyle = FlatStyle.Flat,
        };

        public void SetVolume(bool cinema, int value)
        {
            if (Volume.Capture) return;
            Volume.Minimum = cinema ? -60 : 0;
            Volume.Maximum = cinema ? 0 : 100;
            Volume.Value = value;
            level.Text = value + (cinema ? " dB" : " %");
            Volume.AccessibleName = L.T("hc.volume");
        }

        /// <summary>Which of the two panels is shown; <paramref name="setup"/>: Home Cinema has no speakers yet, or its
        /// wizard is open.</summary>
        public void SetContent(bool cinema, bool setup)
        {
            this.cinema = cinema;
            setupNeeded = cinema && setup;
            LblTitle.Visible = LblSub.Visible = cinema;
            LblState.Visible = SwitchMode.Visible = listHost.Visible = BtnRooms.Visible = !cinema;
            modes.Visible = Night.Visible = Mute.Visible = cinema && !setup;
            volumeRow.Visible = !setupNeeded;
            Play.AutoSize = BtnOpen.AutoSize = !cinema;
        }

        /// <summary>The state of Home Cinema as its page has it.</summary>
        public void SetCinema(string mode, string music, string surround, bool night, bool mute, bool canChange)
        {
            Music.Checked = mode == music;
            Surround.Checked = mode == surround;
            Music.TabStop = !Surround.Checked;
            Surround.TabStop = Surround.Checked;
            Night.Checked = night;
            Mute.Checked = mute;
            Music.Enabled = Surround.Enabled = Night.Enabled = canChange;
            PaintSegment(Music);
            PaintSegment(Surround);
        }

        /// <summary>The chosen half is filled. After the page style, which knows nothing of this.</summary>
        void PaintSegment(RadioButton b)
        {
            bool on = b.Checked;
            Color fill = modern ? Theme.Action : SystemColors.Highlight;
            b.UseVisualStyleBackColor = false;
            b.FlatStyle = FlatStyle.Flat;
            b.BackColor = on ? fill : modern ? Theme.ButtonBack : SystemColors.Control;
            b.ForeColor = on ? (modern && !SystemInformation.HighContrast ? Color.White : SystemColors.HighlightText)
                : modern ? Theme.Text : SystemColors.ControlText;
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.BorderColor = on ? fill : modern ? Theme.Divider : SystemColors.ControlDark;
            b.FlatAppearance.CheckedBackColor = fill;
            b.FlatAppearance.MouseOverBackColor = on ? fill : modern ? Theme.ButtonHover : SystemColors.ControlLight;
            b.FlatAppearance.MouseDownBackColor = on ? fill : modern ? Theme.ButtonDown : SystemColors.ControlLight;
        }

        public readonly Label LblTitle = new Label { Name = "lblTrayTitle", AutoSize = true, Tag = "bold", Margin = Padding.Empty };
        public readonly Label LblSub = new Label { Name = "lblTrayCinemaState", AutoSize = true, Tag = "hint", Margin = Padding.Empty };
        public readonly Label LblNow = new Label { Name = "lblTrayNow", AutoSize = true, Margin = Padding.Empty };
        public readonly Label LblState = new Label { Name = "lblTrayState", AutoSize = true, Tag = "bold", Margin = Padding.Empty };

        public event Action OpenMain, OpenRooms;

        /// <summary>When the panel was hidden (ms of <see cref="NowMs"/>): a click on the tray icon just after it is the click that closed it.</summary>
        public long ClosedAtMs = long.MinValue / 2;

        readonly RoomsList list;
        readonly Panel listHost = new Panel { Name = "panelTrayRooms", AutoScroll = true, Margin = Padding.Empty };
        readonly TableLayoutPanel root = new TableLayoutPanel { Name = "layoutTray", ColumnCount = 1, Dock = DockStyle.Fill, Margin = Padding.Empty };
        readonly FlowLayoutPanel buttons = new FlowLayoutPanel { Name = "panelTrayLinks", AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Margin = Padding.Empty };
        bool modern = true, fitting;
        bool atRight = true, growUp = true;
        Rectangle area;

        public TrayPanel(RoomsList rooms)
        {
            list = rooms;
            Name = "trayPanel";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;
            Padding = new Padding(1);

            for (int i = 0; i < 10; i++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.Controls.Add(LblTitle, 0, 0);
            root.Controls.Add(LblSub, 0, 1);
            root.Controls.Add(LblNow, 0, 2);
            root.Controls.Add(LblState, 0, 3);
            list.Dock = DockStyle.Top;
            listHost.Controls.Add(list);
            listHost.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            quick.Controls.AddRange(new Control[] { Play, SwitchMode });
            root.Controls.Add(quick, 0, 4);
            for (int i = 0; i < 2; i++) modes.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            modes.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            modes.Controls.Add(Music, 0, 0);
            modes.Controls.Add(Surround, 1, 0);
            root.Controls.Add(modes, 0, 5);
            root.Controls.Add(Night, 0, 6);
            volumeRow.Controls.AddRange(new Control[] { Volume, level });
            root.Controls.Add(volumeRow, 0, 7);
            root.Controls.Add(Mute, 0, 8);
            root.Controls.Add(listHost, 0, 9);
            buttons.Controls.Add(BtnOpen);
            buttons.Controls.Add(BtnRooms);
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.Controls.Add(buttons, 0, 10);
            Controls.Add(root);

            LblNow.Visible = false;
            Texts();
            BtnOpen.Click += (s, e) => { Hide(); OpenMain?.Invoke(); };
            BtnRooms.Click += (s, e) => { Hide(); OpenRooms?.Invoke(); };
            Deactivate += (s, e) => { if (Visible) Hide(); };
            VisibleChanged += (s, e) =>
            {
                if (Visible) return;
                ClosedAtMs = NowMs;
                // A mode button that gets the focus is clicked: the panel never opens with the focus on one.
                ActiveControl = Play;
            };
            Paint += (s, e) =>
            {
                using (var pen = new Pen(modern ? Theme.Divider : SystemColors.ControlDark))
                    e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
            };
        }

        public static long NowMs => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

        int Dp(int v) => (int)Math.Round(v * DeviceDpi / 96f);

        public bool Modern
        {
            get => modern;
            set
            {
                modern = value;
                BackColor = modern ? Theme.Content : SystemColors.Control;
                Invalidate();
            }
        }

        /// <summary>The language changed.</summary>
        public void ApplyTexts()
        {
            Texts();
            list.Retranslate();
        }

        void Texts()
        {
            BtnOpen.Text = L.T("tray.openApp");
            BtnRooms.Text = L.T("tray.roomsDetail");
            LblTitle.Text = L.T("nav.cinema");
            Music.Text = L.T("tray.music");
            Surround.Text = L.T("tray.surround");
            Night.Text = L.T("tray.night");
            Mute.Text = L.T("hc.mute");
        }

        public void SetTexts(string nowPlaying, string state)
        {
            string np = string.IsNullOrEmpty(nowPlaying) ? "" : L.T("pl.nowPlaying", nowPlaying);
            if (LblNow.Text != np) LblNow.Text = np;
            LblNow.Visible = np.Length > 0;
            if (LblState.Text != state) LblState.Text = LblSub.Text = state;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { Hide(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        /// <summary>Shows the panel in the corner of the work area on the side of the taskbar, on the monitor of the cursor.</summary>
        public void ShowNearTray(Point cursor)
        {
            var screen = Screen.FromPoint(cursor);
            Rectangle wa = screen.WorkingArea, b = screen.Bounds;
            area = wa;
            atRight = true;
            growUp = true;
            if (wa.Left > b.Left) atRight = false;      // taskbar on the left: the corner next to it
            else if (wa.Top > b.Top) growUp = false;    // taskbar on top
            // taskbar on the right or at the bottom, or hidden: the lower right corner

            Opacity = 0;
            // inside the right monitor before the first paint, so the window gets the DPI of that monitor
            Location = new Point(atRight ? wa.Right - 10 : wa.Left + 1, growUp ? wa.Bottom - 10 : wa.Top + 1);
            ActiveControl = Play;
            if (!Visible) Show();
            Fit(true);
            Opacity = 1;
            Activate();
        }

        /// <summary>The height follows the list of rooms; the corner stays where it is. Cheap when nothing changed.</summary>
        public void Fit(bool force)
        {
            if (fitting || !Visible || IsDisposed) return;
            fitting = true;
            try
            {
                int w = Math.Min(Dp(WidthDp), Math.Max(Dp(220), area.Width - Dp(16))), pad = Dp(12), inner = w - 2 * pad - 2;
                if (root.Padding.All != pad) root.Padding = new Padding(pad);
                LblTitle.MaximumSize = LblSub.MaximumSize = LblNow.MaximumSize = LblState.MaximumSize = new Size(inner, 0);
                LblTitle.Margin = new Padding(0, 0, 0, Dp(2));
                LblSub.Margin = new Padding(0, 0, 0, Dp(10));
                LblNow.Margin = new Padding(0, 0, 0, Dp(4));
                LblState.Margin = new Padding(0, 0, 0, Dp(8));
                modes.Size = new Size(inner, Dp(36));
                modes.Margin = new Padding(0, Dp(10), 0, 0);
                Music.Margin = new Padding(0, 0, Dp(2), 0);
                Surround.Margin = new Padding(Dp(2), 0, 0, 0);
                Night.Margin = new Padding(0, Dp(8), 0, 0);
                volumeRow.Margin = new Padding(0, Dp(8), 0, 0);
                Mute.Margin = new Padding(0, Dp(4), 0, 0);
                buttons.Margin = new Padding(0, Dp(cinema ? 12 : 8), 0, 0);
                Play.Margin = cinema ? Padding.Empty : new Padding(0, 0, Dp(8), 0);
                BtnOpen.Margin = cinema ? Padding.Empty : new Padding(0, 0, Dp(8), 0);
                BtnRooms.Margin = Padding.Empty;
                if (cinema) Play.Size = BtnOpen.Size = new Size(inner, Dp(36));
                list.FitWidth(inner);
                int listH = list.GetPreferredSize(new Size(inner, 0)).Height;

                buttons.MaximumSize = new Size(inner, 0);
                quick.MaximumSize = new Size(inner, 0);
                Volume.Size = new Size(inner - Dp(70), Dp(30));
                int others = pad * 2 + 2;
                foreach (Control c in root.Controls)
                    if (c.Visible && c != listHost)
                        others += (c == modes ? modes.Height : c.GetPreferredSize(new Size(inner, 0)).Height) + c.Margin.Vertical;
                int maxList = Math.Max(Dp(80), (int)(area.Height * 0.8) - others - Dp(16));
                int lh = Math.Max(Dp(24), Math.Min(listH, maxList));
                listHost.AutoScroll = listH > lh;
                listHost.MinimumSize = new Size(0, lh);
                listHost.MaximumSize = new Size(0, lh);
                int h = others + (listHost.Visible ? lh : 0);

                int m = Dp(8);
                int x = atRight ? area.Right - w - m : area.Left + m;
                int y = growUp ? area.Bottom - h - m : area.Top + m;
                var want = new Rectangle(x, y, w, h);
                if (force || Bounds != want) Bounds = want;
            }
            finally { fitting = false; }
        }
    }
}
