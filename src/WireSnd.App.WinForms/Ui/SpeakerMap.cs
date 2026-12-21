using System;
using System.Linq;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using WireSnd.Core.HomeCinema;
using WireSnd.Core.Localization;

namespace WireSnd.App.WinForms.Ui
{
    sealed class SpeakerMap : Control
    {
        static readonly Point[] Positions = { new Point(21, 17), new Point(79, 17), new Point(50, 16), new Point(65, 32),
            new Point(10, 53), new Point(90, 53), new Point(24, 84), new Point(76, 84) };
        SpeakerSelection layout;
        int[][] groups = Array.Empty<int[]>();
        SpeakerLevel[] levels = Array.Empty<SpeakerLevel>();
        int selected = -1, testing = -1;
        bool both;
        /// <summary>The speaker, and whether its whole pair is meant (a click on the caption of a pair).</summary>
        public event Action<int, bool> Picked;

        public SpeakerMap()
        {
            DoubleBuffered = ResizeRedraw = TabStop = true;
            SetStyle(ControlStyles.Selectable, true);
            Size = new Size(400, 230);
            AccessibleRole = AccessibleRole.Graphic;
        }

        public void SetLayout(SpeakerSelection selection)
        {
            layout = selection;
            groups = Speakers.Roles.Take(8).Select(role => Enumerable.Range(0, layout.Positions.Count)
                .Where(i => layout.Positions[i].Role == role).ToArray()).ToArray();
            levels = new SpeakerLevel[layout.Positions.Count];
            selected = testing = -1;
            Invalidate();
        }

        public void UpdateLevels(SpeakerLevel[] readings)
        {
            bool changed = false;
            for (int i = 0; i < levels.Length; i++)
            {
                var old = levels[i];
                var value = readings[i];
                changed |= old.Db != value.Db || old.Muted != value.Muted || old.Missing != value.Missing;
                levels[i] = value;
            }
            if (changed) Invalidate();
        }

        public void Highlight(int index)
        {
            if (testing == index) return;
            testing = index;
            Invalidate();
        }

        public void SelectChannel(int index, bool pair)
        {
            selected = index;
            both = pair;
            Invalidate();
        }

        Rectangle BoundsFor(int i)
        {
            int r = Math.Min(Width / 15, Height / 10);
            return new Rectangle(Width * Positions[i].X / 100 - r, Height * Positions[i].Y / 100 - r, r * 2, r * 2);
        }

        void Pick(int index, bool pair = false)
        {
            if (index >= 0) Picked?.Invoke(index, pair);
        }

        // Two speakers of one device in one role (a stereo TV as the centre) are drawn as a screen with a left and a right half.
        bool IsScreen(int i) => Speakers.Roles[i] == "FC" && groups[i].Length == 2 && layout.Pair(groups[i][0]) != null;

        Rectangle ScreenFor(int i)
        {
            var b = BoundsFor(i);
            int r = b.Width / 2;
            return new Rectangle(b.X + r - r * 2, b.Y + r / 6, r * 4, r * 5 / 3);
        }

        Rectangle ScreenCaption(int i)
        {
            var s = ScreenFor(i);
            return new Rectangle(s.X + s.Width / 4, s.Bottom, s.Width / 2, Font.Height + (int)(4 * DeviceDpi / 96f));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            Focus();
            for (int i = 0; i < groups.Length; i++)
            {
                if (IsScreen(i))
                {
                    var s = ScreenFor(i);
                    if (s.Contains(e.Location)) { Pick(groups[i][e.X < s.X + s.Width / 2 ? 0 : 1]); return; }
                    if (ScreenCaption(i).Contains(e.Location)) { Pick(groups[i][0], true); return; }
                    continue;
                }
                var b = BoundsFor(i);
                int r = b.Width / 2;
                int index = layout.Hit(Speakers.Roles[i], e.X - b.X - r, e.Y - b.Y - r, r, selected);
                if (index >= 0) { Pick(index); return; }
            }
        }

        protected override bool IsInputKey(Keys key) =>
            key == Keys.Left || key == Keys.Right || key == Keys.Up || key == Keys.Down || base.IsInputKey(key);

        protected override void OnKeyDown(KeyEventArgs e)
        {
            int delta = e.KeyCode == Keys.Left || e.KeyCode == Keys.Up ? -1 :
                e.KeyCode == Keys.Right || e.KeyCode == Keys.Down ? 1 : 0;
            if (delta != 0) Pick(layout?.Move(selected, delta) ?? -1);
            else if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) Pick(selected);
            else { base.OnKeyDown(e); return; }
            e.SuppressKeyPress = true;
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        void DrawScreen(Graphics g, int i, Pen line, Pen edge, Brush level, Brush accent, Brush idle, float unit)
        {
            var s = ScreenFor(i);
            int half = s.Width / 2, bar = Math.Max(2, (int)(4 * unit)), gap = (int)(3 * unit);
            g.FillRectangle(idle, s);
            for (int side = 0; side < 2; side++)
            {
                int index = groups[i][side];
                var area = new Rectangle(s.X + side * half, s.Y, half, s.Height);
                var reading = levels[index];
                bool active = testing == index, chosen = selected == index || both && Array.IndexOf(groups[i], selected) >= 0;
                if (active) g.FillRectangle(accent, area);
                string label = L.T(side == 0 ? "hc.side.left.short" : "hc.side.right.short");
                string mark = active ? " ▶" : reading.Missing ? " !" : reading.Muted ? " ×" : "";
                TextRenderer.DrawText(g, label + mark, Font, new Rectangle(area.X, area.Y, area.Width, area.Height - bar - gap),
                    active ? (SystemInformation.HighContrast ? SystemColors.HighlightText : Color.White) :
                    reading.Missing || reading.Muted ? Theme.Warn : Theme.Text,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                // The level grows from the middle of the screen outwards, so stereo is visible as two different bars.
                int length = reading.Db > -60 ? (half - 2 * gap) * Math.Min(60, 60 + reading.Db) / 60 : 0;
                if (length > 0)
                    g.FillRectangle(level, side == 0 ? area.Right - gap - length : area.X + gap, area.Bottom - gap - bar, length, bar);
                g.DrawRectangle(line, area);
                if (chosen) g.DrawRectangle(edge, Rectangle.Inflate(area, -(int)unit, -(int)unit));
                if (Focused && selected == index) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(area, -gap, -gap), Theme.Text, Theme.Nav);
            }
            TextRenderer.DrawText(g, Speakers.Roles[i], Font, ScreenCaption(i), Theme.Text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            if (Width < 32 || Height < 32) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int w = Width, h = Height, x = w / 2, y = h * 54 / 100;
            float unit = DeviceDpi / 96f;
            g.Clear(Theme.Nav);
            using (var line = new Pen(Theme.Divider, unit))
            using (var edge = new Pen(Theme.Accent, 2 * unit))
            using (var level = new Pen(Theme.Signal, 4 * unit))
            using (var levelFill = new SolidBrush(Theme.Signal))
            using (var accent = new SolidBrush(Theme.Action))
            using (var idle = new SolidBrush(Theme.ButtonBack))
            {
                g.DrawEllipse(line, w / 6, h / 6, w * 2 / 3, h * 2 / 3);
                g.DrawLine(edge, w * 36 / 100, h / 35, w * 64 / 100, h / 35);
                for (int i = 0; i < groups.Length; i++)
                {
                    if (groups[i].Length == 0) continue;
                    var b = BoundsFor(i);
                    g.DrawLine(line, x, y, b.Left + b.Width / 2, b.Top + b.Height / 2);
                }
                int r = h / 14;
                g.FillEllipse(idle, x - r, y - r, r * 2, r * 2);
                g.DrawEllipse(edge, x - r / 3, y - r / 2, 2 * r / 3, 2 * r / 3);
                g.DrawArc(edge, x - r * 2 / 3, y + r / 3, r * 4 / 3, r, 200, 140);
                for (int i = 0; i < groups.Length; i++)
                {
                    var group = groups[i];
                    if (group.Length == 0) continue;
                    if (IsScreen(i)) { DrawScreen(g, i, line, edge, levelFill, accent, idle, unit); continue; }
                    var bounds = BoundsFor(i);
                    string role = Speakers.Roles[i];
                    g.FillEllipse(idle, bounds);
                    g.DrawEllipse(line, bounds);
                    int pad = (int)(3 * unit);
                    var ring = Rectangle.Inflate(bounds, pad, pad);
                    bool split = group.Length == 2;
                    int visible = group.Length > 2 && Array.IndexOf(group, testing) >= 0 ? testing :
                        Array.IndexOf(group, selected) >= 0 ? selected : group[0];
                    for (int side = 0; side < (split ? 2 : 1); side++)
                    {
                        int index = split ? group[side] : visible;
                        var reading = levels[index];
                        var area = bounds;
                        int start = split ? (side == 0 ? 90 : 270) : 130;
                        if (split)
                        {
                            area.Width /= 2;
                            area.X += side * area.Width;
                        }
                        bool active = testing == index;
                        bool chosen = split ? selected == index : Array.IndexOf(group, selected) >= 0;
                        if (active) g.FillPie(accent, bounds, start, split ? 180 : 360);
                        if (chosen) g.DrawArc(edge, bounds, start, split ? 180 : 360);
                        if (reading.Db > -60)
                            g.DrawArc(level, ring, start, (60 + reading.Db) * (split ? 2.85f : 4.6f));
                        string label = split ? (layout.Positions[index].Channel + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : role;
                        string mark = active ? "▶" : reading.Missing ? "!" : reading.Muted ? "×" : "";
                        if (mark.Length != 0) label += Environment.NewLine + mark;
                        TextRenderer.DrawText(g, label, Font, area, active ? (SystemInformation.HighContrast ? SystemColors.HighlightText : Color.White) :
                            reading.Missing || reading.Muted ? Theme.Warn : Theme.Text,
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                        if (Focused && chosen) ControlPaint.DrawFocusRectangle(g, area, Theme.Text, Theme.Nav);
                    }
                    if (split) g.DrawLine(line, bounds.X + bounds.Width / 2, bounds.Top, bounds.X + bounds.Width / 2, bounds.Bottom);
                    if (group.Length > 1)
                    {
                        int top = i >= 6 ? bounds.Top - 2 * pad - Font.Height : bounds.Bottom + 2 * pad;
                        var caption = new Rectangle(bounds.X - pad, top, bounds.Width + 2 * pad, Font.Height);
                        TextRenderer.DrawText(g, split ? role : "×" + group.Length, Font, caption, Theme.Text,
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
                    }
                }
                if (Focused && selected < 0) ControlPaint.DrawFocusRectangle(g, ClientRectangle, Theme.Text, Theme.Nav);
            }
        }
    }
}
