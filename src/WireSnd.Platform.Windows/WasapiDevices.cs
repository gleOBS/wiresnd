using System;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using WireSnd.Platform.Windows.Interop;

namespace WireSnd.Platform.Windows
{
    public sealed class AudioDeviceInfo
    {
        public string Id;
        public string Name;
        public bool IsDefault;

        public override string ToString() => IsDefault ? L.T("wasapi.defaultSuffix", Name) : Name;
    }

    public static class WasapiDevices
    {
        /// <summary>Id of the default output device; null if there is none.</summary>
        public static string DefaultRenderId()
        {
            IMMDeviceEnumerator en = null;
            IMMDevice d = null;
            try
            {
                en = CoreAudio.CreateEnumerator();
                d = en.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Multimedia);
                return d.GetId();
            }
            catch (COMException) { return null; }
            finally
            {
                CoreAudio.Release(d);
                CoreAudio.Release(en);
            }
        }

        public static List<AudioDeviceInfo> RenderDevices() => Devices(EDataFlow.Render);

        /// <summary>Microphones and other inputs (for the Home Cinema latency measurement).</summary>
        public static List<AudioDeviceInfo> CaptureDevices() => Devices(EDataFlow.Capture);

        static List<AudioDeviceInfo> Devices(EDataFlow flow)
        {
            var list = new List<AudioDeviceInfo>();
            IMMDeviceEnumerator en = null;
            IMMDeviceCollection col = null;
            try
            {
                en = CoreAudio.CreateEnumerator();
                string defaultId = null;
                try
                {
                    var d = en.GetDefaultAudioEndpoint(flow, ERole.Multimedia);
                    defaultId = d.GetId();
                    CoreAudio.Release(d);
                }
                catch (COMException) { }   // no output devices at all

                col = en.EnumAudioEndpoints(flow, CoreAudio.DeviceStateActive);
                uint n = col.GetCount();
                for (uint i = 0; i < n; i++)
                {
                    var dev = col.Item(i);
                    try
                    {
                        string id = dev.GetId();
                        list.Add(new AudioDeviceInfo { Id = id, Name = FriendlyName(dev) ?? id, IsDefault = id == defaultId });
                    }
                    finally { CoreAudio.Release(dev); }
                }
            }
            finally
            {
                CoreAudio.Release(col);
                CoreAudio.Release(en);
            }
            return list;
        }

        internal static string FriendlyName(IMMDevice dev)
        {
            IPropertyStore store = null;
            try
            {
                store = dev.OpenPropertyStore(0);
                var key = CoreAudio.PKEY_Device_FriendlyName;
                store.GetValue(ref key, out var pv);
                try { return pv.vt == 31 ? Marshal.PtrToStringUni(pv.pointer) : null; }   // VT_LPWSTR
                finally { CoreAudio.PropVariantClear(ref pv); }
            }
            catch (COMException) { return null; }
            finally { CoreAudio.Release(store); }
        }

        internal static IMMDevice Open(IMMDeviceEnumerator en, string id) =>
            id == null ? en.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Multimedia) : en.GetDevice(id);
    }
}
