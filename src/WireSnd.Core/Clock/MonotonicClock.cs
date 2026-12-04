using System.Diagnostics;

namespace WireSnd.Core.Clock
{
    /// <summary>Monotonic time in nanoseconds. Everything platform-specific about time sits behind this.</summary>
    public interface IMonotonicClock
    {
        long NowNs { get; }
    }

    /// <summary>QueryPerformanceCounter on Windows, CLOCK_MONOTONIC elsewhere.</summary>
    public sealed class StopwatchClock : IMonotonicClock
    {
        public static readonly StopwatchClock Instance = new StopwatchClock();

        static readonly long Freq = Stopwatch.Frequency;

        public long NowNs
        {
            get
            {
                // integer split keeps full precision; ticks * 1e9 would overflow after a few weeks of uptime
                long t = Stopwatch.GetTimestamp();
                long sec = t / Freq, rem = t % Freq;
                return sec * 1_000_000_000L + rem * 1_000_000_000L / Freq;
            }
        }
    }
}
