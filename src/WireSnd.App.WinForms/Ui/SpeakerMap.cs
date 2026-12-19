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
        static readonly Point[] positions = { new Point(16, 18), new Point(84, 18), new Point(50, 12), new Point(68, 30),
            new Point(9, 53), new Point(91, 53), new Point(25, 85), new Point(75, 85) };
        readonly HashSet<string> present = new HashSet<string>();
        string current;

        public SpeakerMap()
        {
            DoubleBuffered = ResizeRedraw = true;
            TabStop = false;
            Size = new Size(370, 172);
        }

        public void SetLayout(HomeCinemaProfile profile)
        {
            present.Clear();
            foreach (var d in profile.Hardware.Devices) present.UnionWith(Speakers.Describe(profile, d));
            Highlight(null);
            Invalidate();
        }

        public void Highlight(string role)
        {
            current = role;
            AccessibleName = L.T("hc.testStart") + " " + role;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int w = Width, h = Height, r = Math.Min(w / 15, h / 9);
            using (var outline = new Pen(Theme.Divider, 2))
            using (var accent = new SolidBrush(Theme.Action))
            using (var idle = new SolidBrush(Theme.NavSelected))
            {
                g.DrawEllipse(outline, w / 4, h / 4, w / 2, h / 2);
                g.DrawEllipse(outline, w / 2 - r / 2, h / 2 - r / 2, r, r);
                g.DrawArc(outline, w / 2 - r, h / 2, 2 * r, r, 180, 180);
                for (int i = 0; i < positions.Length; i++)
                {
                    string role = Speakers.Roles[i];
                    if (!present.Contains(role)) continue;
                    bool active = role == current;
                    var bounds = new Rectangle(w * positions[i].X / 100 - r, h * positions[i].Y / 100 - r, 2 * r, 2 * r);
                    g.FillEllipse(active ? accent : idle, bounds);
                    TextRenderer.DrawText(g, role, Font, bounds, active ? Color.White : Theme.Text,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                }
            }
        }
    }
}
