using System;
using System.Threading;

namespace WireSnd.Core.Audio
{
    /// <summary>What the playout engine reads from: a stream addressed by source sample index.</summary>
    public interface IPlayoutSource
    {
        /// <summary>Newest frame and its source time, used to map source time to sample index.</summary>
        bool TryGetAnchor(out long frame, out long srcTimeNs);

        /// <summary>The engine reads forward without gaps, except right after it jumps to a new position.</summary>
        /// <returns>number of frames that were not available (zeros or concealment)</returns>
        int CopyOut(long sampleIndex, float[] dst, int dstFrame, int frames);

        /// <summary>Frames before this sample are consumed; packets for them count as late.</summary>
        void MarkRead(long nextSampleIndex);

        /// <summary>Samples by which the audio read at an index lags the source sample of that index (codec look-ahead).</summary>
        int DelaySamples { get; }
    }

    /// <summary>
    /// Decoded PCM indexed by frame number (sampleIndex / 480), 1024 slots ≈ 10 s. Used for the direct feed of
    /// the sink on the source PC. One writer (capture thread) and one reader (audio thread), no locks: a slot is
    /// invalidated, filled, then published by a volatile write of its frame number.
    /// </summary>
    public sealed class PcmFrameBuffer : IPlayoutSource
    {
        public const int FrameSamples = 480;   // 10 ms
        public const int Slots = 1024;
        const int Mask = Slots - 1;

        readonly float[] data = new float[Slots * FrameSamples * 2];
        readonly long[] frameNo = new long[Slots];
        readonly long[] srcTime = new long[Slots];
        long latest, readFrame;

        long received, late;
        public long Received => Volatile.Read(ref received);
        public long Late => Volatile.Read(ref late);

        public PcmFrameBuffer() { Reset(); }

        public void Reset()
        {
            for (int i = 0; i < Slots; i++) Volatile.Write(ref frameNo[i], -1);
            Volatile.Write(ref latest, -1);
            Volatile.Write(ref readFrame, -1);
        }

        public long LatestFrame => Volatile.Read(ref latest);
        public int DelaySamples => 0;

        public void WriteFloat(long frame, long srcTimeNs, float[] stereo, bool silent)
        {
            if (!Begin(frame, out int slot)) return;
            if (silent) Array.Clear(data, slot * FrameSamples * 2, FrameSamples * 2);
            else Array.Copy(stereo, 0, data, slot * FrameSamples * 2, FrameSamples * 2);
            Commit(frame, slot, srcTimeNs);
        }

        public void WritePcm16(long frame, long srcTimeNs, ReadOnlySpan<byte> pcm)
        {
            if (pcm.Length != FrameSamples * 4 || !Begin(frame, out int slot)) return;
            Pcm16.Decode(pcm, data, slot * FrameSamples * 2, FrameSamples * 2);
            Commit(frame, slot, srcTimeNs);
        }

        public void WriteSilence(long frame, long srcTimeNs)
        {
            if (!Begin(frame, out int slot)) return;
            Array.Clear(data, slot * FrameSamples * 2, FrameSamples * 2);
            Commit(frame, slot, srcTimeNs);
        }

        bool Begin(long frame, out int slot)
        {
            slot = (int)(frame & Mask);
            if (frame < 0 || frame <= Volatile.Read(ref readFrame) || frame < Volatile.Read(ref frameNo[slot]))
            {
                Interlocked.Increment(ref late);
                return false;
            }
            Volatile.Write(ref frameNo[slot], -1);
            return true;
        }

        void Commit(long frame, int slot, long srcTimeNs)
        {
            srcTime[slot] = srcTimeNs;
            Volatile.Write(ref frameNo[slot], frame);
            if (frame > Volatile.Read(ref latest)) Volatile.Write(ref latest, frame);
            Interlocked.Increment(ref received);
        }

        /// <summary>Newest frame and its source time, used to map source time to sample index.</summary>
        public bool TryGetAnchor(out long frame, out long srcTimeNs)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                frame = Volatile.Read(ref latest);
                if (frame < 0) break;
                int slot = (int)(frame & Mask);
                srcTimeNs = srcTime[slot];
                if (Volatile.Read(ref frameNo[slot]) == frame) return true;
            }
            frame = -1;
            srcTimeNs = 0;
            return false;
        }

        /// <returns>number of frames that were not in the buffer (written as zeros)</returns>
        public int CopyOut(long sampleIndex, float[] dst, int dstFrame, int frames)
        {
            int missing = 0, done = 0;
            while (done < frames)
            {
                long s = sampleIndex + done;
                int at = (dstFrame + done) * 2;
                if (s < 0)
                {
                    int n = (int)Math.Min(frames - done, -s);
                    Array.Clear(dst, at, n * 2);
                    missing += n;
                    done += n;
                    continue;
                }
                long f = s / FrameSamples;
                int off = (int)(s % FrameSamples);
                int len = Math.Min(frames - done, FrameSamples - off);
                int slot = (int)(f & Mask);
                if (Volatile.Read(ref frameNo[slot]) == f)
                    Array.Copy(data, (slot * FrameSamples + off) * 2, dst, at, len * 2);
                else
                {
                    Array.Clear(dst, at, len * 2);
                    missing += len;
                }
                done += len;
            }
            return missing;
        }

        /// <summary>Frames before this sample are consumed; packets for them count as late.</summary>
        public void MarkRead(long nextSampleIndex)
        {
            Volatile.Write(ref readFrame, nextSampleIndex / FrameSamples - 1);
        }
    }

    public static class Pcm16
    {
        public static void Encode(float[] src, int offset, int samples, Span<byte> dst)
        {
            for (int i = 0; i < samples; i++)
            {
                float v = src[offset + i] * 32768f;
                int s = v >= 32767f ? 32767 : v <= -32768f ? -32768 : (int)Math.Round(v);
                dst[2 * i] = (byte)s;
                dst[2 * i + 1] = (byte)(s >> 8);
            }
        }

        public static void Decode(ReadOnlySpan<byte> src, float[] dst, int offset, int samples)
        {
            for (int i = 0; i < samples; i++)
                dst[offset + i] = (short)(src[2 * i] | (src[2 * i + 1] << 8)) / 32768f;
        }
    }
}
