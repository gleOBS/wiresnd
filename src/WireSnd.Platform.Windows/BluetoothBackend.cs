using System;

namespace WireSnd.Platform.Windows
{
    // The seam between the Bluetooth receiver (plain code: policy, logging, status) and the WinRT layer
    // (BluetoothWinRt.cs). Nothing here mentions a WinRT type, so the receiver can be loaded and its JIT-compiled
    // methods run on Windows 7/8, where WinRT does not exist: the WinRT class is only ever created after the OS
    // version has been checked.

    /// <summary>What the WinRT layer reports. Called from thread-pool threads; never throws.</summary>
    internal interface IBluetoothHost
    {
        /// <summary>A paired device was found (or renamed). <paramref name="key"/> is "bt:AABBCCDDEEFF".</summary>
        void Appeared(string key, string name);
        void Gone(string key);
        /// <summary>The connection of this attempt is open. False: refused (stale) — the layer closes it.</summary>
        bool Opened(string key, long attempt);
        /// <summary>This attempt is still wanted (the device is allowed and no newer attempt replaced it). Asked right before a connection is created.</summary>
        bool IsCurrent(string key, long attempt);
        /// <summary>The connection of this attempt did not open or dropped. <paramref name="reason"/> null: an ordinary disconnect.</summary>
        void Lost(string key, long attempt, string reason);
        /// <summary>"" = the adapter is fine, else "нет Bluetooth-адаптера" / "Bluetooth выключен".</summary>
        void Adapter(string problem);
        /// <summary>The first enumeration of paired devices is complete.</summary>
        void Enumerated();
        void Say(string message);
    }

    /// <summary>Does what the commands say. Creates a connection ONLY in <c>Open</c>.</summary>
    internal interface IBluetoothBackend : WireSnd.Core.Inputs.IBluetoothTarget, IDisposable
    {
        void Start();
        /// <summary>Once a second: restarts a watcher that stopped, re-checks the adapter now and then.</summary>
        void Tick();
    }
}
