using System;
using WireSnd.Core.Localization;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using WireSnd.Core.Audio;
using WireSnd.Core.Clock;
using WireSnd.Platform.Windows.Interop;

namespace WireSnd.Platform.Windows
{
    /// <summary>
    /// Process loopback (Windows 10 2004+): captures the mix of all audio on the system EXCEPT what this process
    /// (and its child processes) plays. Lets the source PC play the delayed, synchronised copy through the very
    /// device it captures from without feeding it back into the capture. Not tied to a device (no DeviceId).
    /// Same contract as <see cref="WasapiLoopbackCapture"/>: 48 kHz stereo float, hostTimeNs = QPC of the first
    /// frame, Silent/Discontinuity flags, Idle after the queue has been drained.
    /// Differences from WasapiLoopbackCapture: (1) blocks of exact zeros are flagged Silent here (the engine streams
    /// zeros when nothing plays and does not flag them); (2) HostTimeOffsetNs is applied to data blocks only, the Idle
    /// call carries the plain current clock reading (it says "the queue is empty now", not "when it is heard");
    /// (3) the stamps are synthetic (frame counter from the start QPC), not the DAC position; (4) only one client may
    /// live per process: Start throws InvalidOperationException while a previous capture is still stopping.
    /// NOTE: the audio of other programs still sounds directly from the speakers; see docs/process-loopback.md.
    /// </summary>
    public sealed class WasapiProcessLoopbackCapture : IAudioCapture
    {
        /// <summary>First Windows 10 build on which process loopback was observed to work (2004).</summary>
        public const int MinBuild = 19041;

        const int Rate = SampleTimeline.SampleRate;
        const long BufferHns = 1_000_000;   // 100 ms
        const int AudclntSBufferEmpty = 0x08890001;
        const int ActivationTimeoutMs = 5000;

        static readonly bool supported = Detect();
        // Windows allows one process-loopback client per process: 1 while a capture thread (or Probe) holds it
        static int slot;

        readonly uint targetPid;
        readonly bool includeTarget;
        Thread thread;
        volatile bool stop;

        public event CaptureCallback Data;
        public event Action<Exception> Failed;

        /// <summary>
        /// Added to every block's hostTimeNs. Measured on Windows 10 19045: the process-loopback QPC stamps the moment the
        /// block was produced (about 0.5 ms before delivery plus the 10 ms block), whereas WasapiLoopbackCapture stamps
        /// the moment the audio reaches the DAC (about 18 ms after delivery). Set this to the output latency
        /// (about +18 ms) if the stamps must mean "when it is heard"; default 0.
        /// </summary>
        public long HostTimeOffsetNs { get; set; }

        /// <summary>Not tied to a device: always null.</summary>
        public string DeviceId => null;
        public string FormatDescription { get; private set; }

        /// <summary>
        /// True if the OS has the API (Windows 10 build 19041 or newer). Never throws; touches no missing API
        /// (Windows 7/8 have no mmdevapi activation entry point, and nothing here is bound until it is called).
        /// </summary>
        public static bool IsSupported => supported;

        static bool Detect()
        {
            try { return ProcessLoopbackInterop.WindowsBuild() >= MinBuild && ProcessLoopbackInterop.ApiPresent(); }
            catch (Exception) { return false; }
        }

        /// <summary>Captures everything except the process tree of the current process.</summary>
        public WasapiProcessLoopbackCapture() : this(CurrentPid(), false) { }

        /// <param name="processId">root of the process tree</param>
        /// <param name="includeOnlyTarget">false: everything except that tree; true: only that tree</param>
        public WasapiProcessLoopbackCapture(int processId, bool includeOnlyTarget)
        {
            targetPid = (uint)processId;
            includeTarget = includeOnlyTarget;
        }

        static int CurrentPid()
        {
            using (var p = Process.GetCurrentProcess()) return p.Id;
        }

        /// <summary>Actually tries to activate and initialise the capture once. null = it works, else the reason.</summary>
        public static string Probe()
        {
            if (!supported) return L.T("wasapi.needWin", MinBuild);
            string result = null;
            var t = new Thread(() =>
            {
                IAudioClient c = null;
                try
                {
                    c = ProcessLoopbackInterop.Activate((uint)CurrentPid(), ProcessLoopbackInterop.ModeExclude, ActivationTimeoutMs);
                    InitClient(c, IntPtr.Zero);
                }
                catch (Exception ex) { result = WasapiError.Describe(ex, "capture", L.T("wasapi.st.check")).Message; }
                finally { ProcessLoopbackInterop.Free(c); Volatile.Write(ref slot, 0); }
            }) { IsBackground = true };
            if (!TryStartWorker(t)) return L.T("wasapi.prevCapture");
            if (!t.Join(ActivationTimeoutMs + 2000)) return L.T("wasapi.checkTimeout");
            return result;
        }

        static void InitClient(IAudioClient client, IntPtr eventHandle)
        {
            // process loopback has no mix format: the client chooses it
            IntPtr fmt = WaveFormatInfo.AllocFloat(Rate, 2);
            try
            {
                uint flags = CoreAudio.StreamFlagsLoopback | CoreAudio.StreamFlagsAutoConvertPcm | CoreAudio.StreamFlagsSrcDefaultQuality;
                if (eventHandle != IntPtr.Zero) flags |= CoreAudio.StreamFlagsEventCallback;
                client.Initialize(0, flags, BufferHns, 0, fmt, IntPtr.Zero);
            }
            finally { Marshal.FreeHGlobal(fmt); }
        }

        static bool TryStartWorker(Thread worker)
        {
            if (Interlocked.CompareExchange(ref slot, 1, 0) != 0) return false;
            try
            {
                worker.SetApartmentState(ApartmentState.MTA);
                worker.Start();
                return true; // the worker now owns the slot
            }
            catch
            {
                Volatile.Write(ref slot, 0);
                throw;
            }
        }

        /// <exception cref="InvalidOperationException">the previous capture of this process has not stopped yet</exception>
        public void Start()
        {
            if (thread != null) throw new InvalidOperationException(L.T("wasapi.alreadyCapturing"));
            var worker = new Thread(Run) { IsBackground = true, Name = "WASAPI process loopback", Priority = ThreadPriority.Highest };
            if (!TryStartWorker(worker)) throw new InvalidOperationException(L.T("wasapi.prevCapture"));
            thread = worker;
        }

        void Run()
        {
            IAudioClient client = null;
            IAudioCaptureClient cap = null;
            IntPtr mmcss = IntPtr.Zero;
            var ev = new AutoResetEvent(false);
            string stage = L.T("wasapi.st.activate");
            try
            {
                client = ProcessLoopbackInterop.Activate(targetPid,
                    includeTarget ? ProcessLoopbackInterop.ModeInclude : ProcessLoopbackInterop.ModeExclude, ActivationTimeoutMs);
                stage = L.T("wasapi.st.init");
                IntPtr evh = ev.SafeWaitHandle.DangerousGetHandle();
                InitClient(client, evh);
                stage = L.T("wasapi.st.handler");
                client.SetEventHandle(evh);
                stage = L.T("wasapi.st.init");
                FormatDescription = L.T("wasapi.procFormat", Rate);

                cap = (IAudioCaptureClient)client.GetService(ref CoreAudio.IID_IAudioCaptureClient);
                // Reserve a full requested buffer before entering MMCSS. Some virtual process
                // clients do not report a buffer size; keep the larger-packet fallback for them.
                int capacity = (int)(Rate * BufferHns / 10_000_000);
                try { capacity = Math.Max(capacity, checked((int)client.GetBufferSize())); }
                catch (NotImplementedException) { }
                catch (COMException e) when (!WasapiError.DeviceGone(e.HResult)) { }
                var stereo = new float[checked(capacity * 2)];

                mmcss = Mmcss.Join();
                stage = L.T("wasapi.st.start");
                client.Start();
                stage = L.T("wasapi.st.capture");
                while (!stop)
                {
                    ev.WaitOne(5);   // the event fires per period; the timeout also paces Idle when nothing is playing
                    while (!stop && cap.GetNextPacketSize() > 0)
                    {
                        int hr = cap.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out ulong qpc);
                        if (hr == AudclntSBufferEmpty) break;
                        if (hr < 0) Marshal.ThrowExceptionForHR(hr);

                        int n = checked((int)frames);
                        if (stereo.Length / 2 < n) stereo = new float[checked(n * 2)];
                        bool silent = (flags & CoreAudio.BufferFlagsSilent) != 0;
                        if (silent) Array.Clear(stereo, 0, n * 2);
                        else if (n > 0) Marshal.Copy(data, stereo, 0, n * 2);
                        cap.ReleaseBuffer(frames);
                        if (n == 0) continue;
                        // with nothing playing the engine delivers a steady stream of exact zeros without the Silent flag
                        if (!silent && AllZero(stereo, n * 2)) silent = true;

                        long hostNs = qpc != 0 && (flags & CoreAudio.BufferFlagsTimestampError) == 0
                            ? (long)qpc * 100 + HostTimeOffsetNs
                            : StopwatchClock.Instance.NowNs - n * 1_000_000_000L / Rate + HostTimeOffsetNs;
                        var cf = CaptureFlags.None;
                        if ((flags & CoreAudio.BufferFlagsDataDiscontinuity) != 0) cf |= CaptureFlags.Discontinuity;
                        if (silent) cf |= CaptureFlags.Silent;
                        Data?.Invoke(stereo, n, hostNs, cf);
                    }
                    if (!stop) Data?.Invoke(stereo, 0, StopwatchClock.Instance.NowNs, CaptureFlags.Idle);
                }
                client.Stop();
            }
            catch (Exception ex)
            {
                if (!stop) WasapiError.Raise(Failed, WasapiError.Describe(ex, "process capture", stage));
            }
            finally
            {
                Mmcss.Leave(mmcss);
                // Every interface is released completely and explicitly (the capture client and the audio client may
                // share one RCW; FinalRelease on an already released one is a no-op here). Only one process-loopback
                // client can live per process, a leaked reference makes the next Initialize fail with E_UNEXPECTED.
                ProcessLoopbackInterop.Free(cap);
                ProcessLoopbackInterop.Free(client);
                ev.Dispose();
                Volatile.Write(ref slot, 0);
            }
        }

        static bool AllZero(float[] f, int count)
        {
            for (int i = 0; i < count; i++) if (f[i] != 0f) return false;
            return true;
        }

        public void Dispose()
        {
            stop = true;
            thread?.Join(3000);   // the slot guard in Start reports a capture that is still stopping
        }
    }
}
