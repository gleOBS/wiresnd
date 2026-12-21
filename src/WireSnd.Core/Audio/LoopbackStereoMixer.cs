using System;
using WireSnd.Core.HomeCinema;

namespace WireSnd.Core.Audio
{
    /// <summary>
    /// Folds a multichannel loopback capture to stereo so that the centre and the surrounds are not lost. Not
    /// normalized: front-only content stays bit for bit; a momentary gain reduction handles overload instead.
    /// </summary>
    public sealed class LoopbackStereoMixer
    {
        const double ReleaseSeconds = 0.5;

        readonly float[,] matrix;
        readonly int channels;
        readonly float release;      // per frame, linear, so the gain gets back to exactly 1
        float gain = 1;

        LoopbackStereoMixer(float[,] matrix, int channels, int sampleRate)
        {
            this.matrix = matrix;
            this.channels = channels;
            release = (float)(1 / (ReleaseSeconds * sampleRate));
        }

        /// <summary>The current overload gain, 1 when nothing is being reduced.</summary>
        public float Gain => gain;

        /// <summary>Null when there is nothing to fold (mono, stereo) or the layout is not understood.</summary>
        public static LoopbackStereoMixer TryCreate(uint channelMask, int channels, int sampleRate)
        {
            if (channels <= 2 || sampleRate <= 0) return null;
            try
            {
                var matrix = Downmix.Matrix(ChannelLayout.FromMask(channelMask, channels), ChannelLayout.Stereo,
                    new DownmixOptions { Normalize = false });
                return new LoopbackStereoMixer(matrix, channels, sampleRate);
            }
            catch (NotSupportedException) { return null; }
            catch (ArgumentException) { return null; }
        }

        /// <summary>Mixes interleaved input frames into interleaved stereo. Allocates nothing.</summary>
        public void Process(float[] input, int frames, float[] stereo)
        {
            for (int f = 0; f < frames; f++)
            {
                int at = f * channels;
                float l = 0, r = 0;
                for (int c = 0; c < channels; c++)
                {
                    float s = input[at + c];
                    l += matrix[0, c] * s;
                    r += matrix[1, c] * s;
                }
                gain = Math.Min(1f, gain + release);
                float peak = Math.Max(Math.Abs(l), Math.Abs(r));
                if (peak * gain > 1f) gain = 1f / peak;
                stereo[2 * f] = Math.Max(-1f, Math.Min(1f, l * gain));
                stereo[2 * f + 1] = Math.Max(-1f, Math.Min(1f, r * gain));
            }
        }
    }
}
