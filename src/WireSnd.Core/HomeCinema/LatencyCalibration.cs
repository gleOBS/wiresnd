using System;
using System.Threading;
using System.Linq;
using System.Collections.Generic;
using WireSnd.Core.Audio;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>Something the runtime plays instead of the source for a while (channel test, latency measurement).</summary>
    public interface IRenderOverride
    {
        bool Done { get; }
        /// <summary>Fills every device buffer (frames × channels, interleaved). Must not allocate.</summary>
        void Fill(float[][] deviceInterleaved, int frames);
    }

    public sealed class DeviceLatencyResult
    {
        public int Device { get; set; }
        public int Channel { get; set; } = -1;
        /// <summary>The device's own delay relative to the fastest device, ready for <see cref="OutputDevice.LatencyMs"/>.</summary>
        public double LatencyMs { get; set; }
        /// <summary>Correlation peak over its surroundings; below <see cref="LatencyCalibration.MinConfidence"/> the sweep was not heard.</summary>
        public double Confidence { get; set; }
        public bool Heard { get; set; }
        /// <summary>False when the repeated sweeps of this speaker disagree about its delay.</summary>
        public bool Steady { get; set; } = true;
    }

    /// <summary>
    /// Measures how late each device sounds compared with the others (§19, stage 7): a log sweep is played on the first assigned full-range
    /// channel of every device in turn at known frames of the engine timeline while one microphone records; the
    /// difference between where each sweep is found in the recording and where it was scheduled is that device's delay.
    /// Only differences matter, so the microphone needs no timestamps. The bridge delay that the runtime adds in front of
    /// non-master devices is taken out, because the runtime compensates it itself.
    /// </summary>
    public sealed class LatencyCalibration : IRenderOverride
    {
        public const double MinConfidence = 6;
        /// <summary>Below this the noise starts to hide the direct sound before a speaker counts as not heard (simulated).
        /// A good measurement with a webcam microphone gave 25 to 37 (2026-12-23).</summary>
        public const double WeakConfidence = 20;
        /// <summary>Channels of one device share its converter, so only the air path differs. 20 ms is about 7 m; a larger
        /// difference is a wrong arrival, not a speaker.</summary>
        public const double MaxChannelSpreadMs = 20;
        /// <summary>How long before the loudest arrival the direct sound is looked for (40 ms is a 14 m longer path).</summary>
        const double LookBackMs = 40;
        /// <summary>The direct sound may be this much weaker than the loudest reflection (about −9 dB).</summary>
        const double DirectRatio = 0.35;
        /// <summary>Repeated sweeps of one speaker must agree within this of their median.</summary>
        const double SteadyMs = 1;
        /// <summary>Two sound card clocks differ by far less than this (300 ppm).</summary>
        const double MaxDrift = 300e-6;
        readonly int rounds;
        readonly int[] devChannels;
        readonly (string Key, string Endpoint, int Mask, string[] Roles)[] measured;
        readonly List<(int Device, int Channel, bool Sub)> targets = new List<(int, int, bool)>();
        readonly float[] lowSweep;
        public bool PerChannel { get; }
        readonly float[] sweep;
        readonly int lead, spacing, total;
        readonly double sampleRate, bridgeMs;
        readonly float[] recording;
        int recorded, pos;
        volatile bool interrupted;
        int recordedAtStart = -1;

        public bool Interrupted => interrupted;
        public int Devices => devChannels.Length;
        public bool Done => Volatile.Read(ref pos) >= total;
        /// <summary>Frames the playback lasts; keep recording a little longer (the slowest device's delay).</summary>
        public int TotalFrames => total;
        public int RecordedFrames => Volatile.Read(ref recorded);

        public LatencyCalibration(HardwareProfile hardware, double sampleRate, double bridgeMs, double levelDbfs = -12,
            double sweepSeconds = 0.5, double spacingSeconds = 1.5, double leadSeconds = 0.5, bool perChannel = false, int rounds = 1)
        {
            if (rounds < 1 || rounds > 9) throw new ArgumentOutOfRangeException(nameof(rounds));
            this.rounds = rounds;
            if (hardware?.Devices == null || hardware.Devices.Count == 0) throw new ArgumentException("the hardware profile has no device", nameof(hardware));
            if (!(levelDbfs <= 0 && levelDbfs >= -60)) throw new ArgumentException("level must be within −60…0 dBFS", nameof(levelDbfs));
            this.sampleRate = sampleRate;
            this.bridgeMs = bridgeMs;
            devChannels = new int[hardware.Devices.Count];
            measured = new (string, string, int, string[])[devChannels.Length];
            PerChannel = perChannel;
            for (int d = 0; d < devChannels.Length; d++)
            {
                var device = hardware.Devices[d];
                if (device.Channels < 1 || !Speakers.ValidAssignments(device))
                    throw new ArgumentException("invalid channel layout for calibration", nameof(hardware));
                devChannels[d] = device.Channels;
                measured[d] = (device.Key, device.EndpointId, device.ReportedMask, device.Assignments.ToArray());
                int fullRange = device.Assignments.FindIndex(x => x != "-" && x != "LFE");
                if (!perChannel)
                    targets.Add((d, fullRange >= 0 ? fullRange : Math.Max(0, device.Assignments.IndexOf("LFE")),
                        fullRange < 0 && device.Assignments.Contains("LFE")));
                else
                    for (int c = 0; c < device.Channels; c++)
                        if (device.Assignments.Count == 0 || device.Assignments[c] != "-")
                            targets.Add((d, c, device.Assignments.Count != 0 && device.Assignments[c] == "LFE"));
            }
            int n = (int)Math.Round(sweepSeconds * sampleRate);
            sweep = TestSignals.LogSweep(SweepLowHz, SweepHighHz(sampleRate), sampleRate, n, Math.Pow(10, levelDbfs / 20));
            lowSweep = TestSignals.LogSweep(35, 125, sampleRate, n, Math.Pow(10, levelDbfs / 20));
            int fade = Math.Min(n / 4, (int)(0.01 * sampleRate));
            for (int i = 0; i < fade; i++)
            {
                float env = (float)(0.5 * (1 - Math.Cos(Math.PI * i / fade)));
                lowSweep[i] *= env;
                lowSweep[n - 1 - i] *= env;
                sweep[i] *= env;
                sweep[n - 1 - i] *= env;
            }
            lead = (int)Math.Round(leadSeconds * sampleRate);
            spacing = Math.Max(n + 1, (int)Math.Round(spacingSeconds * sampleRate));
            total = checked(lead + spacing * targets.Count * rounds);
            // One microphone writer. Allow startup and a trailing second, then stop growing.
            recording = new float[checked(total + (int)(sampleRate * 5))];
        }

        /// <summary>Engine frame at which sweep <paramref name="d"/> starts; every round plays all targets in turn.</summary>
        public int ScheduledFrame(int d) => lead + spacing * d;

        public void Fill(float[][] deviceInterleaved, int frames)
        {
            if (frames < 0 || deviceInterleaved == null || deviceInterleaved.Length < devChannels.Length)
                throw new ArgumentException("invalid calibration buffer");
            for (int d = 0; d < devChannels.Length; d++)
                if (deviceInterleaved[d] == null || deviceInterleaved[d].Length < (long)frames * devChannels[d])
                    throw new ArgumentException("device buffer too short");
            // where the microphone was when playback began: both run in real time, so sweep d is looked for after
            // recordedAtStart + ScheduledFrame(d) (the output and air delays come on top)
            if (pos == 0 && recordedAtStart < 0) recordedAtStart = RecordedFrames;
            for (int d = 0; d < devChannels.Length; d++) Array.Clear(deviceInterleaved[d], 0, frames * devChannels[d]);
            for (int i = 0; i < frames; i++, pos++)
            {
                if (pos < lead || pos >= total) continue;
                long rel = pos - lead;
                int d = (int)(rel / spacing) % targets.Count;
                int k = (int)(rel % spacing);
                var target = targets[d];
                if (k < sweep.Length) deviceInterleaved[target.Device][i * devChannels[target.Device] + target.Channel] =
                    target.Sub ? lowSweep[k] : sweep[k];
            }
        }

        /// <summary>Microphone samples (any channel count; the first channel is used), from the capture thread.</summary>
        public void Record(float[] interleaved, int frames, int channels) =>
            Record(interleaved, frames, channels, CaptureFlags.None);

        public void Record(float[] interleaved, int frames, int channels, CaptureFlags flags)
        {
            if (channels <= 0 || frames < 0 || interleaved == null || interleaved.Length < (long)frames * channels)
                throw new ArgumentException("invalid microphone buffer");
            int start = RecordedFrames;
            // WASAPI can flag the first packet. A later gap changes the time between
            // sweeps even if both waveforms still correlate perfectly.
            if (start != 0 && (flags & CaptureFlags.Discontinuity) != 0) interrupted = true;
            int n = Math.Min(frames, recording.Length - start);
            for (int i = 0; i < n; i++) recording[start + i] = interleaved[i * channels];
            Volatile.Write(ref recorded, start + n);
        }

        /// <summary>Finds every sweep in the recording. Devices that were not heard get Heard = false and no latency.</summary>
        public List<DeviceLatencyResult> Analyze(CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            int samples = RecordedFrames;
            int before = Math.Min((int)(0.2 * sampleRate), spacing / 4);
            var found = new List<(double Ms, double Confidence)>[targets.Count];
            for (int i = 0; i < found.Length; i++) found[i] = new List<(double, double)>();
            var results = new List<DeviceLatencyResult>();
            // sweep d is searched from a little before where it would be with no delay at all (the microphone's own
            // buffering can make it look early) to before the next sweep could begin
            int after = spacing - before;
            for (int d = 0; d < targets.Count * rounds; d++)
            {
                cancellation.ThrowIfCancellationRequested();
                int expected = Math.Max(0, recordedAtStart) + ScheduledFrame(d);
                // Keep FFT working memory bounded even for a large number of speakers.
                int start = Math.Min(samples, Math.Max(0, expected - before));
                int end = Math.Min(samples, expected + after + sweep.Length);
                var window = new float[Math.Max(0, end - start)];
                Array.Copy(recording, start, window, 0, window.Length);
                var target = targets[d % targets.Count];
                var reference = target.Sub ? lowSweep : sweep;
                var corr = Correlate(window, reference, cancellation);
                var (peak, conf) = Peak(corr, 0, expected + after - start);
                // A short overlap with the next speaker can have a large peak-to-RMS
                // ratio in an otherwise quiet window. Require a full, matching waveform.
                if (conf >= MinConfidence && !Matches(window, peak, reference)) conf = 0;
                // The loudest arrival can be a reflection. A bass sweep is too narrow to tell arrivals apart.
                if (conf >= MinConfidence && !target.Sub) peak = FirstArrival(window, reference, peak, cancellation);
                peak += start;
                found[d % targets.Count].Add((conf >= MinConfidence
                    ? (peak - ScheduledFrame(d)) * 1000.0 / sampleRate - (target.Device == 0 ? 0 : bridgeMs) : double.NaN, conf));
            }
            RemoveDrift(found);
            // One slammed door may spoil a round, not the result: most rounds must hear the speaker and agree.
            int most = rounds / 2 + 1;
            var raw = new double[targets.Count];
            for (int t = 0; t < targets.Count; t++)
            {
                var heard = found[t].Where(x => !double.IsNaN(x.Ms)).Select(x => x.Ms).ToList();
                var r = new DeviceLatencyResult { Device = targets[t].Device, Channel = PerChannel ? targets[t].Channel : -1,
                    Confidence = Median(found[t].Select(x => x.Confidence)), Heard = heard.Count >= most };
                raw[t] = r.Heard ? Median(heard) : double.NaN;
                r.Steady = !r.Heard || heard.Count(x => Math.Abs(x - raw[t]) <= SteadyMs) >= most;
                results.Add(r);
            }
            double min = double.MaxValue;
            foreach (var v in raw) if (!double.IsNaN(v)) min = Math.Min(min, v);
            for (int i = 0; i < results.Count; i++)
                results[i].LatencyMs = results[i].Heard ? Math.Round(raw[i] - min, 1) : 0;
            return results;
        }

        /// <summary>
        /// The microphone and the outputs run on different clocks. Over the seconds between two rounds that moves every
        /// speaker alike, which must not look like rounds that disagree. All speakers together give the common slope.
        /// </summary>
        void RemoveDrift(List<(double Ms, double Confidence)>[] found)
        {
            var slopes = new List<double>();
            double roundMs = 1000.0 * spacing * targets.Count / sampleRate;
            foreach (var rows in found)
                for (int a = 0; a < rows.Count; a++)
                    for (int b = a + 1; b < rows.Count; b++)
                        if (!double.IsNaN(rows[a].Ms) && !double.IsNaN(rows[b].Ms)) slopes.Add((rows[b].Ms - rows[a].Ms) / ((b - a) * roundMs));
            if (slopes.Count == 0) return;
            double slope = Median(slopes);
            if (Math.Abs(slope) > MaxDrift) return;   // not a clock: something moved, and Steady will say so
            for (int t = 0; t < found.Length; t++)
                for (int i = 0; i < found[t].Count; i++)
                    found[t][i] = (found[t][i].Ms - slope * (i * roundMs + 1000.0 * spacing * t / sampleRate), found[t][i].Confidence);
        }

        static double Median(IEnumerable<double> values)
        {
            var sorted = values.OrderBy(x => x).ToList();
            return (sorted[(sorted.Count - 1) / 2] + sorted[sorted.Count / 2]) / 2;
        }

        /// <summary>True when the channels of one device differ by more than the air path can explain. Subwoofers are left
        /// out: their crossover delays the sound and a bass sweep is measured less exactly.</summary>
        public bool SpreadTooLarge(IReadOnlyList<DeviceLatencyResult> results)
        {
            if (!PerChannel || results.Count != targets.Count) return false;
            for (int d = 0; d < Devices; d++)
            {
                double min = double.MaxValue, max = double.MinValue;
                for (int i = 0; i < results.Count; i++)
                {
                    if (targets[i].Device != d || targets[i].Sub || !results[i].Heard) continue;
                    min = Math.Min(min, results[i].LatencyMs);
                    max = Math.Max(max, results[i].LatencyMs);
                }
                if (max - min > MaxChannelSpreadMs + 0.05) return true;   // the results are rounded to 0.1 ms
            }
            return false;
        }

        /// <summary>
        /// The first arrival of the sweep at or before <paramref name="loudest"/>. Dividing the spectrum by the sweep's own
        /// gives the impulse response without the long ripple of a plain correlation, and dropping the negative
        /// frequencies gives its envelope, so an inverted arrival counts as well.
        /// </summary>
        int FirstArrival(float[] observed, float[] reference, int loudest, CancellationToken cancellation)
        {
            int from = Math.Max(0, loudest - (int)(LookBackMs * sampleRate / 1000));
            int length = Math.Min(observed.Length - from, loudest - from + reference.Length + (int)(0.05 * sampleRate));
            int n = 1;
            while (n < length + reference.Length) n <<= 1;
            var xr = new double[n]; var xi = new double[n];
            var rr = new double[n]; var ri = new double[n];
            for (int i = 0; i < length; i++) xr[i] = observed[from + i];
            for (int i = 0; i < reference.Length; i++) rr[i] = reference[i];
            Fft(xr, xi, false, cancellation);
            Fft(rr, ri, false, cancellation);
            double top = 0;
            for (int i = 0; i < n / 2; i++) top = Math.Max(top, rr[i] * rr[i] + ri[i] * ri[i]);
            double low = SweepLowHz * n / sampleRate, high = SweepHighHz(sampleRate) * n / sampleRate;
            for (int i = 0; i < n; i++)
            {
                if (i <= low || i >= high) { xr[i] = xi[i] = 0; continue; }
                double weight = 0.5 * (1 - Math.Cos(2 * Math.PI * (i - low) / (high - low))) / (rr[i] * rr[i] + ri[i] * ri[i] + 1e-3 * top);
                double a = xr[i] * rr[i] + xi[i] * ri[i];
                double b = xi[i] * rr[i] - xr[i] * ri[i];
                xr[i] = a * weight; xi[i] = b * weight;
            }
            Fft(xr, xi, true, cancellation);

            int count = Math.Min(n, loudest - from + (int)(0.001 * sampleRate) + 1);
            var envelope = new double[count];
            double max = 0;
            for (int i = 0; i < count; i++)
            {
                envelope[i] = Math.Sqrt(xr[i] * xr[i] + xi[i] * xi[i]);
                max = Math.Max(max, envelope[i]);
            }
            var sorted = (double[])envelope.Clone();
            Array.Sort(sorted);
            double threshold = Math.Max(DirectRatio * max, 5 * sorted[count / 2]);   // the median is the room noise
            for (int i = 0; i < count; i++)
            {
                if (envelope[i] < threshold) continue;
                while (i + 1 < count && envelope[i + 1] > envelope[i]) i++;
                return from + i;
            }
            return loudest;   // nothing stands out of the noise
        }

        const double SweepLowHz = 300;
        static double SweepHighHz(double sampleRate) => Math.Min(8000, sampleRate * 0.4);

        static bool Matches(float[] observed, int offset, float[] reference)
        {
            if (offset < 0 || offset > observed.Length - reference.Length) return false;
            double xy = 0, xx = 0, yy = 0;
            for (int i = 0; i < reference.Length; i++)
            {
                double x = observed[offset + i], y = reference[i];
                xx += x * x;
                yy += y * y;
                xy += x * y;
            }
            // Normalised correlation is independent of microphone gain and polarity.
            const double minMatch = 0.05;
            return xx > 0 && yy > 0 && Math.Abs(xy) >= minMatch * Math.Sqrt(xx * yy);
        }

        public bool Apply(HardwareProfile hardware, IReadOnlyList<DeviceLatencyResult> results)
        {
            if (Interrupted || results.Count != targets.Count || hardware.Devices.Count != Devices) return false;
            // The same channel counts can belong to a different endpoint or clock master.
            for (int d = 0; d < Devices; d++)
            {
                var current = hardware.Devices[d];
                var previous = measured[d];
                if (current.Channels != devChannels[d] || current.Key != previous.Key ||
                    current.EndpointId != previous.Endpoint || current.ReportedMask != previous.Mask ||
                    current.Assignments == null || !previous.Roles.SequenceEqual(current.Assignments)) return false;
            }
            if (SpreadTooLarge(results)) return false;
            var slowest = new double[Devices];
            for (int i = 0; i < results.Count; i++)
            {
                var r = results[i];
                var target = targets[i];
                if (!r.Heard || !r.Steady || r.Device != target.Device || r.Channel != (PerChannel ? target.Channel : -1) ||
                    !(r.LatencyMs >= 0 && r.LatencyMs <= 2000)) return false;
                // A sweep skips the channel's own delay, playback does not. Measuring one channel per device keeps those
                // delays, so the device has to count as later by the measured channel's own one.
                double own = PerChannel ? 0 : Math.Max(0, hardware.Devices[r.Device].Trim(target.Channel).DelayMs);
                slowest[r.Device] = Math.Max(slowest[r.Device], Math.Min(2000, Math.Round(r.LatencyMs + own, 1)));
            }
            foreach (var r in results)
            {
                var device = hardware.Devices[r.Device];
                device.LatencyMs = slowest[r.Device];
                if (PerChannel) device.Trim(r.Channel).DelayMs = Math.Round(device.LatencyMs - r.LatencyMs, 1);
            }
            return true;
        }

        /// <summary>Peak of |corr| in [lo, hi) and its ratio to the RMS of the same range.</summary>
        static (int Index, double Confidence) Peak(double[] corr, int lo, int hi)
        {
            lo = Math.Max(0, lo);
            hi = Math.Min(corr.Length, hi);
            if (hi - lo < 2) return (lo, 0);
            int best = lo;
            double max = 0, sum = 0;
            for (int i = lo; i < hi; i++)
            {
                double a = Math.Abs(corr[i]);
                sum += a * a;
                if (a > max) { max = a; best = i; }
            }
            double rms = Math.Sqrt(sum / (hi - lo));
            return (best, rms > 0 ? max / rms : 0);
        }

        /// <summary>corr[k] = Σ x[k+i]·r[i] for every lag k ≥ 0 at which r starts inside x.</summary>
        public static double[] Correlate(float[] x, float[] r, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            int n = 1;
            long length = (long)x.Length + r.Length;
            if (length > 1 << 29) throw new ArgumentException("correlation input too long");
            while (n < length) n <<= 1;
            var xr = new double[n]; var xi = new double[n];
            var rr = new double[n]; var ri = new double[n];
            for (int i = 0; i < x.Length; i++) xr[i] = x[i];
            for (int i = 0; i < r.Length; i++) rr[i] = r[i];
            Fft(xr, xi, false, cancellation);
            Fft(rr, ri, false, cancellation);
            for (int i = 0; i < n; i++)
            {
                // X · conj(R)
                double a = xr[i] * rr[i] + xi[i] * ri[i];
                double b = xi[i] * rr[i] - xr[i] * ri[i];
                xr[i] = a; xi[i] = b;
            }
            Fft(xr, xi, true, cancellation);
            var c = new double[Math.Max(0, x.Length)];
            for (int i = 0; i < c.Length; i++) c[i] = xr[i];
            return c;
        }

        /// <summary>In-place radix-2 FFT; the inverse is scaled by 1/n.</summary>
        static void Fft(double[] re, double[] im, bool inverse, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                cancellation.ThrowIfCancellationRequested();
                double ang = 2 * Math.PI / len * (inverse ? 1 : -1);
                double wr = Math.Cos(ang), wi = Math.Sin(ang);
                for (int i = 0; i < n; i += len)
                {
                    double cr = 1, ci = 0;
                    for (int k = 0; k < len / 2; k++)
                    {
                        int a = i + k, b = a + len / 2;
                        double tr = re[b] * cr - im[b] * ci, ti = re[b] * ci + im[b] * cr;
                        re[b] = re[a] - tr; im[b] = im[a] - ti;
                        re[a] += tr; im[a] += ti;
                        double ncr = cr * wr - ci * wi;
                        ci = cr * wi + ci * wr;
                        cr = ncr;
                    }
                }
            }
            if (inverse) for (int i = 0; i < n; i++) { re[i] /= n; im[i] /= n; }
        }
    }
}
