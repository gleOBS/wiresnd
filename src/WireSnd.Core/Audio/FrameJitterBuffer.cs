using System;
using System.Threading;
using WireSnd.Core.Codec;

namespace WireSnd.Core.Audio
{
    [Flags]
    public enum FrameKind : byte
    {
        Opus = 0,
        Pcm = 1,
        Silence = 2,
        Restart = 4,   // decoder state must be reset before this frame
    }

    /// <summary>
    /// Ring jitter buffer of encoded frames indexed by frame number, 1024 slots ≈ 10 s. The network thread
    /// writes frames in any order (primary, RED copy, retransmission); the audio thread decodes them strictly
    /// in order while it reads, and conceals what did not arrive in time. No locks: a slot is invalidated,
    /// filled, then published by a volatile write of its frame number.
    /// </summary>
    public sealed class FrameJitterBuffer : IPlayoutSource
    {
        public const int Slots = 1024;
        public const int MaxPayload = PcmFrameBuffer.FrameSamples * 4;   // a PCM16 stereo frame
        const int Frame = PcmFrameBuffer.FrameSamples;
        const int Mask = Slots - 1;
        const int MaxConcealRun = 8;      // after 80 ms of PLC play silence instead of a drone
        const int EpochShift = 44;
        const long FrameBits = (1L << EpochShift) - 1;
        const long EpochMask = (1L << 19) - 1;   // keeps the packed value positive

        readonly byte[][] data = new byte[Slots][];
        readonly int[] length = new int[Slots];
        readonly byte[] kind = new byte[Slots];
        readonly long[] frameNo = new long[Slots];
        readonly long[] srcTime = new long[Slots];
        long latest, first;
        long readState;  // (epoch << 44) | (last consumed frame + 1); written by the reader
        long epoch;       // bumped by Reset so a stale reader position cannot mark a new stream late

        // reader state (audio thread only)
        readonly IFrameDecoder decoder;
        readonly byte[] scratch = new byte[MaxPayload];
        readonly float[] cur = new float[Frame * 2];
        long curFrame = long.MinValue;
        volatile int delaySamples;
        long readerEpoch = -1, decodedEpoch;
        bool curMissing, opusRun;
        int concealRun;

        long received, late, duplicates, concealedFrames;
        public long Received => Volatile.Read(ref received);
        public long Late => Volatile.Read(ref late);
        public long Duplicates => Volatile.Read(ref duplicates);
        public long ConcealedFrames => Volatile.Read(ref concealedFrames);

        public FrameJitterBuffer(IFrameDecoder decoder)
        {
            this.decoder = decoder;
            for (int i = 0; i < Slots; i++) data[i] = new byte[MaxPayload];
            Reset();
        }

        /// <summary>Network thread: the source restarted its stream.</summary>
        public void Reset()
        {
            // empty first, new epoch last: a reader that still sees frames stamps its position with the old
            // epoch, so it can never mark the new stream (which numbers frames from 0 again) as late
            for (int i = 0; i < Slots; i++) Volatile.Write(ref frameNo[i], -1);
            Volatile.Write(ref latest, -1);
            Volatile.Write(ref epoch, (Volatile.Read(ref epoch) + 1) & EpochMask);
        }

        internal long Epoch => Volatile.Read(ref epoch);
        public long LatestFrame => Volatile.Read(ref latest);

        /// <summary>Look-ahead of the stream's codec; the receiver sets it from the packet flags.</summary>
        public int DelaySamples
        {
            get => delaySamples;
            set => delaySamples = value;
        }

        /// <summary>First frame stored after the last reset; -1 while empty.</summary>
        public long FirstFrame => Volatile.Read(ref latest) < 0 ? -1 : Volatile.Read(ref first);

        /// <summary>Last frame handed to the decoder (or concealed); -1 before playback.</summary>
        public long ReadFrame
        {
            get
            {
                long st = Volatile.Read(ref readState);
                return (st >> EpochShift) == Volatile.Read(ref epoch) ? (st & FrameBits) - 1 : -1;
            }
        }

        public bool Has(long frame) => frame >= 0 && Volatile.Read(ref frameNo[(int)(frame & Mask)]) == frame;

        /// <returns>true if the frame was stored; false for a duplicate, a late or a malformed one</returns>
        public bool Write(long frame, long srcTimeNs, FrameKind k, ReadOnlySpan<byte> payload)
        {
            if (frame < 0 || payload.Length > MaxPayload) return false;
            if ((k & FrameKind.Silence) == 0)
            {
                if (payload.Length == 0) return false;
                if ((k & FrameKind.Pcm) != 0 && payload.Length != MaxPayload) return false;
            }
            int slot = (int)(frame & Mask);
            long stored = Volatile.Read(ref frameNo[slot]);
            if (stored == frame) { Interlocked.Increment(ref duplicates); return false; }
            if (frame < stored || frame <= ReadFrame) { Interlocked.Increment(ref late); return false; }

            if (Volatile.Read(ref latest) < 0) Volatile.Write(ref first, frame);
            Volatile.Write(ref frameNo[slot], -1);
            payload.CopyTo(data[slot]);
            length[slot] = payload.Length;
            kind[slot] = (byte)k;
            srcTime[slot] = srcTimeNs;
            Volatile.Write(ref frameNo[slot], frame);
            if (frame > Volatile.Read(ref latest)) Volatile.Write(ref latest, frame);
            Interlocked.Increment(ref received);
            return true;
        }

        public bool TryGetAnchor(out long frame, out long srcTimeNs)
        {
            readerEpoch = Epoch;   // before `latest`: see Reset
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

        public int CopyOut(long sampleIndex, float[] dst, int dstFrame, int frames)
        {
            // A restarted stream can reuse the same frame numbers. Only the audio thread
            // touches decoder history. Keep the read position tied to the original anchor.
            long currentEpoch = Epoch;
            if (readerEpoch >= 0 && readerEpoch != currentEpoch)
            {
                Array.Clear(dst, dstFrame * 2, frames * 2);
                return frames;
            }
            if (decodedEpoch != currentEpoch)
            {
                curFrame = long.MinValue;
                decodedEpoch = currentEpoch;
            }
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
                long f = s / Frame;
                int off = (int)(s % Frame);
                int len = Math.Min(frames - done, Frame - off);
                if (f != curFrame) Advance(f);
                Array.Copy(cur, off * 2, dst, at, len * 2);
                if (curMissing) missing += len;
                done += len;
            }
            return missing;
        }

        /// <summary>The buffer tracks consumption itself: a frame is consumed when it is decoded.</summary>
        public void MarkRead(long nextSampleIndex) { }

        void Advance(long f)
        {
            if (f != curFrame + 1)
            {
                // the engine jumped: nothing of the decoder's history applies
                opusRun = false;
                concealRun = 0;
            }

            if (TryTake(f, out int len, out FrameKind k))
            {
                if ((k & FrameKind.Silence) != 0)
                {
                    Array.Clear(cur, 0, cur.Length);
                    opusRun = false;
                }
                else if ((k & FrameKind.Pcm) != 0)
                {
                    Pcm16.Decode(new ReadOnlySpan<byte>(scratch, 0, len), cur, 0, Frame * 2);
                    opusRun = false;
                }
                else
                {
                    if (!opusRun || (k & FrameKind.Restart) != 0) decoder.Reset();
                    try
                    {
                        decoder.Decode(new ReadOnlySpan<byte>(scratch, 0, len), cur, 0);
                        opusRun = true;
                    }
                    catch (Exception)   // corrupt payload: treat as lost
                    {
                        Array.Clear(cur, 0, cur.Length);
                        opusRun = false;
                    }
                }
                concealRun = 0;
                curMissing = false;
            }
            else
            {
                if (opusRun && concealRun < MaxConcealRun)
                {
                    try { decoder.Conceal(cur, 0); }
                    catch (Exception) { Array.Clear(cur, 0, cur.Length); opusRun = false; }
                    concealRun++;
                }
                else
                {
                    Array.Clear(cur, 0, cur.Length);
                    opusRun = false;
                }
                curMissing = true;
                if (f >= Volatile.Read(ref first)) Interlocked.Increment(ref concealedFrames);   // frames from before we joined are not losses
            }

            curFrame = f;
            Volatile.Write(ref readState, (decodedEpoch << EpochShift) | ((f + 1) & FrameBits));
        }

        bool TryTake(long f, out int len, out FrameKind k)
        {
            int slot = (int)(f & Mask);
            len = 0;
            k = 0;
            if (Volatile.Read(ref frameNo[slot]) != f) return false;
            len = length[slot];
            k = (FrameKind)kind[slot];
            if ((uint)len > MaxPayload) return false;
            Array.Copy(data[slot], scratch, len);
            return Volatile.Read(ref frameNo[slot]) == f;   // the writer did not reuse the slot meanwhile
        }
    }
}
