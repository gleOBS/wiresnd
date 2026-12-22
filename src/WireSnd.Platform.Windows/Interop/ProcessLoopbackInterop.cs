using System;
using System.Runtime.InteropServices;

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

    /// <summary>The COM callback retains the result even if the initiating thread stops waiting.</summary>
    [ClassInterface(ClassInterfaceType.None)]
    sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        readonly ActivationResult completion;

        public ActivationHandler(ActivationResult completion) { this.completion = completion; }

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            int result;
            object client = null;
            try
            {
                int hr = operation.GetActivateResult(out int activation, out client);
                result = hr < 0 ? hr : activation;
            }
            catch (Exception ex) { result = ex.HResult < 0 ? ex.HResult : unchecked((int)0x80004005); }
            completion.Complete(result, client);
            return 0;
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

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, BestFitMapping = false, ThrowOnUnmappableChar = true, SetLastError = true)]
        static extern IntPtr GetProcAddress(IntPtr module, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool FreeLibrary(IntPtr module);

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
                var info = new OsVersionInfo { Size = Marshal.SizeOf<OsVersionInfo>() };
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
                if (m == IntPtr.Zero) return false;
                try { return GetProcAddress(m, "ActivateAudioInterfaceAsync") != IntPtr.Zero; }
                finally
                {
                    if (!FreeLibrary(m)) System.Diagnostics.Trace.TraceWarning("FreeLibrary failed for mmdevapi");
                }
            }
            catch (Exception) { return false; }
        }

        /// <summary>Activates an IAudioClient that captures everything except (or only) the process tree of <paramref name="pid"/>.</summary>
        public static IAudioClient Activate(uint pid, int mode, int timeoutMs)
        {
            IntPtr prm = IntPtr.Zero, pv = IntPtr.Zero;
            using (var completion = new ActivationResult(Free, () =>
            {
                if (pv != IntPtr.Zero) Marshal.FreeHGlobal(pv);
                if (prm != IntPtr.Zero) Marshal.FreeHGlobal(prm);
            }))
            {
                prm = Marshal.AllocHGlobal(12);
                pv = Marshal.AllocHGlobal(24);
                Marshal.WriteInt32(prm, 0, ActivationTypeProcessLoopback);
                Marshal.WriteInt32(prm, 4, unchecked((int)pid));
                Marshal.WriteInt32(prm, 8, mode);
                for (int i = 0; i < 24; i += 4) Marshal.WriteInt32(pv, i, 0);
                Marshal.WriteInt16(pv, 0, unchecked((short)VtBlob));
                Marshal.WriteInt32(pv, 8, 12);
                Marshal.WriteIntPtr(pv, 8 + IntPtr.Size, prm);

                var handler = new ActivationHandler(completion);
                Guid iid = CoreAudio.IID_IAudioClient;
                int hr = ActivateAudioInterfaceAsync(VirtualDevicePath, ref iid, pv, handler, out var op);
                try
                {
                    if (hr < 0) Marshal.ThrowExceptionForHR(hr);
                    return completion.Wait<IAudioClient>(timeoutMs);
                }
                finally { Free(op); }
            }
        }
    }
}
