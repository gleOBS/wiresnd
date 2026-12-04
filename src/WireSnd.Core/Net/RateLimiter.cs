using System;

namespace WireSnd.Core.Net
{
    /// <summary>Token bucket: at most <c>rate</c> events a second on average, bursts of at most <c>burst</c>. Not thread-safe.</summary>
    public sealed class RateLimiter
    {
        readonly double perSecond, burst;
        double tokens;
        long lastNs;
        bool started;

        public RateLimiter(double perSecond, double burst)
        {
            this.perSecond = perSecond;
            this.burst = Math.Max(1, burst);
            tokens = this.burst;
        }

        public bool TryTake(long nowNs)
        {
            if (!started) { started = true; lastNs = nowNs; }
            tokens = Math.Min(burst, tokens + (nowNs - lastNs) / 1e9 * perSecond);
            lastNs = nowNs;
            if (tokens < 1) return false;
            tokens -= 1;
            return true;
        }
    }
}
