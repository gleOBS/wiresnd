using System;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>
    /// Fixed-ratio multichannel sample-rate converter (windowed sinc, 32 taps, 512 phases with linear interpolation).
    /// Home Cinema runs at 48 kHz; this sits at the edge for a source or a device that Windows runs at another rate
    /// (44.1, 96, 192 kHz…). Push input with <see cref="Write"/> and take output with <see cref="Read"/>, or let
    /// <see cref="Pull"/> ask a producer for exactly as much input as it needs. Allocates nothing after construction.
    /// No delay in the signal's own time (output frame i is input time i/OutRate), but output is held back until
    /// 17 input frames past it have arrived (about 0.35 ms at 48 kHz).
    /// </summary>
    public sealed class RateConverter
    {
        public const int Half = 16, Phases = 512;
        public int Channels { get; }
        public int InRate { get; }
        public int OutRate { get; }
        public double DelayInputFrames => Half + 1;

        readonly double step;            // input frames per output frame
        readonly float[] table;          // (Phases + 1) × 2·Half
        readonly float[] buf;            // capacity × channels, input frames
        readonly int capacity;
        int count;                       // input frames held
        double pos;                      // input position of the next output frame (relative to buf[0])
        readonly float[] chunk;
        readonly int chunkFrames;

        /// <param name="maxBlockFrames">the largest Write or producer chunk</param>
        public RateConverter(int channels, int inRate, int outRate, int maxBlockFrames = 4096)
        {
            if (channels < 1) throw new ArgumentOutOfRangeException(nameof(channels));
            if (inRate < 8000 || outRate < 8000 || inRate > 768000 || outRate > 768000) throw new ArgumentOutOfRangeException(nameof(inRate), "rates must be within 8…768 kHz");
            Channels = channels; InRate = inRate; OutRate = outRate;
            step = (double)inRate / outRate;
            chunkFrames = Math.Max(64, maxBlockFrames);
            capacity = chunkFrames * 2 + 4 * Half + 8;
            buf = new float[capacity * channels];
            chunk = new float[chunkFrames * channels];
            count = Half;                // starts with Half frames of silence: the first output is centred on frame Half
            pos = Half;

            double fc = Math.Min(1.0, (double)outRate / inRate) * 0.92;   // of the input Nyquist
            int taps = 2 * Half;
            table = new float[(Phases + 1) * taps];
            for (int p = 0; p <= Phases; p++)
            {
                double frac = (double)p / Phases;
                double sum = 0;
                for (int t = 0; t < taps; t++)
                {
                    double x = t - (Half - 1) - frac;          // distance of tap t from the output position
                    double w = Kaiser(x / Half, 8.0) * fc * Sinc(fc * x);
                    table[p * taps + t] = (float)w;
                    sum += w;
                }
                for (int t = 0; t < taps; t++) table[p * taps + t] = (float)(table[p * taps + t] / sum);   // unity DC gain
            }
        }

        static double Sinc(double x) => Math.Abs(x) < 1e-12 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x);

        static double Kaiser(double x, double beta)
        {
            if (Math.Abs(x) > 1) return 0;
            return I0(beta * Math.Sqrt(1 - x * x)) / I0(beta);
        }

        static double I0(double x)
        {
            double s = 1, t = 1;
            for (int k = 1; k < 40; k++) { t *= x / (2 * k); s += t * t; }
            return s;
        }

        /// <summary>Output frames that can be read now.</summary>
        public int Available
        {
            get
            {
                double last = count - Half - 1;      // the last position whose taps are all present
                return last < pos ? 0 : (int)((last - pos) / step) + 1;
            }
        }

        /// <summary>Appends input; at most the block size given to the constructor.</summary>
        public void Write(float[] interleaved, int frames)
        {
            if (frames > chunkFrames) throw new ArgumentException("block larger than the converter was made for");
            Compact();
            if (count + frames > capacity) throw new InvalidOperationException("read the output before writing more input");
            Array.Copy(interleaved, 0, buf, count * Channels, frames * Channels);
            count += frames;
        }

        /// <summary>Writes up to <paramref name="frames"/> output frames; returns how many.</summary>
        public int Read(float[] interleaved, int frames, int offsetFrames = 0)
        {
            int n = Math.Min(frames, Available);
            int taps = 2 * Half, ch = Channels;
            for (int i = 0; i < n; i++)
            {
                int ip = (int)Math.Floor(pos);
                double fp = (pos - ip) * Phases;
                int ph = (int)fp;
                float a = (float)(fp - ph);
                int t0 = ph * taps, t1 = t0 + taps;
                int first = ip - (Half - 1);
                int o = (offsetFrames + i) * ch;
                for (int c = 0; c < ch; c++)
                {
                    float acc = 0;
                    int b = first * ch + c;
                    for (int t = 0; t < taps; t++, b += ch)
                    {
                        float w = table[t0 + t] + a * (table[t1 + t] - table[t0 + t]);
                        acc += w * buf[b];
                    }
                    interleaved[o + c] = acc;
                }
                pos += step;
            }
            return n;
        }

        /// <summary>
        /// Fills exactly <paramref name="frames"/> output frames, asking <paramref name="produce"/> for input chunks
        /// (it must fill the given frames × channels of the buffer it gets).
        /// </summary>
        public void Pull(float[] interleaved, int frames, Action<float[], int> produce)
        {
            int done = 0;
            while (done < frames)
            {
                done += Read(interleaved, frames - done, done);
                if (done >= frames) break;
                int need = (int)Math.Ceiling((frames - done) * step) + 2;
                int n = Math.Min(chunkFrames, Math.Max(16, need));
                produce(chunk, n);
                Write(chunk, n);
            }
        }

        /// <summary>Drops input frames that no future output needs.</summary>
        void Compact()
        {
            // At large downsampling ratios the next tap can lie beyond all buffered input.
            int drop = Math.Min(count, (int)Math.Floor(pos) - Half);
            if (drop <= 0) return;
            Array.Copy(buf, drop * Channels, buf, 0, (count - drop) * Channels);
            count -= drop;
            pos -= drop;
        }
    }
}
