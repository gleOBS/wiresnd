using System;
using System.Windows.Forms;
using WireSnd.Core.Localization;

namespace WireSnd.App.WinForms.Ui
{
    /// <summary>
    /// A level slider in steps of half a dB with its value label. Only the user's moves are reported: <see cref="Show"/>
    /// never writes back, and the label keeps the true value when it is between two steps or outside the range.
    /// </summary>
    sealed class DbSlider
    {
        public readonly TrackBar Bar = new TrackBar { TickStyle = TickStyle.None, AutoSize = false, Height = 30 };
        public readonly Label Value = new Label { AutoSize = true, Anchor = AnchorStyles.Left };
        bool showing;

        public DbSlider(int minDb, int maxDb, Action<double> edit)
        {
            Bar.SetRange(minDb * 2, maxDb * 2);
            Bar.LargeChange = 2;
            Bar.ValueChanged += (s, e) =>
            {
                if (showing) return;
                double db = Bar.Value / 2.0;
                Value.Text = Format(db);
                edit(db);
            };
        }

        public static string Format(double db) => db.ToString("+0.##;-0.##;0", L.Culture) + " dB";

        public void Show(double db)
        {
            showing = true;
            try { Bar.Value = Math.Max(Bar.Minimum, Math.Min(Bar.Maximum, (int)Math.Round(db * 2))); }
            finally { showing = false; }
            Value.Text = Format(db);
        }
    }
}
