using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace WireSnd.App.WinForms.Ui
{
    /// <summary>
    /// A scrolling page that stays where the user left it. Every layout of a WinForms container scrolls the focused control
    /// back into view unless the page was moved with the scroll bar; the wheel does not count. A playing cinema changes its
    /// texts all the time, so the page jumped back while it was being scrolled. Here a control is shown once, when it gets
    /// the focus (Tab), and after that only on request.
    /// </summary>
    class ScrollPage : UserControl
    {
        bool revealing;
        IntPtr shownFocus;

        /// <summary>Scrolls to a control on purpose.</summary>
        public void Reveal(Control control)
        {
            revealing = true;
            try { ScrollControlIntoView(control); }
            finally { revealing = false; }
        }

        protected override Point ScrollToControl(Control activeControl)
        {
            if (!revealing)
            {
                if (!activeControl.ContainsFocus) return DisplayRectangle.Location;
                IntPtr focus = GetFocus();
                if (focus == shownFocus) return DisplayRectangle.Location;
                shownFocus = focus;
            }
            return base.ScrollToControl(activeControl);
        }

        [DllImport("user32.dll")]
        static extern IntPtr GetFocus();
    }
}
