using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace WireSnd.App.WinForms.Ui
{
    /// <summary>
    /// The mouse wheel over a number, a closed list or a slider of a scrolling page scrolls the page. Windows gives the
    /// wheel to the control under the pointer, so scrolling past a field changed it: the volume went to 0 dB unnoticed.
    /// An open list keeps the wheel, and so do the sliders of the rooms flyout and of the tray panel.
    /// </summary>
    sealed class PageWheel : IMessageFilter
    {
        const int WM_MOUSEWHEEL = 0x20A;
        readonly Form form;

        public PageWheel(Form form) { this.form = form; }

        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg != WM_MOUSEWHEEL) return false;
            Control target = Control.FromChildHandle(m.HWnd);   // null for the popup of an open list
            if (target == null || target.FindForm() != form) return false;
            bool field = false;
            ScrollableControl page = null;
            for (Control c = target; c != null; c = c.Parent)
            {
                if (c is FlyoutPanel) return false;
                var combo = c as ComboBox;
                if (combo != null && combo.DroppedDown) return false;
                if (combo != null || c is UpDownBase || c is TrackBar || FitsWhole(c as TextBox)) field = true;
                var scroll = c as ScrollableControl;
                // the nearest page that can move, else the nearest one
                if (scroll != null && scroll.AutoScroll && (page == null || !page.VerticalScroll.Visible && scroll.VerticalScroll.Visible)) page = scroll;
            }
            if (!field || page == null) return false;
            // A page that fits has nothing to scroll; the field still must not change, or it would depend on the window size.
            if (page.VerticalScroll.Visible) SendMessage(page.Handle, m.Msg, m.WParam, m.LParam);
            return true;
        }

        /// <summary>A text box with several lines that are all visible: it has nothing to scroll itself.</summary>
        static bool FitsWhole(TextBox box)
        {
            if (box == null || !box.Multiline) return false;
            if (box.TextLength == 0) return true;
            Point last = box.GetPositionFromCharIndex(box.TextLength - 1);
            return box.GetPositionFromCharIndex(0).Y >= 0 && last.Y + box.Font.Height <= box.ClientSize.Height;
        }

        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
    }
}
