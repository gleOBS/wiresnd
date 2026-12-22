using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WireSnd.Core
{
    public sealed class JournalHistory
    {
        readonly Queue<string> entries = new Queue<string>();
        int length;
        const int Limit = 200000;
        public int Count => entries.Count;
        public int Errors { get; private set; }

        static bool Error(string line) => line.StartsWith("! ", StringComparison.Ordinal);
        public bool Add(string line)
        {
            bool trimmed = line.Length > Limit;
            if (trimmed) line = line.Substring(0, Limit);
            entries.Enqueue(line);
            if (Error(line)) Errors++;
            length += line.Length + 2;
            while (length > Limit && entries.Count > 1)
            {
                string first = entries.Dequeue();
                length -= first.Length + 2;
                if (Error(first)) Errors--;
                trimmed = true;
            }
            return trimmed;
        }

        public void Clear()
        {
            entries.Clear();
            length = Errors = 0;
        }

        public IEnumerable<string> Filter(string text, bool errorsOnly) => entries.Where(line =>
            (!errorsOnly || Error(line)) && line.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0);

        // The export has no free-form input. Never try to redact arbitrary exception text.
        public string Diagnostics(Version version, bool cinema, int outputs, int? latency, int? loss) =>
            string.Format(CultureInfo.InvariantCulture,
                "WireSnd {0}\r\nCinema={1}\r\nOutputs={2}\r\nDelayMs={3}\r\nLossPermille={4}\r\nEntries={5}\r\nErrors={6}\r\n",
                version, cinema, outputs, latency, loss, Count, Errors);
    }
}
