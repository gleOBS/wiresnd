using System;

namespace WireSnd.Core.Simulation
{
    /// <summary>One direction of a link: base delay, exponential jitter, rare spikes, Gilbert–Elliott bursty loss.</summary>
    public sealed class LinkProfile
    {
        public string Name { get; set; } = "custom";
        public double BaseDelayMs { get; set; }
        public double JitterMeanMs { get; set; }
        public double SpikeProb { get; set; }
        public double SpikeMinMs { get; set; }
        public double SpikeMaxMs { get; set; }
        public double PGoodToBad { get; set; }
        public double PBadToGood { get; set; }
        public double LossInGood { get; set; }
        public double LossInBad { get; set; }
        public bool Fifo { get; set; } = true;

        public static LinkProfile Ideal() => new LinkProfile { Name = "ideal", BaseDelayMs = 0.1 };

        public static LinkProfile Lan() => new LinkProfile { Name = "lan", BaseDelayMs = 0.3, JitterMeanMs = 0.1 };

        /// <summary>Placeholder until stage-0 measurements of the real TL-WR740N WDS link replace these numbers.</summary>
        public static LinkProfile Wr740nWds() => new LinkProfile
        {
            Name = "wr740n-wds",
            BaseDelayMs = 2.5,
            JitterMeanMs = 2.5,
            SpikeProb = 0.01,
            SpikeMinMs = 20,
            SpikeMaxMs = 80,
            PGoodToBad = 0.004,
            PBadToGood = 0.35,
            LossInGood = 0.002,
            LossInBad = 0.6,
            Fifo = false,
        };
    }

    public sealed class GilbertElliott
    {
        readonly LinkProfile p;
        readonly Random rng;

        public bool Bad { get; private set; }

        public GilbertElliott(LinkProfile p, Random rng) { this.p = p; this.rng = rng; }

        public bool NextLost()
        {
            if (Bad) { if (rng.NextDouble() < p.PBadToGood) Bad = false; }
            else if (rng.NextDouble() < p.PGoodToBad) Bad = true;
            return rng.NextDouble() < (Bad ? p.LossInBad : p.LossInGood);
        }
    }

    /// <summary>Deterministic for a given seed, so tests are reproducible.</summary>
    public sealed class LinkSimulator
    {
        readonly LinkProfile p;
        readonly Random rng;
        readonly GilbertElliott loss;
        long lastArrivalNs = long.MinValue;

        public LinkProfile Profile => p;

        public LinkSimulator(LinkProfile profile, int seed)
        {
            p = profile;
            rng = new Random(seed);
            loss = new GilbertElliott(p, rng);
        }

        /// <returns>false if the packet is lost</returns>
        public bool Transmit(long sendNs, out long arriveNs)
        {
            bool lost = loss.NextLost();
            arriveNs = sendNs + (long)(DelayMs() * 1e6);
            if (p.Fifo && arriveNs < lastArrivalNs) arriveNs = lastArrivalNs;
            if (!lost && p.Fifo) lastArrivalNs = arriveNs;
            return !lost;
        }

        /// <summary>Delay of a packet that is never lost (e.g. for clock-sync tests).</summary>
        public double DelayMs()
        {
            double ms = p.BaseDelayMs;
            if (p.JitterMeanMs > 0) ms += -p.JitterMeanMs * Math.Log(1 - rng.NextDouble());
            if (p.SpikeProb > 0 && rng.NextDouble() < p.SpikeProb)
                ms += p.SpikeMinMs + rng.NextDouble() * (p.SpikeMaxMs - p.SpikeMinMs);
            return ms;
        }
    }
}
