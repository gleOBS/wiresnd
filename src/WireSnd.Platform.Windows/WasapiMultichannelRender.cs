// Not verified on a device: written and compiled in a Linux container.
using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using WireSnd.Core.Clock;
using WireSnd.Core.HomeCinema;
using WireSnd.Core.Localization;
using WireSnd.Platform.Windows.Interop;

namespace WireSnd.Platform.Windows.Interop
{
    /// <summary>IAudioClient3 (Windows 10+): the whole vtable, IAudioClient and IAudioClient2 methods first.</summary>
    [ComImport, Guid("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient3
    {
        // IAudioClient
        void Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr audioSessionGuid);
        uint GetBufferSize();
        long GetStreamLatency();
        uint GetCurrentPadding();
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);
        IntPtr GetMixFormat();
        void GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr eventHandle);
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object GetService(ref Guid iid);
        // IAudioClient2
        void IsOffloadCapable(int category, out int offloadCapable);
        void SetClientProperties(IntPtr properties);
        void GetBufferSizeLimits(IntPtr format, int eventDriven, out long minBufferDuration, out long maxBufferDuration);
        // IAudioClient3
        void GetSharedModeEnginePeriod(IntPtr format, out uint defaultPeriodInFrames, out uint fundamentalPeriodInFrames,
            out uint minPeriodInFrames, out uint maxPeriodInFrames);
        void GetCurrentSharedModeEnginePeriod(out IntPtr format, out uint currentPeriodInFrames);
        void InitializeSharedAudioStream(uint streamFlags, uint periodInFrames, IntPtr format, IntPtr audioSessionGuid);
    }

    static class AudioClient3Interop
    {
        public static Guid IID_IAudioClient3 = new Guid("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42");
    }
}

namespace WireSnd.Platform.Windows
{
    /// <summary>
    /// Multichannel event-driven WASAPI output in the device's own mix format (WAVEFORMATEXTENSIBLE), for the home
    /// cinema path. Shared mode by default: IAudioClient3 low-latency stream at the engine's minimum period where
    /// Windows offers it, otherwise IAudioClient::Initialize with a 10 ms buffer. With <c>exclusive</c> it first tries
    /// exclusive mode (mix format, then 32/24/16-bit PCM at the same rate, channels and mask) and falls back to shared
    /// without raising <see cref="Failed"/>; <see cref="ModeDescription"/> says what was opened and why.
    /// The source always renders float in the device's channel count and order; conversion to the device sample
    /// format (float32, or PCM 16 with TPDF dither, 24, 32) happens here.
    /// </summary>
    public sealed class WasapiMultichannelRender : IMultichannelOutput
    {
        const long SharedBufferHns = 100_000;   // 10 ms
        const int ShareShared = 0, ShareExclusive = 1;
        const uint E_NOINTERFACE = 0x80004002;
        const uint AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED = 0x88890019;
        const int StartTimeoutMs = 5000;

        enum SampleKind { Float32, Pcm16, Pcm24, Pcm32 }

        readonly string deviceId;
        readonly bool tryExclusive;
        readonly AutoResetEvent bufferEvent = new AutoResetEvent(false);
        readonly ManualResetEventSlim ready = new ManualResetEventSlim(false);
        Thread thread;
        Exception startupFailure;
        volatile bool stop;
        bool disposed;
        IMultichannelRenderSource source;
        uint rng = 0x9E3779B9;

        public event Action<Exception> Failed;
        public string DeviceId => deviceId;
        public int Channels { get; private set; }
        public int SampleRate { get; private set; }
        public uint ChannelMask { get; private set; }
        public double ReportedLatencyMs { get; private set; }
        /// <summary>Known after Start: mode, sample format and period, and why exclusive mode was not used if asked for.</summary>
        public string ModeDescription { get; private set; }
        public bool IsExclusive { get; private set; }
        public int BufferFrames { get; private set; }

        /// <param name="deviceId">null = default output device</param>
        /// <param name="exclusive">try exclusive mode first; shared mode is the fallback</param>
        public WasapiMultichannelRender(string deviceId, bool exclusive = false)
        {
            this.deviceId = deviceId;
            tryExclusive = exclusive;
        }

        /// <summary>Waits for the client to start on its MTA thread. Startup failures are thrown
        /// to the caller. Later failures are reported through <see cref="Failed"/>.</summary>
        public void Start(IMultichannelRenderSource source)
        {
#if NET6_0_OR_GREATER
            ArgumentNullException.ThrowIfNull(source);
#else
            if (source == null) throw new ArgumentNullException(nameof(source));
#endif
            if (disposed) throw new ObjectDisposedException(nameof(WasapiMultichannelRender));
            if (thread != null) throw new InvalidOperationException();
            this.source = source;
            thread = new Thread(Run) { IsBackground = true, Name = "WASAPI multichannel render", Priority = ThreadPriority.Highest };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
            if (!ready.Wait(StartTimeoutMs)) throw new TimeoutException("WASAPI output startup timed out");
            if (startupFailure != null) throw startupFailure;
        }

        sealed class Opened
        {
            public IAudioClient Client;
            public ExtensibleFormat Format;
            public bool Exclusive;
            public string Mode;
        }

        void Run()
        {
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            IAudioClient client = null;
            IAudioRenderClient render = null;
            IntPtr mmcss = IntPtr.Zero;
            string stage = L.T("wasapi.st.find");
            try
            {
                en = CoreAudio.CreateEnumerator();
                dev = WasapiDevices.Open(en, deviceId);
                stage = L.T("wasapi.st.init");

                string exclusiveRefusal = null;
                Opened o = tryExclusive ? OpenExclusive(dev, out exclusiveRefusal) : null;
                if (o == null) o = OpenShared(dev);
                client = o.Client;
                var fmt = o.Format;
                SampleKind kind = KindOf(fmt);

                client.SetEventHandle(bufferEvent.SafeWaitHandle.DangerousGetHandle());
                int bufferFrames = (int)client.GetBufferSize();
                long latencyHns = client.GetStreamLatency();
                render = (IAudioRenderClient)client.GetService(ref CoreAudio.IID_IAudioRenderClient);

                int ch = fmt.Channels, rate = fmt.SampleRate;
                Channels = ch;
                source.Prepare(rate);
                ChannelMask = fmt.ChannelMask;
                ReportedLatencyMs = latencyHns / 10_000.0;
                BufferFrames = bufferFrames;
                IsExclusive = o.Exclusive;
                ModeDescription = o.Mode + ", " + fmt + ", buffer " + bufferFrames + " frames"
                    + (tryExclusive && !o.Exclusive ? "; exclusive mode not used: " + exclusiveRefusal : "");

                var fbuf = new float[bufferFrames * ch];
                short[] s16 = kind == SampleKind.Pcm16 ? new short[bufferFrames * ch] : null;
                int[] s32 = kind == SampleKind.Pcm32 ? new int[bufferFrames * ch] : null;
                byte[] s24 = kind == SampleKind.Pcm24 ? new byte[bufferFrames * ch * 3] : null;
                int mask32 = fmt.ValidBits >= 8 && fmt.ValidBits < 32 ? ~((1 << (32 - fmt.ValidBits)) - 1) : -1;

                // pre-roll silence so the first callback has something queued in front of it
                render.GetBuffer((uint)bufferFrames);
                render.ReleaseBuffer((uint)bufferFrames, CoreAudio.BufferFlagsSilent);

                mmcss = Mmcss.Join();
                stage = L.T("wasapi.st.start");
                client.Start();
                SampleRate = rate;
                stage = L.T("wasapi.st.play");
                ready.Set();

                long latencyNs = latencyHns * 100;
                while (!stop)
                {
                    if (!bufferEvent.WaitOne(200))
                    {
                        // no event: a lost device usually shows up as an error from GetCurrentPadding
                        if (!stop) client.GetCurrentPadding();
                        continue;
                    }
                    if (stop) break;

                    // exclusive event mode: the whole buffer is ours on every event, the other one is playing
                    int queued = o.Exclusive ? bufferFrames : (int)client.GetCurrentPadding();
                    int avail = o.Exclusive ? bufferFrames : bufferFrames - queued;
                    if (avail <= 0) continue;

                    long playNs = StopwatchClock.Instance.NowNs + queued * 1_000_000_000L / rate + latencyNs;
                    int n = avail * ch;
                    source.Render(fbuf, avail, ch, playNs);

                    IntPtr p = render.GetBuffer((uint)avail);
                    switch (kind)
                    {
                        case SampleKind.Float32:
                            Marshal.Copy(fbuf, 0, p, n);
                            break;
                        case SampleKind.Pcm16:
                            for (int i = 0; i < n; i++) s16[i] = ToPcm16Dithered(fbuf[i]);
                            Marshal.Copy(s16, 0, p, n);
                            break;
                        case SampleKind.Pcm24:
                            for (int i = 0, b = 0; i < n; i++, b += 3)
                            {
                                int v = (int)Math.Round(Clamp(fbuf[i]) * 8388607.0);
                                s24[b] = (byte)v;
                                s24[b + 1] = (byte)(v >> 8);
                                s24[b + 2] = (byte)(v >> 16);
                            }
                            Marshal.Copy(s24, 0, p, n * 3);
                            break;
                        case SampleKind.Pcm32:
                            for (int i = 0; i < n; i++)
                            {
                                double v = Math.Round(Clamp(fbuf[i]) * 2147483647.0);
                                s32[i] = (v >= 2147483647.0 ? int.MaxValue : (int)v) & mask32;
                            }
                            Marshal.Copy(s32, 0, p, n);
                            break;
                    }
                    render.ReleaseBuffer((uint)avail, 0);
                }
                client.Stop();
            }
            catch (Exception ex)
            {
                if (!stop)
                {
                    var failure = WasapiError.Describe(ex, "output", stage);
                    if (!ready.IsSet) startupFailure = failure;
                    else WasapiError.Raise(Failed, failure);
                }
            }
            finally
            {
                ready.Set();
                Mmcss.Leave(mmcss);
                CoreAudio.Release(render);
                CoreAudio.Release(client);
                CoreAudio.Release(dev);
                CoreAudio.Release(en);
            }
        }

        static SampleKind KindOf(ExtensibleFormat f)
        {
            if (f.IsFloat && f.ContainerBits == 32) return SampleKind.Float32;
            if (f.IsPcm && f.ContainerBits == 16) return SampleKind.Pcm16;
            if (f.IsPcm && f.ContainerBits == 24) return SampleKind.Pcm24;
            if (f.IsPcm && f.ContainerBits == 32) return SampleKind.Pcm32;
            throw new NotSupportedException(L.T("wasapi.outFmtUnsupported", f));
        }

        /// <summary>Shared mode in the mix format: IAudioClient3 at the minimum engine period, else a 10 ms buffer.</summary>
        static Opened OpenShared(IMMDevice dev)
        {
            object o3 = null;
            try
            {
                o3 = dev.Activate(ref AudioClient3Interop.IID_IAudioClient3, CoreAudio.ClsctxAll, IntPtr.Zero);
                var c3 = (IAudioClient3)o3;
                IntPtr mix = c3.GetMixFormat();
                try
                {
                    var f = ExtensibleFormat.Read(mix);
                    KindOf(f);
                    c3.GetSharedModeEnginePeriod(mix, out uint defFrames, out _, out uint minFrames, out _);
                    uint period = minFrames > 0 ? minFrames : defFrames;
                    c3.InitializeSharedAudioStream(CoreAudio.StreamFlagsEventCallback, period, mix, IntPtr.Zero);
                    var client = (IAudioClient)o3;
                    o3 = null;
                    return new Opened
                    {
                        Client = client, Format = f, Exclusive = false,
                        Mode = "shared, low-latency period " + period + " frames (" + (period * 1000.0 / f.SampleRate).ToString("0.##", CultureInfo.InvariantCulture) + " ms)",
                    };
                }
                finally { Marshal.FreeCoTaskMem(mix); }
            }
            catch (Exception ex) when (Recoverable(ex))
            {
                // older Windows (E_NOINTERFACE), periodicity locked by another stream, driver refusal: plain Initialize
            }
            finally { CoreAudio.Release(o3); }

            IAudioClient c = Activate(dev);
            try
            {
                IntPtr mix = c.GetMixFormat();
                try
                {
                    var f = ExtensibleFormat.Read(mix);
                    KindOf(f);
                    c.Initialize(ShareShared, CoreAudio.StreamFlagsEventCallback, SharedBufferHns, 0, mix, IntPtr.Zero);
                    return new Opened { Client = c, Format = f, Exclusive = false, Mode = "shared, 10 ms buffer requested" };
                }
                finally { Marshal.FreeCoTaskMem(mix); }
            }
            catch
            {
                CoreAudio.Release(c);
                throw;
            }
        }

        /// <summary>Exclusive mode at the device's default period; null (with the reason) if no candidate format opens.</summary>
        static Opened OpenExclusive(IMMDevice dev, out string refusal)
        {
            refusal = null;
            IAudioClient c = Activate(dev);
            ExtensibleFormat mix;
            long period;
            try
            {
                IntPtr pm = c.GetMixFormat();
                try { mix = ExtensibleFormat.Read(pm); }
                finally { Marshal.FreeCoTaskMem(pm); }
                c.GetDevicePeriod(out period, out _);
            }
            catch (Exception ex) when (Recoverable(ex))
            {
                CoreAudio.Release(c);
                refusal = Reason(ex);
                return null;
            }

            catch
            {
                CoreAudio.Release(c);
                throw;
            }

            var candidates = new[]
            {
                new[] { mix.ContainerBits, mix.ValidBits, mix.IsFloat ? 1 : 0 },
                new[] { 32, 24, 0 },
                new[] { 24, 24, 0 },
                new[] { 16, 16, 0 },
            };
            foreach (var k in candidates)
            {
                var f = new ExtensibleFormat
                {
                    Channels = mix.Channels, SampleRate = mix.SampleRate, ContainerBits = k[0], ValidBits = k[1],
                    ChannelMask = mix.ChannelMask, IsFloat = k[2] == 1, IsPcm = k[2] == 0,
                    BlockAlign = mix.Channels * k[0] / 8,
                };
                IntPtr want = ExtensibleFormat.Alloc(f.SampleRate, f.Channels, f.ContainerBits, f.ValidBits, f.ChannelMask, f.IsFloat);
                try
                {
                    try
                    {
                        c.Initialize(ShareExclusive, CoreAudio.StreamFlagsEventCallback, period, period, want, IntPtr.Zero);
                    }
                    catch (COMException ex) when ((uint)ex.HResult == AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED)
                    {
                        // align the period to the frame count the driver wants, on a fresh client
                        uint frames = c.GetBufferSize();
                        CoreAudio.Release(c);
                        c = null;
                        c = Activate(dev);
                        period = (long)(10_000_000.0 * frames / f.SampleRate + 0.5);
                        c.Initialize(ShareExclusive, CoreAudio.StreamFlagsEventCallback, period, period, want, IntPtr.Zero);
                    }
                    return new Opened
                    {
                        Client = c, Format = f, Exclusive = true,
                        Mode = "exclusive, period " + (period / 10_000.0).ToString("0.##", CultureInfo.InvariantCulture) + " ms",
                    };
                }
                catch (Exception ex) when (Recoverable(ex))
                {
                    refusal = Reason(ex);
                    // a failed Initialize leaves the client unusable
                    CoreAudio.Release(c);
                    c = null;
                    try { c = Activate(dev); }
                    catch (Exception ex2) when (Recoverable(ex2)) { refusal = Reason(ex2); return null; }
                }
                catch
                {
                    CoreAudio.Release(c);
                    throw;
                }
                finally { Marshal.FreeHGlobal(want); }
            }
            CoreAudio.Release(c);
            return null;
        }

        /// <summary>A COM refusal we can fall back from; a lost device is not one.</summary>
        static bool Recoverable(Exception ex) =>
            (WasapiError.FromHResult(ex) && !WasapiError.DeviceGone(ex.HResult))
            || ex is NotSupportedException;

        static string Reason(Exception ex)
        {
            if ((uint)ex.HResult == E_NOINTERFACE) return "interface not available";
            string reason = WasapiError.Decode(ex.HResult) ?? ex.Message;
            return reason + " (0x" + ((uint)ex.HResult).ToString("X8", CultureInfo.InvariantCulture) + ")";
        }

        internal static IAudioClient Activate(IMMDevice dev) =>
            (IAudioClient)dev.Activate(ref CoreAudio.IID_IAudioClient, CoreAudio.ClsctxAll, IntPtr.Zero);

        static float Clamp(float x) => x > 1f ? 1f : x < -1f ? -1f : float.IsNaN(x) ? 0f : x;

        /// <summary>16-bit with TPDF dither (±1 LSB triangular), rounded and clipped.</summary>
        short ToPcm16Dithered(float x)
        {
            double d = Rand() - Rand();
            double v = Math.Floor(Clamp(x) * 32767.0 + d + 0.5);
            return v > 32767 ? (short)32767 : v < -32768 ? (short)-32768 : (short)v;
        }

        /// <summary>Uniform [0, 1) from xorshift32 (render thread only).</summary>
        double Rand()
        {
            uint s = rng;
            s ^= s << 13;
            s ^= s >> 17;
            s ^= s << 5;
            rng = s;
            return s * (1.0 / 4294967296.0);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            stop = true;
            try { bufferEvent.Set(); } catch (ObjectDisposedException) { }
            var t = thread;
            bool finished = t == null || t == Thread.CurrentThread || t.Join(2000);
            // the handles are only freed once the render thread can no longer touch them
            if (finished && t != Thread.CurrentThread)
            {
                bufferEvent.Dispose();
                ready.Dispose();
            }
        }
    }
}
