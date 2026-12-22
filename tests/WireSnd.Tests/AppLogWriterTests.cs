using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using WireSnd.App.WinForms;
using Xunit;

namespace WireSnd.Tests
{
    /// <summary>The log file writer (AppLogWriter.cs is compiled into the tests): lines reach the disk within about a second.</summary>
    public sealed class AppLogWriterTests : IDisposable
    {
        readonly string dir = Path.Combine(Path.GetTempPath(), "wiresnd-logtest-" + Guid.NewGuid().ToString("N"));

        public void Dispose() { try { Directory.Delete(dir, true); } catch (Exception) { } }

        static string ReadShared(string path)
        {
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var r = new StreamReader(f, Encoding.UTF8)) return r.ReadToEnd();
        }

        string TheFile() { var files = Directory.GetFiles(dir, "wiresnd-*.log"); return files.Length == 1 ? files[0] : null; }

        [Fact]
        public void A_line_is_on_the_disk_within_about_a_second_while_the_writer_keeps_running()
        {
            var w = new AppLogWriter(dir);
            w.Start();
            try
            {
                var sw = Stopwatch.StartNew();
                w.Write("первая строка");
                string text = "";
                while (sw.ElapsedMilliseconds < 3000)
                {
                    string f = TheFile();
                    if (f != null) { text = ReadShared(f); if (text.Contains("первая строка")) break; }
                    Thread.Sleep(20);
                }
                long took = sw.ElapsedMilliseconds;
                Assert.Contains("первая строка", text);
                Assert.True(took < 1600, "took " + took + " ms");

                // the file can be read AND copied while the program holds the log, and a second line follows
                File.Copy(TheFile(), Path.Combine(dir, "copy.txt"));
                w.Write("вторая строка");
                sw.Restart();
                while (sw.ElapsedMilliseconds < 3000 && !ReadShared(TheFile()).Contains("вторая строка")) Thread.Sleep(20);
                Assert.Contains("вторая строка", ReadShared(TheFile()));
            }
            finally { w.Stop(); }
        }

        [Fact]
        public void Without_a_Stop_nothing_more_is_needed_for_the_lines_to_be_there()
        {
            // the process "dies" here: no Stop, no Flush
            var w = new AppLogWriter(dir);
            w.Start();
            for (int i = 0; i < 50; i++) w.Write("line " + i);
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 3000 && !(TheFile() != null && ReadShared(TheFile()).Contains("line 49"))) Thread.Sleep(20);
            string text = ReadShared(TheFile());
            Assert.Contains("line 0", text);
            Assert.Contains("line 49", text);
            Assert.True(sw.ElapsedMilliseconds < 1600);
            w.Stop();
        }

        [Fact]
        public void A_failing_disk_never_throws_and_the_lines_are_written_once_it_works_again()
        {
            // the log folder is blocked by a file with the same name
            string blocker = dir + "-blocker";
            File.WriteAllText(blocker, "x");
            string folder = Path.Combine(blocker, "logs");
            try
            {
                var w = new AppLogWriter(folder, 100);
                w.Start();
                w.Write("lost?");
                Thread.Sleep(400);   // several failed attempts
                w.Flush();
                File.Delete(blocker);   // the disk comes back
                var sw = Stopwatch.StartNew();
                string text = "";
                while (sw.ElapsedMilliseconds < 3000)
                {
                    var files = Directory.Exists(folder) ? Directory.GetFiles(folder, "wiresnd-*.log") : Array.Empty<string>();
                    if (files.Length == 1) { text = ReadShared(files[0]); if (text.Contains("lost?")) break; }
                    Thread.Sleep(30);
                }
                Assert.Contains("lost?", text);
                w.Stop();
            }
            finally { try { if (File.Exists(blocker)) File.Delete(blocker); if (Directory.Exists(blocker)) Directory.Delete(blocker, true); } catch (Exception) { } }
        }

        [Fact]
        public void Stop_writes_the_rest_and_a_deleted_log_folder_is_recreated()
        {
            var w = new AppLogWriter(dir, 60000);   // the timer alone would not write for a minute
            w.Start();
            w.Write("a");
            w.Stop();
            Assert.Contains("a", ReadShared(TheFile()));

            var w2 = new AppLogWriter(dir, 100);
            w2.Start();
            w2.Write("b");
            Thread.Sleep(500);
            Directory.Delete(dir, true);
            w2.Write("c");
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 3000 && !(Directory.Exists(dir) && TheFile() != null)) Thread.Sleep(30);
            Assert.NotNull(TheFile());
            Assert.Contains("c", ReadShared(TheFile()));
            w2.Stop();
        }

        [Fact]
        public void A_new_day_and_a_big_file_start_new_files_and_old_days_are_removed()
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "wiresnd-2020-01-01.log"), "old");
            var day = new DateTime(2026, 11, 12, 10, 0, 0);
            var w = new AppLogWriter(dir, 100, 200, () => day);
            w.Start();
            for (int i = 0; i < 20; i++) { w.Write(new string('x', 50)); w.Flush(); }
            day = day.AddDays(1);
            w.Write("next day");
            w.Stop();
            Assert.False(File.Exists(Path.Combine(dir, "wiresnd-2020-01-01.log")));
            Assert.True(File.Exists(Path.Combine(dir, "wiresnd-2026-11-12.log")));
            Assert.True(File.Exists(Path.Combine(dir, "wiresnd-2026-11-12.2.log")));
            Assert.Contains("next day", File.ReadAllText(Path.Combine(dir, "wiresnd-2026-11-13.log")));
        }

        [Theory]
        [InlineData("wiresnd-2020-01-01-backup.log")]
        [InlineData("wiresnd-2020-01-01.notes.log")]
        [InlineData("wiresnd-2020-01-01.02.log")]
        [InlineData("wiresnd-2020-01-01.1.log")]
        public void CleanupOnlyRemovesFilesNamedByTheWriter(string name)
        {
            Directory.CreateDirectory(dir);
            var other = Path.Combine(dir, name);
            var rotated = Path.Combine(dir, "wiresnd-2020-01-01.12.log");
            File.WriteAllText(other, "keep");
            File.WriteAllText(rotated, "old");
            var w = new AppLogWriter(dir, now: () => new DateTime(2026, 12, 1));
            w.Start();
            w.Stop();
            Assert.False(File.Exists(rotated));
            Assert.True(File.Exists(other));
        }

        [Fact]
        public void StoppingDuringConcurrentWritesKeepsAcceptedLinesAndIgnoresLateWrites()
        {
            var w = new AppLogWriter(dir, 60000);
            w.Start();
            w.Write("accepted");
            System.Threading.Tasks.Parallel.Invoke(
                () => { for (int i = 0; i < 100; i++) w.Write("racing " + i); },
                w.Stop);
            w.Stop();
            w.Write("after stop");
            w.Flush();
            string text = ReadShared(TheFile());
            Assert.Contains("accepted", text);
            Assert.DoesNotContain("after stop", text);
        }
    }
}
