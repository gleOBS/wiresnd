using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using WireSnd.Core;
using WireSnd.Core.Clock;
using WireSnd.Core.Net;
using WireSnd.Core.Profiling;

namespace WireSnd.Probe
{
    static class Program
    {
        static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

        static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            if (args.Length == 0) return Usage();

            var opt = ParseOptions(args);
            if (opt == null) return Usage();
            try
            {
                switch (args[0].ToLowerInvariant())
                {
                    case "server":
                        return RunServer(opt);
                    case "client":
                        if (args.Length < 2 || !IPAddress.TryParse(args[1], out var ip) ||
                            ip.AddressFamily != AddressFamily.InterNetwork || !TryParameters(opt, 30, out var client)) return Usage();
                        return RunClient(ip, opt, client);
                    case "selftest":
                        if (!TryParameters(opt, 10, out var local)) return Usage();
                        using (StartServer(opt))
                            return RunClient(IPAddress.Loopback, opt, local);
                    default:
                        return Usage();
                }
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                Console.Error.WriteLine("Порт UDP 47000 или 47001 занят. Закройте WireSnd (прототип) или другой экземпляр зонда.");
                return 2;
            }
        }

        static int Usage()
        {
            Console.WriteLine(@"WireSnd.Probe — зонд сети (этап 0)

  WireSnd.Probe server [--key фраза] [--unlimited]
      --key: обслуживать только узлы с этим ключом связки (клиент: те же --key). --unlimited: снять пределы
      (по умолчанию как у источника: 2 сессии, 250 000 Б/с, 60 с; для длинных прогонов, например --duration 600, нужен флаг).
      Запускать на ПК-источнике. Слушает UDP 47000 (тестовый поток) и 47001 (часы).

  WireSnd.Probe client <IP источника> [--duration 30] [--rate 50] [--size 1200] [--out папка]
      Запускать на ПК-приёмнике. Принимает поток, синхронизирует часы и печатает отчёт.
      Для критерия этапа 0 (часы через WDS 10 мин): --duration 600

  WireSnd.Probe selftest
      Сервер и клиент на этом ПК (127.0.0.1), 10 с — проверка, что всё работает.");
            return 1;
        }

        static Dictionary<string, string> ParseOptions(string[] args)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < args.Length; i++)
                if (args[i].Equals("--unlimited", StringComparison.OrdinalIgnoreCase)) d["unlimited"] = "1";
                else if (args[i].StartsWith("--"))
                {
                    if (i + 1 >= args.Length || args[i + 1].StartsWith("--") || string.IsNullOrWhiteSpace(args[i + 1])) return null;
                    d[args[i].Substring(2)] = args[++i];
                }
            return d;
        }

        static int Int(Dictionary<string, string> o, string key, int def) =>
            !o.TryGetValue(key, out var s) ? def : int.TryParse(s, out var v) ? v : 0;

        static bool TryParameters(Dictionary<string, string> opt, int seconds, out ProbeParams prm) =>
            ProbeParams.TryFromSeconds(Int(opt, "duration", seconds), Int(opt, "rate", 50), Int(opt, "size", 1200), out prm);

        sealed class ServerPair : IDisposable
        {
            public ClockSyncServer Clock;
            public ProbeServer Probe;
            public bool TimerActive;
            public void Dispose()
            {
                try { Probe?.Dispose(); }
                finally
                {
                    try { Clock?.Dispose(); }
                    finally
                    {
                        if (TimerActive) timeEndPeriod(1);
                        TimerActive = false;
                    }
                }
            }
        }

        static ServerPair StartServer(Dictionary<string, string> opt)
        {
            opt.TryGetValue("key", out string key);
            bool unlimited = opt.ContainsKey("unlimited");
            var p = new ServerPair();
            try
            {
                p.Clock = new ClockSyncServer(Ports.Clock, null, key);
                p.Probe = new ProbeServer(Ports.Media, null, unlimited, key);
                // Only the probe's packet pacing needs it; the audio path is event-driven.
                p.TimerActive = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && timeBeginPeriod(1) == 0;
            }
            catch { p.Dispose(); throw; }
            p.Probe.Log += m => Console.WriteLine(DateTime.Now.ToString("HH:mm:ss ") + m);
            return p;
        }

        static int RunServer(Dictionary<string, string> opt)
        {
            using (StartServer(opt))
            {
                Console.WriteLine(opt.ContainsKey("key") ? "Ключ связки задан: обслуживаются только узлы с этим ключом." : "Ключа связки нет: сервер открыт всем в сети.");
                Console.WriteLine(opt.ContainsKey("unlimited") ? "Без ограничений (--unlimited): до 8 сессий, любой поток и длительность." : "Пределы как у источника: не более 2 сессий, 250 000 Б/с, 60 с (шире — флаг --unlimited).");
                Console.WriteLine("Сервер зонда: UDP 47000 (поток) и 47001 (часы). Адреса этого ПК: " + string.Join(", ", LocalAddresses()));
                Console.WriteLine("Ctrl+C — выход.");
                var quit = new ManualResetEvent(false);
                Console.CancelKeyPress += (s, e) => { e.Cancel = true; quit.Set(); };
                quit.WaitOne();
            }
            return 0;
        }

        static int RunClient(IPAddress ip, Dictionary<string, string> opt, ProbeParams prm)
        {
            string outDir = opt.TryGetValue("out", out var o) ? o : Environment.CurrentDirectory;
            var clock = StopwatchClock.Instance;

            using (var cs = new ClockSyncClient(clock))
            {
                if (opt.TryGetValue("key", out string ckey)) cs.GroupKey = ckey;
                // short runs need many RTT samples for P99; long runs measure the real 4/s schedule
                cs.ForceFast = prm.DurationMs <= 60_000;
                cs.StartLog();
                cs.SetServer(new IPEndPoint(ip, Ports.Clock));

                Console.WriteLine($"Синхронизация часов с {ip} (3 с)…");
                Thread.Sleep(3000);
                var e0 = cs.Estimate;
                if (!e0.Valid)
                {
                    Console.Error.WriteLine("Нет ответа сервера часов (UDP 47001). Проверьте IP, что на источнике запущен «WireSnd.Probe server», и брандмауэр там.");
                    return 3;
                }
                Console.WriteLine(string.Format(Ru, "Смещение {0:0.000} мс, RTT мин {1:0.00} мс", e0.OffsetNs / 1e6, e0.RttMinNs / 1e6));

                using (var rx = new ProbeReceiver(new IPEndPoint(ip, Ports.Media), prm, clock))
                {
                    if (opt.TryGetValue("key", out string rkey)) rx.GroupKey = rkey;
                    rx.Start();
                    long startNs = clock.NowNs;
                    long lastPrint = 0;
                    bool warned = false;
                    while (!rx.Finished)
                    {
                        Thread.Sleep(200);
                        long elapsed = (clock.NowNs - startNs) / 1_000_000L;
                        if (elapsed > prm.DurationMs + 5000) { Console.WriteLine("Сервер не прислал завершение, заканчиваю по таймауту."); break; }
                        if (!warned && rx.Count == 0 && elapsed > 3000)
                        {
                            Console.Error.WriteLine("Поток не идёт (UDP 47000). Проверьте брандмауэр на источнике.");
                            warned = true;
                        }
                        if (elapsed - lastPrint >= 5000)
                        {
                            lastPrint = elapsed;
                            PrintStatus(elapsed / 1000.0, rx.Count, prm, cs);
                        }
                    }

                    var rec = rx.Snapshot();
                    var report = NetworkAnalyzer.Analyze(rec, cs.StopLog(), cs.PredictionErrors(), cs.Estimate);
                    var text = report.ToText();
                    Console.WriteLine();
                    Console.WriteLine(text);
                    Save(outDir, text, rec);
                    return rec.Count > 0 ? 0 : 4;
                }
            }
        }

        static void PrintStatus(double sec, int received, ProbeParams prm, ClockSyncClient cs)
        {
            var e = cs.Estimate;
            var pe = cs.PredictionErrors().Select(Math.Abs).ToArray();
            Array.Sort(pe);
            string pred = pe.Length > 0 ? string.Format(Ru, "{0:0.000} мс", Stats.Percentile(pe, 0.95) / 1e6) : "—";
            Console.WriteLine(string.Format(Ru,
                "{0,5:0} с | принято {1} | смещение {2:0.000} мс, дрейф {3:+0.0;-0.0} ppm, RTT P50 {4:0.0} мс | ошибка прогноза P95 {5}",
                sec, received, e.OffsetNs / 1e6, e.SkewPpm, e.RttP50Ns / 1e6, pred));
        }

        static void Save(string dir, string report, ProbeRecording rec)
        {
            try
            {
                Directory.CreateDirectory(dir);
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                string txt = Path.Combine(dir, $"probe-{stamp}.txt");
                string csv = Path.Combine(dir, $"probe-{stamp}-packets.csv");
                File.WriteAllText(txt, report, Encoding.UTF8);
                using (var w = new StreamWriter(csv, false, Encoding.UTF8))
                {
                    w.WriteLine("seq;src_time_ns;arrival_ns");
                    for (int i = 0; i < rec.Count; i++)
                        w.WriteLine($"{rec.Seq[i]};{rec.SrcTimeNs[i]};{rec.ArrivalNs[i]}");
                }
                Console.WriteLine("Сохранено: " + txt);
                Console.WriteLine("Сырые данные: " + csv);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Не удалось сохранить отчёт: " + ex.Message);
            }
        }

        static IEnumerable<string> LocalAddresses()
        {
            try
            {
                return Dns.GetHostAddresses(Dns.GetHostName())
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => a.ToString());
            }
            catch (SocketException) { return new string[0]; }
        }

        [DllImport("winmm.dll")]
        static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")]
        static extern uint timeEndPeriod(uint ms);
    }
}
