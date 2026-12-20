using System;
using System.Threading;
using System.Collections.Generic;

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
        public int Device;
        /// <summary>The device's own delay relative to the fastest device, ready for <see cref="OutputDevice.LatencyMs"/>.</summary>
        public double LatencyMs;
        /// <summary>Correlation peak over its surroundings; below <see cref="LatencyCalibration.MinConfidence"/> the sweep was not heard.</summary>
        public double Confidence;
        public bool Heard;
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
        readonly int[] devChannels, sweepChannels;
        readonly float[] sweep;
        readonly int lead, spacing, total;
        readonly double sampleRate, bridgeMs;
        readonly float[] recording;
        int recorded, pos;
        int recordedAtStart = -1;

        public int Devices => devChannels.Length;
        public bool Done => Volatile.Read(ref pos) >= total;
        /// <summary>Frames the playback lasts; keep recording a little longer (the slowest device's delay).</summary>
        public int TotalFrames => total;
        public int RecordedFrames => Volatile.Read(ref recorded);

        public LatencyCalibration(HardwareProfile hardware, double sampleRate, double bridgeMs, double levelDbfs = -12,
            double sweepSeconds = 0.5, double spacingSeconds = 1.5, double leadSeconds = 0.5)
        {
            if (hardware?.Devices == null || hardware.Devices.Count == 0) throw new ArgumentException("the hardware profile has no device", nameof(hardware));
            if (!(levelDbfs <= 0 && levelDbfs >= -60)) throw new ArgumentException("level must be within −60…0 dBFS", nameof(levelDbfs));
            this.sampleRate = sampleRate;
            this.bridgeMs = bridgeMs;
            devChannels = new int[hardware.Devices.Count];
            sweepChannels = new int[devChannels.Length];
            for (int d = 0; d < devChannels.Length; d++)
            {
                var device = hardware.Devices[d];
                if (device.Channels < 1 || !Speakers.ValidAssignments(device))
                    throw new ArgumentException("invalid channel layout for calibration", nameof(hardware));
                devChannels[d] = device.Channels;
                int fullRange = device.Assignments.FindIndex(x => x != "-" && x != "LFE");
                sweepChannels[d] = fullRange >= 0 ? fullRange : Math.Max(0, device.Assignments.IndexOf("LFE"));
            }
            int n = (int)Math.Round(sweepSeconds * sampleRate);
            sweep = TestSignals.LogSweep(300, Math.Min(8000, sampleRate * 0.4), sampleRate, n, Math.Pow(10, levelDbfs / 20));
            int fade = Math.Min(n / 4, (int)(0.01 * sampleRate));
            for (int i = 0; i < fade; i++)
            {
                float env = (float)(0.5 * (1 - Math.Cos(Math.PI * i / fade)));
                sweep[i] *= env;
                sweep[n - 1 - i] *= env;
            }
            lead = (int)Math.Round(leadSeconds * sampleRate);
            spacing = Math.Max(n + 1, (int)Math.Round(spacingSeconds * sampleRate));
            total = checked(lead + spacing * devChannels.Length);
            // One microphone writer. Allow startup and a trailing second, then stop growing.
            recording = new float[checked(total + (int)(sampleRate * 5))];
        }

        /// <summary>Engine frame at which the sweep of device <paramref name="d"/> starts.</summary>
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
                int d = (int)(rel / spacing);
                int k = (int)(rel % spacing);
                if (k < sweep.Length) deviceInterleaved[d][i * devChannels[d] + sweepChannels[d]] = sweep[k];
            }
        }

        /// <summary>Microphone samples (any channel count; the first channel is used), from the capture thread.</summary>
        public void Record(float[] interleaved, int frames, int channels)
        {
            if (channels <= 0 || frames < 0 || interleaved == null || interleaved.Length < (long)frames * channels)
                throw new ArgumentException("invalid microphone buffer");
            int start = RecordedFrames;
            int n = Math.Min(frames, recording.Length - start);
            for (int i = 0; i < n; i++) recording[start + i] = interleaved[i * channels];
            Volatile.Write(ref recorded, start + n);
        }

        /// <summary>Finds every sweep in the recording. Devices that were not heard get Heard = false and no latency.</summary>
        public List<DeviceLatencyResult> Analyze(CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            var rec = new float[RecordedFrames];
            Array.Copy(recording, rec, rec.Length);
            var corr = Correlate(rec, sweep, cancellation);
            var raw = new double[devChannels.Length];
            var results = new List<DeviceLatencyResult>();
            // sweep d is searched from a little before where it would be with no delay at all (the microphone's own
            // buffering can make it look early) to before the next sweep could begin
            int before = (int)(0.2 * sampleRate);
            int after = spacing - before;
            for (int d = 0; d < devChannels.Length; d++)
            {
                cancellation.ThrowIfCancellationRequested();
                int expected = Math.Max(0, recordedAtStart) + ScheduledFrame(d);
                var (peak, conf) = Peak(corr, expected - before, expected + after);
                var r = new DeviceLatencyResult { Device = d, Confidence = conf, Heard = conf >= MinConfidence };
                raw[d] = r.Heard ? (peak - ScheduledFrame(d)) * 1000.0 / sampleRate - (d == 0 ? 0 : bridgeMs) : double.NaN;
                results.Add(r);
            }
            double min = double.MaxValue;
            foreach (var v in raw) if (!double.IsNaN(v)) min = Math.Min(min, v);
            foreach (var r in results) r.LatencyMs = r.Heard ? Math.Round(raw[r.Device] - min, 1) : 0;
            return results;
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
            while (n < x.Length + r.Length) n <<= 1;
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
