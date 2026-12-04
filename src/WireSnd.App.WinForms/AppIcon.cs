using System;
using System.Drawing;
using System.Windows.Forms;

namespace WireSnd.App.WinForms
{
    /// <summary>The application icon (WireSnd.ico, embedded) at the size a window or the tray needs.</summary>
    static class AppIcon
    {
        public static Icon Window => Load(SystemInformation.IconSize);
        public static Icon Tray => Load(SystemInformation.SmallIconSize);

        static Icon Load(Size size)
        {
            try
            {
                using (var s = typeof(AppIcon).Assembly.GetManifestResourceStream("WireSnd.ico"))
                    if (s != null) return new Icon(s, size);
            }
            catch (Exception) { }
            return SystemIcons.Application;
        }
    }
}
