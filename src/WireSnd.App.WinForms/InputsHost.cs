using System;
using System.Collections.Generic;
using WireSnd.Core.Inputs;

namespace WireSnd.App.WinForms
{
    /// <summary>
    /// Network players (AirPlay, DLNA, Bluetooth): owns the access rules, runs exactly the receivers whose service
    /// is enabled and plays what they receive on a Windows output device. All members are for the UI thread.
    /// </summary>
    sealed partial class InputsHost : IDisposable
    {
        readonly Settings settings;
        readonly Action<string> log;

        public readonly InputGate Gate = new InputGate();

        public InputsHost(Settings settings, Action<string> log)
        {
            this.settings = settings;
            this.log = log;
            speakerName = settings.InputName.Length > 0 ? settings.InputName : "WireSnd " + Environment.MachineName;
            outputId = settings.InputOutputId.Length > 0 ? settings.InputOutputId : null;
            Gate.LoadRules(settings.InputRules);
            Gate.Mode = settings.InputOnlyAllowed ? InputAccessMode.OnlyAllowed : InputAccessMode.AllExceptBlocked;
            Gate.SetService(InputService.AirPlay, settings.InputAirPlay);
            Gate.SetService(InputService.Dlna, settings.InputDlna);
            Gate.SetService(InputService.Bluetooth, settings.InputBluetooth);
            Gate.Enabled = settings.InputsEnabled;
            Gate.Refused += OnRefused;
            StartRuntime();
        }

        string speakerName, outputId;

        /// <summary>The name phones show for this PC. Changing it restarts the running receivers.</summary>
        public string SpeakerName
        {
            get => speakerName;
            set
            {
                value = (value ?? "").Trim();
                if (value.Length == 0 || value == speakerName) return;
                speakerName = value;
                runtime.SpeakerName = value;
            }
        }

        /// <summary>Windows output device the music is played on; null = the default device.</summary>
        public string OutputId
        {
            get => outputId;
            set
            {
                if (value == outputId) return;
                outputId = value;
                runtime.RestartOutput();   // only the output; the receivers stay
            }
        }

        public static string ServiceName(InputService s) => InputServiceNames.Of(s);

        /// <summary>Gate, name and device into the settings file.</summary>
        public bool Save()
        {
            settings.InputsEnabled = Gate.Enabled;
            settings.InputAirPlay = Gate.GetService(InputService.AirPlay);
            settings.InputDlna = Gate.GetService(InputService.Dlna);
            settings.InputBluetooth = Gate.GetService(InputService.Bluetooth);
            settings.InputOnlyAllowed = Gate.Mode == InputAccessMode.OnlyAllowed;
            settings.InputName = speakerName;
            settings.InputOutputId = outputId ?? "";
            settings.InputRules = Gate.SaveRules();
            return settings.Save();
        }
    }
}
