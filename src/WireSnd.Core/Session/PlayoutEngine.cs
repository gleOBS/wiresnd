using System;
using System.Threading;
using WireSnd.Core.Audio;
using WireSnd.Core.Clock;
using WireSnd.Core.Dsp;

namespace WireSnd.Core.Session
{
    /// <summary>Maps local time to the source's clock.</summary>
    public interface IRemoteClock
    {
        bool Ready { get; }
        long ToRemote(long localNs);
        /// <summary>Ready + ToRemote from one snapshot of the clock model.</summary>
        bool TryToRemote(long localNs, out long remoteNs);
    }

    /// <summary>Sink on the source PC: same clock.</summary>
    public sealed class IdentityClock : IRemoteClock
    {
        public static readonly IdentityClock Instance = new IdentityClock();
        public bool Ready => true;
        public long ToRemote(long localNs) => localNs;
        public bool TryToRemote(long localNs, out long remoteNs) { remoteNs = localNs; return true; }
    }

    public sealed class SyncedClock : IRemoteClock
    {
        readonly ClockSyncClient client;
        public SyncedClock(ClockSyncClient client) { this.client = client; }
        public bool Ready => client.Latest.Valid;
        public long ToRemote(long localNs) => client.Latest.ToRemote(localNs);

        public bool TryToRemote(long localNs, out long remoteNs)
        {
            var e = client.Latest;
            remoteNs = e.Valid ? e.ToRemote(localNs) : 0;
            return e.Valid;
        }
    }

    /// <summary>
    /// Plays source sample s at local time toLocal(srcTime(s)) + D + roomTrim.
    /// The read position is steered onto that schedule by a PI loop that changes the playback rate by a
    /// fraction of a percent (windowed-sinc interpolation, so no clicks and no audible pitch change). This
    /// absorbs the difference between the two sound cards' crystals and slow clock-sync wander. Only when the
    /// error exceeds 30 ms (delay changed, stream restarted) the position jumps, with a 5 ms crossfade.
    /// </summary>
    public sealed class PlayoutEngine : IRenderSource
    {
        const int SampleRate = SampleTimeline.SampleRate;
        const int Frame = PcmFrameBuffer.FrameSamples;
        const double HardResyncSamples = SampleRate * 0.030;
        const int CrossfadeFrames = SampleRate * 5 / 1000;
        const long StaleSamples = SampleRate;   // newest packet older than 1 s → stream stopped
        const long Slots = PcmFrameBuffer.Slots;

        const double ErrorFilterTauSec = 0.3;
        const double Kp = 1.0 / SampleRate;           // closes a small error with a 1 s time constant
        const double Ki = Kp / 4;                     // per second; learns the constant drift (critically damped)
        const double IntegrateBelow = SampleRate * 0.002;   // a large offset is the P term's job: no wind-up
        const double MaxIntegral = 1e-3;              // ±1000 ppm of crystal difference
        const double MaxAdjust = 5e-3;                // ±0.5 % ≈ 9 cents, below what the ear notices
        const double AdjustDeadband = 1e-6;           // keeps a perfectly timed stream bit-exact

        static readonly SincKernel Kernel = SincKernel.Playout;
        static readonly int Half = Kernel.Half;

        readonly IPlayoutSource buffer;
        readonly IRemoteClock clock;
        readonly float[] fade = new float[CrossfadeFrames * 2];
        float[] win = new float[32768];   // source samples [winStart, winStart + winCount)
        long winStart;
        int winCount;
        double pos;                      // source position of the next output sample
        double errFilt, integral;
        long lastAnchor = -1, streamEpoch;
        bool playing;
        int offCount;

        // Only control writers take this lock. RenderCore reads one published total, so a
        // source delay change cannot combine a short delay with the previous negative trim.
        readonly object timingGate = new object();
        volatile int delayMs = 200, trimMs, effectiveDelayMs = 200;
        public int DelayMs { get => delayMs; set => SetTiming(value, null); }
        public int TrimMs { get => trimMs; set => SetTiming(null, value); }
        internal int EffectiveDelayMs => effectiveDelayMs;

        internal void SetTiming(int? delay, int? trim)
        {
            lock (timingGate)
            {
                delayMs = delay ?? delayMs;
                trimMs = trim ?? trimMs;
                effectiveDelayMs = delayMs + trimMs;
            }
        }

        /// <summary>
        /// Volume of this sink, 0..1000 ‰ of the slider's travel. The scale is perceptual, a square law:
        /// gain = (v / 1000)², i.e. 40·log10(v/1000) dB — 1000 → 0 dB (untouched, bit-exact), 707 → −6 dB,
        /// 500 → −12 dB, 250 → −24 dB, 100 → −40 dB, 0 → silence. It tracks loudness far better than a linear
        /// gain and, unlike a pure dB scale, reaches true zero without a special bottom step.
        /// May be set from any thread; the audio thread glides to the new gain at a constant slope
        /// (full scale in <see cref="GainRampMs"/> ms), so neither a change nor mute clicks.
        /// </summary>
        public int VolumePermille { get => volumePermille; set => volumePermille = value; }
        public bool Muted { get => muted; set => muted = value; }
        volatile int volumePermille = 1000;
        volatile bool muted;

        public const int GainRampMs = 25;
        const float GainStep = 1f / (SampleRate * GainRampMs / 1000);   // per output sample
        float gain = 1f;                 // applied to the last output sample; audio thread only

        /// <summary>The gain <see cref="VolumePermille"/> stands for, 0..1.</summary>
        public static float GainOf(int volumePermille)
        {
            if (volumePermille >= 1000) return 1f;
            if (volumePermille <= 0) return 0f;
            float x = volumePermille / 1000f;
            return x * x;
        }

        // statistics, written by the audio thread
        double errorMs, ratePpm, bufferedMs;
        long resyncs, missingFrames, callbacks;
        public double ErrorMs => Volatile.Read(ref errorMs);
        public double RatePpm => Volatile.Read(ref ratePpm);
        public double BufferedMs => Volatile.Read(ref bufferedMs);
        public long Resyncs => Volatile.Read(ref resyncs);
        public long MissingFrames => Volatile.Read(ref missingFrames);
        public long Callbacks => Volatile.Read(ref callbacks);
        public bool Playing => playing;

        public PlayoutEngine(IPlayoutSource buffer, IRemoteClock clock)
        {
            this.buffer = buffer;
            this.clock = clock;
        }

        volatile bool restartRequested;

        /// <summary>
        /// The next callback starts afresh on the schedule, as after silence, instead of steering from the old read
        /// position. For a new output device that takes over after a pause. Any thread.
        /// </summary>
        public void RequestRestart() => restartRequested = true;

        readonly PeakMeter meter = new PeakMeter();

        /// <summary>Peak of what was handed to the device over the last 100..200 ms, after volume and mute, dBFS; -90 = silence.</summary>
        public int LevelDb => meter.LevelDb;

        /// <summary>The playout itself is <see cref="RenderCore"/>; this adds the one output point of the level meter, on the finished block.</summary>
        public void Render(float[] out48, int frames, long firstFramePlayNs)
        {
            RenderCore(out48, frames, firstFramePlayNs);
            meter.Add(out48, frames);
        }

        void RenderCore(float[] out48, int frames, long firstFramePlayNs)
        {
            Interlocked.Increment(ref callbacks);
            // A short stream can restart within the same ring window, even at the same
            // frame number. Discard prefetched samples before using the new schedule.
            var network = buffer as FrameJitterBuffer;
            long epoch = network?.Epoch ?? 0;
            if (epoch != streamEpoch)
            {
                streamEpoch = epoch;
                playing = false;
                offCount = 0;
            }
            if (restartRequested) { restartRequested = false; playing = false; }
            if (!clock.TryToRemote(firstFramePlayNs - EffectiveDelayMs * 1_000_000L, out long remote)
                || !buffer.TryGetAnchor(out long anchor, out long anchorSrcNs)
                || (network != null && network.Epoch != epoch))
            {
                Silence(out48, frames);
                return;
            }
            if (anchor < lastAnchor - Slots) playing = false;   // the source restarted
            lastAnchor = anchor;

            double desired = anchor * (double)Frame + (remote - anchorSrcNs) * (SampleRate / 1e9) + buffer.DelaySamples;
            long newest = (anchor + 1) * Frame;
            if (desired > newest + StaleSamples)
            {
                Silence(out48, frames);
                return;
            }

            if (!playing)
            {
                StartAt((long)Math.Round(desired));
                errFilt = 0;
                playing = true;
                gain = TargetGain();   // out of silence: nothing to glide from
            }

            double err = pos - desired;   // > 0: ahead of the schedule
            double rate = 1;
            bool off = Math.Abs(err) > HardResyncSamples;
            offCount = off ? offCount + 1 : 0;
            if (off && offCount < 2)
            {
                // one wild timestamp from the device or the clock is not a reason to jump: wait for the next callback
                rate = 1 - integral;
                Generate(out48, frames, rate);
            }
            else if (off)
            {
                offCount = 0;
                int x = Math.Min(CrossfadeFrames, frames);
                Generate(fade, x, 1);                      // what would have come next at the old position
                StartAt((long)Math.Round(desired));
                Generate(out48, frames, 1);
                for (int i = 0; i < x; i++)
                {
                    float w = (i + 0.5f) / x;
                    out48[2 * i] = out48[2 * i] * w + fade[2 * i] * (1 - w);
                    out48[2 * i + 1] = out48[2 * i + 1] * w + fade[2 * i + 1] * (1 - w);
                }
                Interlocked.Increment(ref resyncs);
                errFilt = 0;
            }
            else
            {
                double dt = (double)frames / SampleRate;
                errFilt += (err - errFilt) * (1 - Math.Exp(-dt / ErrorFilterTauSec));
                if (Math.Abs(errFilt) < IntegrateBelow) integral += Ki * errFilt * dt;
                if (integral > MaxIntegral) integral = MaxIntegral;
                if (integral < -MaxIntegral) integral = -MaxIntegral;

                double adjust = Kp * errFilt + integral;
                if (adjust > MaxAdjust) adjust = MaxAdjust;
                if (adjust < -MaxAdjust) adjust = -MaxAdjust;
                if (Math.Abs(adjust) < AdjustDeadband) adjust = 0;
                rate = 1 - adjust;
                Generate(out48, frames, rate);
            }

            if (network != null && network.Epoch != epoch)
            {
                // A reset during decoding invalidates the entire block.
                Silence(out48, frames);
                return;
            }
            ApplyGain(out48, frames);
            buffer.MarkRead((long)pos - (Half - 1));
            Volatile.Write(ref errorMs, errFilt * 1000.0 / SampleRate);
            Volatile.Write(ref ratePpm, (rate - 1) * 1e6);
            Volatile.Write(ref bufferedMs, (newest - pos) * 1000.0 / SampleRate);
        }

        void StartAt(long index)
        {
            pos = index;
            winStart = index - (Half - 1);
            winCount = 0;
        }

        /// <summary>Writes <paramref name="frames"/> output frames reading the source at <paramref name="rate"/> source samples per output sample.</summary>
        void Generate(float[] dst, int frames, double rate)
        {
            // the kernel reads Half − 1 frames behind and Half frames ahead of the position
            long needEnd = (long)(pos + frames * rate) + Half + 2;
            int need = (int)(needEnd - winStart);
            if (win.Length < need * 2) Array.Resize(ref win, need * 2 + 1024);
            if (need > winCount)
            {
                Interlocked.Add(ref missingFrames, buffer.CopyOut(winStart + winCount, win, winCount, need - winCount));
                winCount = need;
            }

            double p = pos - winStart;
            for (int i = 0; i < frames; i++)
            {
                int ip = (int)p;
                double frac = p - ip;
                if (frac == 0)
                {
                    dst[2 * i] = win[2 * ip];
                    dst[2 * i + 1] = win[2 * ip + 1];
                }
                else Kernel.Interpolate(win, ip, frac, out dst[2 * i], out dst[2 * i + 1]);
                p += rate;
            }
            pos = winStart + p;

            int drop = (int)p - (Half - 1);
            if (drop > 0)
            {
                Array.Copy(win, drop * 2, win, 0, (winCount - drop) * 2);
                winStart += drop;
                winCount -= drop;
            }
        }

        float TargetGain() => Muted ? 0f : GainOf(VolumePermille);

        /// <summary>Volume and mute, in place. At full volume the samples are not touched at all.</summary>
        void ApplyGain(float[] buf, int frames)
        {
            float target = TargetGain(), g = gain;
            int i = 0;
            if (g != target)
            {
                // constant slope towards the target, then hold
                for (; i < frames && g != target; i++)
                {
                    g = g < target ? Math.Min(target, g + GainStep) : Math.Max(target, g - GainStep);
                    buf[2 * i] *= g;
                    buf[2 * i + 1] *= g;
                }
                gain = g;
            }
            if (g == 1f) return;
            if (g == 0f)
            {
                Array.Clear(buf, 2 * i, 2 * (frames - i));
                return;
            }
            for (int k = 2 * i; k < 2 * frames; k++) buf[k] *= g;
        }

        void Silence(float[] out48, int frames)
        {
            Array.Clear(out48, 0, frames * 2);
            playing = false;
        }
    }
}
