using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace WireSnd.App.WinForms
{
    /// <summary>What the tray icon says: nothing special, sound is flowing (green dot), something is wrong (yellow dot).</summary>
    enum TrayState { Normal, Playing, Problem }

    /// <summary>
    /// The three tray icons: the application icon, and the same icon with a coloured dot in the corner. Drawn once per
    /// size and cached; the native handles made here are released by <see cref="Dispose"/> (DestroyIcon).
    /// </summary>
    sealed class TrayIcons : IDisposable
    {
        readonly Dictionary<TrayState, Icon> icons = new Dictionary<TrayState, Icon>();
        readonly List<IntPtr> handles = new List<IntPtr>();
        Size size;

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool DestroyIcon(IntPtr handle);

        public Icon Get(TrayState state)
        {
            Size now = System.Windows.Forms.SystemInformation.SmallIconSize;
            if (now != size) { Clear(); size = now; }
            Icon icon;
            if (icons.TryGetValue(state, out icon)) return icon;
            icon = state == TrayState.Normal ? AppIcon.Tray : Make(state);
            icons[state] = icon;
            return icon;
        }

        Icon Make(TrayState state)
        {
            try
            {
                using (var baseIcon = AppIcon.Tray)
                using (var bmp = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.DrawIcon(baseIcon, new Rectangle(0, 0, size.Width, size.Height));
                        float d = size.Width * 0.5f;
                        float edge = size.Width / 12f + 0.5f;   // the white ring around the dot stays inside the icon
                        var dot = new RectangleF(size.Width - d - edge - 0.5f, size.Height - d - edge - 0.5f, d, d);
                        using (var ring = new SolidBrush(Color.White)) g.FillEllipse(ring, RectangleF.Inflate(dot, edge, edge));
                        using (var fill = new SolidBrush(state == TrayState.Playing ? Color.FromArgb(46, 170, 70) : Color.FromArgb(245, 190, 0)))
                            g.FillEllipse(fill, dot);
                    }
                    IntPtr h = bmp.GetHicon();
                    handles.Add(h);
                    return Icon.FromHandle(h);   // does not own the handle: DestroyIcon in Dispose
                }
            }
            catch (Exception) { return AppIcon.Tray; }
        }

        void Clear()
        {
            foreach (var kv in icons) if (kv.Value != null && !handles.Contains(kv.Value.Handle)) kv.Value.Dispose();
            icons.Clear();
            foreach (var h in handles) DestroyIcon(h);
            handles.Clear();
        }

        public void Dispose() => Clear();
    }
}
