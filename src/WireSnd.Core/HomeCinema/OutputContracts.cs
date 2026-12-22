using System;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>Pulls interleaved float audio for one multichannel device (called on the device's render thread).</summary>
    public interface IMultichannelRenderSource
    {
        /// <summary>Called once with the negotiated rate before the endpoint starts pulling.</summary>
        void Prepare(int sampleRate);
        /// <param name="interleaved">buffer to fill: frames × channels floats</param>
        /// <param name="firstFramePlayNs">monotonic time (StopwatchClock) at which the first frame reaches the DAC</param>
        void Render(float[] interleaved, int frames, int channels, long firstFramePlayNs);
    }

    /// <summary>A local multichannel output endpoint (WASAPI shared/exclusive render on Windows, a mock in tests).</summary>
    public interface IMultichannelOutput : IDisposable
    {
        string DeviceId { get; }
        /// <summary>Known after Start: the format the device actually runs.</summary>
        int Channels { get; }
        int SampleRate { get; }
        /// <summary>WAVEFORMATEXTENSIBLE channel mask the device reported (0 = none reported).</summary>
        uint ChannelMask { get; }
        /// <summary>Stream latency the device reported, in ms (not the acoustic latency of the TV or speakers).</summary>
        double ReportedLatencyMs { get; }
        event Action<Exception> Failed;
        void Start(IMultichannelRenderSource source);
    }

    /// <param name="interleaved">frames × channels floats at the capture's sample rate</param>
    public delegate void MultichannelCaptureCallback(float[] interleaved, int frames, int channels, long hostTimeNs, WireSnd.Core.Audio.CaptureFlags flags);

    /// <summary>A multichannel source (WASAPI loopback of a 5.1/7.1 endpoint on Windows, a mock in tests).</summary>
    public interface IMultichannelCapture : IDisposable
    {
        string DeviceId { get; }
        /// <summary>Known before Start: the layout the source delivers (MaskReported false when it was guessed).</summary>
        ChannelLayout Layout { get; }
        int SampleRate { get; }
        event MultichannelCaptureCallback Data;
        event Action<Exception> Failed;
        void Start();
    }

    /// <summary>The existing 48 kHz stereo capture seen as a multichannel source.</summary>
    public sealed class StereoCaptureAdapter : IMultichannelCapture
    {
        readonly WireSnd.Core.Audio.IAudioCapture inner;
        public StereoCaptureAdapter(WireSnd.Core.Audio.IAudioCapture inner)
        {
            this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
        }
        public string DeviceId => inner.DeviceId;
        public ChannelLayout Layout => ChannelLayout.Stereo;
        public int SampleRate => 48000;
        public event MultichannelCaptureCallback Data;
        public event Action<Exception> Failed;
        void OnData(float[] data, int frames, long time, WireSnd.Core.Audio.CaptureFlags flags) =>
            Data?.Invoke(data, frames, 2, time, flags);
        void OnFailed(Exception error) => Failed?.Invoke(error);
        public void Start()
        {
            inner.Data += OnData;
            inner.Failed += OnFailed;
            inner.Start();
        }
        public void Dispose()
        {
            inner.Data -= OnData;
            inner.Failed -= OnFailed;
            inner.Dispose();
        }
    }
}
