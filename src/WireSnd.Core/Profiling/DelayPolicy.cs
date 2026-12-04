using System;

namespace WireSnd.Core.Profiling
{
    /// <summary>Shared playout delay D and loss-protection settings derived from measurements (plan §4, §7).</summary>
    public static class DelayPolicy
    {
        public const double FrameMs = 20;
        public const double OutputBufferMs = 20;
        public const double MarginMs = 20;
        public const int MinDelayMs = 60;
        public const int MaxDelayMs = 2000;
        public const int DefaultDelayMs = 200;   // before the first calibration

        /// <summary>D = P99.9(delay variation) + 2 × RTT_p95 (one NACK round) + frame + output buffer + margin, rounded up to 10 ms.</summary>
        public static int RecommendDelayMs(double variationP999Ms, double rttP95Ms)
        {
            if (double.IsNaN(variationP999Ms) || double.IsNaN(rttP95Ms)) return DefaultDelayMs;
            double d = variationP999Ms + 2 * rttP95Ms + FrameMs + OutputBufferMs + MarginMs;
            int r = (int)(Math.Ceiling(d / 10.0) * 10);
            return Math.Max(MinDelayMs, Math.Min(MaxDelayMs, r));
        }

        /// <summary>RED copies per packet: N-1 and N-2 by default, plus N-4 when long loss bursts are common.</summary>
        public static int RecommendRedDepth(int lossEvents, int burstsOf3OrMore)
        {
            if (lossEvents == 0) return 2;
            return burstsOf3OrMore > lossEvents * 0.1 ? 3 : 2;
        }

        /// <summary>One XOR parity packet per this many media packets.</summary>
        public static int RecommendParityGroup(double lossPct)
        {
            return lossPct > 2 ? 4 : 5;
        }
    }

    public enum DelayChange
    {
        None,
        /// <summary>The first request after start (or after a switch to auto) is taken as it is, up or down.</summary>
        First,
        /// <summary>Raised with headroom: the request rounded up to 20 ms plus 20 ms.</summary>
        Raise,
        /// <summary>Lowered after the request stayed far below the delay for minutes.</summary>
        Lower,
    }

    /// <summary>
    /// The "Auto" shared delay: follows what the sinks ask for, but calmly — every change is a hard resync in
    /// every room. Up: to the request rounded up to 20 ms plus 20 ms of headroom, at once when the shortage is
    /// plain (40 ms or more), otherwise not more often than every 30 s. Down: only when the request has stayed
    /// at least 40 ms below the delay for 5 minutes, and then to the highest request of that time plus headroom.
    /// Time is passed in (monotonic ns), so the policy is testable without waiting. Not thread-safe.
    /// </summary>
    public sealed class AutoDelayController
    {
        public const int HeadroomMs = 20;
        public const int RoundMs = 20;
        public const int ShortageMs = 40;
        public const int LowerGapMs = 40;
        public const long MinRaiseIntervalNs = 30_000_000_000L;
        public const long LowerHoldNs = 300_000_000_000L;

        int current;
        bool established;
        bool changed;
        long lastChangeNs;
        long belowSinceNs = -1;
        int belowMaxMs;

        public AutoDelayController(int currentMs) { current = Clamp(currentMs); }

        public int CurrentMs => current;

        /// <summary>Starts over from <paramref name="currentMs"/>: the next request is taken as it is.</summary>
        public void Reset(int currentMs)
        {
            current = Clamp(currentMs);
            established = false;
            changed = false;
            belowSinceNs = -1;
        }

        static int Clamp(int ms) => Math.Max(DelayPolicy.MinDelayMs, Math.Min(DelayPolicy.MaxDelayMs, ms));

        static int RoundUp(int ms) => (ms + RoundMs - 1) / RoundMs * RoundMs;

        /// <param name="wantedMs">largest delay the sinks ask for; 0 = no data</param>
        /// <param name="newMs">the delay to use when the result is not <see cref="DelayChange.None"/></param>
        public DelayChange Evaluate(long nowNs, int wantedMs, out int newMs)
        {
            newMs = current;
            if (wantedMs <= 0) { belowSinceNs = -1; return DelayChange.None; }
            int want = Clamp(wantedMs);

            if (!established)
            {
                established = true;
                if (want == current) return DelayChange.None;
                return Take(nowNs, want, DelayChange.First, out newMs);
            }

            if (want > current)
            {
                belowSinceNs = -1;
                bool plain = want - current >= ShortageMs;
                if (!plain && changed && nowNs - lastChangeNs < MinRaiseIntervalNs) return DelayChange.None;
                return Take(nowNs, Clamp(RoundUp(want) + HeadroomMs), DelayChange.Raise, out newMs);
            }

            if (want <= current - LowerGapMs)
            {
                if (belowSinceNs < 0) { belowSinceNs = nowNs; belowMaxMs = want; }
                else if (want > belowMaxMs) belowMaxMs = want;
                if (nowNs - belowSinceNs < LowerHoldNs) return DelayChange.None;

                int target = Clamp(RoundUp(belowMaxMs) + HeadroomMs);
                belowSinceNs = -1;   // either way, a new stretch starts
                if (target > current - RoundMs) return DelayChange.None;
                return Take(nowNs, target, DelayChange.Lower, out newMs);
            }

            belowSinceNs = -1;
            return DelayChange.None;
        }

        DelayChange Take(long nowNs, int ms, DelayChange kind, out int newMs)
        {
            newMs = ms;
            if (ms == current) return DelayChange.None;
            current = ms;
            changed = true;
            lastChangeNs = nowNs;
            belowSinceNs = -1;
            return kind;
        }

        /// <summary>The delay was set from outside (manual mode); follow it without counting it as a change of the policy.</summary>
        public void Follow(int ms) { current = Clamp(ms); belowSinceNs = -1; }
    }
}
