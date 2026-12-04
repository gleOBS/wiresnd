using System;
using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WireSnd.App.WinForms
{
    static class Program
    {
        // per logon session: one WireSnd per user desktop
        const string InstanceMutexName = @"Local\WireSnd.SingleInstance";
        const string ShowEventName = @"Local\WireSnd.ShowWindow";

        /// <summary>The main window, for the error handlers (null before it exists).</summary>
        internal static volatile MainForm Form;
        static int dumps;

        /// <summary>Full text of an exception into the log file; at most 200 per run (a loop must not fill the disk).</summary>
        static void Dump(string what, Exception ex)
        {
            try
            {
                if (Interlocked.Increment(ref dumps) <= 200) AppLog.Write(what + ":" + Environment.NewLine + ex);
                else if (dumps == 201) AppLog.Write("Слишком много исключений: подробности больше не пишутся.");
                AppLog.Flush();
            }
            catch (Exception) { }
        }

        static void InstallHandlers()
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) =>
            {
                Dump("Необработанное исключение в потоке окна", e.Exception);
                try { Form?.LogAny("Внутренняя ошибка: " + e.Exception.GetType().Name + ": " + e.Exception.Message + " (подробности в файле журнала). Работа продолжается."); }
                catch (Exception) { }
            };
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                var ex = e.ExceptionObject as Exception;
                Dump("Необработанное исключение" + (e.IsTerminating ? " (процесс завершается)" : ""),
                    ex ?? new Exception(Convert.ToString(e.ExceptionObject)));
            };
            TaskScheduler.UnobservedTaskException += (s, e) =>
            {
                Dump("Необработанное исключение задачи", e.Exception);
                e.SetObserved();
            };
        }

        [STAThread]
        static void Main(string[] args)
        {
            using (var instance = new Mutex(true, InstanceMutexName, out bool first))
            using (var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName))
            {
                if (!first)
                {
                    // a second start only brings up the window of the first one
                    AllowSetForegroundWindow(ASFW_ANY);
                    showEvent.Set();
                    return;
                }

                AppLog.Start();
                InstallHandlers();
                GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
                timeBeginPeriod(1);   // Thread.Sleep(5) in the capture loop must not round up to 15.6 ms
                try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.AboveNormal; }
                catch (Exception) { }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                // --no-firewall: the user manages the firewall rules (UDP 47000-47002 inbound) themselves
                bool manageFirewall = Array.IndexOf(args, "--no-firewall") < 0;
                // --minimized: start in the tray without showing the window (this is how autostart launches us)
                bool startHidden = Array.IndexOf(args, Autostart.MinimizedArg) >= 0;

                var form = new MainForm(manageFirewall, startHidden);
                Form = form;
                var wait = ThreadPool.RegisterWaitForSingleObject(showEvent, (s, timedOut) => form.RequestShow(), null, Timeout.Infinite, false);
                try { Application.Run(form); }
                finally
                {
                    wait.Unregister(null);
                    timeEndPeriod(1);
                    AppLog.Write("Программа закрыта.");
                    AppLog.Stop();
                }
                GC.KeepAlive(instance);
            }
        }

        const int ASFW_ANY = -1;

        [DllImport("user32.dll")]
        static extern bool AllowSetForegroundWindow(int processId);

        [DllImport("winmm.dll")]
        static extern uint timeBeginPeriod(uint ms);

        [DllImport("winmm.dll")]
        static extern uint timeEndPeriod(uint ms);
    }
}
