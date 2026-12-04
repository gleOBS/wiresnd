using System;
using System.Drawing;
using System.Windows.Forms;

namespace WireSnd.App.WinForms.Ui
{
    /// <summary>
    /// The panel that slides in from the right edge over the window: a soft shade and a line on its left edge. Its left
    /// strip is painted by the panel itself (a child control cannot be transparent over its siblings).
    /// </summary>
    sealed class FlyoutPanel : Panel
    {
        bool modern = true;

        public FlyoutPanel()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        }

        public bool Modern
        {
            get => modern;
            set { modern = value; BackColor = modern ? Theme.Content : SystemColors.Control; Invalidate(); }
        }

        /// <summary>Width of the shade strip, device pixels.</summary>
        public int EdgeWidth => (int)Math.Round(6 * DeviceDpi / 96f);

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            int w = EdgeWidth;
            for (int x = 0; x < w - 1; x++)
            {
                // outwards (left) the shade is light, towards the panel it darkens
                float t = (x + 1f) / w;
                Color c = Theme.Blend(modern ? Color.White : SystemColors.Control, Color.FromArgb(150, 150, 150), t * 0.55f);
                using (var pen = new Pen(c)) g.DrawLine(pen, x, 0, x, Height);
            }
            using (var pen = new Pen(modern ? Color.FromArgb(160, 160, 160) : SystemColors.ControlDark))
                g.DrawLine(pen, w - 1, 0, w - 1, Height);
        }
    }
}
