using System;
using System.Collections.Generic;
using System.Threading;
using WireSnd.Core.Audio;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>
    /// Runs Home Cinema locally: capture → source bridge → engine (driven by the master device) → master device directly,
    /// every other device through its own <see cref="DeviceClockBridge"/> (per-device ASRC). Device 0 of the profile is
    /// the master clock. No network path and no Multiroom delay are involved (§6, §9).
    /// Platform objects are passed in, so this class runs with mock devices in tests.
    /// </summary>
    public sealed class HomeCinemaRuntime : IDisposable
    {
        public const int MaxCallbackFrames = 8192;

        public HomeCinemaEngine Engine { get; }
        public ChannelLayout SourceLayout => capture.Layout;
        public event Action<Exception> Failed;
        /// <summary>Underruns of the source bridge (capture → master) and of each secondary device bridge.</summary>
        public long SourceUnderruns => sourceBridge.Underruns;
        public long DeviceUnderruns(int device) => device == 0 ? 0 : bridges[device].Underruns;
        public double DeviceRatio(int device) => device == 0 ? 1 : bridges[device].Ratio;
        public double SourceRatio => sourceBridge.Ratio;

        /// <summary>Delay of the clock bridge in front of every device but the master; the engine aligns for it.</summary>
        public double BridgeLatencyMs { get; }

        IRenderOverride test;
        /// <summary>
        /// While set and not done, the devices play this channel test or measurement instead of the source (the source keeps being
        /// drained). Calibration stays silent before the microphone starts and after the last sweep until released.
        /// Set null to go back to the source. Tests set their own level. Engine mute also silences the test.
        /// </summary>
        public IRenderOverride Test { get => Volatile.Read(ref test); set => Volatile.Write(ref test, value); }

        // One producer per meter. The UI consumes peaks independently of callback frequency.
        readonly float[] peaks;
        readonly float[][] channelPeaks;
        public int TakeChannelDb(int device, int channel)
        {
            float peak = Interlocked.Exchange(ref channelPeaks[device][channel], 0);
            return peak > 0 ? (int)Math.Round(20 * Math.Log10(peak)) : -90;
        }

        void ObserveOutput(int device, float[] samples, int frames, int channels)
        {
            var levels = channelPeaks[device];
            float overall = 0;
            for (int c = 0; c < channels; c++)
            {
                float peak = 0;
                for (int i = c; i < frames * channels; i += channels)
                {
                    float sample = Math.Abs(samples[i]);
                    if (sample > peak && !float.IsInfinity(sample)) peak = sample;
                }
                if (c < levels.Length && peak > Volatile.Read(ref levels[c])) Volatile.Write(ref levels[c], peak);
                if (peak > overall) overall = peak;
            }
            if (overall > Volatile.Read(ref peaks[device + 1])) Volatile.Write(ref peaks[device + 1], overall);
        }

        volatile bool auditionOnly;
        public bool AuditionOnly { get => auditionOnly; set => auditionOnly = value; }
        public int TakeSourceDb() => TakeDb(0);
        public int TakeOutputDb(int device) => TakeDb(device + 1);

        int TakeDb(int slot)
        {
            float peak = Interlocked.Exchange(ref peaks[slot], 0);
            return peak > 0 ? (int)Math.Round(20 * Math.Log10(peak)) : -90;
        }

        void Observe(int slot, float[] samples, int count)
        {
            float peak = 0;
            for (int i = 0; i < count; i++)
            {
                float v = Math.Abs(samples[i]);
                if (v > peak && !float.IsInfinity(v)) peak = v;
            }
            if (peak > Volatile.Read(ref peaks[slot])) Volatile.Write(ref peaks[slot], peak);
        }

        readonly IMultichannelCapture capture;
        readonly int srcChannels;
        readonly IReadOnlyList<IMultichannelOutput> outputs;
        readonly DeviceClockBridge sourceBridge;
        readonly DeviceClockBridge[] bridges;
        readonly float[] src;
        readonly float[][] dev;
        readonly int[] devChannels;
        readonly double sampleRate;
        int started, disposed;

        /// <param name="outputs">one per device of the profile, same order; outputs[0] is the master clock</param>
        /// <param name="bufferMs">target fill of each bridge: covers one callback of each side plus jitter</param>
        public HomeCinemaRuntime(HomeCinemaProfile profile, IAudioCapture capture, IReadOnlyList<IMultichannelOutput> outputs,
            double sampleRate = 48000, double bufferMs = 30, int maxBlock = 1024)
            : this(profile, new StereoCaptureAdapter(capture ?? throw new ArgumentNullException(nameof(capture))), outputs, sampleRate, bufferMs, maxBlock)
        {
        }

        /// <summary>Native multichannel source: its layout is mapped, downmixed or upmixed by the engine and preset.</summary>
        public HomeCinemaRuntime(HomeCinemaProfile profile, IMultichannelCapture capture, IReadOnlyList<IMultichannelOutput> outputs,
            double sampleRate = 48000, double bufferMs = 30, int maxBlock = 1024)
        {
            if (profile == null) throw new ArgumentNullException(nameof(profile));
            this.capture = capture ?? throw new ArgumentNullException(nameof(capture));
            srcChannels = capture.Layout.Count;
            if (capture.SampleRate != (int)sampleRate)
            {
                // the one conversion on the way in: everything inside runs at the engine rate
                capConv = new RateConverter(srcChannels, capture.SampleRate, (int)sampleRate, MaxCallbackFrames);
                capOut = new float[((int)Math.Ceiling(MaxCallbackFrames * sampleRate / capture.SampleRate) + 64) * srcChannels];
            }
            this.outputs = outputs ?? throw new ArgumentNullException(nameof(outputs));
            if (outputs.Count != profile.Hardware.Devices.Count || outputs.Count == 0)
                throw new ArgumentException("one output per profile device is required");
            this.sampleRate = sampleRate;
            if (!(bufferMs >= 0 && bufferMs <= 2000)) throw new ArgumentOutOfRangeException(nameof(bufferMs));
            int target = Math.Max(64, (int)(bufferMs * sampleRate / 1000));
            BridgeLatencyMs = target * 1000.0 / sampleRate;
            Engine = new HomeCinemaEngine(profile, sampleRate, capture.Layout, maxBlock, BridgeLatencyMs);
            sourceBridge = new DeviceClockBridge(srcChannels, sampleRate, target);
            int n = outputs.Count;
            bridges = new DeviceClockBridge[n];
            peaks = new float[n + 1];
            channelPeaks = new float[n][];
            devChannels = new int[n];
            dev = new float[n][];
            for (int d = 0; d < n; d++)
            {
                devChannels[d] = profile.Hardware.Devices[d].Channels;
                channelPeaks[d] = new float[devChannels[d]];
                dev[d] = new float[MaxCallbackFrames * devChannels[d]];
                if (d > 0) bridges[d] = new DeviceClockBridge(devChannels[d], sampleRate, target);
            }
            src = new float[MaxCallbackFrames * srcChannels];
            outConv = new RateConverter[n];
            bridgeProduce = new Action<float[], int>[n];
            masterProduce = (chunk, m) =>
            {
                ProduceEngine(m);
                Array.Copy(dev[0], chunk, m * devChannels[0]);
            };
            for (int d = 1; d < n; d++) bridgeProduce[d] = bridges[d].Read;
            src2 = capConv != null ? new float[MaxCallbackFrames * srcChannels] : null;
            outTmp = new float[n][];
            for (int d = 0; d < n; d++) outTmp[d] = new float[MaxCallbackFrames * devChannels[d]];
        }

        readonly RateConverter capConv;
        readonly float[] capOut;
        readonly RateConverter[] outConv;
        readonly float[][] outTmp;

        void PrepareOutput(int d, int rate)
        {
            if (rate != (int)sampleRate)
                outConv[d] = new RateConverter(devChannels[d], (int)sampleRate, rate, MaxCallbackFrames);
        }

        /// <summary>Sample rate of device <paramref name="d"/> when it differs from the engine (converted), else 0.</summary>
        public int ConvertedRate(int d) => outConv[d]?.OutRate ?? 0;

        /// <summary>Starts devices (master last, so the bridges have readers) and then the capture.</summary>
        public void Start() => Start(CancellationToken.None);

        public void Start(CancellationToken cancellation)
        {
            if (Volatile.Read(ref disposed) != 0) throw new ObjectDisposedException(nameof(HomeCinemaRuntime));
            if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("already started");
            try
            {
                capture.Failed += OnFailed;
                capture.Data += OnCapture;
                for (int d = outputs.Count - 1; d >= 0; d--)
                {
                    cancellation.ThrowIfCancellationRequested();
                    outputs[d].Failed += OnFailed;
                    outputs[d].Start(d == 0 ? (IMultichannelRenderSource)new MasterSource(this) : new BridgeSource(this, d));
                }
                cancellation.ThrowIfCancellationRequested();
                capture.Start();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        void OnFailed(Exception e) => Failed?.Invoke(e);

        void OnCapture(float[] interleaved, int frames, int channels, long hostTimeNs, CaptureFlags flags)
        {
            if (Volatile.Read(ref disposed) != 0 || frames <= 0 || channels != srcChannels) return;
            Observe(0, interleaved, frames * channels);
            if (capConv == null) { sourceBridge.Write(interleaved, frames); return; }
            for (int done = 0; done < frames;)
            {
                int n = Math.Min(MaxCallbackFrames, frames - done);
                if (done == 0) capConv.Write(interleaved, n);
                else
                {
                    Array.Copy(interleaved, done * channels, src2, 0, n * channels);
                    capConv.Write(src2, n);
                }
                int m = capConv.Read(capOut, capOut.Length / channels);
                if (m > 0) sourceBridge.Write(capOut, m);
                done += n;
            }
        }

        readonly float[] src2;

        /// <summary>One engine block at the engine rate: dev[0] is the master's audio, the others go into their bridges.</summary>
        void ProduceEngine(int n)
        {
            sourceBridge.Read(src, n);
            var t = Volatile.Read(ref test);
            var measurement = t as LatencyCalibration;
            bool muted = Engine.Muted;
            bool audition = AuditionOnly;
            bool playTest = t != null && !muted && !t.Done && (measurement == null || measurement.RecordedFrames > 0);
            if (playTest || audition || measurement != null || t != null && muted)
            {
                // Keep delay lines and filters moving while the program is replaced.
                // Feed silence so content from the test interval cannot play afterwards.
                if (!audition)
                {
                    Array.Clear(src, 0, n * srcChannels);
                    Engine.Process(src, n, dev);
                }
                if (playTest) t.Fill(dev, n);
                else for (int d = 0; d < dev.Length; d++) Array.Clear(dev[d], 0, n * devChannels[d]);
            }
            else Engine.Process(src, n, dev);
            for (int d = 1; d < bridges.Length; d++) bridges[d].Write(dev[d], n);
        }

        void RenderMaster(float[] buf, int frames, int channels)
        {
            var conv = outConv[0];
            for (int done = 0; done < frames;)
            {
                int n = Math.Min(MaxCallbackFrames, frames - done);
                if (conv == null)
                {
                    ProduceEngine(n);
                    CopyChannels(dev[0], devChannels[0], buf, done, channels, n);
                }
                else
                {
                    conv.Pull(outTmp[0], n, masterProduce);
                    CopyChannels(outTmp[0], devChannels[0], buf, done, channels, n);
                }
                done += n;
            }
        }

        readonly Action<float[], int> masterProduce;
        readonly Action<float[], int>[] bridgeProduce;

        void RenderSecondary(int d, float[] buf, int frames, int channels)
        {
            var conv = outConv[d];
            for (int done = 0; done < frames;)
            {
                int n = Math.Min(MaxCallbackFrames, frames - done);
                if (conv == null)
                {
                    // dev belongs to the master until Write completes. Only the bridge is shared.
                    bridges[d].Read(outTmp[d], n);
                    CopyChannels(outTmp[d], devChannels[d], buf, done, channels, n);
                }
                else
                {
                    conv.Pull(outTmp[d], n, bridgeProduce[d]);
                    CopyChannels(outTmp[d], devChannels[d], buf, done, channels, n);
                }
                done += n;
            }
        }

        /// <summary>Profile channels → device channels: extra device channels are silent, missing ones are dropped.</summary>
        static void CopyChannels(float[] from, int fromCh, float[] to, int toFrame, int toCh, int frames)
        {
            int common = Math.Min(fromCh, toCh);
            for (int f = 0; f < frames; f++)
            {
                int a = f * fromCh, b = (toFrame + f) * toCh;
                for (int c = 0; c < common; c++) to[b + c] = from[a + c];
                for (int c = common; c < toCh; c++) to[b + c] = 0;
            }
        }

        // A driver may still have a queued callback while capture and outputs are closing.
        // Never advance an audition after stop or publish a block that raced with shutdown.
        void Render(int device, float[] samples, int frames, int channels)
        {
            if (Volatile.Read(ref disposed) == 0)
            {
                if (device == 0) RenderMaster(samples, frames, channels);
                else RenderSecondary(device, samples, frames, channels);
                if (Volatile.Read(ref disposed) == 0)
                {
                    ObserveOutput(device, samples, frames, channels);
                    return;
                }
            }
            Array.Clear(samples, 0, frames * channels);
        }

        sealed class MasterSource : IMultichannelRenderSource
        {
            readonly HomeCinemaRuntime r;
            public void Prepare(int rate) => r.PrepareOutput(0, rate);
            public MasterSource(HomeCinemaRuntime r) { this.r = r; }
            public void Render(float[] interleaved, int frames, int channels, long firstFramePlayNs)
            {
                r.Render(0, interleaved, frames, channels);
            }
        }

        sealed class BridgeSource : IMultichannelRenderSource
        {
            readonly HomeCinemaRuntime r;
            readonly int d;
            public void Prepare(int rate) => r.PrepareOutput(d, rate);
            public BridgeSource(HomeCinemaRuntime r, int d) { this.r = r; this.d = d; }
            public void Render(float[] interleaved, int frames, int channels, long firstFramePlayNs)
            {
                r.Render(d, interleaved, frames, channels);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            capture.Data -= OnCapture;
            capture.Failed -= OnFailed;
            foreach (var o in outputs) o.Failed -= OnFailed;
            try { capture.Dispose(); } catch (Exception e) { OnFailed(e); }
            foreach (var o in outputs) { try { o.Dispose(); } catch (Exception e) { OnFailed(e); } }
        }
    }
}
