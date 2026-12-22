using System;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Diagnostics;
using WireSnd.Core.Inputs;
using WireSnd.Platform.Windows;

namespace WireSnd.App.WinForms
{
    // A thin wrapper over InputsRuntime (WireSnd.Core.Inputs): the logic lives there and is tested without WinForms.
    sealed partial class InputsHost
    {
        static readonly TimeSpan PairingLength = TimeSpan.FromMinutes(2);
        const int RefusedLogGapSeconds = 30;

        InputsRuntime runtime;
        System.Windows.Forms.Timer timer;
        bool disposed;

        // refusal log: one line per service+device in 30 s (Refused comes from receiver threads)
        readonly object refusedLock = new object();
        readonly Dictionary<string, long> refusedAt = new Dictionary<string, long>();

        void StartRuntime()
        {
            runtime = new InputsRuntime(Gate, () => new WasapiRender(outputId), log);
            runtime.SpeakerName = speakerName;
            RegisterReceivers();
            runtime.Apply();
            timer = new System.Windows.Forms.Timer { Interval = 1000 };
            timer.Tick += (s, e) => { if (!disposed) runtime.Tick(); };
            timer.Start();
        }

        /// <summary>
        /// One registration per service: nothing else in the core or the UI changes for a new service.
        /// A service without a registration reports "не поддерживается" and nothing listens.
        /// </summary>
        void RegisterReceivers()
        {
            runtime.Register(InputService.AirPlay, (name, gate, sink) => new WireSnd.Inputs.AirPlay.AirPlayReceiver(name, gate, sink));
            runtime.Register(InputService.Dlna, (name, gate, sink) => new WireSnd.Inputs.Dlna.DlnaReceiver(name, gate, sink,
                new WireSnd.Inputs.Dlna.CompositeMediaDecoderFactory(
                    new WireSnd.Inputs.Dlna.ManagedMediaDecoderFactory(), new MediaFoundationDecoderFactory())));
            // Bluetooth only where Windows can do it (10 build 19041+); elsewhere the service stays "не поддерживается".
            // The sound is not ours: Windows plays it on its default output, which is captured as usual — no sink here.
            if (BluetoothSupported)
                runtime.Register(InputService.Bluetooth, (name, gate, sink) => bluetooth = new BluetoothAudioReceiver(gate));
        }

        // the receiver the runtime created last; it is read for the list of paired devices only
        volatile BluetoothAudioReceiver bluetooth;

        /// <summary>This Windows can use the PC as a Bluetooth speaker (Windows 10 2004+). Never throws.</summary>
        public static bool BluetoothSupported => BluetoothAudioReceiver.IsSupported;

        /// <summary>Why not, in Russian; empty when supported.</summary>
        public static string BluetoothUnsupportedReason => BluetoothAudioReceiver.UnsupportedReason;

        /// <summary>Snapshot of the paired devices and their state; empty while the service is not running.</summary>
        public IReadOnlyList<BluetoothPeer> BluetoothPeers
        {
            get
            {
                try
                {
                    var b = bluetooth;
                    if (b == null || !BluetoothSupported || !StatusOf(InputService.Bluetooth).StartsWith(L.T("in.running"), StringComparison.Ordinal))
                        return Array.Empty<BluetoothPeer>();
                    return b.GetPeers();
                }
                catch (Exception) { return Array.Empty<BluetoothPeer>(); }
            }
        }

        void OnRefused(InputService s, InputDevice d)
        {
            string key = s + "|" + d.Id;
            long now = Stopwatch.GetTimestamp();
            lock (refusedLock)
            {
                if (refusedAt.TryGetValue(key, out long last) && (now - last) / Stopwatch.Frequency < RefusedLogGapSeconds) return;
                if (refusedAt.Count > 1000) refusedAt.Clear();
                refusedAt[key] = now;
            }
            log(L.T("in.refused", ServiceName(s), d));
        }

        /// <summary>Makes the running receivers match the gate. Also done by the runtime itself when the gate changes.</summary>
        public void Apply() => runtime.Apply();

        /// <summary>One short line for the UI: "выключено", "работает", "ошибка: …".</summary>
        public string StatusOf(InputService s) => runtime.StatusOf(s);

        /// <summary>"iPhone (AirPlay) — название" while something plays, else "".</summary>
        public string NowPlaying
        {
            get
            {
                var np = runtime.NowPlaying;
                if (np == null) return "";
                string who = np.Device == null ? "" : TitleOf(np.Device);
                string text = who + " (" + ServiceName(np.Service) + ")";
                return !string.IsNullOrEmpty(np.Title) ? text + " — " + np.Title : text;
            }
        }

        /// <summary>The user's title if there is one, else the reported name, else the identifier.</summary>
        string TitleOf(InputDevice d)
        {
            foreach (var k in Gate.GetDevices())
                if (string.Equals(k.Id, d.Id, StringComparison.OrdinalIgnoreCase) && k.DisplayName.Length > 0) return k.DisplayName;
            return !string.IsNullOrEmpty(d.Name) ? d.Name : d.Id;
        }

        /// <summary>Opens the "add a device" window for two minutes: receivers are announced, nobody is let in until allowed.</summary>
        public void StartPairing() => runtime.StartPairing(PairingLength);

        public bool PairingActive => runtime.PairingActive;

        public int PairingSecondsLeft
        {
            get { return (int)Math.Ceiling(runtime.PairingLeft.TotalSeconds); }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (timer != null) { timer.Stop(); timer.Dispose(); timer = null; }
            Gate.Refused -= OnRefused;
            runtime.Dispose();
        }
    }
}
