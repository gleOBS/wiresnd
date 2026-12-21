using System;
using System.Linq;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using WireSnd.Core.HomeCinema;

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
        public event Action<int> Picked;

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

        public void SelectChannel(int index)
        {
            selected = index;
            Invalidate();
        }

        Rectangle BoundsFor(int i)
        {
            int r = Math.Min(Width / 15, Height / 10);
            return new Rectangle(Width * Positions[i].X / 100 - r, Height * Positions[i].Y / 100 - r, r * 2, r * 2);
        }

        void Pick(int index)
        {
            if (index >= 0) Picked?.Invoke(index);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            Focus();
            for (int i = 0; i < groups.Length; i++)
            {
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
