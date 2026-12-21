// Not verified on a device: written and compiled in a Linux container.
using System;
using System.Globalization;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using WireSnd.Platform.Windows.Interop;

namespace WireSnd.Platform.Windows
{
    /// <summary>One IsFormatSupported check: the format asked for and what the endpoint answered.</summary>
    public sealed class WasapiFormatCheck
    {
        public string Mode { get; internal set; }   // "shared" or "exclusive"
        public string Requested { get; internal set; }   // e.g. "6 ch 48000 Hz 32-bit float, mask 0x60F (FL FR FC LFE SL SR)"
        public int HResult { get; internal set; }
        /// <summary>S_OK: supported as is.</summary>
        public bool Supported { get; internal set; }
        /// <summary>S_FALSE in shared mode: the closest format the engine offers instead (null otherwise).</summary>
        public string ClosestMatch { get; internal set; }

        public override string ToString()
        {
            string answer = Supported ? "supported"
                : (uint)HResult == 1 ? "not as is; closest: " + ClosestMatch
                : (uint)HResult == 0x88890008 ? "unsupported format"
                : "error 0x" + ((uint)HResult).ToString("X8", CultureInfo.InvariantCulture) + (WasapiError.Decode(HResult) is string r ? " (" + r + ")" : "");
            return Mode + " " + Requested + ": " + answer;
        }
    }

    /// <summary>What an output endpoint reports about its formats; for the hardware-test checklist.</summary>
    public sealed class WasapiProbeResult
    {
        public string EndpointId { get; internal set; }
        public string FriendlyName { get; internal set; }
        public int MixChannels { get; internal set; }
        public int MixSampleRate { get; internal set; }
        public int MixContainerBits { get; internal set; }
        public int MixValidBits { get; internal set; }
        public uint MixChannelMask { get; internal set; }
        public bool MixIsFloat { get; internal set; }
        public string MixDescription { get; internal set; }
        /// <summary>IAudioClient::GetDevicePeriod, in 100-ns units (0 if not read).</summary>
        public long DefaultPeriodHns { get; internal set; }
        public long MinimumPeriodHns { get; internal set; }
        /// <summary>IAudioClient3::GetSharedModeEnginePeriod for the mix format, in frames; null without IAudioClient3.</summary>
        public string SharedEnginePeriods { get; internal set; }
        public List<WasapiFormatCheck> Checks { get; } = new List<WasapiFormatCheck>();
        /// <summary>Errors met while probing (the probe goes on after each).</summary>
        public List<string> Errors { get; } = new List<string>();

        public override string ToString()
        {
            var sb = new StringBuilder();
            sb.AppendLine("Endpoint: " + EndpointId);
            sb.AppendLine("Name: " + (FriendlyName ?? "(unknown)"));
            sb.AppendLine("Mix format: " + (MixDescription ?? "(not read)"));
            if (DefaultPeriodHns > 0)
                sb.AppendLine("Device period: default " + (DefaultPeriodHns / 10000.0).ToString("0.###", CultureInfo.InvariantCulture) + " ms, minimum "
                    + (MinimumPeriodHns / 10000.0).ToString("0.###", CultureInfo.InvariantCulture) + " ms");
            sb.AppendLine("Shared engine period (IAudioClient3): " + (SharedEnginePeriods ?? "not available"));
            foreach (var c in Checks) sb.AppendLine(c.ToString());
            foreach (var e in Errors) sb.AppendLine("Error: " + e);
            return sb.ToString();
        }
    }

    /// <summary>
    /// Reads the mix format of an output endpoint and asks it (IsFormatSupported) about the standard multichannel
    /// layouts at 48 kHz float, so the owner can check real endpoint formats and channel masks on the PC.
    /// Plain-English text: it is a diagnostic for the developer, not a user-facing message.
    /// </summary>
    public static class WasapiFormatProbe
    {
        const int ShareShared = 0, ShareExclusive = 1;

        static readonly int[] StdChannels = { 2, 4, 6, 8 };
        static readonly uint[] StdMasks = { 0x3, 0x33, 0x60F, 0x63F };

        /// <param name="deviceId">null = default output device</param>
        public static WasapiProbeResult Probe(string deviceId)
        {
            var r = new WasapiProbeResult();
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            IAudioClient client = null;
            IntPtr mix = IntPtr.Zero;
            try
            {
                en = CoreAudio.CreateEnumerator();
                dev = WasapiDevices.Open(en, deviceId);
                r.EndpointId = dev.GetId();
                r.FriendlyName = WasapiDevices.FriendlyName(dev);
                client = WasapiMultichannelRender.Activate(dev);

                mix = client.GetMixFormat();
                var f = ExtensibleFormat.Read(mix);
                r.MixChannels = f.Channels;
                r.MixSampleRate = f.SampleRate;
                r.MixContainerBits = f.ContainerBits;
                r.MixValidBits = f.ValidBits;
                r.MixChannelMask = f.ChannelMask;
                r.MixIsFloat = f.IsFloat;
                r.MixDescription = f.ToString();

                try
                {
                    client.GetDevicePeriod(out long def, out long min);
                    r.DefaultPeriodHns = def;
                    r.MinimumPeriodHns = min;
                }
                catch (COMException ex) { r.Errors.Add("GetDevicePeriod: " + Hr(ex)); }

                r.SharedEnginePeriods = EnginePeriods(dev, mix, r.Errors);

                for (int i = 0; i < StdChannels.Length; i++)
                    r.Checks.Add(Check(client, ShareShared, 48000, StdChannels[i], 32, 32, StdMasks[i], true));

                // exclusive mode: the mix format as is, then the PCM layouts WasapiMultichannelRender tries
                r.Checks.Add(Check(client, ShareExclusive, f.SampleRate, f.Channels, f.ContainerBits, f.ValidBits, f.ChannelMask, f.IsFloat));
                r.Checks.Add(Check(client, ShareExclusive, f.SampleRate, f.Channels, 32, 24, f.ChannelMask, false));
                r.Checks.Add(Check(client, ShareExclusive, f.SampleRate, f.Channels, 24, 24, f.ChannelMask, false));
                r.Checks.Add(Check(client, ShareExclusive, f.SampleRate, f.Channels, 16, 16, f.ChannelMask, false));
            }
            catch (Exception ex) when (ex is COMException || ex is InvalidCastException)
            {
                r.Errors.Add(Hr(ex));
            }
            finally
            {
                if (mix != IntPtr.Zero) Marshal.FreeCoTaskMem(mix);
                CoreAudio.Release(client);
                CoreAudio.Release(dev);
                CoreAudio.Release(en);
            }
            return r;
        }

        static WasapiFormatCheck Check(IAudioClient client, int shareMode, int rate, int channels, int containerBits,
            int validBits, uint mask, bool isFloat)
        {
            var c = new WasapiFormatCheck
            {
                Mode = shareMode == ShareShared ? "shared" : "exclusive",
                Requested = ExtensibleFormat.Describe(rate, channels, containerBits, validBits, mask, isFloat),
            };
            IntPtr want = ExtensibleFormat.Alloc(rate, channels, containerBits, validBits, mask, isFloat);
            IntPtr closest = IntPtr.Zero;
            try
            {
                c.HResult = client.IsFormatSupported(shareMode, want, out closest);
                c.Supported = c.HResult == 0;
                if (c.HResult == 1 && closest != IntPtr.Zero) c.ClosestMatch = ExtensibleFormat.Read(closest).ToString();
            }
            finally
            {
                Marshal.FreeHGlobal(want);
                if (closest != IntPtr.Zero) Marshal.FreeCoTaskMem(closest);
            }
            return c;
        }

        static string EnginePeriods(IMMDevice dev, IntPtr mix, List<string> errors)
        {
            object o = null;
            try
            {
                o = dev.Activate(ref AudioClient3Interop.IID_IAudioClient3, CoreAudio.ClsctxAll, IntPtr.Zero);
                var c3 = (IAudioClient3)o;
                c3.GetSharedModeEnginePeriod(mix, out uint def, out uint fund, out uint min, out uint max);
                return "default " + def + ", fundamental " + fund + ", min " + min + ", max " + max + " frames";
            }
            catch (Exception ex) when (ex is COMException || ex is InvalidCastException)
            {
                if ((uint)ex.HResult != 0x80004002) errors.Add("IAudioClient3: " + Hr(ex));   // E_NOINTERFACE = older Windows
                return null;
            }
            finally { CoreAudio.Release(o); }
        }

        static string Hr(Exception ex)
        {
            string reason = WasapiError.Decode(ex.HResult) ?? ex.Message;
            return reason + " (0x" + ((uint)ex.HResult).ToString("X8", CultureInfo.InvariantCulture) + ")";
        }
    }

    /// <summary>
    /// WAVEFORMATEXTENSIBLE read and written with the fields multichannel output needs (valid bits, channel mask),
    /// which <see cref="WaveFormatInfo"/> does not carry.
    /// </summary>
    sealed class ExtensibleFormat
    {
        const ushort TagPcm = 1, TagFloat = 3, TagExtensible = 0xFFFE;
        static readonly Guid SubtypePcm = new Guid("00000001-0000-0010-8000-00aa00389b71");
        static readonly Guid SubtypeFloat = new Guid("00000003-0000-0010-8000-00aa00389b71");

        static readonly string[] SpeakerNames =
            { "FL", "FR", "FC", "LFE", "BL", "BR", "FLC", "FRC", "BC", "SL", "SR", "TC", "TFL", "TFC", "TFR", "TBL", "TBC", "TBR" };

        public int Channels, SampleRate, BlockAlign, ContainerBits, ValidBits;
        public uint ChannelMask;
        public bool IsFloat, IsPcm;

        public static ExtensibleFormat Read(IntPtr p)
        {
            var w = WaveFormatInfo.Read(p);
            var f = new ExtensibleFormat
            {
                Channels = w.Channels,
                SampleRate = w.SampleRate,
                BlockAlign = w.BlockAlign,
                ContainerBits = w.Bits,
                ValidBits = w.Bits,
                IsFloat = w.IsFloat,
                IsPcm = w.IsPcm,
            };
            if ((ushort)Marshal.ReadInt16(p, 0) == TagExtensible && (ushort)Marshal.ReadInt16(p, 16) >= 22)
            {
                int valid = (ushort)Marshal.ReadInt16(p, 18);
                if (valid > 0 && valid <= f.ContainerBits) f.ValidBits = valid;
                f.ChannelMask = unchecked((uint)Marshal.ReadInt32(p, 20));
            }
            return f;
        }

        /// <summary>WAVEFORMATEXTENSIBLE (40 bytes); free with Marshal.FreeHGlobal.</summary>
        public static IntPtr Alloc(int sampleRate, int channels, int containerBits, int validBits, uint mask, bool isFloat)
        {
            IntPtr p = Marshal.AllocHGlobal(40);
            int block = channels * containerBits / 8;
            Marshal.WriteInt16(p, 0, unchecked((short)TagExtensible));
            Marshal.WriteInt16(p, 2, (short)channels);
            Marshal.WriteInt32(p, 4, sampleRate);
            Marshal.WriteInt32(p, 8, sampleRate * block);
            Marshal.WriteInt16(p, 12, (short)block);
            Marshal.WriteInt16(p, 14, (short)containerBits);
            Marshal.WriteInt16(p, 16, 22);
            Marshal.WriteInt16(p, 18, (short)validBits);
            Marshal.WriteInt32(p, 20, unchecked((int)mask));
            Marshal.Copy((isFloat ? SubtypeFloat : SubtypePcm).ToByteArray(), 0, p + 24, 16);
            return p;
        }

        public static string MaskNames(uint mask)
        {
            if (mask == 0) return "none";
            var sb = new StringBuilder();
            for (int i = 0; i < SpeakerNames.Length; i++)
                if ((mask & (1u << i)) != 0) sb.Append(sb.Length == 0 ? "" : " ").Append(SpeakerNames[i]);
            return sb.ToString();
        }

        public static string Describe(int rate, int channels, int containerBits, int validBits, uint mask, bool isFloat)
        {
            string bits = isFloat ? containerBits + "-bit float"
                : validBits != containerBits ? validBits + "-in-" + containerBits + "-bit PCM" : containerBits + "-bit PCM";
            return channels + " ch " + rate + " Hz " + bits + ", mask 0x" + mask.ToString("X", CultureInfo.InvariantCulture) + " (" + MaskNames(mask) + ")";
        }

        public override string ToString() =>
            IsFloat || IsPcm ? Describe(SampleRate, Channels, ContainerBits, ValidBits, ChannelMask, IsFloat)
                : Channels + " ch " + SampleRate + " Hz " + ContainerBits + "-bit (not PCM or float), mask 0x" + ChannelMask.ToString("X", CultureInfo.InvariantCulture);
    }
}
