using System;

namespace WireSnd.Core.HomeCinema
{
    [Flags]
    public enum LevelHint { None = 0, Muted = 1, Slider = 2, Windows = 4, Default = 8, Player = 16, Routing = 32 }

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
