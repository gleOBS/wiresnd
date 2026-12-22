using System;
using WireSnd.Core.Localization;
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
                else if (dumps == 201) AppLog.Write(L.T("app.tooManyEx"));
                AppLog.Flush();
            }
            catch (Exception) { }
        }

        static void InstallHandlers()
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) =>
            {
                Dump(L.T("app.exUi"), e.Exception);
                try { Form?.LogAny(L.T("app.internalErr", e.Exception.GetType().Name, e.Exception.Message)); }
                catch (Exception) { }
            };
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                var ex = e.ExceptionObject as Exception;
                Dump(L.T(e.IsTerminating ? "app.exTerminating" : "app.exUnhandled"),
                    ex ?? new InvalidOperationException(Convert.ToString(e.ExceptionObject, L.Culture)));
            };
            TaskScheduler.UnobservedTaskException += (s, e) =>
            {
                Dump(L.T("app.exTask"), e.Exception);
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
                // Match only a successful timer request, including startup failures.
                bool timerActive = timeBeginPeriod(1) == 0;
                try
                {
                    try
                    {
                        using (var process = Process.GetCurrentProcess())
                            process.PriorityClass = ProcessPriorityClass.AboveNormal;
                    }
                    catch (Exception) { }

                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    // --no-firewall: the user manages the firewall rules themselves.
                    bool manageFirewall = Array.IndexOf(args, "--no-firewall") < 0;
                    bool startHidden = Array.IndexOf(args, Autostart.MinimizedArg) >= 0;

                    using (var form = new MainForm(manageFirewall, startHidden))
                    {
                        Form = form;
                        Application.AddMessageFilter(new Ui.PageWheel(form));
                        var wait = ThreadPool.RegisterWaitForSingleObject(showEvent, (s, timedOut) => form.RequestShow(), null, Timeout.Infinite, false);
                        try { Application.Run(form); }
                        finally
                        {
                            wait.Unregister(null);
                            Form = null;
                        }
                    }
                    AppLog.Write(L.T("app.closed"));
                    AppLog.Stop();
                }
                finally
                {
                    if (timerActive) _ = timeEndPeriod(1);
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
