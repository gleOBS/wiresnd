namespace WireSnd.Core.Session
{
    /// <summary>Immutable snapshot of a sink's counters for the application's log; see <see cref="SinkNode.Snapshot"/>.</summary>
    public sealed class SinkStats
    {
        /// <summary>Deviation from the schedule, ms (filtered).</summary>
        public double ErrorMs { get; }
        /// <summary>Playback rate change, ppm.</summary>
        public double RatePpm { get; }
        /// <summary>Audio waiting in the buffer ahead of the read position, ms.</summary>
        public double BufferedMs { get; }
        /// <summary>Hard resynchronisations.</summary>
        public long Resyncs { get; }
        /// <summary>Primary packets lost lately, ‰.</summary>
        public int LossPermille { get; }
        public long RedRecovered { get; }
        public long RtxRecovered { get; }
        public long Late { get; }
        public long ConcealedFrames { get; }
        /// <summary>Delay announced by the source (the one in force), ms.</summary>
        public int SourceDelayMs { get; }
        public bool ClockValid { get; }
        public bool ClockConverged { get; }
        /// <summary>Median round trip of the clock exchange, ms; 0 without a clock.</summary>
        public double RttMs { get; }
        public double SkewPpm { get; }
        /// <summary>Media packets received.</summary>
        public long Packets { get; }
        public bool Playing { get; }
        public bool HasOutput { get; }
        /// <summary>Peak output level over the last ~200 ms, dBFS; -90 = silence.</summary>
        public int LevelDb { get; }

        public SinkStats(double errorMs, double ratePpm, double bufferedMs, long resyncs, int lossPermille, long redRecovered,
            long rtxRecovered, long late, long concealedFrames, int sourceDelayMs, bool clockValid, bool clockConverged,
            double rttMs, double skewPpm, long packets, bool playing, bool hasOutput)
            : this(errorMs, ratePpm, bufferedMs, resyncs, lossPermille, redRecovered, rtxRecovered, late, concealedFrames, sourceDelayMs,
                  clockValid, clockConverged, rttMs, skewPpm, packets, playing, hasOutput, -90) { }

        public SinkStats(double errorMs, double ratePpm, double bufferedMs, long resyncs, int lossPermille, long redRecovered,
            long rtxRecovered, long late, long concealedFrames, int sourceDelayMs, bool clockValid, bool clockConverged,
            double rttMs, double skewPpm, long packets, bool playing, bool hasOutput, int levelDb)
        {
            LevelDb = levelDb;
            ErrorMs = errorMs; RatePpm = ratePpm; BufferedMs = bufferedMs; Resyncs = resyncs; LossPermille = lossPermille;
            RedRecovered = redRecovered; RtxRecovered = rtxRecovered; Late = late; ConcealedFrames = concealedFrames;
            SourceDelayMs = sourceDelayMs; ClockValid = clockValid; ClockConverged = clockConverged; RttMs = rttMs;
            SkewPpm = skewPpm; Packets = packets; Playing = playing; HasOutput = hasOutput;
        }
    }

    /// <summary>Immutable snapshot of a source's counters; see <see cref="SourceNode.Snapshot"/>.</summary>
    public sealed class SourceStats
    {
        public int SinkCount { get; }
        /// <summary>The shared delay, ms.</summary>
        public int DelayMs { get; }
        /// <summary>Largest delay the sinks ask for, ms; 0 = no data.</summary>
        public int WantedBySinks { get; }
        public int RedDepth { get; }
        public long Retransmits { get; }
        public long FramesSent { get; }
        public long SilentFrames { get; }
        public long BytesSent { get; }
        /// <summary>Peak of the captured signal over the last ~200 ms, dBFS; -90 = silence.</summary>
        public int LevelDb { get; }

        public SourceStats(int sinkCount, int delayMs, int wantedBySinks, int redDepth, long retransmits, long framesSent,
            long silentFrames, long bytesSent)
            : this(sinkCount, delayMs, wantedBySinks, redDepth, retransmits, framesSent, silentFrames, bytesSent, -90) { }

        public SourceStats(int sinkCount, int delayMs, int wantedBySinks, int redDepth, long retransmits, long framesSent,
            long silentFrames, long bytesSent, int levelDb)
        {
            LevelDb = levelDb;
            SinkCount = sinkCount; DelayMs = delayMs; WantedBySinks = wantedBySinks; RedDepth = redDepth;
            Retransmits = retransmits; FramesSent = framesSent; SilentFrames = silentFrames; BytesSent = bytesSent;
        }
    }
}
