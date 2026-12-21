using System;
using System.Globalization;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using WireSnd.Core.Session;

namespace WireSnd.App.WinForms.Ui
{
    /// <summary>Where a <see cref="RoomsList"/> gets its rooms and where its commands go (the source or the sink of this PC).</summary>
    interface IRoomsSource
    {
        /// <summary>All rooms of the group now; empty if there is no group.</summary>
        IReadOnlyList<RoomInfo> GetRooms();
        /// <summary>The text shown instead of the list when there are no rooms.</summary>
        string EmptyText { get; }
        bool SetRoom(uint roomId, int permille, bool muted, int trimMs);
        /// <summary>The room is an output of this PC (any of them).</summary>
        bool IsOwn(uint roomId);
        /// <summary>The trim the output of this PC really plays with; null for a room of another PC.</summary>
        int? EffectiveTrim(uint roomId);
    }

    /// <summary>
    /// The list of the rooms of the group: name, volume, mute, room trim and loss of each. One class, two places (the page
    /// "Комнаты" and the flyout panel); both take the data from the same <see cref="IRoomsSource"/>. A value the user is
    /// changing, or has changed a moment ago, or that waits for the confirmation of the sink, is not overwritten by the update.
    /// </summary>
    sealed class RoomsList : TableLayoutPanel
    {
        sealed class Row
        {
            public uint Id;
            public TableLayoutPanel Panel;
            public Label Name, Percent, Info, Eff;
            public LevelMeter Meter;
            public TrackBar Volume;
            public CheckBox Mute;
            public NumericUpDown Trim;
            public long UserAtMs = long.MinValue / 2;
        }

        const long UserHoldMs = 700;

        readonly IRoomsSource src;
        readonly Action<Control> styler;
        readonly Label empty = new Label { AutoSize = true, ForeColor = SystemColors.GrayText };
        readonly List<Row> rows = new List<Row>();
        bool syncing, modern;

        /// <summary>Compact: no room trim and no "действует" line (the tray panel); volume, mute and level stay.</summary>
        readonly bool compact;

        public RoomsList(IRoomsSource source, Action<Control> styler, string emptyName, bool compact = false)
        {
            src = source;
            this.compact = compact;
            this.styler = styler;
            ColumnCount = 1;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            empty.Name = emptyName;
            empty.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            Controls.Add(empty);
            Resize += (s, e) => UpdateEmptyWidth();
        }

        public bool Modern
        {
            get => modern;
            set { modern = value; foreach (var r in rows) { r.Panel.Invalidate(); r.Meter.Modern = value; } }
        }

        static long Now => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

        int Dp(int v) => (int)Math.Round(v * DeviceDpi / 96f);

        /// <summary>The wrapping width of the notes for a list that is about to be that wide (the owner measures before the first layout).</summary>
        public void FitWidth(int width) => UpdateEmptyWidth(width);

        void UpdateEmptyWidth(int width = 0)
        {
            int w = Math.Max(Dp(160), (width > 0 ? width : ClientSize.Width) - Dp(8));
            if (empty.MaximumSize.Width != w) empty.MaximumSize = new Size(w, 0);
            foreach (var r in rows) if (r.Eff.MaximumSize.Width != w) r.Eff.MaximumSize = new Size(w, 0);
        }

        /// <summary>The language changed: the rows are made again (with the new texts) at the next update.</summary>
        public void Retranslate()
        {
            SuspendLayout();
            foreach (var r in rows) { Controls.Remove(r.Panel); r.Panel.Dispose(); }
            rows.Clear();
            empty.Text = "";
            ResumeLayout(true);
        }

        /// <summary>Re-reads the rooms (UI thread). Cheap: touches a control only when its value differs.</summary>
        public void UpdateRooms()
        {
            var list = src.GetRooms();
            string note = list.Count == 0 ? src.EmptyText : "";
            if (empty.Text != note) empty.Text = note;
            if (empty.Visible != (list.Count == 0)) empty.Visible = list.Count == 0;
            UpdateEmptyWidth();

            bool same = list.Count == rows.Count;
            for (int i = 0; same && i < list.Count; i++) same = list[i].RoomId == rows[i].Id;
            if (!same) Rebuild(list);

            long now = Now;
            syncing = true;
            try
            {
                for (int i = 0; i < list.Count; i++) Sync(rows[i], list[i], now);
            }
            finally { syncing = false; }
        }

        void Sync(Row r, RoomInfo info, long now)
        {
            string name = info.Name.Length > 0 ? info.Name : L.T("room.default", info.RoomId.ToString("X8", CultureInfo.InvariantCulture));
            if (info.IsSelf || src.IsOwn(info.RoomId)) name += L.T("room.thisPc");
            else if (info.IsLocal) name += L.T("room.sourcePc");
            if (r.Name.Text != name) r.Name.Text = name;

            bool ctl = info.CanControl, trim = info.CanControl && info.CanTrim;
            if (r.Volume.Enabled != ctl) r.Volume.Enabled = ctl;
            if (r.Mute.Enabled != ctl) r.Mute.Enabled = ctl;
            if (r.Trim.Enabled != trim) r.Trim.Enabled = trim;

            bool hold = info.Pending || r.Volume.Capture || r.Trim.ContainsFocus || now - r.UserAtMs < UserHoldMs;
            if (!hold)
            {
                int v = Math.Max(0, Math.Min(100, (info.VolumePermille + 5) / 10));
                if (r.Volume.Value != v) r.Volume.Value = v;
                if (r.Mute.Checked != info.Muted) r.Mute.Checked = info.Muted;
                int t = Math.Max(-OutputSetting.MaxTrim, Math.Min(OutputSetting.MaxTrim, info.TrimMs));
                if (r.Trim.Value != t) r.Trim.Value = t;
            }
            r.Meter.SetLevelDb(info.LevelDb);
            int? eff = src.EffectiveTrim(info.RoomId);
            string effText = eff.HasValue && eff.Value != info.TrimMs
                ? L.T("room.effective", eff.Value) : "";
            if (compact) effText = "";
            if (r.Eff.Text != effText) { r.Eff.Text = effText; r.Eff.Visible = effText.Length > 0; }
            string pct = r.Volume.Value + " %";
            if (r.Percent.Text != pct) r.Percent.Text = pct;

            string text = !info.CanControl ? L.T("room.oldVersion")
                : !info.CanTrim ? L.T("room.oldTrim")
                : info.Pending ? L.T("stat.waiting")
                : info.IsLocal ? ""
                : L.T("room.loss", (info.LossPermille / 10.0).ToString("0.0", L.Culture));
            r.Info.ForeColor = info.LossPermille > 20 ? (modern ? Theme.Warn : SystemColors.WindowText)
                : modern ? Theme.TextSub : SystemColors.GrayText;
            r.Info.AccessibleName = name + " " + text;
            r.Meter.AccessibleName = name + " " + info.LevelDb + " dBFS";
            if (r.Info.Text != text) r.Info.Text = text;
        }

        void Rebuild(IReadOnlyList<RoomInfo> list)
        {
            SuspendLayout();
            foreach (var r in rows) { Controls.Remove(r.Panel); r.Panel.Dispose(); }
            rows.Clear();
            foreach (var info in list)
            {
                // runtime-made controls: sizes in device pixels (the form has been scaled already)
                string id = info.RoomId.ToString("X8", CultureInfo.InvariantCulture);
                var r = new Row
                {
                    Id = info.RoomId,
                    Panel = new TableLayoutPanel
                    {
                        Name = "room_" + id, Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                        ColumnCount = 3, RowCount = 4, Margin = Padding.Empty, Padding = new Padding(0, Dp(8), 0, Dp(8)),
                    },
                    Name = new Label { Name = "lblRoomName_" + id, AutoSize = false, Height = Dp(22), AutoEllipsis = true, Tag = "bold", Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 0, Dp(8), Dp(4)) },
                    Volume = new TrackBar
                    {
                        Name = "trkRoomVolume_" + id, Minimum = 0, Maximum = 100, TickStyle = TickStyle.None, AutoSize = false, Height = Dp(28),
                        SmallChange = 2, LargeChange = 10, Margin = Padding.Empty, Anchor = AnchorStyles.Left | AnchorStyles.Right,
                    },
                    Percent = new Label { Name = "lblRoomPercent_" + id, AutoSize = true, MinimumSize = new Size(Dp(46), 0), Anchor = AnchorStyles.Left, Margin = new Padding(Dp(6), 0, 0, 0) },
                    Mute = new CheckBox { Name = "chkRoomMute_" + id, Text = L.T("common.mute"), AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(Dp(6), 0, 0, 0) },
                    Info = new Label { Name = "lblRoomInfo_" + id, AutoSize = true, ForeColor = SystemColors.GrayText, Anchor = AnchorStyles.Right, Margin = new Padding(0, 0, 0, Dp(4)) },
                    Meter = new LevelMeter { Name = "meterRoom_" + id, Width = Dp(100), Height = Dp(10), Anchor = AnchorStyles.Left, Margin = new Padding(Dp(16), 0, 0, 0), Modern = modern },
                    Eff = new Label { Name = "lblRoomEff_" + id, AutoSize = true, Visible = false, ForeColor = SystemColors.GrayText, Anchor = AnchorStyles.Left, Margin = new Padding(0, Dp(2), 0, 0) },
                    Trim = new NumericUpDown { Name = "numRoomTrim_" + id, Minimum = -OutputSetting.MaxTrim, Maximum = OutputSetting.MaxTrim, Width = Dp(64), Anchor = AnchorStyles.Left, Margin = new Padding(Dp(8), 0, Dp(4), 0) },
                };
                var p = r.Panel;
                p.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                p.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                p.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                var trimLbl = new Label { Text = L.T("room.trimLabel"), AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0) };
                var trimRow = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0, Dp(4), 0, 0), Anchor = AnchorStyles.Left };
                trimRow.Controls.Add(trimLbl);
                trimRow.Controls.Add(r.Trim);
                trimRow.Controls.Add(r.Meter);
                if (compact)
                {
                    // the room trim stays a (hidden) control that keeps the value; only the level is shown
                    trimLbl.Visible = false;
                    r.Trim.Visible = false;
                    r.Meter.Margin = Padding.Empty;
                    r.Meter.Width = Dp(154);
                }
                p.Controls.Add(r.Name, 0, 0);
                p.SetColumnSpan(r.Name, 2);
                p.Controls.Add(r.Info, 2, 0);
                p.Controls.Add(r.Volume, 0, 1);
                p.Controls.Add(r.Percent, 1, 1);
                p.Controls.Add(r.Mute, 2, 1);
                p.Controls.Add(trimRow, 0, 2);
                p.SetColumnSpan(trimRow, 3);
                p.Controls.Add(r.Eff, 0, 3);
                p.SetColumnSpan(r.Eff, 3);
                var panel = p;
                p.Paint += (s, e) =>
                {
                    if (!modern) return;   // a thin line between the rooms
                    using (var pen = new Pen(Theme.Divider)) e.Graphics.DrawLine(pen, 0, panel.Height - 1, panel.Width, panel.Height - 1);
                };

                // the first values are written before the handlers exist
                r.Volume.Value = Math.Max(0, Math.Min(100, (info.VolumePermille + 5) / 10));
                r.Mute.Checked = info.Muted;
                r.Trim.Value = Math.Max(-OutputSetting.MaxTrim, Math.Min(OutputSetting.MaxTrim, info.TrimMs));
                r.Volume.ValueChanged += (s, e) => UserChanged(r);
                r.Mute.CheckedChanged += (s, e) => UserChanged(r);
                r.Trim.ValueChanged += (s, e) => UserChanged(r);

                Controls.Add(p);
                r.Eff.MaximumSize = new Size(Math.Max(Dp(160), ClientSize.Width - Dp(8)), 0);
                styler?.Invoke(p);
                rows.Add(r);
            }
            ResumeLayout(true);
        }

        void UserChanged(Row r)
        {
            r.Percent.Text = r.Volume.Value + " %";
            if (syncing) return;
            r.UserAtMs = Now;
            src.SetRoom(r.Id, r.Volume.Value * 10, r.Mute.Checked, (int)r.Trim.Value);
        }
    }
}
