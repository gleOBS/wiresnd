using System;
using System.Drawing;
using System.Drawing.Text;
using Microsoft.Win32;

namespace WireSnd.App.WinForms.Ui
{
    /// <summary>Colours and fonts of the modern (Windows 10 "Settings" style) view. Light theme only.</summary>
    static class Theme
    {
        public static readonly Color Content = Color.White;
        public static readonly Color Nav = Color.FromArgb(242, 242, 242);
        public static readonly Color NavHover = Color.FromArgb(229, 229, 229);
        public static readonly Color NavSelected = Color.FromArgb(218, 218, 218);
        public static readonly Color Text = Color.FromArgb(26, 26, 26);
        public static readonly Color TextSub = Color.FromArgb(102, 102, 102);
        public static readonly Color TextDisabled = Color.FromArgb(145, 145, 145);
        public static readonly Color Warn = Color.FromArgb(196, 43, 28);
        public static readonly Color Divider = Color.FromArgb(225, 225, 225);
        public static readonly Color ButtonBack = Color.FromArgb(225, 225, 225);
        public static readonly Color ButtonHover = Color.FromArgb(207, 207, 207);
        public static readonly Color ButtonDown = Color.FromArgb(190, 190, 190);

        static readonly Color FallbackAccent = Color.FromArgb(0, 120, 215);   // #0078D7
        static Color? accent;
        static Font body, bold, title, mono, nav, glyph;
        static bool glyphChecked;

        /// <summary>The Windows accent colour (Windows 10+), #0078D7 elsewhere or when the registry has nothing.</summary>
        public static Color Accent
        {
            get
            {
                if (accent == null) accent = LoadAccent();
                return accent.Value;
            }
        }

        public static Color AccentHover => Blend(Accent, Color.Black, 0.12f);

        public static Font Body => body ?? (body = Make("Segoe UI", 9f, FontStyle.Regular, SystemFonts.MessageBoxFont));
        public static Font Bold => bold ?? (bold = new Font(Body, FontStyle.Bold));
        public static Font Nav10 => nav ?? (nav = Make("Segoe UI", 10f, FontStyle.Regular, Body));
        public static Font Mono => mono ?? (mono = Make("Consolas", 9f, FontStyle.Regular, SystemFonts.DefaultFont));

        /// <summary>Page heading: Segoe UI Light 18 pt if the system has it (Windows 7 and later do), else the body font.</summary>
        public static Font Title
        {
            get
            {
                if (title != null) return title;
                string family = Has("Segoe UI Light") ? "Segoe UI Light" : Has("Segoe UI Semilight") ? "Segoe UI Semilight" : "Segoe UI";
                return title = Make(family, 18f, FontStyle.Regular, Body);
            }
        }

        /// <summary>Icon font of the navigation list (Windows 10 only); null elsewhere, then the list shows text only.</summary>
        public static Font Glyphs
        {
            get
            {
                if (!glyphChecked)
                {
                    glyphChecked = true;
                    if (Has("Segoe MDL2 Assets")) glyph = Make("Segoe MDL2 Assets", 11f, FontStyle.Regular, null);
                }
                return glyph;
            }
        }

        public static Color Blend(Color a, Color b, float t) => Color.FromArgb(
            (int)Math.Round(a.R + (b.R - a.R) * t), (int)Math.Round(a.G + (b.G - a.G) * t), (int)Math.Round(a.B + (b.B - a.B) * t));

        static Font Make(string family, float pt, FontStyle style, Font fallback)
        {
            try { if (Has(family)) return new Font(family, pt, style); }
            catch (Exception) { }
            return fallback == null ? null : new Font(fallback.FontFamily, pt, style);
        }

        static bool Has(string family)
        {
            try
            {
                using (var fonts = new InstalledFontCollection())
                    foreach (var f in fonts.Families)
                        if (string.Equals(f.Name, family, StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch (Exception) { }
            return false;
        }

        static Color LoadAccent()
        {
            try
            {
                // only Windows 10 has a user accent colour; before it ColorizationColor is the Aero glass tint
                if (Environment.OSVersion.Version.Major >= 10)
                    using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM"))
                    {
                        object v = key?.GetValue("AccentColor");
                        if (v is int)
                        {
                            int n = (int)v;   // 0xAABBGGRR
                            return Readable(Color.FromArgb(n & 0xFF, (n >> 8) & 0xFF, (n >> 16) & 0xFF));
                        }
                        v = key?.GetValue("ColorizationColor");
                        if (v is int)
                        {
                            int n = (int)v;   // 0xAARRGGBB
                            return Readable(Color.FromArgb((n >> 16) & 0xFF, (n >> 8) & 0xFF, n & 0xFF));
                        }
                    }
            }
            catch (Exception) { }
            return FallbackAccent;
        }

        /// <summary>A very light accent would not carry a white knob or white text: darken it.</summary>
        static Color Readable(Color c)
        {
            for (int i = 0; i < 6 && Luminance(c) > 0.42; i++) c = Blend(c, Color.Black, 0.15f);
            return c;
        }

        static double Luminance(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
    }
}
