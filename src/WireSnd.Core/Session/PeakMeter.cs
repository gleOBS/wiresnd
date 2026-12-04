using System;

namespace WireSnd.Core.Session
{
    /// <summary>
    /// Peak of the last 100..200 ms of a stereo stream in dBFS (-90 = silence). One writer (an audio thread) calls
    /// <see cref="Add"/>; any thread reads <see cref="LevelDb"/>. No allocation, no lock: the result is one volatile
    /// int. A level that has not been refreshed for half a second (the stream stopped) reads as silence.
    /// </summary>
    internal sealed class PeakMeter
    {
        public const int SilenceDb = -90;
        const int WindowFrames = 4800;   // 100 ms at 48 kHz

        float cur, prev;
        int curFrames;
        volatile int db = SilenceDb;
        volatile int lastTick = Environment.TickCount;

        public void Add(float[] stereo, int frames)
        {
            float p = cur;
            int n = frames * 2;
            for (int i = 0; i < n; i++)
            {
                float v = stereo[i];
                if (v < 0) v = -v;
                if (v > p) p = v;
            }
            cur = p;
            curFrames += frames;
            if (curFrames >= WindowFrames) { prev = cur; cur = 0; curFrames = 0; }
            db = ToDb(Math.Max(cur, prev));
            lastTick = Environment.TickCount;
        }

        public static int ToDb(float peak)
        {
            if (!(peak > 3e-5f)) return SilenceDb;
            double d = 20 * Math.Log10(peak);
            return d >= 0 ? 0 : (int)Math.Round(d);
        }

        public int LevelDb => unchecked(Environment.TickCount - lastTick) > 500 ? SilenceDb : db;

        /// <summary>The wire form: dB + 90, 0..90.</summary>
        public static byte ToRaw(int levelDb) => (byte)Math.Max(0, Math.Min(90, levelDb + 90));
    }
}
