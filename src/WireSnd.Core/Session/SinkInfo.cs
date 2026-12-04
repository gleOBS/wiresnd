using System.Net;

namespace WireSnd.Core.Session
{
    /// <summary>One sink ("room") as the source sees it; an immutable snapshot from <see cref="SourceNode.GetSinks"/>.</summary>
    public sealed class SinkInfo
    {
        /// <summary>
        /// Stable identifier for <see cref="SourceNode.SetSinkVolume"/>: "address:port" of the sink's socket, or
        /// <see cref="SourceNode.LocalSinkId"/> for the sink on the source PC. It lasts as long as the sink stays
        /// subscribed; a sink that was restarted comes back with another port, i.e. as another id.
        /// </summary>
        public string Id { get; }
        /// <summary>null for the local sink.</summary>
        public IPEndPoint EndPoint { get; }
        /// <summary>Room name given by the sink; "" if it sent none (an older version).</summary>
        public string Name { get; }
        /// <summary>0..1000 ‰. While a command of the source is on its way, the commanded value; otherwise what the sink reports.</summary>
        public int VolumePermille { get; }
        public bool Muted { get; }
        /// <summary>Primary packets the sink lost lately, ‰ (before repair).</summary>
        public int LossPermille { get; }
        /// <summary>Delay this sink asks for, ms; 0 = no opinion.</summary>
        public int WantDelayMs { get; }
        /// <summary>The sink on the source PC, attached with <see cref="SourceNode.AttachLocal"/>.</summary>
        public bool IsLocal { get; }
        /// <summary>false for a sink of an older version that neither reports nor accepts volume.</summary>
        public bool CanControl { get; }
        /// <summary>A command of the source has not been confirmed by the sink yet.</summary>
        public bool Pending { get; }

        /// <summary>
        /// Stable id of the room (<see cref="SinkNode.RoomId"/>); lasts across restarts of the sink. A sink of an older
        /// version has none: the source then makes one up from its address (stable while the sink keeps its port).
        /// </summary>
        public uint RoomId { get; }
        /// <summary>Room trim, ms, -300..300; the commanded one while a command is on its way.</summary>
        public int TrimMs { get; }
        /// <summary>false for a sink of an older version without room trim.</summary>
        public bool CanTrim { get; }
        /// <summary>Peak level of the sink's output over the last ~200 ms, dBFS; -90 = silence or not reported.</summary>
        public int LevelDb { get; }

        public SinkInfo(string id, IPEndPoint endPoint, string name, int volumePermille, bool muted,
            int lossPermille, int wantDelayMs, bool isLocal, bool canControl, bool pending)
            : this(id, endPoint, name, volumePermille, muted, lossPermille, wantDelayMs, isLocal, canControl, pending, 0, 0, false) { }

        public SinkInfo(string id, IPEndPoint endPoint, string name, int volumePermille, bool muted,
            int lossPermille, int wantDelayMs, bool isLocal, bool canControl, bool pending,
            uint roomId, int trimMs, bool canTrim)
            : this(id, endPoint, name, volumePermille, muted, lossPermille, wantDelayMs, isLocal, canControl, pending, roomId, trimMs, canTrim, -90) { }

        public SinkInfo(string id, IPEndPoint endPoint, string name, int volumePermille, bool muted,
            int lossPermille, int wantDelayMs, bool isLocal, bool canControl, bool pending,
            uint roomId, int trimMs, bool canTrim, int levelDb)
        {
            LevelDb = levelDb;
            RoomId = roomId;
            TrimMs = trimMs;
            CanTrim = canTrim;
            Id = id;
            EndPoint = endPoint;
            Name = name ?? "";
            VolumePermille = volumePermille;
            Muted = muted;
            LossPermille = lossPermille;
            WantDelayMs = wantDelayMs;
            IsLocal = isLocal;
            CanControl = canControl;
            Pending = pending;
        }

        public override string ToString() => (Name.Length > 0 ? Name + " " : "") + "[" + Id + "]";
    }
}
