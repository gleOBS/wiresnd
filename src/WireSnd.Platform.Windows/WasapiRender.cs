using System;
using System.Globalization;
using WireSnd.Core.Localization;
using System.Runtime.InteropServices;
using System.Threading;
using WireSnd.Core.Audio;
using WireSnd.Core.Dsp;
using WireSnd.Platform.Windows.Interop;

namespace WireSnd.Platform.Windows
{
    /// <summary>A failure of a WASAPI device with the HRESULT and a plain-language reason in the message.</summary>
    public sealed class AudioDeviceException : Exception
    {
        public AudioDeviceException(string message, int hresult, Exception inner) : base(message, inner) { HResult = hresult; }
    }

    internal static class WasapiError
    {
        /// <summary>Plain-language reason for an HRESULT; null if the code is not known.</summary>
        public static string Decode(int hr)
        {
            switch ((uint)hr)
            {
                case 0x88890001: return L.T("wasapi.hr.88890001");
                case 0x88890002: return L.T("wasapi.hr.88890002");
                case 0x88890003: return L.T("wasapi.hr.88890003");
                case 0x88890004: return L.T("wasapi.hr.88890004");
                case 0x88890005: return L.T("wasapi.hr.88890005");
                case 0x88890006: return L.T("wasapi.hr.88890006");
                case 0x88890008: return L.T("wasapi.hr.88890008");
                case 0x88890009: return L.T("wasapi.hr.88890009");
                case 0x8889000A: return L.T("wasapi.hr.8889000a");
                case 0x8889000E: return L.T("wasapi.hr.8889000e");
                case 0x8889000F: return L.T("wasapi.hr.8889000f");
                case 0x88890010: return L.T("wasapi.hr.88890010");
                case 0x88890011: return L.T("wasapi.hr.88890011");
                case 0x88890012: return L.T("wasapi.hr.88890012");
                case 0x88890017: return L.T("wasapi.hr.88890017");
                case 0x80070490: return L.T("wasapi.hr.80070490");
                case 0x80070005: return L.T("wasapi.hr.80070005");
                case 0x80070057: return L.T("wasapi.hr.80070057");
                case 0x80070032: return L.T("wasapi.hr.80070032");
                case 0x8007001F: return L.T("wasapi.hr.8007001f");
                case 0x80004001: return L.T("wasapi.hr.80004001");
                case 0x80004002: return L.T("wasapi.hr.80004002");
                case 0x80004005: return L.T("wasapi.hr.80004005");
                case 0x8007000E: return L.T("wasapi.hr.8007000e");
                case 0x800706BA:
                case 0x800706BE: return L.T("wasapi.hr.800706be");
                default: return null;
            }
        }

        /// <summary>The exception that goes to <c>Failed</c>: what was being done, why, and the HRESULT.</summary>
        public static Exception Describe(Exception ex, string what, string stage)
        {
            if (ex is AudioDeviceException) return ex;
            bool com = ex is System.Runtime.InteropServices.COMException || ex is InvalidCastException;
            int hr = com ? ex.HResult : 0;
            string reason = com ? Decode(hr) : null;
            if (reason == null) reason = com ? L.T("wasapi.unknownReason", ex.Message) : ex.Message;
            string text = stage + ": " + reason + (com ? " (0x" + ((uint)hr).ToString("X8", CultureInfo.InvariantCulture) + ")" : "");
            return new AudioDeviceException(text, hr, ex);
        }

        /// <summary>Raises the event so that a throwing handler cannot kill the WASAPI thread (and so the process).</summary>
        public static void Raise(Action<Exception> handlers, Exception ex)
        {
            if (handlers == null) return;
            foreach (Delegate d in handlers.GetInvocationList())
            {
                try { ((Action<Exception>)d)(ex); }
                catch (Exception) { }
            }
        }

        public static bool DeviceGone(int hr) => (uint)hr == 0x88890004 || (uint)hr == 0x80070490;
    }
    /// <summary>
    /// Shared-mode event-driven WASAPI output with a 10 ms buffer. For every callback the time at which the first
    /// written frame reaches the DAC is derived from IAudioClock::GetPosition (position + QPC of that position).
    /// Asks Windows for 48 kHz stereo float; if the driver refuses, opens the mix format and converts itself.
    /// </summary>
    public sealed class WasapiRender : IAudioOutput
    {
        const long BufferHns = 100_000;   // 10 ms
        const int Rate48 = 48000;
        const int Chunk48 = 240;

        readonly string deviceId;
        Thread thread;
        volatile bool stop;
        IRenderSource source;

        public event Action<Exception> Failed;
        public string DeviceId => deviceId;
        public string FormatDescription { get; private set; }
        public int BufferFrames { get; private set; }

        /// <param name="deviceId">null = default output device</param>
        public WasapiRender(string deviceId)
        {
            this.deviceId = deviceId;
        }

        public void Start(IRenderSource source)
        {
            this.source = source;
            thread = new Thread(Run) { IsBackground = true, Name = "WASAPI render", Priority = ThreadPriority.Highest };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        void Run()
        {
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            IAudioClient client = null;
            IAudioRenderClient render = null;
            IAudioClock clock = null;
            IntPtr mmcss = IntPtr.Zero;
            var ev = new AutoResetEvent(false);
            string stage = L.T("wasapi.st.find");
            try
            {
                en = CoreAudio.CreateEnumerator();
                dev = WasapiDevices.Open(en, deviceId);
                stage = L.T("wasapi.st.open");
                client = Activate(dev);
                stage = L.T("wasapi.st.init");

                WaveFormatInfo devFmt;
                bool direct;
                IntPtr want = WaveFormatInfo.AllocFloat(Rate48, 2);
                try
                {
                    client.Initialize(0, CoreAudio.StreamFlagsEventCallback | CoreAudio.StreamFlagsAutoConvertPcm | CoreAudio.StreamFlagsSrcDefaultQuality,
                        BufferHns, 0, want, IntPtr.Zero);
                    devFmt = WaveFormatInfo.Read(want);
                    direct = true;
                }
                catch (COMException cex) when (!WasapiError.DeviceGone(cex.HResult))
                {
                    // a failed Initialize leaves the client unusable; take a fresh one with the mix format
                    CoreAudio.Release(client);
                    client = Activate(dev);
                    IntPtr mix = client.GetMixFormat();
                    try
                    {
                        devFmt = WaveFormatInfo.Read(mix);
                        if (!devFmt.IsFloat || devFmt.Bits != 32) throw new NotSupportedException(L.T("wasapi.outFmtUnsupported", devFmt));
                        client.Initialize(0, CoreAudio.StreamFlagsEventCallback, BufferHns, 0, mix, IntPtr.Zero);
                    }
                    finally { Marshal.FreeCoTaskMem(mix); }
                    direct = devFmt.SampleRate == Rate48 && devFmt.Channels == 2;
                }
                finally { Marshal.FreeHGlobal(want); }
                FormatDescription = direct ? devFmt.ToString() : L.T("wasapi.ownConversion", devFmt);

                client.SetEventHandle(ev.SafeWaitHandle.DangerousGetHandle());
                int bufferFrames = (int)client.GetBufferSize();
                BufferFrames = bufferFrames;
                render = (IAudioRenderClient)client.GetService(ref CoreAudio.IID_IAudioRenderClient);
                clock = (IAudioClock)client.GetService(ref CoreAudio.IID_IAudioClock);
                double freq = clock.GetFrequency();
                int streamRate = devFmt.SampleRate;
                int devCh = devFmt.Channels;

                var buf48 = new float[(bufferFrames + Chunk48) * 2 * 2];
                var resampler = direct ? null : new SincResampler(Rate48, streamRate, Chunk48);
                var scratch = direct ? null : new float[resampler.MaxOutput(Chunk48) * 2];
                // Before the final conversion there are fewer than bufferFrames waiting, then at most one chunk more.
                var fifo = direct ? null : new float[checked(bufferFrames * 2 + scratch.Length)];
                int fifoFrames = 0;
                var outDev = direct ? null : new float[checked(bufferFrames * devCh)];

                // pre-roll silence so the first callback has something to replace
                render.GetBuffer((uint)bufferFrames);
                render.ReleaseBuffer((uint)bufferFrames, CoreAudio.BufferFlagsSilent);
                long written = bufferFrames;

                mmcss = Mmcss.Join();
                stage = L.T("wasapi.st.start");
                client.Start();
                stage = L.T("wasapi.st.play");
                while (!stop)
                {
                    if (!ev.WaitOne(200))
                    {
                        // a lost device may stop signalling: asking for the padding reports it
                        if (!stop) client.GetCurrentPadding();
                        continue;
                    }
                    int avail = bufferFrames - (int)client.GetCurrentPadding();
                    if (avail <= 0) continue;

                    clock.GetPosition(out ulong pos, out ulong qpc);
                    double posFrames = (double)pos * streamRate / freq;
                    long playNs = (long)(qpc * 100.0 + (written - posFrames) * 1e9 / streamRate);

                    IntPtr p = render.GetBuffer((uint)avail);
                    if (direct)
                    {
                        source.Render(buf48, avail, playNs);
                        Marshal.Copy(buf48, 0, p, avail * 2);
                    }
                    else
                    {
                        while (fifoFrames < avail)
                        {
                            // what is rendered now leaves the resampler half a kernel later
                            long chunkNs = playNs + (long)(fifoFrames * 1e9 / streamRate) + resampler.DelayInputFrames * 1_000_000_000L / Rate48;
                            source.Render(buf48, Chunk48, chunkNs);
                            int m = resampler.Process(buf48, Chunk48, scratch);
                            Array.Copy(scratch, 0, fifo, fifoFrames * 2, m * 2);
                            fifoFrames += m;
                        }
                        Array.Clear(outDev, 0, avail * devCh);
                        for (int i = 0; i < avail; i++)
                        {
                            outDev[i * devCh] = fifo[2 * i];
                            if (devCh > 1) outDev[i * devCh + 1] = fifo[2 * i + 1];
                        }
                        fifoFrames -= avail;
                        Array.Copy(fifo, avail * 2, fifo, 0, fifoFrames * 2);
                        Marshal.Copy(outDev, 0, p, avail * devCh);
                    }
                    render.ReleaseBuffer((uint)avail, 0);
                    written += avail;
                }
                client.Stop();
            }
            catch (Exception ex)
            {
                if (!stop) WasapiError.Raise(Failed, WasapiError.Describe(ex, "output", stage));
            }
            finally
            {
                Mmcss.Leave(mmcss);
                CoreAudio.Release(clock);
                CoreAudio.Release(render);
                CoreAudio.Release(client);
                CoreAudio.Release(dev);
                CoreAudio.Release(en);
                ev.Dispose();
            }
        }


        static IAudioClient Activate(IMMDevice dev) =>
            (IAudioClient)dev.Activate(ref CoreAudio.IID_IAudioClient, CoreAudio.ClsctxAll, IntPtr.Zero);

        public void Dispose()
        {
            stop = true;
            thread?.Join(1000);
        }
    }
}
