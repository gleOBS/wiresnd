using System;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace WireSnd.App.WinForms
{
    /// <summary>
    /// The log file: %AppData%\WireSnd\logs\wiresnd-yyyy-MM-dd.log. A thin static front for <see cref="AppLogWriter"/>
    /// (queueing, writes within about a second, forced flush to the disk); nothing here throws.
    /// </summary>
    static class AppLog
    {
        static AppLogWriter writer;

        public static string Folder => Writer.Folder;

        static AppLogWriter Writer
        {
            get
            {
                var w = writer;
                if (w != null) return w;
                w = new AppLogWriter(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WireSnd", "logs"));
                return Interlocked.CompareExchange(ref writer, w, null) ?? w;
            }
        }

        /// <summary>Call once at the start; safe to call again.</summary>
        public static void Start() { try { Writer.Start(); } catch (Exception) { } }

        /// <summary>Queues a line (any thread).</summary>
        public static void Write(string text) { try { Writer.Write(text); } catch (Exception) { } }

        /// <summary>Writes what is queued now, on the calling thread (before the process dies).</summary>
        public static void Flush() { try { Writer.Flush(); } catch (Exception) { } }

        /// <summary>The end of the program: writes the rest.</summary>
        public static void Stop() { try { Writer.Stop(); } catch (Exception) { } }
    }

    /// <summary>
    /// Folds identical consecutive messages (time is not part of the message): the first one passes, the repeats are
    /// counted and reported as "… повторилось N раз" when something else comes or the repeating stops.
    /// </summary>
    sealed class LogCollapser
    {
        string last;
        int repeats;
        long lastAtMs;

        /// <summary>Lines to show for <paramref name="message"/> (0, 1 or 2 lines).</summary>
        public List<string> Add(string message, long nowMs)
        {
            var r = new List<string>(2);
            if (last != null && message == last)
            {
                repeats++;
                lastAtMs = nowMs;
                return r;
            }
            string summary = Summary();
            if (summary != null) r.Add(summary);
            last = message;
            repeats = 0;
            lastAtMs = nowMs;
            r.Add(message);
            return r;
        }

        /// <summary>The summary of repeats, if the message has not repeated for <paramref name="idleMs"/>.</summary>
        public string Idle(long nowMs, long idleMs)
        {
            if (repeats == 0 || nowMs - lastAtMs < idleMs) return null;
            string s = Summary();
            repeats = 0;
            return s;
        }

        string Summary() => repeats == 0 ? null : L.T("log.repeated", repeats);

        public void Reset() { last = null; repeats = 0; }
    }
}
