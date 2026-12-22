using System;
using WireSnd.Core.Localization;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace WireSnd.App.WinForms.Ui
{
    /// <summary>
    /// The small borderless window that pops up over the tray (like the volume mixer of Windows): what is playing, the
    /// state of the group, the rooms with volume / mute / level and two links. It closes when it loses the focus, on Esc
    /// and on a second click on the tray icon (the owner decides that by <see cref="ClosedAtMs"/>).
    /// Sizes are device pixels computed from the DPI of the monitor it is shown on.
    /// </summary>
    sealed class TrayPanel : Form
    {
        public const int WidthDp = 390;
        public readonly Button SwitchMode = new Button { AutoSize = true }, Play = new Button { AutoSize = true };
        public readonly TrackBar Volume = new TrackBar { TickStyle = TickStyle.None, AutoSize = false };
        readonly Label level = new Label { AutoSize = true };
        readonly FlowLayoutPanel quick = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty };

        public void SetVolume(bool cinema, int value)
        {
            if (Volume.Capture) return;
            Volume.Minimum = cinema ? -60 : 0;
            Volume.Maximum = cinema ? 0 : 100;
            Volume.Value = value;
            level.Text = value + (cinema ? " dB" : " %");
            Volume.AccessibleName = L.T("hc.volume");
            listHost.Visible = LinkRooms.Visible = !cinema;
        }

        public readonly Label LblNow = new Label { Name = "lblTrayNow", AutoSize = true, Margin = Padding.Empty };
        public readonly Label LblState = new Label { Name = "lblTrayState", AutoSize = true, Tag = "bold", Margin = Padding.Empty };
        public readonly LinkLabel LinkOpen = new LinkLabel { Name = "linkTrayOpen", Text = L.T("tray.openApp"), AutoSize = true, Margin = Padding.Empty };
        public readonly LinkLabel LinkRooms = new LinkLabel { Name = "linkTrayRooms", Text = L.T("tray.roomsDetail"), AutoSize = true, Margin = Padding.Empty };

        public event Action OpenMain, OpenRooms;

        /// <summary>When the panel was hidden (ms of <see cref="NowMs"/>): a click on the tray icon just after it is the click that closed it.</summary>
        public long ClosedAtMs = long.MinValue / 2;

        readonly RoomsList list;
        readonly Panel listHost = new Panel { Name = "panelTrayRooms", AutoScroll = true, Margin = Padding.Empty };
        readonly TableLayoutPanel root = new TableLayoutPanel { Name = "layoutTray", ColumnCount = 1, Dock = DockStyle.Fill, Margin = Padding.Empty };
        readonly FlowLayoutPanel links = new FlowLayoutPanel { Name = "panelTrayLinks", AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Margin = Padding.Empty };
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

            for (int i = 0; i < 5; i++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.Controls.Add(LblNow, 0, 0);
            root.Controls.Add(LblState, 0, 1);
            list.Dock = DockStyle.Top;
            listHost.Controls.Add(list);
            listHost.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Play.Tag = "primary";
            quick.Controls.AddRange(new Control[] { Play, SwitchMode, Volume, level });
            quick.SetFlowBreak(SwitchMode, true);
            root.Controls.Add(quick, 0, 2);
            root.Controls.Add(listHost, 0, 3);
            links.Controls.Add(LinkOpen);
            links.Controls.Add(LinkRooms);
            root.Controls.Add(links, 0, 4);
            Controls.Add(root);

            LblNow.Visible = false;
            LinkOpen.LinkClicked += (s, e) => { Hide(); OpenMain?.Invoke(); };
            LinkRooms.LinkClicked += (s, e) => { Hide(); OpenRooms?.Invoke(); };
            Deactivate += (s, e) => { if (Visible) Hide(); };
            VisibleChanged += (s, e) => { if (!Visible) ClosedAtMs = NowMs; };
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
                if (modern)
                {
                    LinkOpen.LinkColor = LinkRooms.LinkColor = Theme.Accent;
                    LinkOpen.ActiveLinkColor = LinkRooms.ActiveLinkColor = Theme.AccentHover;
                    LinkOpen.LinkBehavior = LinkRooms.LinkBehavior = LinkBehavior.HoverUnderline;
                }
                else
                {
                    LinkOpen.LinkColor = LinkRooms.LinkColor = Color.FromArgb(0, 0, 255);
                    LinkOpen.ActiveLinkColor = LinkRooms.ActiveLinkColor = Color.Red;
                    LinkOpen.LinkBehavior = LinkRooms.LinkBehavior = LinkBehavior.SystemDefault;
                }
                Invalidate();
            }
        }

        /// <summary>The language changed.</summary>
        public void ApplyTexts()
        {
            LinkOpen.Text = L.T("tray.openApp");
            LinkRooms.Text = L.T("tray.roomsDetail");
            list.Retranslate();
        }

        public void SetTexts(string nowPlaying, string state)
        {
            string np = string.IsNullOrEmpty(nowPlaying) ? "" : L.T("pl.nowPlaying", nowPlaying);
            if (LblNow.Text != np) LblNow.Text = np;
            LblNow.Visible = np.Length > 0;
            if (LblState.Text != state) LblState.Text = state;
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
                LblNow.MaximumSize = new Size(inner, 0);
                LblState.MaximumSize = new Size(inner, 0);
                LblNow.Margin = new Padding(0, 0, 0, Dp(4));
                LblState.Margin = new Padding(0, 0, 0, Dp(8));
                links.Margin = new Padding(0, Dp(8), 0, 0);
                LinkRooms.Margin = new Padding(Dp(24), 0, 0, 0);
                list.FitWidth(inner);
                int listH = list.GetPreferredSize(new Size(inner, 0)).Height;

                links.MaximumSize = new Size(inner, 0);
                quick.MaximumSize = new Size(inner, 0);
                Volume.Size = new Size(inner - Dp(85), Dp(30));
                int others = quick.GetPreferredSize(new Size(inner, 0)).Height + pad * 2 + 2 + links.GetPreferredSize(new Size(inner, 0)).Height + links.Margin.Vertical
                    + (LblNow.Visible ? LblNow.GetPreferredSize(new Size(inner, 0)).Height + LblNow.Margin.Vertical : 0)
                    + LblState.GetPreferredSize(new Size(inner, 0)).Height + LblState.Margin.Vertical;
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
