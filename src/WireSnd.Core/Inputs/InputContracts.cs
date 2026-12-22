using System;
using System.Net;

namespace WireSnd.Core.Inputs
{
    /// <summary>A way for a phone or a player to use this PC as a speaker.</summary>
    public enum InputService
    {
        AirPlay = 0,
        Dlna = 1,
        Bluetooth = 2,
    }

    /// <summary>The device that wants to play. <see cref="Id"/> is what access rules are keyed by.</summary>
    public sealed class InputDevice
    {
        /// <summary>"mac:AA-BB-CC-DD-EE-FF" when the hardware address is known, else "ip:192.168.1.5"; Bluetooth: "bt:AABBCCDDEEFF".</summary>
        public string Id { get; set; } = "";
        /// <summary>What the device calls itself; may be empty.</summary>
        public string Name { get; set; } = "";
        /// <summary>null for Bluetooth.</summary>
        public IPAddress Address { get; set; }

        /// <summary>True when the request came from this PC itself (one of its own addresses or loopback).</summary>
        public bool IsLocal { get; set; }
        /// <summary>The raw User-Agent (or similar) the device sent; for the log only, never for access decisions.</summary>
        public string UserAgent { get; set; } = "";

        // Sessions and display snapshots must not share a mutable identity with a receiver.
        internal InputDevice Snapshot() => (InputDevice)MemberwiseClone();

        /// <summary>Identity of a LAN peer: by MAC when the neighbour table knows it, else by IP. This PC itself is always <see cref="LocalHost.Id"/>.</summary>
        public static InputDevice FromAddress(IPAddress address, string name)
            => FromAddress(address, name, LocalHost.Default);

        internal static InputDevice FromAddress(IPAddress address, string name, LocalHost local)
        {
            if (address == null) throw new ArgumentNullException(nameof(address));
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (local != null && local.IsLocal(address))
            {
                // Windows asks from its own adapters (physical, Hyper-V…), each with its own MAC: that is one device
                return new InputDevice { Id = LocalHost.Id, Name = LocalHost.Name, Address = address, IsLocal = true };
            }
            string mac = IPAddress.IsLoopback(address) ? null : NeighborTable.TryGetMac(address);
            return new InputDevice
            {
                Id = mac != null ? "mac:" + mac : "ip:" + address,
                Name = (name ?? "").Trim(),
                Address = address,
            };
        }

        public override string ToString() => Name.Length > 0 ? Name + " [" + Id + "]" : Id;
    }

    /// <summary>
    /// The one place that decides who may play. A receiver MUST call <see cref="IsAllowed"/> before it accepts
    /// anything from a device (before answering its first request with success, before opening a session), and
    /// again for every live session when <see cref="Changed"/> fires — a session that is no longer allowed is
    /// torn down at once. A receiver whose service is disabled is not running at all: no listening sockets, no
    /// announcements. This check is the second line for the moment between a setting change and the stop.
    /// </summary>
    public interface IInputGate
    {
        /// <summary>Also records the device as seen, so the user can allow or block it later. Thread-safe, never throws.</summary>
        bool IsAllowed(InputService service, InputDevice device);
        /// <summary>Rules, the mode or the enabled services changed. Raised on an arbitrary thread.</summary>
        event Action Changed;
    }

    /// <summary>Where receivers deliver decoded audio.</summary>
    public interface IInputAudioSink
    {
        /// <summary>
        /// Opens a playback session. Checks the gate itself as well; returns null when the device is not
        /// allowed. A newer session replaces the one that is playing (the older gets <see cref="IInputSession.Closed"/>).
        /// </summary>
        IInputSession Open(InputService service, InputDevice device);
    }

    public interface IInputSession : IDisposable
    {
        /// <summary>
        /// Queues interleaved stereo float audio at the given sample rate (the sink resamples). One writer thread.
        /// Blocks while the queue (about one second) is full, so a sender that decodes faster than real time
        /// is paced. Returns false when the session is closed — the receiver must then stop and disconnect.
        /// </summary>
        bool Write(float[] interleavedStereo, int frames, int sampleRate);
        /// <summary>Pause or seek: drop what is queued.</summary>
        void Flush();
        /// <summary>Volume asked by the sender, linear 0…1.</summary>
        void SetVolume(float gain);
        /// <summary>Track title or similar, for display; may be called at any time.</summary>
        void SetTitle(string title);
        /// <summary>The sink closed the session: replaced by a newer one, no longer allowed, or the sink is gone.</summary>
        bool Closed { get; }
    }

    internal interface IFlushAwareWriter
    {
        int Generation { get; }
        bool Write(float[] data, int frames, int sampleRate, int generation);
    }

    /// <summary>Capture before decoding so that a seek can invalidate even a write that has not started.</summary>
    public readonly struct InputSegment
    {
        readonly IInputSession session;
        readonly int generation;

        public InputSegment(IInputSession session)
        {
            this.session = session;
            generation = (session as IFlushAwareWriter)?.Generation ?? 0;
        }

        public bool Write(float[] data, int frames, int sampleRate) =>
            session is IFlushAwareWriter writer ? writer.Write(data, frames, sampleRate, generation)
                : session.Write(data, frames, sampleRate);
    }

    /// <summary>A protocol front end (AirPlay, DLNA…). Created stopped; Dispose stops it and frees every socket.</summary>
    public interface IInputReceiver : IDisposable
    {
        InputService Service { get; }
        /// <summary>Throws when it cannot start (port taken, no adapter). Not restartable: create a new one.</summary>
        void Start();
        event Action<string> Log;
    }
}
