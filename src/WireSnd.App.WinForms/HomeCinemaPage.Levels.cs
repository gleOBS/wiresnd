using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using WireSnd.App.WinForms.Ui;
using WireSnd.Core.HomeCinema;
using WireSnd.Core.Localization;
using WireSnd.Platform.Windows;

namespace WireSnd.App.WinForms
{
    sealed partial class HomeCinemaPage
    {
        readonly LevelMeter input = new LevelMeter { Width = 320, Height = 10 };
        readonly List<LevelMeter> meters = new List<LevelMeter>();
        readonly Label hints = new Label { AutoSize = true, MaximumSize = new Size(600, 0), ForeColor = Ui.Theme.Warn };
        long lastPoll, lastInput, lastOutput, runningSince;

        public void UpdateLevels(long now)
        {
            if (!Visible || !initialized || step != 0) return;
            MonitorSpeakers();
            int sourceDb = runtime?.TakeSourceDb() ?? -90;
            input.SetLevelDb(sourceDb);
            if (sourceDb > -60) lastInput = now;
            for (int d = 0; d < meters.Count; d++)
            {
                int db = runtime?.TakeOutputDb(d) ?? -90;
                meters[d].SetLevelDb(db);
                if (db > -60) lastOutput = now;
            }
            if (!Running || calibration != null || runtime.Test != null)
            {
                lastPoll = runningSince = lastInput = lastOutput = 0;
                hints.Text = "";
                return;
            }
            if (runningSince == 0) runningSince = now;
            if (now - runningSince < 1200 || now - lastPoll < 1500) return;
            lastPoll = now;
            var hardware = profile.Hardware;
            bool isDefault = WasapiDevices.DefaultRenderId() == hardware.CaptureEndpointId;
            var lines = new List<string>();
            var causes = CinemaLevels.Diagnose(lastInput > 0 && now - lastInput < 1800, lastOutput > 0 && now - lastOutput < 1800,
                chkMute.Checked, Volume, isDefault, null);
            if (causes.HasFlag(LevelHint.Muted)) lines.Add(L.T("hc.muted"));
            if (causes.HasFlag(LevelHint.Slider)) lines.Add(L.T("hc.lowSlider", Volume));
            if (causes.HasFlag(LevelHint.Default)) lines.Add(L.T("hc.defaultHint", cmbCapture.SelectedItem));
            if (causes.HasFlag(LevelHint.Player)) lines.Add(L.T("hc.checkPlayer"));
            if (causes.HasFlag(LevelHint.Routing)) lines.Add(L.T("hc.noRoute"));
            foreach (var d in hardware.Devices)
            {
                int? percent = WasapiDevices.OutputPercent(d.EndpointId);
                if (CinemaLevels.Diagnose(true, true, false, 0, true, percent).HasFlag(LevelHint.Windows))
                    lines.Add(L.T("hc.lowWindows", d.Name, percent));
            }
            hints.Text = string.Join(Environment.NewLine, lines);
        }
    }
}
