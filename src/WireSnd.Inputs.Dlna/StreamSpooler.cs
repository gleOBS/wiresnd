using System;
using System.Diagnostics;
using System.IO;
using WireSnd.Core.Localization;

namespace WireSnd.Inputs.Dlna
{
    /// <summary>Reads a body of unknown length into memory, refusing what would never end.</summary>
    public static class StreamSpooler
    {
        const long MaxBytes = 256L * 1024 * 1024;
        static readonly TimeSpan LiveAfter = TimeSpan.FromSeconds(60);
        const double LiveBytesPerSecond = 80_000;

        /// <summary>The whole body, positioned at its start.</summary>
        /// <exception cref="NotSupportedException">The body is too large, or it arrives like a live stream.</exception>
        public static MemoryStream ReadAll(Stream source)
        {
            var watch = Stopwatch.StartNew();
            return ReadAll(source, MaxBytes, () => watch.Elapsed);
        }

        internal static MemoryStream ReadAll(Stream source, long maxBytes, Func<TimeSpan> elapsed)
        {
            var ms = new MemoryStream();
            var buf = new byte[65536];
            int n;
            while ((n = source.Read(buf, 0, buf.Length)) > 0)
            {
                ms.Write(buf, 0, n);
                // Internet radio has no end: after a minute, a body still arriving below twice 320 kbit/s is taken as live.
                var t = elapsed();
                bool live = t > LiveAfter && ms.Length < LiveBytesPerSecond * t.TotalSeconds;
                if (live || ms.Length > maxBytes) { ms.Dispose(); throw new NotSupportedException(L.T("mf.tooLong")); }
            }
            ms.Position = 0;
            return ms;
        }
    }
}
