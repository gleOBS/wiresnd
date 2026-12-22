using System.Globalization;

namespace WireSnd.Core.Session
{
    /// <summary>One room of the group as a sink sees it (<see cref="SinkNode.GetRooms"/>); an immutable snapshot.</summary>
    public sealed class RoomInfo
    {
        /// <summary>Stable id (see <see cref="SinkNode.RoomId"/>); survives a restart of the sink.</summary>
        public uint RoomId { get; }
        public string Name { get; }
        public int VolumePermille { get; }
        public bool Muted { get; }
        /// <summary>Room trim, ms, -300..300.</summary>
        public int TrimMs { get; }
        /// <summary>Primary packets this room lost lately, ‰.</summary>
        public int LossPermille { get; }
        /// <summary>This sink's own room.</summary>
        public bool IsSelf { get; }
        /// <summary>The sink on the source PC.</summary>
        public bool IsLocal { get; }
        /// <summary>false: a sink of a version without room control; it is shown but volume cannot be set.</summary>
        public bool CanControl { get; }
        /// <summary>false: the trim of this room cannot be set (an older sink).</summary>
        public bool CanTrim { get; }
        /// <summary>A command of this sink for the room is on its way and not yet seen in the list: the values are the commanded ones.</summary>
        public bool Pending { get; }
        /// <summary>Peak level of this room's output over the last ~200 ms, dBFS; -90 = silence or not reported.</summary>
        public int LevelDb { get; }

        public RoomInfo(uint roomId, string name, int volumePermille, bool muted, int trimMs, int lossPermille,
            bool isSelf, bool isLocal, bool canControl, bool canTrim, bool pending)
            : this(roomId, name, volumePermille, muted, trimMs, lossPermille, isSelf, isLocal, canControl, canTrim, pending, -90) { }

        public RoomInfo(uint roomId, string name, int volumePermille, bool muted, int trimMs, int lossPermille,
            bool isSelf, bool isLocal, bool canControl, bool canTrim, bool pending, int levelDb)
        {
            LevelDb = levelDb;
            RoomId = roomId;
            Name = name ?? "";
            VolumePermille = volumePermille;
            Muted = muted;
            TrimMs = trimMs;
            LossPermille = lossPermille;
            IsSelf = isSelf;
            IsLocal = isLocal;
            CanControl = canControl;
            CanTrim = canTrim;
            Pending = pending;
        }

        internal bool SameAs(RoomInfo o) => o != null && RoomId == o.RoomId && Name == o.Name && VolumePermille == o.VolumePermille
            && Muted == o.Muted && TrimMs == o.TrimMs && LossPermille / 10 == o.LossPermille / 10 && IsSelf == o.IsSelf && IsLocal == o.IsLocal
            && CanControl == o.CanControl && CanTrim == o.CanTrim && Pending == o.Pending;

        public override string ToString() => (Name.Length > 0 ? Name : "?") + " #" + RoomId.ToString("X8", CultureInfo.InvariantCulture);
    }
}
