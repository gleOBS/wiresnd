using System;
using System.Collections.Generic;
using System.Windows.Forms;
using WireSnd.App.WinForms.Ui;
using WireSnd.Platform.Windows;

namespace WireSnd.App.WinForms
{
    // The first-run wizard (Ui\WizardForm.cs) and the way its choice is put into the window: the same controls and the same
    // handlers as when the user does it by hand (roles, capture, outputs, key, autostart).
    sealed partial class MainForm
    {
        readonly Button btnWizard = new Button { Name = "btnWizard", Text = "Мастер настройки…", AutoSize = true };

        const string ProcessModeHint = "Звук программ продолжает идти из колонок напрямую, а WireSnd добавляет к нему синхронную копию с задержкой: " +
            "на этом ПК будет слышно одно повторение. Подходит, когда этот ПК сам не слушают или его колонки выключены. " +
            "Чтобы ПК-источник играл только синхронно, нужны два устройства (обычный режим).";

        /// <summary>No settings file, or the wizard was never finished or skipped, and both roles are off.</summary>
        bool WizardWanted => !settings.WizardDone && !settings.Source && !settings.Sink;

        void InitWizard() => btnWizard.Click += (s, e) => RunWizard();

        /// <summary>The wizard; a skip or a closed window only marks it done. Returns true if a choice was applied.</summary>
        bool RunWizard()
        {
            WizardResult res;
            using (var w = new WizardForm(new WizardOptions
            {
                Devices = deviceList,
                DefaultDeviceId = WasapiDevices.DefaultRenderId() ?? "",
                ProcessModeSupported = WasapiProcessLoopbackCapture.IsSupported,
                ProcessModeHint = ProcessModeHint,
                MachineName = Environment.MachineName,
                Autostart = true,
                Modern = modernView,
                Styler = c => StylePage(c, modernView),
            }))
                res = w.ShowDialog(this) == DialogResult.OK ? w.Result : null;

            if (res == null)
            {
                settings.WizardDone = true;
                settings.Save();
                return false;
            }
            ApplyWizard(res);
            return true;
        }

        void ApplyWizard(WizardResult r)
        {
            bool was = loading;
            loading = true;
            try
            {
                chkSource.Checked = r.Source;
                chkSink.Checked = r.Sink;
                if (r.Source)
                {
                    SetCaptureModeUi(r.ProcessMode ? ModeProcess : ModeDevice);
                    if (!r.ProcessMode) Select(cmbCapture, r.CaptureId.Length > 0 ? r.CaptureId : null, true);
                }
                if (r.Sink) ApplyWizardOutputs(r);
                if (r.Key.Length > 0) txtGroupKey.Text = r.Key;
            }
            finally { loading = was; }

            if (r.Key.Length > 0) ApplyGroupKey();
            if (chkAutostart.Checked != r.Autostart) chkAutostart.Checked = r.Autostart;   // the handler writes the registry
            settings.WizardDone = true;
            rolesStarted = true;   // the Shown handler must not start the nodes a second time
            Log("Мастер настройки: " + (r.Source && r.Sink ? "раздаёт и играет" : r.Source ? "раздаёт звук" : "играет звук") + ".");
            ApplyRoles();   // saves everything and starts what was chosen
        }

        /// <summary>
        /// Every chosen device becomes an output of its own; an output that already has the device is kept, the first output
        /// may be pointed at a new device, the others that were not chosen are switched off (not deleted).
        /// </summary>
        void ApplyWizardOutputs(WizardResult r)
        {
            var chosen = new List<OutputRow>();
            var touched = new List<OutputRow>();
            var fresh = new List<string>();
            foreach (string id in r.OutputIds)
            {
                string dev = id.Length > 0 ? id : null;
                OutputRow have = null;
                foreach (var o in outputs) if (ResolveId(o.DeviceId) == ResolveId(dev)) { have = o; break; }
                if (have == null) fresh.Add(dev);
                else if (!chosen.Contains(have)) chosen.Add(have);
            }
            foreach (string dev in fresh)
            {
                string name = r.OutputIds.Count == 1 ? r.RoomName : WizardDeviceName(dev);
                OutputRow row = null;
                var first = outputs[0];
                if (!chosen.Contains(first))
                {
                    row = first;
                    Select(row.Device, dev, true);
                    row.Cfg.DeviceId = dev ?? "";
                }
                else if (outputs.Count < MaxOutputs)
                    row = AddOutputCore(dev, name, WizardDeviceName(dev));
                if (row == null) continue;
                row.Name.Text = name;
                chosen.Add(row);
                touched.Add(row);
            }
            if (r.OutputIds.Count == 1 && chosen.Count == 1 && !touched.Contains(chosen[0]))
                chosen[0].Name.Text = r.RoomName;
            foreach (var o in outputs) o.Enabled.Checked = chosen.Contains(o);
        }

        string WizardDeviceName(string id)
        {
            string n = "";
            foreach (var d in deviceList) if (d.Id == id) n = d.Name;
            if (n.Length == 0) n = Environment.MachineName;
            return n.Length > 32 ? n.Substring(0, 32) : n;
        }
    }
}
