using System;
using System.Globalization;
using System.Runtime.InteropServices;
using WireSnd.Core.Localization;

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

        /// <summary>
        /// A failed COM call: .NET throws some HRESULTs (E_ACCESSDENIED, E_INVALIDARG, E_OUTOFMEMORY, E_NOTIMPL,
        /// E_NOINTERFACE) as ordinary exceptions rather than as COMException.
        /// </summary>
        public static bool FromHResult(Exception ex) =>
            ex is COMException || ex is InvalidCastException || ex is UnauthorizedAccessException ||
            ex is OutOfMemoryException || ex is NotImplementedException || ex.GetType() == typeof(ArgumentException);

        /// <summary>The exception that goes to <c>Failed</c>: what was being done, why, and the HRESULT.</summary>
        public static Exception Describe(Exception ex, string what, string stage)
        {
            if (ex is AudioDeviceException) return ex;
            bool com = FromHResult(ex);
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
}
