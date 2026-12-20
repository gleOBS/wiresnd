using System;

namespace WireSnd.Core.HomeCinema
{
    [Flags]
    public enum LevelHint { None = 0, Muted = 1, Slider = 2, Windows = 4, Default = 8, Player = 16, Routing = 32 }

    /// <summary>One map position can be driven by multiple physical channels, e.g. a stereo TV as FC.</summary>
    public struct SpeakerLevel
    {
        bool assigned, available, audible;
        int peak;
        public bool Missing => assigned && !available;
        public bool Muted => available && !audible;
        public int Db => audible ? peak : -90;

        public void Observe(int db, bool muted, bool missing)
        {
            assigned = true;
            if (missing) return;
            available = true;
            if (muted) return;
            peak = Math.Max(Db, db);
            audible = true;
        }
    }

    public static class CinemaLevels
    {
        public static LevelHint Diagnose(bool input, bool output, bool muted, int sliderDb, bool defaultSource, int? endpoint)
        {
            var hints = muted ? LevelHint.Muted : LevelHint.None;
            if (sliderDb <= -20) hints |= LevelHint.Slider;
            if (endpoint <= 20) hints |= LevelHint.Windows;
            if (!input) hints |= defaultSource ? LevelHint.Player : LevelHint.Default;
            else if (!output && !muted && sliderDb > -20) hints |= LevelHint.Routing;
            return hints;
        }
    }
}
