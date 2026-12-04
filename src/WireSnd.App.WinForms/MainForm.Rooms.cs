using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using WireSnd.App.WinForms.Ui;
using WireSnd.Core.Session;

namespace WireSnd.App.WinForms
{
    // Rooms: this PC's own room (name, volume, mute, trim — the page "Приём"), the list of all rooms of the group (the page
    // "Комнаты" and the flyout panel, one RoomsList class, one data adapter) and the flyout itself.
    sealed partial class MainForm
    {
        readonly TextBox txtRoom = new TextBox { Width = 180, MaxLength = 32 };
        readonly TrackBar trkVolume = NewVolumeBar(200);
        readonly Label lblVolume = new Label { AutoSize = true, Margin = new Padding(0, 6, 8, 3), MinimumSize = new Size(42, 0) };
        readonly CheckBox chkMute = new CheckBox { Text = "Без звука", AutoSize = true, Margin = new Padding(3, 4, 3, 3) };
        readonly Label lblRoomsHint = new Label
        {
            Name = "lblRoomsHint", AutoSize = true, ForeColor = SystemColors.GrayText,
            Text = "Список общий для всех ПК связки: громкость, «Без звука» и поправку любой комнаты можно менять с любого ПК.",
        };
        readonly Label lblSinkRoomHint = new Label
        {
            Name = "lblSinkRoomHint", AutoSize = true, ForeColor = SystemColors.GrayText,
            Text = "Поправка сдвигает именно эту комнату. Её можно менять с любого ПК связки — на странице «Комнаты» и в выезжающей панели «Комнаты»; изменения видны везде.",
        };
        readonly Button btnRoomsMenu = new Button { Name = "btnRoomsMenu", Text = "≡  Комнаты", AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Anchor = AnchorStyles.Left | AnchorStyles.Right };

        RoomsList roomsPage, roomsFlyoutList;
        FlyoutPanel flyout;
        Label lblFlyoutTitle, lblFlyoutHint;
        Panel flyoutScroll;
        readonly Timer flyTimer = new Timer { Interval = 15 };
        bool flyoutOpen, flyAnimating, roomsSyncing;   // roomsSyncing: values are being written by the program, not by the user
        int flyTargetLeft;
        FlyoutFilter flyFilter;

        static TrackBar NewVolumeBar(int width) => new TrackBar
        {
            Minimum = 0, Maximum = 100, Value = 100, TickStyle = TickStyle.None, AutoSize = false,
            Width = width, Height = 24, SmallChange = 2, LargeChange = 10, Margin = new Padding(0, 2, 0, 0),
        };

        static long NowMs => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;


        /// <summary>The rooms of the group for both lists: from the sink of this PC if there is one, else from the source.</summary>
        sealed class RoomsAdapter : IRoomsSource
        {
            static readonly RoomInfo[] None = new RoomInfo[0];
            readonly MainForm f;
            public RoomsAdapter(MainForm form) { f = form; }

            public IReadOnlyList<RoomInfo> GetRooms()
            {
                var s = f.GroupSink();
                if (s != null) return s.GetRooms();
                var src = f.source;
                if (src == null) return None;
                var sinks = src.GetSinks();
                var list = new List<RoomInfo>(sinks.Count);
                foreach (var i in sinks)
                    list.Add(new RoomInfo(i.RoomId, i.Name, i.VolumePermille, i.Muted, i.TrimMs, i.LossPermille, false, i.IsLocal, i.CanControl, i.CanTrim, i.Pending, i.LevelDb));
                return list;
            }

            public string EmptyText
            {
                get
                {
                    bool any = f.AnySinkRunning;
                    if (!any && f.source == null)
                        return "Нет связки: ни трансляция, ни приём не запущены. Включите их — здесь появятся все комнаты.";
                    if (any && f.source == null && f.GroupSink() == null)
                        return "Приёмник ещё не нашёл источник. Как только найдёт, здесь появятся все комнаты связки.";
                    return "Комнат пока нет: приёмники ещё не подключились.";
                }
            }

            public bool SetRoom(uint roomId, int permille, bool muted, int trimMs)
            {
                var own = f.RowOfRoom(roomId);
                if (own?.Sink != null) return own.Sink.SetRoom(roomId, permille, muted, trimMs);
                var s = f.GroupSink();
                if (s != null) return s.SetRoom(roomId, permille, muted, trimMs);
                var src = f.source;
                return src != null && src.SetSink(roomId, permille, muted, trimMs);
            }

            public bool IsOwn(uint roomId) => f.RowOfRoom(roomId)?.Sink != null;

            public int? EffectiveTrim(uint roomId)
            {
                var s = f.RowOfRoom(roomId)?.Sink;
                return s?.EffectiveTrimMs;
            }
        }

        /// <summary>Call with <c>loading</c> set.</summary>
        void InitRooms()
        {
            var adapter = roomsAdapter = new RoomsAdapter(this);
            roomsPage = new RoomsList(adapter, c => StylePage(c, modernView), "lblNoRooms") { Name = "roomList" };
            roomsFlyoutList = new RoomsList(adapter, c => StylePage(c, modernView), "lblNoRoomsFlyout") { Name = "roomListFlyout" };

            BuildFlyout();
            btnRoomsMenu.Click += (s, e) => ToggleFlyout();
            flyTimer.Tick += (s, e) => FlyStep();
        }

        /// <summary>Four times a second.</summary>
        void UpdateRooms()
        {
            if (roomsPage.Visible) roomsPage.UpdateRooms();
            if (flyoutOpen) roomsFlyoutList.UpdateRooms();
        }

        // ---- the flyout ---------------------------------------------------------------------------------------

        void BuildFlyout()
        {
            flyout = new FlyoutPanel { Name = "panelRoomsFlyout", Visible = false, Tag = "keepback", TabStop = false };
            lblFlyoutTitle = new Label { Name = "lblFlyoutTitle", Text = "Комнаты", AutoSize = true, Tag = "title" };
            lblFlyoutHint = new Label { Name = "lblFlyoutHint", Text = "Общий список всех ПК связки.", AutoSize = true, ForeColor = SystemColors.GrayText };
            flyoutScroll = new Panel { Name = "panelFlyoutScroll", AutoScroll = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
            flyoutScroll.Controls.Add(roomsFlyoutList);
            roomsFlyoutList.Dock = DockStyle.Top;
            flyout.Controls.Add(flyoutScroll);
            groupFlyout.Dock = DockStyle.Top;
            groupFlyout.Padding = new Padding(0, 0, 0, 6);
            flyout.Controls.Add(groupFlyout);
            flyout.Controls.Add(lblFlyoutHint);
            flyout.Controls.Add(lblFlyoutTitle);   // the last added docks first: on top
            Controls.Add(flyout);
        }

        /// <summary>Sizes and padding of the flyout for the current DPI; called after every (re)build of the view.</summary>
        void LayoutFlyout()
        {
            flyout.Modern = modernView;
            int edge = flyout.EdgeWidth, pad = Dp(modernView ? 16 : 10);
            flyout.Padding = new Padding(edge + pad, pad, pad, pad);
            lblFlyoutTitle.Dock = DockStyle.Top;
            lblFlyoutTitle.AutoSize = false;
            lblFlyoutTitle.Height = Math.Max(lblFlyoutTitle.Font.Height + Dp(8), Dp(28));
            lblFlyoutHint.Dock = DockStyle.Top;
            lblFlyoutHint.AutoSize = false;
            lblFlyoutHint.Height = lblFlyoutHint.Font.Height + Dp(10);
            // docking order is the order of adding (BuildFlyout): the title and the hint dock first, the scroll area fills the rest
            roomsFlyoutList.Modern = modernView;
            roomsPage.Modern = modernView;
            groupFlyout.Modern = groupPage.Modern = modernView;
            flyout.Width = Dp(340) + edge;
            flyout.Height = Math.Max(Dp(120), ClientSize.Height - StatusHeight);
            flyout.Top = 0;
            if (flyoutOpen && !flyAnimating) flyout.Left = ClientSize.Width - flyout.Width;
            else if (!flyoutOpen) flyout.Left = ClientSize.Width;
            flyout.BringToFront();
        }

        int StatusHeight => lblStatusBar.Parent?.Height ?? 0;

        void ToggleFlyout() { if (flyoutOpen) CloseFlyout(); else OpenFlyout(); }

        void OpenFlyout()
        {
            if (flyoutOpen) return;
            flyoutOpen = true;
            roomsFlyoutList.UpdateRooms();
            flyout.Height = Math.Max(Dp(120), ClientSize.Height - StatusHeight);
            flyout.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            if (!flyout.Visible) flyout.Left = ClientSize.Width;
            flyout.Visible = true;
            flyout.BringToFront();
            flyTargetLeft = ClientSize.Width - flyout.Width;
            flyAnimating = true;
            flyTimer.Start();
            if (flyFilter == null) { flyFilter = new FlyoutFilter(this); Application.AddMessageFilter(flyFilter); }
        }

        void CloseFlyout()
        {
            if (!flyoutOpen) return;
            flyoutOpen = false;
            if (flyFilter != null) { Application.RemoveMessageFilter(flyFilter); flyFilter = null; }
            flyout.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            flyTargetLeft = ClientSize.Width;
            flyAnimating = true;
            flyTimer.Start();
        }

        void FlyStep()
        {
            int dist = flyTargetLeft - flyout.Left;
            if (Math.Abs(dist) <= 1 || !IsHandleCreated)
            {
                flyout.Left = flyTargetLeft;
                flyTimer.Stop();
                flyAnimating = false;
                if (flyoutOpen) flyout.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Right;
                else flyout.Visible = false;
                return;
            }
            int step = Math.Max(Dp(8), Math.Abs(dist) / 3);
            flyout.Left += Math.Sign(dist) * Math.Min(step, Math.Abs(dist));
        }

        /// <summary>Esc closes the flyout.</summary>
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape && flyoutOpen) { CloseFlyout(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        /// <summary>A click anywhere in the window outside the flyout (and not on its button) closes it.</summary>
        sealed class FlyoutFilter : IMessageFilter
        {
            readonly MainForm f;
            public FlyoutFilter(MainForm form) { f = form; }

            public bool PreFilterMessage(ref Message m)
            {
                // WM_LBUTTONDOWN, WM_RBUTTONDOWN, WM_MBUTTONDOWN, WM_NCLBUTTONDOWN, WM_NCRBUTTONDOWN
                if (m.Msg != 0x201 && m.Msg != 0x204 && m.Msg != 0x207 && m.Msg != 0xA1 && m.Msg != 0xA4) return false;
                Control c = Control.FromChildHandle(m.HWnd);
                if (c == null || c.FindForm() != f) return false;
                for (Control p = c; p != null; p = p.Parent)
                    if (p == f.flyout || p == f.btnRoomsMenu) return false;
                f.BeginInvoke(new Action(f.CloseFlyout));
                return false;
            }
        }

        /// <summary>The tray item "Комнаты…".</summary>
        void ShowRoomsFlyout()
        {
            ShowFromTray();
            OpenFlyout();
        }
    }
}
