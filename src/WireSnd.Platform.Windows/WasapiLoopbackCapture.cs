using System;
using WireSnd.Core.Localization;
using System.Runtime.InteropServices;
using System.Threading;
using WireSnd.Core.Audio;
using WireSnd.Core.Clock;
using WireSnd.Core.Dsp;
using WireSnd.Platform.Windows.Interop;

namespace WireSnd.Platform.Windows
{
    /// <summary>
    /// WASAPI loopback of an output device (on the source PC: the VB-Cable input that applications play into).
    /// Converts to 48 kHz stereo float (a surround device is downmixed) and timestamps each block with the device's QPC position.
    /// Loopback is polled: event-driven loopback is not available before Windows 10.
    /// </summary>
    public sealed class WasapiLoopbackCapture : IAudioCapture
    {
        const long BufferHns = 1_000_000;   // 100 ms device buffer; we poll every 5 ms
        const int AudclntSBufferEmpty = 0x08890001;

        readonly string deviceId;
        readonly bool loopback = true;
        Thread thread;
        volatile bool stop;

        public event CaptureCallback Data;
        public event Action<Exception> Failed;
        /// <summary>Raised once on the capture thread after the client actually starts.</summary>
        public event Action Started;

        public string DeviceId => deviceId;
        public string FormatDescription { get; private set; }

        /// <param name="renderDeviceId">null = default output device</param>
        public WasapiLoopbackCapture(string renderDeviceId)
        {
            deviceId = renderDeviceId;
        }

        /// <summary>
        /// With <paramref name="loopback"/> false the device is an input (a microphone) captured directly, with the same
        /// 48 kHz stereo conversion; <paramref name="deviceId"/> must then name a capture endpoint.
        /// </summary>
        public WasapiLoopbackCapture(string deviceId, bool loopback)
        {
            if (deviceId == null && !loopback) throw new ArgumentNullException(nameof(deviceId), "an input device must be named");
            this.deviceId = deviceId;
            this.loopback = loopback;
        }

        public void Start()
        {
            thread = new Thread(Run) { IsBackground = true, Name = "WASAPI loopback", Priority = ThreadPriority.Highest };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        void Run()
        {
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            IAudioClient client = null;
            IAudioCaptureClient cap = null;
            IntPtr mmcss = IntPtr.Zero;
            string stage = L.T("wasapi.st.find");
            try
            {
                en = CoreAudio.CreateEnumerator();
                dev = WasapiDevices.Open(en, deviceId);
                stage = L.T("wasapi.st.open");
                client = (IAudioClient)dev.Activate(ref CoreAudio.IID_IAudioClient, CoreAudio.ClsctxAll, IntPtr.Zero);

                stage = L.T("wasapi.st.init");
                IntPtr mix = client.GetMixFormat();
                WaveFormatInfo fmt;
                try
                {
                    fmt = WaveFormatInfo.Read(mix);
                    client.Initialize(0, loopback ? CoreAudio.StreamFlagsLoopback : 0, BufferHns, 0, mix, IntPtr.Zero);
                }
                finally { Marshal.FreeCoTaskMem(mix); }
                FormatDescription = fmt.ToString();
                if (!fmt.IsFloat && !(fmt.IsPcm && (fmt.Bits == 16 || fmt.Bits == 24 || fmt.Bits == 32)))
                    throw new NotSupportedException(L.T("wasapi.fmtUnsupported", fmt));

                cap = (IAudioCaptureClient)client.GetService(ref CoreAudio.IID_IAudioCaptureClient);
                int capacity = checked((int)client.GetBufferSize());
                var resampler = fmt.SampleRate != SampleTimeline.SampleRate ? new SincResampler(fmt.SampleRate, SampleTimeline.SampleRate, capacity) : null;
                var raw = new byte[checked(capacity * fmt.BlockAlign)];
                var stereo = new float[checked(capacity * 2)];
                // a surround endpoint is folded to stereo (microphones keep their first two channels: calibration)
                var mixer = loopback ? LoopbackStereoMixer.TryCreate(fmt.ChannelMask, fmt.Channels, fmt.SampleRate) : null;
                var surround = mixer == null ? null : new float[checked(capacity * fmt.Channels)];
                var out48 = resampler == null ? null : new float[checked(resampler.MaxOutput(capacity) * 2)];

                mmcss = Mmcss.Join();
                stage = L.T("wasapi.st.start");
                client.Start();
                Started?.Invoke();
                stage = L.T("wasapi.st.capture");
                while (!stop)
                {
                    Thread.Sleep(5);
                    while (!stop && cap.GetNextPacketSize() > 0)
                    {
                        int hr = cap.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out ulong qpc);
                        if (hr == AudclntSBufferEmpty) break;
                        if (hr < 0) Marshal.ThrowExceptionForHR(hr);

                        int n = (int)frames;
                        bool silent = (flags & CoreAudio.BufferFlagsSilent) != 0;
                        if (silent) Array.Clear(stereo, 0, n * 2);
                        else
                        {
                            int bytes = n * fmt.BlockAlign;
                            Marshal.Copy(data, raw, 0, bytes);
                        }
                        cap.ReleaseBuffer(frames);
                        if (n == 0) continue;
                        if (mixer != null)
                        {
                            if (silent) Array.Clear(surround, 0, n * fmt.Channels);
                            else ToFloats(raw, n, fmt, surround);
                            mixer.Process(surround, n, stereo);      // silence too: the overload gain recovers in it
                        }
                        else if (!silent) ToStereo(raw, n, fmt, stereo);

                        long hostNs = qpc != 0 && (flags & CoreAudio.BufferFlagsTimestampError) == 0
                            ? (long)qpc * 100   // 100 ns units of the same QPC that StopwatchClock reads
                            : StopwatchClock.Instance.NowNs - n * 1_000_000_000L / fmt.SampleRate;
                        var cf = CaptureFlags.None;
                        if ((flags & CoreAudio.BufferFlagsDataDiscontinuity) != 0) cf |= CaptureFlags.Discontinuity;
                        if (silent) cf |= CaptureFlags.Silent;

                        if (resampler == null) Data?.Invoke(stereo, n, hostNs, cf);
                        else
                        {
                            int m = resampler.Process(stereo, n, out48);
                            // the resampler's output trails its input by half a kernel
                            Data?.Invoke(out48, m, hostNs - resampler.DelayInputFrames * 1_000_000_000L / fmt.SampleRate, cf);
                        }
                    }
                    // the queue is drained: only now may the source treat missing time as silence
                    if (!stop) Data?.Invoke(stereo, 0, StopwatchClock.Instance.NowNs, CaptureFlags.Idle);
                }
                client.Stop();
            }
            catch (Exception ex)
            {
                if (!stop) WasapiError.Raise(Failed, WasapiError.Describe(ex, "capture", stage));
            }
            finally
            {
                Mmcss.Leave(mmcss);
                CoreAudio.Release(cap);
                CoreAudio.Release(client);
                CoreAudio.Release(dev);
                CoreAudio.Release(en);
            }
        }

        /// <summary>Takes the first two channels (mono is duplicated).</summary>
        static void ToStereo(byte[] raw, int frames, WaveFormatInfo fmt, float[] dst)
        {
            int ch = fmt.Channels, bps = fmt.Bits / 8;
            int right = ch > 1 ? 1 : 0;
            for (int i = 0; i < frames; i++)
            {
                int o = i * fmt.BlockAlign;
                dst[2 * i] = Sample(raw, o, fmt, bps);
                dst[2 * i + 1] = Sample(raw, o + right * bps, fmt, bps);
            }
        }

        static void ToFloats(byte[] raw, int frames, WaveFormatInfo fmt, float[] dst)
        {
            int ch = fmt.Channels, bps = fmt.Bits / 8;
            for (int i = 0; i < frames; i++)
                for (int c = 0; c < ch; c++)
                    dst[i * ch + c] = Sample(raw, i * fmt.BlockAlign + c * bps, fmt, bps);
        }

        static float Sample(byte[] b, int o, WaveFormatInfo fmt, int bps)
        {
            if (fmt.IsFloat) return BitConverter.ToSingle(b, o);
            switch (bps)
            {
                case 2: return BitConverter.ToInt16(b, o) / 32768f;
                case 3: return ((b[o] << 8) | (b[o + 1] << 16) | (b[o + 2] << 24)) / 2147483648f;
                default: return BitConverter.ToInt32(b, o) / 2147483648f;
            }
        }

        public void Dispose()
        {
            stop = true;
            thread?.Join(1000);
        }
    }
}
