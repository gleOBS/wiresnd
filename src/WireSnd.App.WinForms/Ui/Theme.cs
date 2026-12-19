using System;
using System.Drawing;
using System.Drawing.Text;
using Microsoft.Win32;

namespace WireSnd.App.WinForms.Ui
{
    /// <summary>Palette shared by native controls and owner-drawn surfaces.</summary>
    static class Theme
    {
        public static bool Dark { get; set; }
        public static Color Content => Dark ? Color.FromArgb(31, 32, 35) : Color.FromArgb(250, 251, 253);
        public static Color Nav => Dark ? Color.FromArgb(24, 25, 28) : Color.FromArgb(240, 243, 248);
        public static Color NavHover => Dark ? Color.FromArgb(45, 47, 52) : Color.FromArgb(229, 234, 242);
        public static Color NavSelected => Dark ? Color.FromArgb(53, 58, 67) : Color.FromArgb(219, 229, 242);
        public static Color Text => Dark ? Color.WhiteSmoke : Color.FromArgb(28, 33, 41);
        public static Color TextSub => Dark ? Color.FromArgb(195, 199, 208) : Color.FromArgb(87, 94, 105);
        public static Color TextDisabled => Dark ? Color.Silver : Color.Gray;
        public static Color Warn => Dark ? Color.FromArgb(255, 180, 137) : Color.FromArgb(171, 52, 25);
        public static Color Divider => Dark ? Color.FromArgb(76, 80, 90) : Color.FromArgb(218, 224, 232);
        public static Color ButtonBack => Dark ? Color.FromArgb(57, 60, 67) : Color.White;
        public static Color ButtonHover => Dark ? Color.FromArgb(70, 75, 83) : Color.FromArgb(237, 242, 250);
        public static Color ButtonDown => NavSelected;
        public static Color Action => Dark ? Color.FromArgb(27, 99, 158) : Color.FromArgb(0, 94, 166);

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
                return Dark ? Color.FromArgb(116, 198, 255) : accent.Value;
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
