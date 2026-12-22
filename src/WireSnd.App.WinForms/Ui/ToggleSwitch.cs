using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace WireSnd.App.WinForms.Ui
{
    /// <summary>
    /// A check box that looks like the Windows 10 toggle (pill with a knob, caption on the right) when <see cref="Modern"/>
    /// is set and is a plain check box otherwise. The same instance serves both views of the window.
    /// Space toggles, the keyboard focus is shown, a disabled switch is grey. All sizes follow the DPI of the control.
    /// </summary>
    sealed class ToggleSwitch : CheckBox
    {
        bool modern = true, hot, pressed;

        public ToggleSwitch()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        }

        public bool Modern
        {
            get => modern;
            set
            {
                if (modern == value) return;
                modern = value;
                if (AutoSize) { AutoSize = false; AutoSize = true; }   // size it again for the other painting
                Invalidate();
            }
        }

        float Factor => DeviceDpi / 96f;
        int Px(float v) => (int)Math.Round(v * Factor);

        const TextFormatFlags TextFlags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine
            | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;

        public override Size GetPreferredSize(Size proposedSize)
        {
            if (!modern) return base.GetPreferredSize(proposedSize);
            Size text = Text.Length == 0 ? Size.Empty
                : TextRenderer.MeasureText(Text, Font, new Size(int.MaxValue, int.MaxValue), TextFlags);
            int w = Px(2) + Px(40) + (text.Width > 0 ? Px(12) + text.Width : 0) + Px(6);
            int h = Math.Max(Px(20), text.Height) + Px(8);
            return new Size(w, h);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (!modern || SystemInformation.HighContrast) { base.OnPaint(e); return; }

            var g = e.Graphics;
            using (var back = new SolidBrush(BackColor)) g.FillRectangle(back, ClientRectangle);

            int tw = Px(40), th = Px(20), d = Px(12);
            var track = new Rectangle(Px(2), (Height - th) / 2, tw, th);
            bool on = Checked, enabled = Enabled;

            Color border, fill, knob;
            if (!enabled)
            {
                border = Color.FromArgb(190, 190, 190);
                fill = on ? Color.FromArgb(190, 190, 190) : Color.Transparent;
                knob = on ? Color.White : Color.FromArgb(170, 170, 170);
            }
            else if (on)
            {
                fill = hot || pressed ? Theme.AccentHover : Theme.Accent;
                border = fill;
                knob = Theme.Dark ? Color.Black : Color.White;
            }
            else
            {
                border = pressed || hot ? Theme.Text : Theme.TextSub;
                fill = pressed ? Theme.NavSelected : Color.Transparent;
                knob = border;
            }

            g.SmoothingMode = SmoothingMode.AntiAlias;
            float pen = Math.Max(1f, 1.5f * Factor);
            var pill = new RectangleF(track.X + pen / 2, track.Y + pen / 2, track.Width - pen, track.Height - pen);
            using (var path = Pill(pill))
            {
                if (fill != Color.Transparent) using (var b = new SolidBrush(fill)) g.FillPath(b, path);
                if (!on || !enabled) using (var p = new Pen(border, pen)) g.DrawPath(p, path);
            }
            float kx = on ? track.Right - (th - d) / 2f - d : track.X + (th - d) / 2f;
            using (var b = new SolidBrush(knob))
                g.FillEllipse(b, kx, track.Y + (th - d) / 2f, d, d);

            var textRect = new Rectangle(track.Right + Px(12), 0, Math.Max(0, Width - track.Right - Px(12)), Height);
            if (Text.Length > 0)
            {
                TextRenderer.DrawText(g, Text, Font, textRect, enabled ? ForeColor : Theme.TextDisabled, TextFlags);
                if (Focused && ShowFocusCues)
                {
                    Size sz = TextRenderer.MeasureText(Text, Font, new Size(int.MaxValue, int.MaxValue), TextFlags);
                    var f = new Rectangle(textRect.X - Px(2), (Height - sz.Height) / 2 - Px(1), Math.Min(sz.Width, textRect.Width) + Px(4), sz.Height + Px(2));
                    ControlPaint.DrawFocusRectangle(g, f, ForeColor, BackColor);
                }
            }
            else if (Focused && ShowFocusCues)
                ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(track, Px(3), Px(3)), ForeColor, BackColor);
        }

        static GraphicsPath Pill(RectangleF r)
        {
            var p = new GraphicsPath();
            float d = r.Height;
            p.AddArc(r.X, r.Y, d, d, 90, 180);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 180);
            p.CloseFigure();
            return p;
        }

        protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hot = pressed = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) pressed = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { pressed = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override void OnCheckedChanged(EventArgs e) { Invalidate(); base.OnCheckedChanged(e); }
    }
}
