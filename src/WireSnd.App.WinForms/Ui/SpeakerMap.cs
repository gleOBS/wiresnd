using System;
using System.Collections.Generic;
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
        readonly HashSet<string> present = new HashSet<string>();
        readonly int[] levels = new int[8];
        readonly bool[] muted = new bool[8], missing = new bool[8];
        string current;
        int selected = -1;
        public event Action<string> Picked;

        public SpeakerMap()
        {
            DoubleBuffered = ResizeRedraw = TabStop = true;
            SetStyle(ControlStyles.Selectable, true);
            Size = new Size(400, 230);
            AccessibleRole = AccessibleRole.Graphic;
        }

        public void SetLayout(HomeCinemaProfile profile)
        {
            present.Clear();
            foreach (var d in profile.Hardware.Devices) present.UnionWith(Speakers.Describe(profile, d));
            selected = Array.FindIndex(Speakers.Roles, x => x != "-" && present.Contains(x));
            Highlight(null);
            UpdateLevels(null);
        }

        public void UpdateLevels(SpeakerLevel[] readings)
        {
            bool changed = readings == null;
            for (int i = 0; i < levels.Length; i++)
            {
                var reading = readings?[i] ?? default;
                int value = Math.Max(-60, Math.Min(0, reading.Db));
                changed |= levels[i] != value || muted[i] != reading.Muted || missing[i] != reading.Missing;
                levels[i] = value;
                muted[i] = reading.Muted;
                missing[i] = reading.Missing;
            }
            if (changed) Invalidate();
        }

        public void Highlight(string role)
        {
            current = role;
            AccessibleName = L.T("hc.speaker") + " " + (role ?? (selected >= 0 ? Speakers.Roles[selected] : ""));
            Invalidate();
        }

        public void SelectRole(string role)
        {
            selected = Array.IndexOf(Speakers.Roles, role, 0, 8);
            Highlight(current);
        }

        Rectangle BoundsFor(int i)
        {
            int r = Math.Min(Width / 15, Height / 10);
            return new Rectangle(Width * Positions[i].X / 100 - r, Height * Positions[i].Y / 100 - r, r * 2, r * 2);
        }

        void Pick(int i)
        {
            if (i < 0 || i >= 8 || !present.Contains(Speakers.Roles[i])) return;
            SelectRole(Speakers.Roles[i]);
            Picked?.Invoke(Speakers.Roles[i]);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            Focus();
            for (int i = 0; i < 8; i++)
                if (BoundsFor(i).Contains(e.Location)) { Pick(i); return; }
        }

        protected override bool IsInputKey(Keys key) =>
            key == Keys.Left || key == Keys.Right || key == Keys.Up || key == Keys.Down || base.IsInputKey(key);

        protected override void OnKeyDown(KeyEventArgs e)
        {
            int delta = e.KeyCode == Keys.Left || e.KeyCode == Keys.Up ? -1 :
                e.KeyCode == Keys.Right || e.KeyCode == Keys.Down ? 1 : 0;
            if (delta != 0)
            {
                for (int n = 1; n <= 8; n++)
                {
                    int i = (selected + n * delta + 16) % 8;
                    if (present.Contains(Speakers.Roles[i])) { Pick(i); break; }
                }
            }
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
                for (int i = 0; i < 8; i++)
                {
                    if (!present.Contains(Speakers.Roles[i])) continue;
                    var b = BoundsFor(i);
                    g.DrawLine(line, x, y, b.Left + b.Width / 2, b.Top + b.Height / 2);
                }
                int r = h / 14;
                g.FillEllipse(idle, x - r, y - r, r * 2, r * 2);
                g.DrawEllipse(edge, x - r / 3, y - r / 2, 2 * r / 3, 2 * r / 3);
                g.DrawArc(edge, x - r * 2 / 3, y + r / 3, r * 4 / 3, r, 200, 140);
                for (int i = 0; i < 8; i++)
                {
                    string role = Speakers.Roles[i];
                    if (!present.Contains(role)) continue;
                    bool active = role == current;
                    var bounds = BoundsFor(i);
                    g.FillEllipse(active ? accent : idle, bounds);
                    g.DrawEllipse(i == selected ? edge : line, bounds);
                    if (levels[i] > -60)
                    {
                        var ring = Rectangle.Inflate(bounds, (int)(3 * unit), (int)(3 * unit));
                        g.DrawArc(level, ring, 130, (60 + levels[i]) * 4.6f);
                    }
                    string label = missing[i] ? role + "!" : muted[i] ? role + "×" : role;
                    TextRenderer.DrawText(g, label, Font, bounds, active ? (SystemInformation.HighContrast ? SystemColors.HighlightText : Color.White) :
                        missing[i] || muted[i] ? Theme.Warn : Theme.Text,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                    if (Focused && selected == i) ControlPaint.DrawFocusRectangle(g, bounds, Theme.Text, Theme.Nav);
                }
            }
        }
    }
}
