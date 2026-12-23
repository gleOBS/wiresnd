using System;
using System.Drawing;
using System.Windows.Forms;

namespace WireSnd.App.WinForms.Ui
{
    /// <summary>
    /// Windows Forms draws the text of a disabled label or button in a shade darker than its background, which cannot be
    /// read in the dark theme. This draws it again in <see cref="Theme.TextDisabled"/> after the control has painted itself.
    /// </summary>
    static class DisabledInk
    {
        public static void Attach(Control c)
        {
            if (!(c is Label || c is ButtonBase) || c is ToggleSwitch) return;
            c.Paint -= Paint;
            c.Paint += Paint;
        }

        static void Paint(object sender, PaintEventArgs e)
        {
            var c = (Control)sender;
            if (c.Enabled || !Theme.Dark || SystemInformation.HighContrast || c.Text.Length == 0) return;
            var r = c.ClientRectangle;
            var align = ContentAlignment.MiddleLeft;
            if (c is Label label)
            {
                if (label.BackColor.A < 255) return;
                align = label.TextAlign;
            }
            else if (c is Button || (c as RadioButton)?.Appearance == Appearance.Button)
            {
                r.Inflate(-2, -2);   // the border stays
                align = ((ButtonBase)c).TextAlign;
            }
            else
            {
                int box = (int)Math.Round(16 * c.DeviceDpi / 96.0);   // the check mark stays
                r = new Rectangle(box, 0, Math.Max(0, r.Width - box), r.Height);
            }
            using (var back = new SolidBrush(c.BackColor)) e.Graphics.FillRectangle(back, r);
            if (!(c is ButtonBase) || align != ContentAlignment.MiddleCenter)
                r = new Rectangle(r.X + c.Padding.Left, r.Y + c.Padding.Top, Math.Max(0, r.Width - c.Padding.Horizontal), Math.Max(0, r.Height - c.Padding.Vertical));
            TextRenderer.DrawText(e.Graphics, c.Text, c.Font, r, Theme.TextDisabled, Flags(align, c));
        }

        static TextFormatFlags Flags(ContentAlignment align, Control c)
        {
            var f = TextFormatFlags.WordBreak;
            if (c is Label label && !label.UseMnemonic) f |= TextFormatFlags.NoPrefix;
            else f |= TextFormatFlags.HidePrefix;
            const ContentAlignment center = ContentAlignment.TopCenter | ContentAlignment.MiddleCenter | ContentAlignment.BottomCenter;
            const ContentAlignment right = ContentAlignment.TopRight | ContentAlignment.MiddleRight | ContentAlignment.BottomRight;
            const ContentAlignment middle = ContentAlignment.MiddleLeft | ContentAlignment.MiddleCenter | ContentAlignment.MiddleRight;
            if ((align & center) != 0) f |= TextFormatFlags.HorizontalCenter;
            else if ((align & right) != 0) f |= TextFormatFlags.Right;
            // vertical centring works for a single line only
            if ((align & middle) != 0) f = (f & ~TextFormatFlags.WordBreak) | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;
            return f;
        }
    }
}
