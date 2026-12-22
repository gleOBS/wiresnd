using System;
using WireSnd.Core.Localization;
using System.Drawing;
using System.Net.Sockets;
using System.Windows.Forms;
using WireSnd.Core.Audio;
using WireSnd.Core.Session;
using WireSnd.Platform.Windows;

namespace WireSnd.App.WinForms
{
    // Starting the nodes (ApplyRoles) and the recovery of the audio devices without a restart of the program.
    //
    // Output (WasapiRender) failed: only that output's sink.SetOutput(null), then SetOutput(new WasapiRender) with a growing
    // pause (2, 5, 10 s, then every 10 s); the other outputs, the SourceNode and the sockets are not touched. A device chosen
    // in the settings that is gone is waited for (nothing is switched to another one); "default" opens whatever is the
    // default then. Capture failed: source.SetCapture(null), then SetCapture(new capture) by the same schedule; the
    // SourceNode, its stream and the local sinks stay. A full restart (ApplyRoles) is only for the role toggles, the
    // quality (codec) and the manual address of the source.
    sealed partial class MainForm
    {
        const string ModeDevice = "device", ModeProcess = "process";

        sealed class CaptureModeChoice
        {
            public string Mode;
            public bool Supported = true;
            public string Text => Mode == ModeProcess
                ? L.T("capmode.process") + (Supported ? "" : L.T("capmode.unavailable"))
                : L.T("capmode.device");
            public override string ToString() => Text;
        }

        static int BackoffMs(int attempt) => attempt <= 0 ? 2000 : attempt == 1 ? 5000 : 10000;

        /// <summary>Runs on the UI thread whatever thread the WASAPI event came from.</summary>
        void PostUi(Action a)
        {
            try { if (!IsDisposed && IsHandleCreated) BeginInvoke(a); }
            catch (InvalidOperationException) { }   // the window is gone
        }

        WasapiRender NewRender(OutputRow r, string id)
        {
            var w = new WasapiRender(id);
            w.Failed += ex => PostUi(() => OutputFailed(r, w, ex));
            return w;
        }

        /// <summary>The selected device exists now (the default one: there is a default).</summary>
        static bool DeviceAvailable(string id)
        {
            try
            {
                if (id == null) return WasapiDevices.DefaultRenderId() != null;
                foreach (var d in WasapiDevices.RenderDevices()) if (d.Id == id) return true;
                return false;
            }
            catch (Exception) { return false; }
        }

        // ---- capture --------------------------------------------------------------------------------------------

        IAudioCapture curCapture;
        bool capFailing, capTrying;
        long capFailStartMs, capNextTryMs, capTryStartMs;
        int capAttempt;

        static string FormatOf(IAudioCapture c) =>
            (c as WasapiLoopbackCapture)?.FormatDescription ?? (c as WasapiProcessLoopbackCapture)?.FormatDescription;

        IAudioCapture MakeCapture()
        {
            IAudioCapture c;
            if (settings.CaptureMode == ModeProcess)
            {
                var pc = new WasapiProcessLoopbackCapture();
                pc.Failed += ex => PostUi(() => CaptureFailed(pc, ex));
                c = pc;
            }
            else
            {
                var dc = new WasapiLoopbackCapture(SelectedId(cmbCapture));
                dc.Failed += ex => PostUi(() => CaptureFailed(dc, ex));
                c = dc;
            }
            curCapture = c;
            return c;
        }

        /// <summary>The process mode needs Windows 10 2004+ and a working activation; null = fine, else the reason.</summary>
        static string ProcessModeProblem()
        {
            try
            {
                if (!WasapiProcessLoopbackCapture.IsSupported) return L.T("cap.needWin");
                return WasapiProcessLoopbackCapture.Probe();
            }
            catch (Exception ex) { return ex.Message; }
        }

        void SetCaptureModeUi(string mode)
        {
            bool was = loading;
            loading = true;
            try
            {
                settings.CaptureMode = mode;
                foreach (CaptureModeChoice c in cmbCaptureMode.Items) if (c.Mode == mode) cmbCaptureMode.SelectedItem = c;
                UpdateCaptureUi();
            }
            finally { loading = was; }
        }

        void UpdateCaptureUi()
        {
            bool proc = settings.CaptureMode == ModeProcess;
            cmbCapture.Enabled = !proc;
            lblCaptureHint.Text = proc
                ? L.T("cap.processHint")
                : WasapiProcessLoopbackCapture.IsSupported ? ""
                : L.T("cap.unavailableHint");
            lblCaptureHint.Visible = lblCaptureHint.Text.Length > 0;
        }

        void CaptureModeSelected()
        {
            if (loading) return;
            var choice = cmbCaptureMode.SelectedItem as CaptureModeChoice;
            if (choice == null) return;
            if (!choice.Supported)
            {
                SetCaptureModeUi(settings.CaptureMode);
                return;
            }
            if (choice.Mode == settings.CaptureMode) return;
            if (choice.Mode == ModeProcess)
            {
                var old = Cursor.Current;
                Cursor.Current = Cursors.WaitCursor;
                string why = ProcessModeProblem();
                Cursor.Current = old;
                if (why != null)
                {
                    LogError(L.T("cap.procFail", why));
                    SetCaptureModeUi(ModeDevice);
                    return;
                }
            }
            SetCaptureModeUi(choice.Mode);
            Log(L.T("cap.modeLog", choice.Text));
            SaveSettings();
            ResetCaptureFailure();
            if (source != null) { ReplaceCapture(); ReconcileOutputs(); }
        }

        /// <summary>The user chose another capture device: only the capture is replaced.</summary>
        void CaptureDeviceSelected()
        {
            if (loading) return;
            SaveSettings();
            ResetCaptureFailure();
            if (source != null) { ReplaceCapture(); ReconcileOutputs(); }
        }

        void ResetCaptureFailure() { capFailing = capTrying = false; capAttempt = 0; }

        /// <summary>Hot replacement: the source, its sockets and the local sinks stay.</summary>
        void ReplaceCapture()
        {
            var s = source;
            if (s == null) return;
            var cap = MakeCapture();
            try { s.SetCapture(cap); }
            catch (Exception ex)
            {
                AppLog.Write("SetCapture: " + ex);
                // Start can throw before the worker can raise Failed. The replacement
                // is already attached, so use the same fallback or retry path.
                if (s == source) CaptureFailed(cap, ex);
            }
        }

        void CaptureFailed(IAudioCapture c, Exception ex)
        {
            if (c != curCapture || source == null) return;
            if (c is WasapiProcessLoopbackCapture)
            {
                LogError(L.T("cap.procFailed", ex.Message));
                SetCaptureModeUi(ModeDevice);
                SaveSettings();
                ResetCaptureFailure();
                ReplaceCapture();
                ReconcileOutputs();
                return;
            }
            if (!capFailing)
            {
                capFailing = true;
                capFailStartMs = NowMs;
                capAttempt = 0;
                LogError(L.T("cap.unavail", ex.Message));
                capNextTryMs = NowMs + BackoffMs(capAttempt++);
            }
            capTrying = false;
            curCapture = null;
            try { source.SetCapture(null); }
            catch (Exception e) { AppLog.Write("SetCapture(null): " + e); }
        }

        // ---- roles ----------------------------------------------------------------------------------------------

        /// <summary>Rebuilds the nodes for the current toggles; every enabled output gets its own sink.</summary>
        void ApplyRoles()
        {
            if (loading) return;
            if (settings.GroupKeyUnreadable && (chkSource.Checked || chkSink.Checked))
            {
                LogError(L.T("grp.unreadable"));
                SetRoles(false, false);
                return;
            }
            if (!CanPlayMultiroom()) { UpdateControls(); SaveSettings(); return; }
            StopAll();
            SaveSettings();
            calibratedFor = null;
            ResetCaptureFailure();
            foreach (var r in outputs) { r.Failing = false; r.Attempt = 0; r.FmtLogged = null; }
            lastKeyLogged = GroupKeyStatus.Off;

            bool wantSource = chkSource.Checked;
            openedDefaultId = WasapiDevices.DefaultRenderId();
            netGroup = new SinkGroup();
            ManualIp(true);

            try
            {
                if (wantSource)
                {
                    if (settings.CaptureMode == ModeProcess)
                    {
                        string why = ProcessModeProblem();
                        if (why != null)
                        {
                            LogError(L.T("cap.procUnavail", why));
                            SetCaptureModeUi(ModeDevice);
                            SaveSettings();
                        }
                    }
                    var capture = MakeCapture();
                    source = new SourceNode(capture, new SourceOptions
                    {
                        Name = Environment.MachineName,
                        Bitrate = settings.Bitrate,
                        DelayAuto = settings.DelayAuto,
                        DelayMs = settings.DelayMs,
                        GroupKey = settings.GroupKey,
                    });
                    source.Log += Log;
                }
                source?.Start();
                sinkActive = chkSink.Checked;
                ReconcileOutputs();
                if (source != null)
                    Log(L.T("cap.started", settings.CaptureMode == ModeProcess
                        ? L.T("cap.startedProc")
                        : L.T("cap.startedDev", cmbCapture.SelectedItem)));
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                LogError(L.T("cap.portsBusy"));
                StopAll();
            }
            catch (Exception ex)
            {
                LogError(L.T("cap.startFail", ex.Message));
                StopAll();
            }
            UpdateControls();
        }

        // ---- the outputs ----------------------------------------------------------------------------------------

        void OutputFailed(OutputRow r, WasapiRender render, Exception ex)
        {
            if (render != r.Render || r.Sink == null) return;   // an old output, already replaced
            r.Render = null;
            r.TryRender = null;
            if (!r.Failing)
            {
                r.Failing = true;
                r.FailStartMs = NowMs;
                r.Attempt = 0;
                LogError(L.T("out.unavail", Quoted(r), ex.Message));
                ScheduleOutputTry(r);
            }
            try { r.Sink.SetOutput(null); }
            catch (Exception e) { AppLog.Write("SetOutput(null): " + e); }
        }

        static void ScheduleOutputTry(OutputRow r)
        {
            r.NextTryMs = NowMs + BackoffMs(r.Attempt);
            r.Attempt++;
        }

        void TryReopenOutput(OutputRow r)
        {
            long now = NowMs;
            var sink = r.Sink;
            if (sink == null) return;
            if (r.Render != null)
            {
                if (now - r.TryStartMs < 15000) return;   // an attempt is still being opened
                try { sink.SetOutput(null); } catch (Exception) { }
                r.Render = null;
            }
            ScheduleOutputTry(r);
            string id = r.DeviceId;
            if (!DeviceAvailable(id)) return;   // the chosen device is not there: wait for it
            try
            {
                var w = NewRender(r, id);
                r.Render = r.TryRender = w;
                r.TryStartMs = now;
                sink.SetOutput(w);
            }
            catch (Exception ex)
            {
                r.Render = r.TryRender = null;
                AppLog.Write(L.T("out.tryFail", Quoted(r), ex.Message));
            }
        }

        /// <summary>Opens the output on <paramref name="outId"/> at once, without restarting anything else.</summary>
        void OpenOutput(OutputRow r, string outId)
        {
            var sink = r.Sink;
            if (sink == null) return;
            r.Failing = false;
            r.Attempt = 0;
            r.TryRender = null;
            var w = NewRender(r, outId);
            r.Render = w;
            try { sink.SetOutput(w); }
            catch (Exception ex)
            {
                r.Render = null;
                r.Failing = true;
                r.FailStartMs = NowMs;
                r.Attempt = 0;
                LogError(L.T("out.unavail", Quoted(r), ex.Message));
                ScheduleOutputTry(r);
            }
        }

        /// <summary>Four times a second: retries and the confirmation of a recovery.</summary>
        void UpdateRecovery(long now)
        {
            foreach (var r in outputs)
            {
                if (!r.Failing || r.Sink == null) continue;
                var t = r.TryRender;
                if (t != null && t == r.Render && t.FormatDescription != null && now - r.TryStartMs >= 1000)
                {
                    r.Failing = false;
                    r.TryRender = null;
                    r.Attempt = 0;
                    Log(L.T("out.restored", Quoted(r), Math.Max(1, (now - r.FailStartMs + 500) / 1000)));
                }
                else if (now >= r.NextTryMs) TryReopenOutput(r);
            }
            if (capFailing && source != null)
            {
                if (capTrying && curCapture != null && FormatOf(curCapture) != null && now - capTryStartMs >= 1000)
                {
                    capFailing = capTrying = false;
                    capAttempt = 0;
                    Log(L.T("cap.restored", Math.Max(1, (now - capFailStartMs + 500) / 1000)));
                }
                else if (now >= capNextTryMs && (!capTrying || now - capTryStartMs > 15000))
                {
                    capNextTryMs = now + BackoffMs(capAttempt++);
                    if (DeviceAvailable(SelectedId(cmbCapture)))
                    {
                        capTrying = true;
                        capTryStartMs = now;
                        ReplaceCapture();
                    }
                }
            }
        }

        /// <summary>The default device of Windows changed (checked every 2 s by Tick).</summary>
        void CheckDefaultDevice(long now)
        {
            if (now < nextDeviceCheckMs || (source == null && !AnySinkRunning)) return;
            nextDeviceCheckMs = now + 2000;
            string def = WasapiDevices.DefaultRenderId();
            if (def == null || def == openedDefaultId) return;
            bool capDef = source != null && settings.CaptureMode == ModeDevice && SelectedId(cmbCapture) == null;
            bool outDef = false;
            foreach (var r in outputs) if (r.Sink != null && r.DeviceId == null) outDef = true;
            openedDefaultId = def;
            if (!capDef && !outDef) { ReconcileOutputs(); return; }
            Log(L.T("dev.defaultChanged"));
            if (capDef) { ResetCaptureFailure(); ReplaceCapture(); }
            foreach (var r in outputs)
                if (r.Sink != null && r.DeviceId == null && !IsLoop(r)) OpenOutput(r, null);
            ReconcileOutputs();
        }
    }
}
