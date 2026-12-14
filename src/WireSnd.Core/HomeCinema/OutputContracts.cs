using System;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>Pulls interleaved float audio for one multichannel device (called on the device's render thread).</summary>
    public interface IMultichannelRenderSource
    {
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
}
