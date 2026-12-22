using System;
using System.Runtime.InteropServices;
using System.Threading;
using WireSnd.Core.Audio;
using WireSnd.Core.Clock;
using WireSnd.Core.HomeCinema;
using WireSnd.Core.Localization;
using WireSnd.Platform.Windows.Interop;

namespace WireSnd.Platform.Windows
{
    /// <summary>
    /// WASAPI loopback of a render endpoint that keeps every channel of its mix format (5.1/7.1 stay 5.1/7.1),
    /// for Home Cinema. The layout comes from the endpoint's channel mask, or is guessed from the channel count
    /// (<see cref="ChannelLayout.MaskReported"/> false). No resampling here: HomeCinemaRuntime converts a rate other than 48 kHz.
    /// Polled every 5 ms like <see cref="WasapiLoopbackCapture"/>. NOT verified on a device yet.
    /// </summary>
    public sealed class WasapiMultichannelLoopbackCapture : IMultichannelCapture
    {
        const long BufferHns = 1_000_000;
        const int AudclntSBufferEmpty = 0x08890001;

        readonly string deviceId;
        Thread thread;
        volatile bool stop;

        public event MultichannelCaptureCallback Data;
        public event Action<Exception> Failed;
        /// <summary>Raised once on the capture thread after the client actually starts.</summary>
        public event Action Started;
        public string DeviceId => deviceId;
        public ChannelLayout Layout { get; }
        public int SampleRate { get; }
        public string FormatDescription { get; }

        /// <summary>Reads the endpoint's mix format at once, so the layout is known before Start.</summary>
        public WasapiMultichannelLoopbackCapture(string renderDeviceId)
        {
            deviceId = renderDeviceId;
            var fmt = ReadMixFormat(renderDeviceId);
            Layout = ChannelLayout.FromMask(fmt.ChannelMask, fmt.Channels);
            SampleRate = fmt.SampleRate;
            FormatDescription = fmt + ", " + Layout;
        }

        /// <summary>The channel count of an endpoint's mix format, to choose between this capture and the stereo one.</summary>
        public static int MixChannels(string renderDeviceId) => ReadMixFormat(renderDeviceId).Channels;

        public static int MixSampleRate(string renderDeviceId) => ReadMixFormat(renderDeviceId).SampleRate;

        public static int OutputFormat(string id, out uint mask)
        {
            var format = ReadMixFormat(id);
            mask = format.ChannelMask;
            return format.Channels;
        }

        static WaveFormatInfo ReadMixFormat(string id)
        {
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            IAudioClient client = null;
            try
            {
                en = CoreAudio.CreateEnumerator();
                dev = WasapiDevices.Open(en, id);
                client = (IAudioClient)dev.Activate(ref CoreAudio.IID_IAudioClient, CoreAudio.ClsctxAll, IntPtr.Zero);
                IntPtr mix = client.GetMixFormat();
                try { return WaveFormatInfo.Read(mix); }
                finally { Marshal.FreeCoTaskMem(mix); }
            }
            finally
            {
                CoreAudio.Release(client);
                CoreAudio.Release(dev);
                CoreAudio.Release(en);
            }
        }

        public void Start()
        {
            thread = new Thread(Run) { IsBackground = true, Name = "WASAPI multichannel loopback", Priority = ThreadPriority.Highest };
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
                    client.Initialize(0, CoreAudio.StreamFlagsLoopback, BufferHns, 0, mix, IntPtr.Zero);
                }
                finally { Marshal.FreeCoTaskMem(mix); }
                if (!fmt.IsFloat && !(fmt.IsPcm && (fmt.Bits == 16 || fmt.Bits == 24 || fmt.Bits == 32)))
                    throw new NotSupportedException(L.T("wasapi.fmtUnsupported", fmt));
                if (fmt.Channels != Layout.Count || fmt.SampleRate != SampleRate ||
                    !Layout.Equals(ChannelLayout.FromMask(fmt.ChannelMask, fmt.Channels)))
                    throw new InvalidOperationException("the format of " + deviceId + " changed since the window read it: " + fmt);

                cap = (IAudioCaptureClient)client.GetService(ref CoreAudio.IID_IAudioCaptureClient);
                int ch = fmt.Channels, bps = fmt.Bits / 8;
                int capacity = checked((int)client.GetBufferSize());
                var raw = new byte[checked(capacity * fmt.BlockAlign)];
                var buf = new float[checked(capacity * ch)];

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
                        if (silent) Array.Clear(buf, 0, n * ch);
                        else
                        {
                            int bytes = n * fmt.BlockAlign;
                            Marshal.Copy(data, raw, 0, bytes);
                        }
                        cap.ReleaseBuffer(frames);
                        if (n == 0) continue;
                        if (!silent)
                            for (int i = 0; i < n; i++)
                                for (int c = 0; c < ch; c++)
                                    buf[i * ch + c] = Sample(raw, i * fmt.BlockAlign + c * bps, fmt, bps);

                        long hostNs = qpc != 0 && (flags & CoreAudio.BufferFlagsTimestampError) == 0
                            ? (long)qpc * 100
                            : StopwatchClock.Instance.NowNs - n * 1_000_000_000L / fmt.SampleRate;
                        var cf = CaptureFlags.None;
                        if ((flags & CoreAudio.BufferFlagsDataDiscontinuity) != 0) cf |= CaptureFlags.Discontinuity;
                        if (silent) cf |= CaptureFlags.Silent;
                        Data?.Invoke(buf, n, ch, hostNs, cf);
                    }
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
