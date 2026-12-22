using System;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>What stereo sound seems to be. Mixed is everything that is neither clearly speech nor clearly music.</summary>
    public enum StereoContent { Mixed, Speech, Music }

    /// <summary>
    /// Tells speech from music by the energy of the voice band over the last five seconds. Speech sits in the middle and
    /// is broken by many short pauses; music goes on without them. The answer is a pair of weights that glide over
    /// seconds, so a wrong guess changes the sound a little and slowly. Allocates only in the constructor.
    /// </summary>
    internal sealed class ContentDetector
    {
        const int Window = 250;             // 20 ms frames
        const int MinFrames = 100;
        const int GapFrames = 25;           // a longer silence is a stop, not a pause between words
        const double Silence = 1e-8;        // mean square, −80 dBFS
        const double GlideSeconds = 2.5;

        readonly int frameLength;
        readonly double glide;
        readonly double[] mid = new double[Window], side = new double[Window];
        double midSum, sideSum;
        int filled, next, count, silentRun;

        /// <summary>0…1 each, together at most 1; the rest is <see cref="StereoContent.Mixed"/>.</summary>
        public double Speech { get; private set; }
        public double Music { get; private set; }

        public ContentDetector(double sampleRate)
        {
            frameLength = Math.Max(1, (int)(sampleRate * 0.02));
            glide = 1 - Math.Exp(-0.02 / GlideSeconds);
        }

        public void Add(double left, double right)
        {
            double m = 0.5 * (left + right), s = 0.5 * (left - right);
            midSum += m * m;
            sideSum += s * s;
            if (++filled < frameLength) return;
            Frame(midSum / frameLength, sideSum / frameLength);
            midSum = sideSum = filled = 0;
        }

        void Frame(double m, double s)
        {
            silentRun = m + s < Silence ? silentRun + 1 : 0;
            if (silentRun > GapFrames) return;   // stopped: keep the last answer
            mid[next] = m;
            side[next] = s;
            next = (next + 1) % Window;
            if (count < Window) count++;
            if (count < MinFrames) return;

            double sumM = 0, sumS = 0;
            for (int i = 0; i < count; i++) { sumM += mid[i]; sumS += side[i]; }
            double mean = (sumM + sumS) / count;
            if (mean < Silence) return;

            int low = 0, quiet = 0, pauses = 0;
            bool inPause = false;
            int first = count < Window ? 0 : next;
            for (int i = 0; i < count; i++)
            {
                int at = (first + i) % Window;
                double e = mid[at] + side[at];
                if (e < 0.25 * mean) low++;                  // half of the mean level
                bool pause = e < 0.01 * mean;                // 20 dB below it
                if (pause) { quiet++; if (!inPause) pauses++; }
                inPause = pause;
            }
            double perWindow = (double)Window / count;
            double speech = Ramp(pauses * perWindow, 3, 7) * Ramp((double)quiet / count, 0.05, 0.15) * Ramp(sumM / (sumM + sumS), 0.8, 0.95);
            double music = (1 - speech) * (1 - Ramp((double)low / count, 0.15, 0.35)) * (1 - Ramp((double)quiet / count, 0.02, 0.08));
            Speech += (speech - Speech) * glide;
            Music += (music - Music) * glide;
        }

        static double Ramp(double x, double from, double to) => Math.Min(1, Math.Max(0, (x - from) / (to - from)));
    }
}
