using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>
    /// The whole Home Cinema chain for one source: source mapping (native channels or stereo upmix), the routing graph,
    /// per-device latency alignment, the optional Night compressor, a peak limiter per device and the master gain ramp.
    /// Everything is allocated in the constructor; <see cref="Process"/> allocates nothing. One audio thread calls
    /// <see cref="Process"/>; <see cref="UpdateRouting(RouteGraph)"/>, <see cref="SetVolumeDb"/> and <see cref="SetMute"/>
    /// may be called from any other thread.
    /// </summary>
    public sealed class HomeCinemaEngine
    {
        /// <summary>Time constant of the master gain ramp: about 99 % of the target after ~55 ms (start-up fade-in).</summary>
        public const double FadeTimeMs = 12;
        public const double RoutingCrossfadeMs = 10;
        public const double MinVolumeDb = -100;
        /// <summary>A multichannel source whose sound is in FL/FR only for this long is taken as stereo and upmixed.</summary>
        public const double StereoDetectSeconds = 1;
        const double StereoBlendSeconds = 0.05;
        const float StereoSilence = 1e-4f;   // −80 dBFS

        // Logical source slots: the speaker inputs in Upmixer.ChannelIds order, then MID and SIDE.
        static readonly string[] LogicalIds = { "FL", "FR", "FC", "LFE", "SL", "SR", "BL", "BR", "MID", "SIDE", RouteEditing.StereoLeft, RouteEditing.StereoRight };
        const int MidSlot = 8, SideSlot = 9;

        enum SourceMode { Native, Stereo, Mono, Downmix }

        public double SampleRate { get; }
        public int MaxBlock { get; }
        public ChannelLayout SourceLayout { get; }
        public IReadOnlyList<OutputDevice> Devices { get; }
        /// <summary>True when the source goes through the stereo upmixer (stereo, mono or downmixed multichannel).</summary>
        public bool Upmixing => upmixer != null;
        public bool NightMode { get; }

        /// <summary>Graph validation warnings, bass management notes and source/device mapping notes.</summary>
        public IReadOnlyList<string> Warnings => Volatile.Read(ref warnings);

        /// <summary>Latency the processing adds: upmixer (0) + limiter look-ahead (0). The rear delay is an effect, see <see cref="RearDelaySamples"/>.</summary>
        public int AlgorithmicLatencySamples => (upmixer?.AlgorithmicLatencySamples ?? 0) + limiters[0].LatencySamples;
        /// <summary>Intentional rear (ambience) delay of the upmixer, in samples.</summary>
        public int RearDelaySamples => upmixer?.RearDelaySamples ?? 0;

        public RouteEngine Routing => processor.Current;
        public double VolumeDb => Volatile.Read(ref volumeDb);
        public bool Muted => Volatile.Read(ref muted);
        public double NightReductionDb => NightMode ? compressor.ReductionDb : 0;

        readonly SourceMode mode;
        readonly int srcChannels;
        readonly int[] srcSlot;              // Native: source channel → logical slot (−1 = dropped)
        readonly int srcFl, srcFr;           // Native: source front pair for MID/SIDE (−1 = absent)
        readonly float[,] downmix;           // Downmix: 2 × source channels
        readonly Upmixer upmixer;
        readonly float[][] logical;          // 12 planar buffers
        readonly float[][] upOuts;           // the first 8 logical buffers, for the upmixer
        readonly float[] left, right;

        // Native source that carries plain stereo (music or a browser playing into a device set to 5.1): only FL/FR have
        // sound, so without help the centre and the rears would stay silent. Audio thread only, except the flag.
        readonly Upmixer stereoUpmixer;      // null when the source has no FL/FR pair
        readonly float[][] stereoOuts;
        readonly bool[] slotFromSource;
        double stereoBlend, frontOnlyFrames;
        bool stereoContent;

        /// <summary>The native multichannel source currently carries stereo only, so it is upmixed like a stereo source.</summary>
        public bool StereoInNativeSource => Volatile.Read(ref stereoContent);

        /// <summary>What the Auto preset takes the sound for, or null when it is off or real multichannel sound is playing.</summary>
        public StereoContent? AutoContent
        {
            get
            {
                var u = upmixer ?? (StereoInNativeSource ? stereoUpmixer : null);
                return u?.Settings.Mode == UpmixMode.Auto ? u.Content : (StereoContent?)null;
            }
        }

        // The bass of plain stereo for the rears: taken before the upmix, which keeps the rears free of bass.
        const double RearBassHz = 120;
        readonly float rearBassGain;
        readonly BiquadCascade rearBassLeft, rearBassRight;

        readonly BassManagementSettings bass;
        readonly bool fillBackLeft, fillBackRight;
        readonly float mainScale, fillScale;
        readonly float[][] trimGains;
        readonly BiquadCascade[][] bassShelves;
        readonly bool stereoEverywhere;      // "stereo on all speakers": the routing copies FL/FR to every pair
        readonly double rearGainDb;
        readonly bool centerPair;            // stereo reaches the centre speakers as it is, see RouteEditing.StereoCenter
        readonly int centerStereo;           // width of a centre made of two speakers, 0 = off
        readonly List<string>[] deviceRoles;
        readonly RouteProcessor processor;
        readonly float[][] routeIn, routeOut;

        readonly int[] devChannels;
        readonly float[][][] devBuf;         // [device][channel][MaxBlock]
        readonly bool[][] devMapped;
        readonly float[][] allChannels;      // every device channel, for the linked compressor and the master ramp
        readonly DelayLine[][] align;
        readonly double[] alignMs;
        readonly int[] alignSamples;
        readonly Compressor compressor;
        readonly PeakLimiter[] limiters;
        readonly GainRamp ramp;

        IReadOnlyList<string> warnings;
        double volumeDb, volumeLinear = 1;
        bool muted;

        /// <exception cref="ArgumentException">with every error, when the graph or the settings are invalid</exception>
        public HomeCinemaEngine(HomeCinemaProfile profile, double sampleRate, ChannelLayout sourceLayout, int maxBlock = 1024)
            : this(profile, sampleRate, sourceLayout, maxBlock, 0) { }

        internal HomeCinemaEngine(HomeCinemaProfile profile, double sampleRate, ChannelLayout sourceLayout, int maxBlock, double bridgeMs)
        {
            if (profile == null) throw new ArgumentNullException(nameof(profile));
            var errors = new List<string>();
            var notes = new List<string>();

            if (!(sampleRate >= 8000 && sampleRate <= 768000)) errors.Add("sample rate must be within 8000…768000 Hz");
            if (maxBlock < 1 || maxBlock > 1 << 16) errors.Add("block size must be within 1…65536 frames");
            if (sourceLayout == null || sourceLayout.Count == 0) errors.Add("source layout is missing");
            var sound = profile.Sound;
            if (sound == null) errors.Add("sound preset is missing");
            else
            {
                if (sound.Upmix == null) errors.Add("upmix settings are missing");
                else errors.AddRange(sound.Upmix.Validate().Select(e => "upmix: " + e));
                if (sound.NightMode && (double.IsNaN(sound.NightRatio) || sound.NightRatio < 1 || sound.NightRatio > 20)) errors.Add("night ratio must be within 1…20");
                if (sound.NightMode && (double.IsNaN(sound.NightThresholdDb) || sound.NightThresholdDb < -60 || sound.NightThresholdDb > 0)) errors.Add("night threshold must be within −60…0 dBFS");
            }
            if (double.IsNaN(profile.LimiterThresholdDbfs) || profile.LimiterThresholdDbfs < -30 || profile.LimiterThresholdDbfs > 0)
                errors.Add("limiter threshold must be within −30…0 dBFS");

            var devices = profile.Hardware?.Devices;
            if (devices == null || devices.Count == 0) errors.Add("the hardware profile has no output device");
            else
            {
                if (!profile.Hardware.ValidMix) errors.Add("invalid speaker mix");
                var keys = new HashSet<string>(StringComparer.Ordinal);
                for (int d = 0; d < devices.Count; d++)
                {
                    var dev = devices[d];
                    if (dev == null) { errors.Add("device " + d + " is missing"); continue; }
                    if (string.IsNullOrEmpty(dev.Key) || dev.Key.IndexOf(':') >= 0) errors.Add("device " + d + ": key must be non-empty and contain no ':'");
                    else if (!keys.Add(dev.Key)) errors.Add("device key " + dev.Key + " is used twice");
                    if (dev.Channels < 1 || dev.Channels > 32) errors.Add("device " + dev.Key + ": channel count must be within 1…32");
                    if (dev.Trims == null || dev.Trims.Count > dev.Channels || dev.Trims.Any(t => t == null || !t.Valid))
                        errors.Add("invalid speaker trim");
                    if (!Speakers.ValidAssignments(dev)) errors.Add("device " + dev.Key + ": invalid speaker assignments");
                    if (double.IsNaN(dev.LatencyMs) || dev.LatencyMs < 0 || dev.LatencyMs > 2000) errors.Add("device " + dev.Key + ": latency must be within 0…2000 ms");
                }
            }
            if (profile.Routing == null) errors.Add("routing graph is missing");

            RouteEngine engine = null;
            if (errors.Count == 0)
            {
                bass = profile.Bass?.Clone();
                stereoEverywhere = sound.Upmix.Mode == UpmixMode.AllSpeakerStereo;
                rearGainDb = sound.Upmix.SurroundLevelDb;
                Devices = devices.Select(device => device.Clone()).ToArray();
                centerPair = sound.Upmix.CenterPair && !stereoEverywhere;
                centerStereo = sound.Upmix.Mode == UpmixMode.Direct ? 0 : profile.Hardware.CenterStereo;
                deviceRoles = Devices.Select(device => Speakers.Describe(profile, device)).ToArray();
                var roles = new HashSet<string>(devices.SelectMany(x => x.Assignments));
                double fill = sound.Upmix.Mode == UpmixMode.Direct ? 0 : profile.Hardware.SurroundFill * 0.01;
                mainScale = (float)(1 / Math.Sqrt(1 + fill * fill));
                fillScale = (float)(fill * mainScale);
                fillBackLeft = roles.Contains("SL") && roles.Contains("BL");
                fillBackRight = roles.Contains("SR") && roles.Contains("BR");
                try { engine = CompileRouting(profile.Routing, bass, sampleRate, maxBlock, notes); }
                catch (ArgumentException e) { errors.Add("routing: " + e.Message); }
            }
            if (errors.Count > 0) throw new ArgumentException(string.Join("; ", errors));

            SampleRate = sampleRate;
            MaxBlock = maxBlock;
            SourceLayout = sourceLayout;
            NightMode = sound.NightMode;

            // ---- source mapping
            srcChannels = sourceLayout.Count;
            logical = LogicalIds.Select(_ => new float[maxBlock]).ToArray();
            upOuts = logical.Take(Upmixer.Channels).ToArray();
            left = new float[maxBlock];
            right = new float[maxBlock];
            srcFl = srcFr = -1;
            if (srcChannels > 2 && sound.Native == NativeSurroundPolicy.Original && !stereoEverywhere)
            {
                mode = SourceMode.Native;
                srcSlot = new int[srcChannels];
                for (int c = 0; c < srcChannels; c++)
                {
                    string name = sourceLayout.Speakers[c].ToString();
                    srcSlot[c] = Array.IndexOf(LogicalIds, name, 0, Upmixer.Channels);
                    if (srcSlot[c] < 0) notes.Add("source speaker " + name + " has no input node and is dropped");
                    else if (engine.InputIndex(name) < 0) notes.Add("source speaker " + name + " has no input node in the graph and is silent");
                }
                srcFl = sourceLayout.IndexOf(Speaker.FL);
                srcFr = sourceLayout.IndexOf(Speaker.FR);
                slotFromSource = new bool[Upmixer.Channels];
                foreach (int slot in srcSlot) if (slot >= 0) slotFromSource[slot] = true;
                if (srcFl >= 0 && srcFr >= 0)
                {
                    stereoUpmixer = new Upmixer(sound.Upmix, sampleRate, maxBlock);
                    stereoOuts = Enumerable.Range(0, Upmixer.Channels).Select(_ => new float[maxBlock]).ToArray();
                }
            }
            else
            {
                if (srcChannels == 1) mode = SourceMode.Mono;
                else if (srcChannels == 2) mode = SourceMode.Stereo;
                else
                {
                    mode = SourceMode.Downmix;
                    downmix = Downmix.Matrix(sourceLayout, ChannelLayout.Stereo);
                    int fl = sourceLayout.IndexOf(Speaker.FL);
                    if (stereoEverywhere && fl >= 0 && downmix[0, fl] > 0)
                    {
                        // keep plain stereo at its own level (the matrix is normalised for the worst case); the limiter guards the peaks
                        float k = 1 / downmix[0, fl];
                        for (int o = 0; o < 2; o++) for (int c = 0; c < srcChannels; c++) downmix[o, c] *= k;
                    }
                }
                upmixer = new Upmixer(sound.Upmix, sampleRate, maxBlock);
            }

            if (sound.Upmix.Mode != UpmixMode.Direct && !stereoEverywhere && bass != null && bass.Enabled && bass.SharedHardwareSubwoofer)
                rearBassGain = profile.Hardware.StereoRearBass * 0.01f;
            if (rearBassGain > 0)
            {
                var low = FilterDesign.Design(FilterSpec.LowPass(RearBassHz, FilterFamily.Butterworth, 2), sampleRate).ToArray();
                rearBassLeft = new BiquadCascade(low);
                rearBassRight = new BiquadCascade(low);
            }

            // ---- routing
            processor = new RouteProcessor(engine, (int)Math.Round(RoutingCrossfadeMs * sampleRate / 1000));
            routeIn = new float[engine.InputIds.Count][];
            for (int i = 0; i < routeIn.Length; i++)
            {
                int slot = Array.IndexOf(LogicalIds, engine.InputIds[i]);
                if (slot >= 0) routeIn[i] = logical[slot];
                else notes.Add("input node " + engine.InputIds[i] + " is not a source channel and stays silent");
            }

            // ---- devices
            int nd = Devices.Count;
            devChannels = Devices.Select(x => x.Channels).ToArray();
            devBuf = new float[nd][][];
            devMapped = new bool[nd][];
            for (int d = 0; d < nd; d++)
            {
                devBuf[d] = Enumerable.Range(0, devChannels[d]).Select(_ => new float[maxBlock]).ToArray();
                devMapped[d] = new bool[devChannels[d]];
            }
            allChannels = devBuf.SelectMany(x => x).ToArray();
            routeOut = new float[engine.OutputIds.Count][];
            for (int o = 0; o < routeOut.Length; o++)
            {
                string id = engine.OutputIds[o];
                if (TryParseOutput(id, out int d, out int c) && c < devChannels[d])
                {
                    routeOut[o] = devBuf[d][c];
                    devMapped[d][c] = true;
                }
                else
                {
                    routeOut[o] = new float[maxBlock];   // computed, then discarded
                    notes.Add("output node " + id + " matches no device channel and is not played");
                }
            }
            for (int d = 0; d < nd; d++)
                for (int c = 0; c < devChannels[d]; c++)
                    if (!devMapped[d][c]) notes.Add("device " + Devices[d].Key + " channel " + c + " has no output node and is silent");

            // ---- alignment: every device is delayed so that all of them sound at the moment of the slowest one
            // The bridge delays secondary outputs in addition to the validated physical latency.
            double EffectiveLatency(int d) => Devices[d].LatencyMs + (d == 0 ? 0 : bridgeMs);
            double maxLat = EffectiveLatency(0);
            for (int d = 1; d < nd; d++) maxLat = Math.Max(maxLat, EffectiveLatency(d));
            alignMs = new double[nd];
            alignSamples = new int[nd];
            align = new DelayLine[nd][];
            trimGains = new float[nd][];
            bassShelves = new BiquadCascade[nd][];
            bool sharedBass = profile.Hardware.BassDb != 0 && !Devices.Any(d => Speakers.Describe(profile, d).Contains("LFE"));
            for (int d = 0; d < nd; d++)
            {
                alignMs[d] = maxLat - EffectiveLatency(d);
                alignSamples[d] = (int)Math.Round(alignMs[d] * sampleRate / 1000);
                align[d] = new DelayLine[devChannels[d]];
                var positions = Speakers.Describe(profile, Devices[d]);
                trimGains[d] = new float[devChannels[d]];
                bassShelves[d] = new BiquadCascade[devChannels[d]];
                for (int c = 0; c < devChannels[d]; c++)
                {
                    var trim = c < Devices[d].Trims.Count ? Devices[d].Trims[c] : new ChannelTrim();
                    int delay = alignSamples[d] + (int)Math.Round(trim.DelayMs * sampleRate / 1000);
                    if (delay > 0) align[d][c] = new DelayLine(delay);
                    var hw = profile.Hardware;
                    string role = positions[c];
                    // A shared sub has no addressable output. Shape the low band of its feeds only.
                    if (sharedBass && (bass?.Destinations.Any(x => x.OutputId == Devices[d].OutputId(c)) ??
                        (role == "FL" || role == "FR")))
                        bassShelves[d][c] = new BiquadCascade(new[] { FilterDesign.LowShelf(sampleRate, 100, 0.707, hw.BassDb) });
                    double group = role == "FC" ? hw.DialogDb : role == "LFE" ? hw.BassDb :
                        role == "SL" || role == "SR" || role == "BL" || role == "BR" ? hw.SurroundDb : 0;
                    trimGains[d][c] = trim.Muted ? 0 : (float)Math.Pow(10, Math.Min(6, trim.GainDb + group) / 20);
                }
            }

            // ---- output stage
            compressor = new Compressor(sampleRate) { ThresholdDb = sound.NightThresholdDb, Ratio = sound.NightRatio };
            limiters = new PeakLimiter[nd];
            for (int d = 0; d < nd; d++) limiters[d] = new PeakLimiter(devChannels[d], sampleRate, profile.LimiterThresholdDbfs, 150, 0);
            ramp = new GainRamp(sampleRate, FadeTimeMs, 0) { Target = 1 };

            warnings = engine.Validation.Warnings.Concat(notes).ToArray();
        }

        RouteEngine CompileRouting(RouteGraph g, BassManagementSettings bass, double fs, int maxBlock, List<string> notes)
        {
            // Bass management is re-applied to a copy, so the compiled graph always matches the profile's bass settings.
            var copy = stereoEverywhere ? RouteEditing.StereoEverywhere(g, Devices, rearGainDb) : g.Clone();
            if (!stereoEverywhere)
                for (int d = 0; d < Devices.Count; d++) RouteEditing.WidenCenter(copy, Devices[d], deviceRoles[d], centerStereo);
            if (centerPair)
                for (int d = 0; d < Devices.Count; d++) RouteEditing.StereoCenter(copy, Devices[d], deviceRoles[d], centerStereo);
            if (bass != null) notes.AddRange(BassManagement.Apply(copy, bass));
            return RouteEngine.Compile(copy, fs, maxBlock);
        }

        bool TryParseOutput(string id, out int device, out int channel)
        {
            device = channel = -1;
            int colon = id?.LastIndexOf(':') ?? -1;
            if (colon <= 0) return false;
            string key = id.Substring(0, colon);
            for (int d = 0; d < Devices.Count; d++)
                if (Devices[d].Key == key) { device = d; break; }
            return device >= 0 && int.TryParse(id.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out channel);
        }

        /// <summary>Delay added to a device so that it sounds together with the slowest device (max LatencyMs − its LatencyMs).</summary>
        public double AlignmentDelayMs(int deviceIndex) => alignMs[deviceIndex];
        public int AlignmentDelaySamples(int deviceIndex) => alignSamples[deviceIndex];

        /// <summary>Current gain reduction of the device's peak limiter, in dB (0 = none).</summary>
        public double LimiterReductionDb(int device) => limiters[device].ReductionDb;

        /// <summary>
        /// Master volume in dB, ramped. It only attenuates (values above 0 dB are taken as 0 dB), so the limiter threshold
        /// still holds after it; at or below <see cref="MinVolumeDb"/> it is silence.
        /// </summary>
        public void SetVolumeDb(double db)
        {
            if (double.IsNaN(db)) throw new ArgumentException("volume is NaN", nameof(db));
            db = Math.Min(0, Math.Max(MinVolumeDb, db));
            Volatile.Write(ref volumeDb, db);
            Volatile.Write(ref volumeLinear, db <= MinVolumeDb ? 0 : Math.Pow(10, db / 20));
        }

        /// <summary>Mute or unmute with the same ramp as the volume (no click).</summary>
        public void SetMute(bool mute) => Volatile.Write(ref muted, mute);

        /// <summary>Compiles a new graph off the audio thread and crossfades to it (10 ms). Inputs and outputs must stay the same.</summary>
        public void UpdateRouting(RouteGraph graph) => UpdateRouting(graph, bass);

        /// <summary>As <see cref="UpdateRouting(RouteGraph)"/>, with new bass management settings (null = leave the graph's own links).</summary>
        public void UpdateRouting(RouteGraph graph, BassManagementSettings bassSettings)
        {
            if (graph == null) throw new ArgumentNullException(nameof(graph));
            var notes = new List<string>();
            var next = CompileRouting(graph, bassSettings?.Clone(), SampleRate, MaxBlock, notes);
            processor.Submit(next);   // throws ArgumentException when inputs or outputs differ
            var old = Volatile.Read(ref warnings);
            // keep the source/device mapping notes, replace the graph and bass ones
            var mapping = old.Where(w => w.StartsWith("source speaker ", StringComparison.Ordinal) || w.StartsWith("input node ", StringComparison.Ordinal)
                || w.StartsWith("output node ", StringComparison.Ordinal) || w.StartsWith("device ", StringComparison.Ordinal));
            Volatile.Write(ref warnings, next.Validation.Warnings.Concat(notes).Concat(mapping).ToArray());
        }

        /// <summary>
        /// Audio thread. interleavedSource holds frames × SourceLayout.Count samples; deviceInterleaved[d] receives
        /// frames × Devices[d].Channels samples. Any frame count (internally chunked by <see cref="MaxBlock"/>).
        /// </summary>
        public void Process(float[] interleavedSource, int frames, float[][] deviceInterleaved)
        {
            if (frames <= 0) return;
            if (interleavedSource == null || interleavedSource.Length < (long)frames * srcChannels)
                throw new ArgumentException("source buffer is shorter than frames × source channels", nameof(interleavedSource));
            if (deviceInterleaved == null || deviceInterleaved.Length < devBuf.Length)
                throw new ArgumentException("one output buffer per device is required", nameof(deviceInterleaved));
            for (int d = 0; d < devBuf.Length; d++)
                if (deviceInterleaved[d] == null || deviceInterleaved[d].Length < (long)frames * devChannels[d])
                    throw new ArgumentException("device buffer is shorter than frames × device channels", nameof(deviceInterleaved));

            for (int done = 0; done < frames;)
            {
                int n = Math.Min(MaxBlock, frames - done);
                Block(interleavedSource, done, n, deviceInterleaved);
                done += n;
            }
        }

        // Share the power of a single surround pair. Never overwrite a discrete pair.
        void Expand(float[][] buses, int n, bool native)
        {
            if (fillBackLeft) Spread(buses, n, Upmixer.SL, Upmixer.BL, native && SourceLayout.Has(Speaker.SL), native && SourceLayout.Has(Speaker.BL));
            if (fillBackRight) Spread(buses, n, Upmixer.SR, Upmixer.BR, native && SourceLayout.Has(Speaker.SR), native && SourceLayout.Has(Speaker.BR));
        }

        void Spread(float[][] buses, int n, int side, int back, bool hasSide, bool hasBack)
        {
            if (hasSide && hasBack) return;
            float[] from = buses[hasBack ? back : side], to = buses[hasBack ? side : back];
            for (int i = 0; i < n; i++)
            {
                to[i] = from[i] * fillScale;
                from[i] *= mainScale;
            }
        }

        void Block(float[] src, int off, int n, float[][] dev)
        {
            LoadSource(src, off, n);
            if (mode != SourceMode.Native) Expand(logical, n, false);
            processor.Process(routeIn, routeOut, n);

            for (int d = 0; d < devBuf.Length; d++)
            {
                var bufs = devBuf[d];
                for (int c = 0; c < bufs.Length; c++)
                {
                    if (!devMapped[d][c]) Array.Clear(bufs[c], 0, n);
                    align[d][c]?.Process(bufs[c], n);
                    bassShelves[d][c]?.Process(bufs[c], 0, n);
                    float gain = trimGains[d][c];
                    if (gain != 1)
                        for (int k = 0; k < n; k++) bufs[c][k] *= gain;
                }
            }

            if (NightMode) compressor.Process(allChannels, n);
            for (int d = 0; d < limiters.Length; d++) limiters[d].Process(devBuf[d], n);
            ramp.Target = Volatile.Read(ref muted) ? 0 : Volatile.Read(ref volumeLinear);
            ramp.Process(allChannels, n);

            for (int d = 0; d < devBuf.Length; d++)
            {
                var o = dev[d];
                int ch = devChannels[d];
                var bufs = devBuf[d];
                for (int c = 0; c < ch; c++)
                {
                    var b = bufs[c];
                    int idx = off * ch + c;
                    for (int k = 0; k < n; k++, idx += ch) o[idx] = b[k];
                }
            }
        }

        void AddRearBass(float[][] buses, int n)
        {
            if (rearBassGain == 0) return;
            float[] l = buses[Upmixer.SL], r = buses[Upmixer.SR];
            for (int k = 0; k < n; k++)
            {
                l[k] += (float)rearBassLeft.Process((double)left[k]) * rearBassGain;
                r[k] += (float)rearBassRight.Process((double)right[k]) * rearBassGain;
            }
        }

        static float Clean(float x) => float.IsNaN(x) || float.IsInfinity(x) ? 0 : x;

        static float PeakOf(float[] b, int n)
        {
            float p = 0;
            for (int k = 0; k < n; k++) { float a = Math.Abs(b[k]); if (a > p) p = a; }
            return p;
        }

        /// <summary>
        /// Crossfades the native channels to the upmix after <see cref="StereoDetectSeconds"/> of sound in FL/FR only, and
        /// back as soon as any other channel has sound. Silence everywhere changes nothing (a pause between tracks).
        /// </summary>
        void UpmixStereoContent(int n)
        {
            for (int s = 0; s < Upmixer.Channels; s++) if (!slotFromSource[s]) Array.Clear(logical[s], 0, n);
            float[] l = logical[srcSlot[srcFl]], r = logical[srcSlot[srcFr]];
            float rest = 0;
            for (int s = 0; s < Upmixer.Channels; s++)
                if (slotFromSource[s] && logical[s] != l && logical[s] != r) rest = Math.Max(rest, PeakOf(logical[s], n));
            if (rest > StereoSilence) { frontOnlyFrames = 0; Volatile.Write(ref stereoContent, false); }
            else if (Math.Max(PeakOf(l, n), PeakOf(r, n)) > StereoSilence)
            {
                frontOnlyFrames += n;
                if (frontOnlyFrames >= StereoDetectSeconds * SampleRate) Volatile.Write(ref stereoContent, true);
            }

            Array.Copy(l, left, n);
            Array.Copy(r, right, n);
            stereoUpmixer.Process(left, right, stereoOuts, n);   // always, so that its filters are settled at the crossfade
            AddRearBass(stereoOuts, n);
            Expand(logical, n, true);
            Expand(stereoOuts, n, false);
            double target = stereoContent ? 1 : 0, start = stereoBlend;
            float[] centreLeft = logical[SideSlot + 1], centreRight = logical[SideSlot + 2];
            if (start == 0 && target == 0)
            {
                Array.Clear(centreLeft, 0, n);
                Array.Clear(centreRight, 0, n);
                return;
            }
            double step = (target > start ? 1 : -1) / (StereoBlendSeconds * SampleRate), w = start;
            for (int s = 0; s < Upmixer.Channels; s++)
            {
                float[] b = logical[s], u = stereoOuts[s];
                w = start;
                for (int k = 0; k < n; k++)
                {
                    if (w != target) { w += step; if (step > 0 ? w > target : w < target) w = target; }
                    b[k] = (float)(b[k] + (u[k] - b[k]) * w);
                }
            }
            w = start;
            for (int k = 0; k < n; k++)
            {
                if (w != target) { w += step; if (step > 0 ? w > target : w < target) w = target; }
                centreLeft[k] = (float)(left[k] * w);
                centreRight[k] = (float)(right[k] * w);
            }
            stereoBlend = w;
        }

        void LoadSource(float[] src, int off, int n)
        {
            int ch = srcChannels;
            float[] mid = logical[MidSlot], side = logical[SideSlot];
            if (mode == SourceMode.Native)
            {
                for (int c = 0; c < ch; c++)
                {
                    int slot = srcSlot[c];
                    if (slot < 0) continue;
                    var b = logical[slot];
                    int idx = off * ch + c;
                    for (int k = 0; k < n; k++, idx += ch) b[k] = Clean(src[idx]);
                }
                if (srcFl >= 0 && srcFr >= 0)
                {
                    float[] l = logical[srcSlot[srcFl]], r = logical[srcSlot[srcFr]];
                    for (int k = 0; k < n; k++) { mid[k] = 0.5f * (l[k] + r[k]); side[k] = 0.5f * (l[k] - r[k]); }
                    UpmixStereoContent(n);
                }
                return;
            }

            switch (mode)
            {
                case SourceMode.Mono:
                    for (int k = 0; k < n; k++) left[k] = right[k] = Clean(src[off + k]);
                    break;
                case SourceMode.Stereo:
                    for (int k = 0, idx = off * 2; k < n; k++, idx += 2) { left[k] = Clean(src[idx]); right[k] = Clean(src[idx + 1]); }
                    break;
                default:
                    for (int k = 0; k < n; k++)
                    {
                        int b = (off + k) * ch;
                        float l = 0, r = 0;
                        for (int c = 0; c < ch; c++)
                        {
                            float x = Clean(src[b + c]);
                            l += downmix[0, c] * x;
                            r += downmix[1, c] * x;
                        }
                        left[k] = l;
                        right[k] = r;
                    }
                    break;
            }
            Array.Copy(left, logical[SideSlot + 1], n);
            Array.Copy(right, logical[SideSlot + 2], n);
            upmixer.Process(left, right, upOuts, n);
            AddRearBass(upOuts, n);
            for (int k = 0; k < n; k++) { mid[k] = 0.5f * (left[k] + right[k]); side[k] = 0.5f * (left[k] - right[k]); }
        }
    }
}
