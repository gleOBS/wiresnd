using System;
using System.Diagnostics;
using System.Threading;
using WireSnd.Core.Audio;
using WireSnd.Core.Dsp;

namespace WireSnd.Core.Inputs
{
    /// <summary>What is playing through the <see cref="InputPlayer"/> right now.</summary>
    public sealed class InputNowPlaying
    {
        public InputService Service { get; set; }
        public InputDevice Device { get; set; }
        public string Title { get; set; } = "";
        /// <summary>Audio arrived within the last two seconds.</summary>
        public bool Active { get; set; }
    }

    /// <summary>
    /// Plays what the receivers deliver on one output device: a queue per session, resampling to 48 kHz, the
    /// sender's volume, and for real-time senders a rate correction of at most 0.1 % that keeps the queue level
    /// (the sender's clock is not the sound card's). One session plays at a time: the newest wins. Every session
    /// passes the gate when it opens and again whenever the rules change.
    /// </summary>
    public sealed class InputPlayer : IInputAudioSink, IRenderSource, IDisposable
    {
        const int Rate = SampleTimeline.SampleRate;
        const int Capacity = Rate * 3;          // frames queued at most
        const int History = 32;                 // frames kept behind the read position for the interpolator
        const int TargetFill = Rate / 4;        // level a real-time stream is held at
        const int PacedPrebuffer = Rate / 20;

        // The one player of this version. To give each service or device its own output, replace `cur` by a map
        // "service/device -> player with its own IAudioOutput" and route Open() by its arguments; receivers only see
        // IInputAudioSink, so none of them changes (see InputsRuntime, where the output is opened).
        // One render consumer. Even the largest read, including its filter history, fits in the ring.
        // Allocate the scratch space once per player, not on the audio thread or on each track change.
        readonly float[] readWindow = new float[Capacity * 2];
        readonly SincKernel playbackKernel = SincKernel.Playout;
        readonly IInputGate gate;
        readonly object sync = new object();
        volatile Session cur;
        volatile bool disposed;

        // monotonic milliseconds (Environment.TickCount is wall-clock-ish and wraps)
        static readonly long Epoch = Stopwatch.GetTimestamp();
        static long NowMs() => (Stopwatch.GetTimestamp() - Epoch) * 1000 / Stopwatch.Frequency;

        /// <summary>A session opened or closed. Raised on a receiver's thread.</summary>
        public event Action SessionChanged;

        public InputPlayer(IInputGate gate)
        {
            this.gate = gate ?? throw new ArgumentNullException(nameof(gate));
            gate.Changed += Recheck;
        }

        public bool HasSession => cur != null;

        public InputNowPlaying NowPlaying
        {
            get
            {
                var s = cur;
                if (s == null) return null;
                return new InputNowPlaying
                {
                    Service = s.Service, Device = s.Device.Snapshot(), Title = s.Title,
                    Active = NowMs() - s.LastWriteMs < 2000,
                };
            }
        }

        public IInputSession Open(InputService service, InputDevice device)
        {
            if (disposed || device == null) return null;
            device = device.Snapshot();
            if (!Allowed(service, device)) return null;
            var s = new Session(this, service, device);
            Session old;
            lock (sync)
            {
                if (disposed) return null;
                old = cur;
                cur = s;
            }
            old?.Close();
            // the rules may have changed between the check above and the moment the session became visible to
            // Recheck: ask again now that it is
            if (disposed || !Allowed(service, device))
            {
                s.Close();
                return null;
            }
            Raise();
            return s;
        }

        /// <summary>The rules changed: a session that is no longer allowed stops now.</summary>
        void Recheck()
        {
            var s = cur;
            if (s != null && !Allowed(s.Service, s.Device)) s.Close();
        }

        /// <summary>A gate that throws means "no".</summary>
        bool Allowed(InputService service, InputDevice device)
        {
            try { return gate.IsAllowed(service, device.Snapshot()); }
            catch (Exception) { return false; }
        }

        /// <summary>Stops whatever plays, e.g. when the whole feature is switched off.</summary>
        public void CloseAll() => cur?.Close();

        /// <summary>Stops the session of one service, if that is what plays; others are left alone.</summary>
        public void CloseService(InputService service)
        {
            var s = cur;
            if (s != null && s.Service == service) s.Close();
        }

        void Detach(Session s)
        {
            bool was;
            lock (sync)
            {
                was = cur == s;
                if (was) cur = null;
            }
            if (was) Raise();
        }

        void Raise()
        {
            try { SessionChanged?.Invoke(); } catch (Exception) { }
        }

        public void Render(float[] stereo48k, int frames, long firstFramePlayNs)
        {
            var s = cur;
            if (s == null) Array.Clear(stereo48k, 0, frames * 2);
            else s.Read(stereo48k, frames);
        }

        public void Dispose()
        {
            Session s;
            lock (sync)
            {
                if (disposed) return;
                disposed = true;   // under the lock Open takes: a session either gets in before this and is closed below, or never
                s = cur;
            }
            gate.Changed -= Recheck;
            s?.Close();
        }

        sealed class Session : IInputSession, IFlushAwareWriter
        {
            readonly InputPlayer owner;
            readonly object q = new object();
            readonly float[] ring = new float[Capacity * 2];
            long w = History, r = History;   // absolute frame numbers; the ring keeps [r − History, w)
            double frac;                     // read position between r and r + 1
            bool closed, buffering = true, paced;
            double levelErr;                 // filtered (queue − target), seconds
            float gain = 1, gainTarget = 1;
            SincResampler resampler;
            int resamplerRate;
            // Flush must invalidate both the resampler's history and a writer waiting for queue space.
            volatile int flushGeneration;
            int resamplerGeneration; // single writer
            float[] tmp = Array.Empty<float>();

            public readonly InputService Service;
            public readonly InputDevice Device;
            public volatile string Title = "";
            long lastWriteMs = NowMs();
            public long LastWriteMs { get { return Interlocked.Read(ref lastWriteMs); } }

            public Session(InputPlayer owner, InputService service, InputDevice device)
            {
                this.owner = owner;
                Service = service;
                Device = device;
            }

            public bool Closed { get { lock (q) return closed; } }

            public void SetTitle(string title) => Title = (title ?? "").Trim();

            public void SetVolume(float g)
            {
                if (float.IsNaN(g)) return;
                lock (q) gainTarget = Math.Max(0f, Math.Min(1f, g));
            }

            public void Flush()
            {
                lock (q)
                {
                    // the interpolator looks back History frames: those must not replay the old sound
                    for (long f = w - History; f < w; f++)
                    {
                        int at = (int)(((f % Capacity) + Capacity) % Capacity) * 2;
                        ring[at] = 0;
                        ring[at + 1] = 0;
                    }
                    r = w;
                    frac = 0;
                    buffering = true;
                    levelErr = 0;
                    flushGeneration++;
                    Monitor.PulseAll(q);
                }
            }

            public int Generation => flushGeneration;
            public bool Write(float[] data, int frames, int sampleRate) => Write(data, frames, sampleRate, flushGeneration);

            public bool Write(float[] data, int frames, int sampleRate, int generation)
            {
                // bad arguments are a failure, not a success: the receiver is told to stop (an empty write is a harmless no-op)
                if (data == null || frames < 0 || (long)frames * 2 > data.Length) return false;
                if (sampleRate < 8000 || sampleRate > 384000) return false;
                if (frames == 0) return !Closed;
                if (generation != flushGeneration) return !Closed;
                float[] src = data;
                int n = frames, off = 0;
                if (sampleRate == Rate) resampler = null; // a later conversion starts a new segment
                else
                {
                    if (resampler == null || resamplerRate != sampleRate || resamplerGeneration != generation)
                    {
                        resampler = new SincResampler(sampleRate, Rate);
                        resamplerRate = sampleRate;
                        resamplerGeneration = generation;
                    }
                    int max = resampler.MaxOutput(frames);
                    if (tmp.Length < max * 2) tmp = new float[max * 2];
                    n = resampler.Process(data, frames, tmp);
                    src = tmp;
                }

                lock (q)
                {
                    while (n > 0)
                    {
                        if (closed) return false;
                        if (generation != flushGeneration) return true; // discarded by seek, session remains usable
                        long free = Capacity - History - (w - r);
                        if (free <= 0)
                        {
                            paced = true;   // the sender runs ahead of real time: it follows us, not we it
                            Monitor.Wait(q, 200);
                            continue;
                        }
                        int c = (int)Math.Min(n, free);
                        int at = (int)(w % Capacity);
                        int first = Math.Min(c, Capacity - at);
                        Array.Copy(src, off * 2, ring, at * 2, first * 2);
                        if (c > first) Array.Copy(src, (off + first) * 2, ring, 0, (c - first) * 2);
                        w += c;
                        off += c;
                        n -= c;
                    }
                    if (closed) return false;
                }
                Interlocked.Exchange(ref lastWriteMs, NowMs());
                return true;
            }

            /// <summary>Audio thread.</summary>
            public void Read(float[] dst, int frames)
            {
                var kernel = owner.playbackKernel;
                var win = owner.readWindow;
                int half = kernel.Half, produced = 0, winBase = 0;
                double ratio = 1, startFrac = 0;
                bool interpolate = false;
                float g, gt;

                lock (q)
                {
                    g = gain;
                    gt = gainTarget;
                    long avail = closed ? 0 : w - r;
                    if (buffering && avail > 0)
                    {
                        bool senderIdle = NowMs() - LastWriteMs > 300;
                        if (avail >= (paced ? PacedPrebuffer : TargetFill) || senderIdle) buffering = false;
                    }
                    if (!buffering && avail > 0)
                    {
                        if (!paced)
                        {
                            levelErr += ((double)(avail - TargetFill) / Rate - levelErr) * 0.005;
                            double c = Math.Max(-0.001, Math.Min(0.001, levelErr * 0.01));
                            ratio = Math.Abs(c) < 2e-5 ? 1 : 1 + c;
                        }
                        if (ratio == 1 && frac == 0)
                        {
                            produced = (int)Math.Min(frames, avail);
                            CopyFromRing(r, dst, 0, produced);
                            r += produced;
                        }
                        else
                        {
                            // output i sits at r + frac + i·ratio and needs `half` frames after it
                            double room = avail - half - 1 - frac;
                            produced = room < 0 ? 0 : (int)Math.Min(frames, Math.Floor(room / ratio) + 1);
                            if (produced > 0)
                            {
                                double end = frac + produced * ratio;
                                int span = (half - 1) + (int)end + half + 2;
                                CopyFromRing(r - (half - 1), win, 0, (int)Math.Min(span, w - (r - (half - 1))));
                                winBase = half - 1;
                                startFrac = frac;
                                interpolate = true;
                                r += (long)end;
                                frac = end - Math.Floor(end);
                            }
                        }
                        if (produced < frames)
                        {
                            // ran dry: what is left (less than the interpolator's reach) is dropped
                            r = w;
                            frac = 0;
                            buffering = true;
                            levelErr = 0;
                        }
                        Monitor.PulseAll(q);
                    }
                    // the ramp below ends at this value
                    float step = 1f / 1200, gEnd = g;
                    for (int i = 0; i < produced && gEnd != gt; i++)
                        gEnd = gt > gEnd ? Math.Min(gt, gEnd + step) : Math.Max(gt, gEnd - step);
                    gain = produced > 0 ? gEnd : gt;
                }

                if (interpolate)
                {
                    for (int i = 0; i < produced; i++)
                    {
                        double pos = startFrac + i * ratio;
                        int b = (int)pos;
                        kernel.Interpolate(win, winBase + b, pos - b, out dst[2 * i], out dst[2 * i + 1]);
                    }
                }
                if (produced < frames) Array.Clear(dst, produced * 2, (frames - produced) * 2);

                if (g != 1f || gt != 1f)
                {
                    const float step = 1f / 1200;
                    for (int i = 0; i < produced; i++)
                    {
                        if (g != gt) g = gt > g ? Math.Min(gt, g + step) : Math.Max(gt, g - step);
                        dst[2 * i] *= g;
                        dst[2 * i + 1] *= g;
                    }
                }
            }

            /// <summary>Caller holds q.</summary>
            void CopyFromRing(long from, float[] dst, int dstFrame, int count)
            {
                if (count <= 0) return;
                int at = (int)(from % Capacity);
                int first = Math.Min(count, Capacity - at);
                Array.Copy(ring, at * 2, dst, dstFrame * 2, first * 2);
                if (count > first) Array.Copy(ring, 0, dst, (dstFrame + first) * 2, (count - first) * 2);
            }

            public void Close()
            {
                lock (q)
                {
                    if (closed) return;
                    closed = true;
                    Monitor.PulseAll(q);
                }
                owner.Detach(this);
            }

            public void Dispose() => Close();
        }
    }
}
