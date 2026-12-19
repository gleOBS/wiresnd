using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace WireSnd.App.WinForms.Ui
{
    /// <summary>
    /// A thin horizontal level bar, -60..0 dBFS: green, yellow above -6 dB. The shown value rises at once and falls
    /// smoothly (about 40 dB a second). Double buffered; it repaints only when the width of the bar changes, and a paint
    /// allocates nothing. Modern: the colours of the theme; classic: system colours.
    /// </summary>
    sealed class LevelMeter : Control
    {
        public const int MinDb = -60, WarnDb = -6;
        const double FallDbPerSec = 40;

        double shown = MinDb;
        long lastTick;
        int lastFill = -1;
        bool modern = true;
        readonly SolidBrush green = new SolidBrush(Color.FromArgb(76, 175, 80));
        readonly SolidBrush yellow = new SolidBrush(Color.FromArgb(255, 193, 7));
        readonly SolidBrush back = new SolidBrush(Color.FromArgb(235, 235, 235));
        readonly Pen border = new Pen(Color.FromArgb(200, 200, 200));

        public LevelMeter()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
            Size = new Size(100, 10);
            lastTick = Stopwatch.GetTimestamp();
            ApplyColours();
        }

        /// <summary>The shown level, dBFS (for tests and the log).</summary>
        public double ShownDb => shown;

        public bool Modern
        {
            get => modern;
            set { if (modern == value) return; modern = value; ApplyColours(); Invalidate(); }
        }

        public void RefreshPalette() { ApplyColours(); Invalidate(); }

        void ApplyColours()
        {
            if (modern)
            {
                green.Color = Color.FromArgb(76, 175, 80);
                yellow.Color = Color.FromArgb(255, 193, 7);
                back.Color = Theme.NavSelected;
                border.Color = Theme.Divider;
            }
            else
            {
                green.Color = SystemColors.Highlight;
                yellow.Color = SystemColors.Highlight;
                back.Color = SystemColors.Window;
                border.Color = SystemColors.ControlDark;
            }
        }

        /// <summary>Feeds a new reading, dBFS (-90 = silence). Call it from the timer; cheap.</summary>
        public void SetLevelDb(int db)
        {
            long now = Stopwatch.GetTimestamp();
            double dt = (now - lastTick) / (double)Stopwatch.Frequency;
            lastTick = now;
            double v = Math.Max(MinDb, Math.Min(0, db));
            double fallen = shown - FallDbPerSec * Math.Min(dt, 1.0);
            shown = v >= fallen ? v : Math.Max(fallen, MinDb);
            int w = Math.Max(0, Width - 2);
            int fill = (int)Math.Round((shown - MinDb) / -MinDb * w);
            if (fill != lastFill) { lastFill = fill; Invalidate(); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            g.FillRectangle(back, r);
            int w = Math.Max(0, Width - 2);
            int fill = (int)Math.Round((shown - MinDb) / -MinDb * w);
            if (fill > 0)
            {
                int warnX = (int)Math.Round((WarnDb - MinDb) / -(double)MinDb * w);
                if (modern && fill > warnX)
                {
                    g.FillRectangle(green, 1, 1, warnX, Height - 2);
                    g.FillRectangle(yellow, 1 + warnX, 1, fill - warnX, Height - 2);
                }
                else g.FillRectangle(green, 1, 1, fill, Height - 2);
            }
            g.DrawRectangle(border, r);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { green.Dispose(); yellow.Dispose(); back.Dispose(); border.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
