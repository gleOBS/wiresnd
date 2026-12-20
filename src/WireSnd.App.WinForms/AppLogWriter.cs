using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace WireSnd.App.WinForms
{
    /// <summary>
    /// The log file writer, without any WinForms dependency (the tests compile this file too): lines are queued and a
    /// background thread appends them to <c>wiresnd-yyyy-MM-dd.log</c> (UTF-8) every <c>interval</c> (about one second),
    /// forcing them to the disk each time (FlushFileBuffers), so a power cut loses at most the last second. The file is
    /// opened per batch with FileShare.ReadWrite | Delete and closed again: it can be read, copied or deleted while the
    /// program runs. A failing disk never throws: the batch stays queued and is retried on the next tick. The last 7 days
    /// are kept; a file over about 5 MB continues in wiresnd-yyyy-MM-dd.2.log, .3.log, …
    /// </summary>
    sealed class AppLogWriter
    {
        const int KeepDays = 7;
        const int MaxQueued = 20000;

        readonly string folder;
        readonly int intervalMs;
        readonly long maxFileBytes;
        readonly Func<DateTime> now;
        readonly object gate = new object();
        readonly List<string> queue = new List<string>();
        readonly object writeGate = new object();
        Thread thread;
        bool started, stopping;
        int lastTickMs = Environment.TickCount;
        string currentPath;
        DateTime currentDay;
        int part = 1;
        long currentSize;
        int rescue;   // a rescue flush is already queued

        public AppLogWriter(string folder, int intervalMs = 1000, long maxFileBytes = 5L * 1024 * 1024, Func<DateTime> now = null)
        {
            this.folder = folder;
            this.intervalMs = intervalMs;
            this.maxFileBytes = maxFileBytes;
            this.now = now ?? (() => DateTime.Now);
        }

        public string Folder => folder;

        public void Start()
        {
            lock (gate)
            {
                if (started) return;
                started = true;
                lastTickMs = Environment.TickCount;
            }
            try
            {
                Directory.CreateDirectory(folder);
                Cleanup();
            }
            catch (Exception) { }
            thread = new Thread(Run) { IsBackground = true, Name = "AppLog" };
            thread.Start();
        }

        /// <summary>Queues a line (any thread).</summary>
        public void Write(string text)
        {
            string line = now().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + text;
            bool stale;
            lock (gate)
            {
                if (!started || stopping) return;
                if (queue.Count >= MaxQueued) queue.RemoveAt(0);
                queue.Add(line);
                stale = unchecked(Environment.TickCount - lastTickMs) > intervalMs * 3L + 1500;
                Monitor.Pulse(gate);
            }
            // the writer thread has not come round for a long time (starved or dead): do not wait for it
            if (stale && Interlocked.Exchange(ref rescue, 1) == 0)
                ThreadPool.QueueUserWorkItem(_ => { try { Flush(); } finally { Interlocked.Exchange(ref rescue, 0); } });
        }

        /// <summary>Writes what is queued now, on the calling thread (before the process dies).</summary>
        public void Flush()
        {
            try { WriteQueued(); } catch (Exception) { }
        }

        /// <summary>The end of the program: writes the rest.</summary>
        public void Stop()
        {
            lock (gate)
            {
                if (!started) return;
                stopping = true;
                Monitor.Pulse(gate);
            }
            try { thread?.Join(2000); } catch (Exception) { }
            Flush();
        }

        void Run()
        {
            while (true)
            {
                // The queue is the wake-up condition. A write before the worker
                // starts waiting must not be lost, even during shutdown.
                lock (gate)
                {
                    if (queue.Count == 0 && !stopping) Monitor.Wait(gate, intervalMs);
                }
                Flush();
                lock (gate) if (stopping) return;
                // a burst of lines is written together: wait a little before the next round
                Thread.Sleep(Math.Min(intervalMs, 200));
            }
        }

        void WriteQueued()
        {
            lock (writeGate)
            {
                List<string> batch;
                lock (gate)
                {
                    lastTickMs = Environment.TickCount;
                    if (queue.Count == 0) return;
                    batch = new List<string>(queue);
                    queue.Clear();
                }
                var sb = new StringBuilder();
                foreach (var l in batch) sb.Append(l).Append("\r\n");
                byte[] bytes = new UTF8Encoding(false).GetBytes(sb.ToString());
                if (!Append(bytes))
                {
                    // the disk is not available: keep the lines for the next try (bounded), carry on silently
                    lock (gate)
                    {
                        queue.InsertRange(0, batch);
                        if (queue.Count > MaxQueued) queue.RemoveRange(0, queue.Count - MaxQueued);
                    }
                }
            }
        }

        bool Append(byte[] bytes)
        {
            try
            {
                DateTime today = now().Date;
                if (currentPath == null || today != currentDay)
                {
                    currentDay = today;
                    part = 1;
                    currentPath = PathFor(today, part);
                    currentSize = SizeOf(currentPath);
                    while (currentSize >= maxFileBytes) { part++; currentPath = PathFor(today, part); currentSize = SizeOf(currentPath); }
                    try { Cleanup(); } catch (Exception) { }
                }
                else if (currentSize >= maxFileBytes)
                {
                    part++;
                    currentPath = PathFor(today, part);
                    currentSize = 0;
                }
                Directory.CreateDirectory(folder);
                using (var f = new FileStream(currentPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                {
                    f.Write(bytes, 0, bytes.Length);
                    f.Flush(true);   // to the disk itself, not just the cache: a power cut must not eat it
                }
                currentSize += bytes.Length;
                return true;
            }
            catch (Exception)
            {
                currentPath = null;   // look at the folder again next time (it may have been deleted)
                return false;
            }
        }

        static long SizeOf(string path)
        {
            var fi = new FileInfo(path);
            return fi.Exists ? fi.Length : 0;
        }

        string PathFor(DateTime day, int part) =>
            Path.Combine(folder, "wiresnd-" + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + (part > 1 ? "." + part.ToString(CultureInfo.InvariantCulture) : "") + ".log");

        void Cleanup()
        {
            DateTime oldest = now().Date.AddDays(-(KeepDays - 1));
            foreach (string f in Directory.GetFiles(folder, "wiresnd-*.log"))
            {
                string n = Path.GetFileName(f);
                if (n.Length < 22) continue;
                if (!DateTime.TryParseExact(n.Substring(8, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) continue;
                if (d >= oldest) continue;
                // A dated backup or export can also match the wildcard. Only remove
                // names that this writer actually generates, including rotated parts.
                int number = 1;
                if (n.Length > 22 && (n.Length < 24 || n[18] != '.' ||
                    !int.TryParse(n.Substring(19, n.Length - 23), NumberStyles.None, CultureInfo.InvariantCulture, out number)))
                    continue;
                if (string.Equals(n, Path.GetFileName(PathFor(d, number)), StringComparison.Ordinal))
                    try { File.Delete(f); } catch (Exception) { }
            }
        }
    }
}
