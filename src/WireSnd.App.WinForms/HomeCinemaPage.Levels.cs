using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using System.Linq;
using System.Threading.Tasks;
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

        bool pollingLevels;
        readonly List<long> outputTimes = new List<long>();

        public void UpdateLevels(long now)
        {
            if (!Visible || !initialized || (step != 0 && step != 3)) return;
            if (step == 3) { MonitorSpeakers(); return; }
            MonitorSpeakers();
            int sourceDb = runtime?.TakeSourceDb() ?? -90;
            input.SetLevelDb(sourceDb);
            if (sourceDb > -60) lastInput = now;
            for (int d = 0; d < meters.Count; d++)
            {
                int db = runtime?.TakeOutputDb(d) ?? -90;
                meters[d].SetLevelDb(db);
                if (db > -60) lastOutput = outputTimes[d] = now;
            }
            if (!Running || calibration != null || runtime.Test != null)
            {
                lastPoll = runningSince = lastInput = lastOutput = 0;
                hints.Text = "";
                return;
            }
            if (runningSince == 0) runningSince = now;
            if (pollingLevels || now - runningSince < 1200 || now - lastPoll < 1500) return;
            lastPoll = now;
            CheckLevels(runtime, now);
        }

        async void CheckLevels(HomeCinemaRuntime session, long now)
        {
            var hardware = profile.Hardware;
            var ids = hardware.Devices.Select(d => d.EndpointId).ToArray();
            int?[] levels;
            string defaultId;
            pollingLevels = true;
            try
            {
                // Keep COM calls off the UI thread. Only one poll can be outstanding.
                var result = await Task.Run(() => (WasapiDevices.DefaultRenderId(), ids.Select(WasapiDevices.OutputPercent).ToArray()));
                defaultId = result.Item1;
                levels = result.Item2;
            }
            catch (Exception) { return; } // an unavailable meter is not silence
            finally { pollingLevels = false; }
            if (IsDisposed || !Visible || runtime != session || calibration != null || runtime.Test != null || step != 0) return;
            bool isDefault = defaultId == null || defaultId == hardware.CaptureEndpointId;
            var lines = new List<string>();
            var causes = CinemaLevels.Diagnose(lastInput > 0 && now - lastInput < 1800, lastOutput > 0 && now - lastOutput < 1800,
                chkMute.Checked, Volume, isDefault, null);
            if (causes.HasFlag(LevelHint.Muted)) lines.Add(L.T("hc.muted"));
            if (causes.HasFlag(LevelHint.Slider)) lines.Add(L.T("hc.lowSlider", Volume));
            if (causes.HasFlag(LevelHint.Default)) lines.Add(L.T("hc.defaultHint", cmbCapture.SelectedItem));
            if (causes.HasFlag(LevelHint.Player)) lines.Add(L.T("hc.checkPlayer"));
            if (causes.HasFlag(LevelHint.Routing)) lines.Add(L.T("hc.noRoute"));
            for (int i = 0; i < hardware.Devices.Count; i++)
            {
                var d = hardware.Devices[i];
                int? percent = levels[i];
                if (lastInput > 0 && now - lastInput < 1800 && now - runningSince > 4000 &&
                    lastOutput > 0 && now - lastOutput < 1800 && (outputTimes[i] == 0 || now - outputTimes[i] > 4000))
                    lines.Add(L.T("hc.outputQuiet", d.Name));
                if (CinemaLevels.Diagnose(true, true, false, 0, true, percent).HasFlag(LevelHint.Windows))
                    lines.Add(L.T("hc.lowWindows", d.Name, percent));
            }
            hints.Text = string.Join(Environment.NewLine, lines);
        }
    }
}
