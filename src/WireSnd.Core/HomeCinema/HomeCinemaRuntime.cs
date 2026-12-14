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

        /// <summary>
        /// Every device but the master plays through a bridge that holds about <paramref name="bridgeMs"/>; the engine is
        /// given a copy of the profile with that delay added to those devices, so the master is delayed to match.
        /// The user's profile is not changed.
        /// </summary>
        static HomeCinemaProfile WithBridgeLatency(HomeCinemaProfile p, double bridgeMs)
        {
            var devices = new List<OutputDevice>();
            for (int d = 0; d < p.Hardware.Devices.Count; d++)
            {
                var x = p.Hardware.Devices[d];
                devices.Add(new OutputDevice
                {
                    Key = x.Key, Name = x.Name, EndpointId = x.EndpointId, Channels = x.Channels,
                    ChannelNames = new List<string>(x.ChannelNames ?? new List<string>()),
                    LatencyMs = x.LatencyMs + (d == 0 ? 0 : bridgeMs), Verified = x.Verified,
                });
            }
            return new HomeCinemaProfile
            {
                Name = p.Name,
                Hardware = new HardwareProfile { Name = p.Hardware.Name, Devices = devices, CaptureEndpointId = p.Hardware.CaptureEndpointId },
                Sound = p.Sound, Routing = p.Routing, Bass = p.Bass, LimiterThresholdDbfs = p.LimiterThresholdDbfs,
            };
        }

        IRenderOverride test;
        /// <summary>
        /// While set and not done, the devices play this channel test or measurement instead of the source (the source keeps being
        /// drained). Set null to go back to the source. Volume and mute of the engine do not apply to the test.
        /// </summary>
        public IRenderOverride Test { get => Volatile.Read(ref test); set => Volatile.Write(ref test, value); }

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
            if (capture.SampleRate != (int)sampleRate)
                throw new NotSupportedException(capture.DeviceId + " runs at " + capture.SampleRate + " Hz; Home Cinema needs " + sampleRate + " Hz");
            srcChannels = capture.Layout.Count;
            this.outputs = outputs ?? throw new ArgumentNullException(nameof(outputs));
            if (outputs.Count != profile.Hardware.Devices.Count || outputs.Count == 0)
                throw new ArgumentException("one output per profile device is required");
            this.sampleRate = sampleRate;
            BridgeLatencyMs = bufferMs;
            Engine = new HomeCinemaEngine(WithBridgeLatency(profile, bufferMs), sampleRate, capture.Layout, maxBlock);
            int target = Math.Max(64, (int)(bufferMs * sampleRate / 1000));
            sourceBridge = new DeviceClockBridge(srcChannels, sampleRate, target);
            int n = outputs.Count;
            bridges = new DeviceClockBridge[n];
            devChannels = new int[n];
            dev = new float[n][];
            for (int d = 0; d < n; d++)
            {
                devChannels[d] = profile.Hardware.Devices[d].Channels;
                dev[d] = new float[MaxCallbackFrames * devChannels[d]];
                if (d > 0) bridges[d] = new DeviceClockBridge(devChannels[d], sampleRate, target);
            }
            src = new float[MaxCallbackFrames * srcChannels];
        }

        /// <summary>Starts devices (master last, so the bridges have readers) and then the capture.</summary>
        public void Start()
        {
            if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("already started");
            capture.Failed += OnFailed;
            capture.Data += OnCapture;
            for (int d = outputs.Count - 1; d >= 0; d--)
            {
                outputs[d].Failed += OnFailed;
                outputs[d].Start(d == 0 ? (IMultichannelRenderSource)new MasterSource(this) : new BridgeSource(this, d));
                if (outputs[d].SampleRate != 0 && outputs[d].SampleRate != (int)sampleRate)
                    OnFailed(new NotSupportedException(outputs[d].DeviceId + " runs at " + outputs[d].SampleRate
                        + " Hz; Home Cinema needs every device at " + sampleRate + " Hz (set it in the Windows sound settings)"));
            }
            capture.Start();
        }

        void OnFailed(Exception e) => Failed?.Invoke(e);

        void OnCapture(float[] interleaved, int frames, int channels, long hostTimeNs, CaptureFlags flags)
        {
            if (frames > 0 && channels == srcChannels) sourceBridge.Write(interleaved, frames);
        }

        void RenderMaster(float[] buf, int frames, int channels)
        {
            for (int done = 0; done < frames;)
            {
                int n = Math.Min(MaxCallbackFrames, frames - done);
                sourceBridge.Read(src, n);
                var t = Volatile.Read(ref test);
                if (t != null && !t.Done) t.Fill(dev, n);
                else Engine.Process(src, n, dev);
                CopyChannels(dev[0], devChannels[0], buf, done, channels, n);
                for (int d = 1; d < bridges.Length; d++) bridges[d].Write(dev[d], n);
                done += n;
            }
        }

        void RenderSecondary(int d, float[] buf, int frames, int channels)
        {
            for (int done = 0; done < frames;)
            {
                int n = Math.Min(MaxCallbackFrames, frames - done);
                bridges[d].Read(dev[d], n);
                CopyChannels(dev[d], devChannels[d], buf, done, channels, n);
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

        sealed class MasterSource : IMultichannelRenderSource
        {
            readonly HomeCinemaRuntime r;
            public MasterSource(HomeCinemaRuntime r) { this.r = r; }
            public void Render(float[] interleaved, int frames, int channels, long firstFramePlayNs) => r.RenderMaster(interleaved, frames, channels);
        }

        sealed class BridgeSource : IMultichannelRenderSource
        {
            readonly HomeCinemaRuntime r;
            readonly int d;
            public BridgeSource(HomeCinemaRuntime r, int d) { this.r = r; this.d = d; }
            public void Render(float[] interleaved, int frames, int channels, long firstFramePlayNs) => r.RenderSecondary(d, interleaved, frames, channels);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            capture.Data -= OnCapture;
            try { capture.Dispose(); } catch (Exception e) { OnFailed(e); }
            foreach (var o in outputs) { try { o.Dispose(); } catch (Exception e) { OnFailed(e); } }
        }
    }
}
