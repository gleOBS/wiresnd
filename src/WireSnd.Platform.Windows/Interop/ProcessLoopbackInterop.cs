using System;
using WireSnd.Core.Localization;
using System.Runtime.InteropServices;
using System.Threading;

namespace WireSnd.Platform.Windows.Interop
{
    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig] int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    /// <summary>Marker: the completion handler may be called from any thread without marshaling.</summary>
    [ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAgileObject { }

    /// <summary>
    /// Completion handler of ActivateAudioInterfaceAsync. It owns the parameter buffers (the API may read them until it
    /// calls back) and the wait event. If the waiter gave up (timeout), the late callback releases the activated
    /// client and the buffers itself, so a late client cannot occupy the process's single process-loopback slot.
    /// </summary>
    [ClassInterface(ClassInterfaceType.None)]
    sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        readonly object gate = new object();
        readonly ManualResetEvent done = new ManualResetEvent(false);
        IntPtr prm, pv;
        bool completed, abandoned;
        int result = unchecked((int)0x80004005);
        object client;

        public ActivationHandler(IntPtr prm, IntPtr pv) { this.prm = prm; this.pv = pv; }

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            int res;
            object iface = null;
            try
            {
                int hr = operation.GetActivateResult(out int r, out iface);
                res = hr < 0 ? hr : r;
                if (res < 0) { ProcessLoopbackInterop.Free(iface); iface = null; }
            }
            catch (Exception ex) { res = ex.HResult != 0 ? ex.HResult : unchecked((int)0x80004005); iface = null; }
            lock (gate)
            {
                completed = true;
                if (abandoned)
                {
                    ProcessLoopbackInterop.Free(iface);   // nobody waits for it any more
                    ReleaseBuffers();
                    done.Close();
                }
                else { result = res; client = iface; done.Set(); }
            }
            return 0;
        }

        /// <summary>Waits for the callback. On timeout the handler takes over the buffers and the event.</summary>
        public IAudioClient Wait(int timeoutMs)
        {
            bool ok = done.WaitOne(timeoutMs);
            lock (gate)
            {
                if (!completed)
                {
                    abandoned = true;
                    throw new TimeoutException(L.T("wasapi.actTimeout", timeoutMs));
                }
                var c = client; client = null;
                ReleaseBuffers();
                done.Close();
                if (result < 0) Marshal.ThrowExceptionForHR(result);
                return (IAudioClient)c;
            }
        }

        /// <summary>The call itself failed: no callback will come.</summary>
        public void Cancel() { lock (gate) { ReleaseBuffers(); done.Close(); } }

        void ReleaseBuffers()
        {
            if (pv != IntPtr.Zero) Marshal.FreeHGlobal(pv);
            if (prm != IntPtr.Zero) Marshal.FreeHGlobal(prm);
            pv = prm = IntPtr.Zero;
        }
    }

    /// <summary>Process-loopback activation of IAudioClient (Windows 10 2004+, mmdevapi.dll).</summary>
    static class ProcessLoopbackInterop
    {
        const string VirtualDevicePath = "VAD\\Process_Loopback";
        const int ActivationTypeProcessLoopback = 1;
        const ushort VtBlob = 65;

        public const int ModeInclude = 0;
        public const int ModeExclude = 1;

        [DllImport("mmdevapi.dll", PreserveSig = true)]
        static extern int ActivateAudioInterfaceAsync(
            [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
            ref Guid riid,
            IntPtr activationParams,
            IActivateAudioInterfaceCompletionHandler handler,
            out IActivateAudioInterfaceAsyncOperation operation);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibraryW(string name);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        static extern IntPtr GetProcAddress(IntPtr module, string name);

        [DllImport("ntdll.dll")]
        static extern int RtlGetVersion(ref OsVersionInfo info);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct OsVersionInfo
        {
            public int Size, Major, Minor, Build, Platform;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Csd;
        }

        /// <summary>The real Windows build number (not subject to manifest-based version lies); 0 if unknown.</summary>
        public static int WindowsBuild()
        {
            try
            {
                var info = new OsVersionInfo { Size = Marshal.SizeOf(typeof(OsVersionInfo)) };
                return RtlGetVersion(ref info) == 0 && info.Major >= 10 ? info.Build : 0;
            }
            catch (Exception) { return 0; }
        }

        /// <summary>
        /// Releases every reference of the RCW. A process-loopback client must be gone completely before the next
        /// one is initialised in this process (otherwise Initialize fails with E_UNEXPECTED).
        /// </summary>
        public static void Free(object o)
        {
            try { if (o != null && Marshal.IsComObject(o)) Marshal.FinalReleaseComObject(o); }
            catch (InvalidComObjectException) { }   // the shared RCW was already released through its other interface
        }

        public static bool ApiPresent()
        {
            try
            {
                IntPtr m = LoadLibraryW("mmdevapi.dll");
                return m != IntPtr.Zero && GetProcAddress(m, "ActivateAudioInterfaceAsync") != IntPtr.Zero;
            }
            catch (Exception) { return false; }
        }

        /// <summary>Activates an IAudioClient that captures everything except (or only) the process tree of <paramref name="pid"/>.</summary>
        public static IAudioClient Activate(uint pid, int mode, int timeoutMs)
        {
            IntPtr prm = Marshal.AllocHGlobal(12);
            IntPtr pv = Marshal.AllocHGlobal(24);
            Marshal.WriteInt32(prm, 0, ActivationTypeProcessLoopback);
            Marshal.WriteInt32(prm, 4, unchecked((int)pid));
            Marshal.WriteInt32(prm, 8, mode);
            for (int i = 0; i < 24; i += 4) Marshal.WriteInt32(pv, i, 0);
            Marshal.WriteInt16(pv, 0, unchecked((short)VtBlob));
            Marshal.WriteInt32(pv, 8, 12);                          // cbSize
            Marshal.WriteIntPtr(pv, 8 + IntPtr.Size, prm);          // pBlob (pointer-aligned)

            // from here the handler owns both buffers
            var handler = new ActivationHandler(prm, pv);
            Guid iid = CoreAudio.IID_IAudioClient;
            int hr;
            IActivateAudioInterfaceAsyncOperation op;
            try { hr = ActivateAudioInterfaceAsync(VirtualDevicePath, ref iid, pv, handler, out op); }
            catch (Exception) { handler.Cancel(); throw; }
            if (hr < 0) { handler.Cancel(); Marshal.ThrowExceptionForHR(hr); }
            try { return handler.Wait(timeoutMs); }
            finally { Free(op); }
        }
    }
}
