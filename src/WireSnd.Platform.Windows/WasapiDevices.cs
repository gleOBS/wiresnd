using System;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using WireSnd.Platform.Windows.Interop;

namespace WireSnd.Platform.Windows
{
    public sealed class AudioDeviceInfo
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public bool IsDefault { get; set; }

        public override string ToString() => IsDefault ? L.T("wasapi.defaultSuffix", Name) : Name;
    }

    public static class WasapiDevices
    {
        // IAudioEndpointVolume vtable through GetMute. Only the two getters are used.
        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IEndpointLevel
        {
            void Register(IntPtr callback);
            void Unregister(IntPtr callback);
            void GetChannelCount(out uint count);
            void SetMaster(float level, IntPtr context);
            void SetMasterScalar(float level, IntPtr context);
            void GetMaster(out float level);
            void GetMasterScalar(out float level);
            void SetChannel(uint channel, float level, IntPtr context);
            void SetChannelScalar(uint channel, float level, IntPtr context);
            void GetChannel(uint channel, out float level);
            void GetChannelScalar(uint channel, out float level);
            void SetMute(int mute, IntPtr context);
            void GetMute(out int mute);
        }

        public static int? OutputPercent(string id)
        {
            IMMDeviceEnumerator en = null;
            IMMDevice device = null;
            IEndpointLevel level = null;
            try
            {
                en = CoreAudio.CreateEnumerator();
                device = Open(en, id);
                var iid = typeof(IEndpointLevel).GUID;
                level = (IEndpointLevel)device.Activate(ref iid, CoreAudio.ClsctxAll, IntPtr.Zero);
                level.GetMute(out int muted);
                level.GetMasterScalar(out float value);
                return muted != 0 ? 0 : (int)Math.Round(value * 100);
            }
            catch (COMException) { return null; }
            catch (InvalidCastException) { return null; }
            finally
            {
                CoreAudio.Release(level);
                CoreAudio.Release(device);
                CoreAudio.Release(en);
            }
        }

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
                    try { defaultId = d.GetId(); }
                    finally { CoreAudio.Release(d); }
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
                finally
                {
                    if (CoreAudio.PropVariantClear(ref pv) < 0)
                        System.Diagnostics.Trace.TraceWarning("PropVariantClear failed for the friendly name");
                }
            }
            catch (COMException) { return null; }
            finally { CoreAudio.Release(store); }
        }

        internal static IMMDevice Open(IMMDeviceEnumerator en, string id) =>
            id == null ? en.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Multimedia) : en.GetDevice(id);
    }
}
