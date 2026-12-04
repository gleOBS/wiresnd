using System;

namespace WireSnd.Core.Audio
{
    [Flags]
    public enum CaptureFlags
    {
        None = 0,
        Discontinuity = 1,   // the device lost data before this block
        Silent = 2,
        /// <summary>
        /// No frames: the capture thread found the device queue empty at hostTimeNs. Everything the device
        /// produced before that moment has been delivered, so the source may fill the gap with silence.
        /// </summary>
        Idle = 4,
    }

    /// <param name="stereo48k">interleaved stereo float at 48 kHz (the platform layer converts)</param>
    /// <param name="hostTimeNs">monotonic time of the first frame, same clock as <see cref="Clock.StopwatchClock"/></param>
    public delegate void CaptureCallback(float[] stereo48k, int frames, long hostTimeNs, CaptureFlags flags);

    public interface IAudioCapture : IDisposable
    {
        string DeviceId { get; }
        event CaptureCallback Data;
        event Action<Exception> Failed;
        void Start();
    }

    public interface IRenderSource
    {
        /// <param name="firstFramePlayNs">monotonic time at which the first frame reaches the DAC</param>
        void Render(float[] stereo48k, int frames, long firstFramePlayNs);
    }

    public interface IAudioOutput : IDisposable
    {
        string DeviceId { get; }
        event Action<Exception> Failed;
        void Start(IRenderSource source);
    }
}
