using System;
using WireSnd.Core.HomeCinema;
using WireSnd.Core.Localization;
using System.Drawing;
using System.Windows.Forms;
using WireSnd.App.WinForms.Ui;

namespace WireSnd.App.WinForms
{
    // The tray icon, hiding to the tray, the start in the tray and the "Программа" options.
    sealed partial class MainForm
    {
        readonly CheckBox chkAutostart, chkCloseToTray;   // toggles, made in the constructor (NewToggle)

        NotifyIcon tray;
        ToolStripMenuItem miSource, miSink;
        FormWindowState restoreState = FormWindowState.Normal;
        bool startHidden;      // --minimized: the first Show() of Application.Run is swallowed
        bool rolesStarted;     // the nodes were started without the window ever being shown
        bool exiting;          // "Выход" was chosen: the close button logic must not hide the window again
        bool closeButton;      // inside the handling of the title bar close button / Alt+F4
        string trayText;
        readonly TrayIcons trayIcons = new TrayIcons();
        Icon trayShownIcon;
        ToolStripMenuItem miSync, miOpen, miRooms, miExit, miHomeCinema;
        ToolStripMenuItem miCinemaPlay, miMusic, miSurround, miNight;
        HomeCinemaPage homeCinema;
        TrayPanel trayPanel;
        RoomsList roomsTrayList;
        readonly Timer trayClickTimer = new Timer();   // a single click waits for the double-click time

        /// <summary>Call with <c>loading</c> set, after the role checkboxes have their saved values.</summary>
        void InitTray()
        {
            Icon = AppIcon.Window;
            chkAutostart.Checked = Autostart.IsEnabled();
            chkCloseToTray.Checked = settings.CloseToTray;

            miOpen = new ToolStripMenuItem("", null, (s, e) => ShowFromTray());
            miOpen.Font = new Font(miOpen.Font, FontStyle.Bold);
            miSource = new ToolStripMenuItem("", null, (s, e) => chkSource.Checked = !chkSource.Checked) { Checked = chkSource.Checked };
            miSink = new ToolStripMenuItem("", null, (s, e) => chkSink.Checked = !chkSink.Checked) { Checked = chkSink.Checked };
            miRooms = new ToolStripMenuItem("", null, (s, e) => ShowTrayPanel());
            miSync = new ToolStripMenuItem("", null, (s, e) =>
            {
                if (groupAdapter.Available) groupAdapter.SetSyncTest(!groupAdapter.SyncTest);
            });
            miExit = new ToolStripMenuItem("", null, (s, e) => ExitApp());
            miHomeCinema = new ToolStripMenuItem("", null, (s, e) => ShowHomeCinema());
            miCinemaPlay = new ToolStripMenuItem("", null, (s, e) => ToggleCinemaFromTray());
            miMusic = new ToolStripMenuItem("", null, (s, e) => homeCinema.SetMode(FactoryPresets.StereoAll));
            miSurround = new ToolStripMenuItem("", null, (s, e) => homeCinema.SetMode(FactoryPresets.Surround));
            miNight = new ToolStripMenuItem("", null, (s, e) => homeCinema.ToggleNight());
            ToolStripSeparator cinemaTop = new ToolStripSeparator(), cinemaBottom = new ToolStripSeparator(),
                multiTop = new ToolStripSeparator(), multiBottom = new ToolStripSeparator();
            var menu = new ContextMenuStrip();
            menu.Items.AddRange(new ToolStripItem[] { miOpen, miCinemaPlay, cinemaTop, miMusic, miSurround, miNight, cinemaBottom,
                miRooms, miHomeCinema, multiTop, miSource, miSink, miSync, multiBottom, miExit });
            menu.Opening += (s, e) =>
            {
                bool cinema = settings.CinemaMode;
                foreach (var item in new ToolStripItem[] { miCinemaPlay, cinemaTop, miMusic, miSurround, miNight, cinemaBottom })
                    item.Visible = cinema;
                foreach (var item in new ToolStripItem[] { miRooms, multiTop, miSource, miSink, miSync, multiBottom })
                    item.Visible = !cinema;
                miOpen.Text = L.T(cinema ? "tray.openApp" : "tray.open");
                if (cinema)
                {
                    miCinemaPlay.Text = L.T(homeCinema.NeedsSetup ? "hc.setup" : homeCinema.Active ? "hc.stop" : "hc.start");
                    miMusic.Text = L.T("tray.music");
                    miSurround.Text = L.T("tray.surround");
                    miNight.Text = L.T("tray.night");
                    miMusic.Checked = homeCinema.ModeId == FactoryPresets.StereoAll;
                    miSurround.Checked = homeCinema.ModeId == FactoryPresets.Surround;
                    miNight.Checked = homeCinema.Night;
                    miMusic.Enabled = miSurround.Enabled = miNight.Enabled = homeCinema.CanChangeSound;
                }
                bool avail = groupAdapter.Available;
                miSync.Enabled = avail;
                miSync.Checked = avail && groupAdapter.SyncTest;
            };

            roomsTrayList = new RoomsList(roomsAdapter, c => StylePage(c, modernView), "lblNoRoomsTray", true) { Name = "roomListTray" };
            trayPanel = new TrayPanel(roomsTrayList);
            trayPanel.OpenMain += ShowFromTray;
            trayPanel.SwitchMode.Click += (s, e) =>
            {
                trayPanel.Hide();
                SwitchMode(!settings.CinemaMode);
            };
            trayPanel.Play.Click += (s, e) =>
            {
                if (settings.CinemaMode) ToggleCinemaFromTray();
                else if (chkSource.Checked || chkSink.Checked) StopMultiroom();
                else if (settings.ResumeSource || settings.ResumeSink) SetRoles(settings.ResumeSource, settings.ResumeSink);
                else { trayPanel.Hide(); ShowFromTray(); ShowPage(1); }
                RefreshTrayPanel();
            };
            trayPanel.Music.Click += (s, e) => { homeCinema.SetMode(FactoryPresets.StereoAll); RefreshTrayPanel(); };
            trayPanel.Surround.Click += (s, e) => { homeCinema.SetMode(FactoryPresets.Surround); RefreshTrayPanel(); };
            trayPanel.Night.Click += (s, e) => { homeCinema.ToggleNight(); RefreshTrayPanel(); };
            trayPanel.Mute.Click += (s, e) => { homeCinema.Muted = !homeCinema.Muted; RefreshTrayPanel(); };
            trayPanel.Volume.Scroll += (s, e) =>
            {
                if (settings.CinemaMode) homeCinema.Volume = trayPanel.Volume.Value;
                else trkVolume.Value = trayPanel.Volume.Value;
                RefreshTrayPanel();
            };
            trayPanel.OpenRooms += () => { ShowFromTray(); ShowPage(0); };
            trayClickTimer.Tick += (s, e) => { trayClickTimer.Stop(); ShowTrayPanel(); };

            chkSource.CheckedChanged += (s, e) => miSource.Checked = chkSource.Checked;
            chkSink.CheckedChanged += (s, e) => miSink.Checked = chkSink.Checked;
            chkCloseToTray.CheckedChanged += (s, e) =>
            {
                if (loading) return;
                settings.CloseToTray = chkCloseToTray.Checked;
                settings.Save();
            };
            chkAutostart.CheckedChanged += (s, e) =>
            {
                if (loading) return;
                if (Autostart.Set(chkAutostart.Checked)) return;
                Log(L.T("app.autostartFail"));
                loading = true;
                chkAutostart.Checked = Autostart.IsEnabled();
                loading = false;
            };

            trayShownIcon = trayIcons.Get(TrayState.Normal);
            tray = new NotifyIcon { Icon = trayShownIcon, ContextMenuStrip = menu, Visible = true };
            tray.MouseClick += (s, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                // the click that closed the panel (it lost the focus on mouse down) must not open it again
                if (TrayPanel.NowMs - trayPanel.ClosedAtMs < 500) return;
                trayClickTimer.Stop();
                trayClickTimer.Interval = Math.Max(50, SystemInformation.DoubleClickTime);
                trayClickTimer.Start();
            };
            tray.DoubleClick += (s, e) =>
            {
                trayClickTimer.Stop();
                trayPanel.Hide();
                if (Visible && WindowState != FormWindowState.Minimized) HideToTray();
                else ShowFromTray();
            };
            UpdateTrayText();
        }

        /// <summary>Tooltip of the tray icon: what this PC is doing right now (Windows allows 63 characters).</summary>
        void UpdateTrayText()
        {
            if (tray == null) return;
            string text = settings.CinemaMode && homeCinema != null ? homeCinema.Summary : trayTipText;
            if (text.Length > 63) text = text.Substring(0, 63);
            if (text != trayText) { trayText = text; tray.Text = text; }
            // trayState is Multiroom's; a cinema that lost its device is a problem of its own
            var icon = trayIcons.Get(settings.CinemaMode && homeCinema?.WaitingForDevice == true ? TrayState.Problem : trayState);
            if (icon != trayShownIcon) { trayShownIcon = icon; tray.Icon = icon; }
            if (trayPanel != null && trayPanel.Visible)
            {
                roomsTrayList.UpdateRooms();
                RefreshTrayPanel();
            }
        }

        void RefreshTrayPanel()
        {
            if (trayPanel == null || !trayPanel.Visible) return;
            UpdateTrayPanelTexts();
            trayPanel.Fit(false);
        }

        /// <summary>Start or stop from the tray; without speakers, the wizard.</summary>
        void ToggleCinemaFromTray()
        {
            if (homeCinema.NeedsSetup)
            {
                trayPanel.Hide();
                ShowHomeCinema();
                if (homeCinema.OutputCount == 0 && !homeCinema.SettingUp) homeCinema.Toggle();   // opens the wizard
                return;
            }
            bool starting = !homeCinema.Active;
            homeCinema.Toggle();
            if (starting && !homeCinema.Active) { trayPanel.Hide(); ShowHomeCinema(); }   // the window tells why
        }

        void UpdateTrayPanelTexts()
        {
            bool cinema = settings.CinemaMode;
            trayPanel.SetContent(cinema, cinema && homeCinema.NeedsSetup);
            trayPanel.SetTexts(inputs != null && inputs.Gate.Enabled ? inputs.NowPlaying : "",
                cinema ? homeCinema.State : L.T("mode.multi") + " · " + panelStateText);
            bool playing = cinema ? homeCinema.Active : chkSource.Checked || chkSink.Checked;
            trayPanel.SwitchMode.Text = "→ " + L.T("nav.cinema");
            if (cinema) trayPanel.SetCinema(homeCinema.ModeId, FactoryPresets.StereoAll, FactoryPresets.Surround,
                homeCinema.Night, homeCinema.Muted, homeCinema.CanChangeSound);
            trayPanel.Play.Text = cinema && homeCinema.NeedsSetup ? L.T("hc.setup") :
                !cinema && !playing && !settings.ResumeSource && !settings.ResumeSink ? L.T("tray.openApp") :
                L.T(playing ? "hc.stop" : "hc.start");
            trayPanel.SetVolume(cinema, cinema ? homeCinema.Volume : trkVolume.Value);
        }

        /// <summary>The mini-panel over the tray (one click on the icon, the item "Комнаты…"); the same call closes it.</summary>
        void ShowTrayPanel()
        {
            if (trayPanel == null || IsDisposed) return;
            if (trayPanel.Visible) { trayPanel.Hide(); return; }
            trayPanel.Modern = modernView;
            roomsTrayList.Modern = modernView;
            trayPanel.Font = modernView ? Theme.Body : Control.DefaultFont;
            StylePage(trayPanel, modernView);
            roomsTrayList.UpdateRooms();
            UpdateTrayPanelTexts();
            trayPanel.ShowNearTray(Cursor.Position);
        }

        /// <summary>Called by a second copy of the program (from a pool thread): show the window of this one.</summary>
        public void RequestShow()
        {
            try { BeginInvoke(new Action(ShowFromTray)); }
            catch (InvalidOperationException) { }   // no window yet, or it is already gone
        }

        void ShowFromTray()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = restoreState;
            Activate();
        }

        /// <summary>A field that still has the focus gets no Leave when the window is closed or hidden.</summary>
        void ApplyTypedFields()
        {
            ApplyGroupKey();
            ApplySpeakerName();
        }

        void HideToTray()
        {
            ApplyTypedFields();
            if (txtSource.Text.Trim() != settings.SourceIp) ApplyRoles();
            Hide();
            if (settings.TrayHintShown || tray == null) return;
            settings.TrayHintShown = true;
            settings.Save();
            tray.ShowBalloonTip(5000, L.T("tray.balloonTitle"), L.T("tray.balloonText", L.T("tray.exit")), ToolTipIcon.Info);
        }

        void CinemaAlert(string text)
        {
            if (!Visible) tray?.ShowBalloonTip(5000, L.T("nav.cinema"), text, ToolTipIcon.Warning);
        }

        void PlayCinemaAtLaunch()
        {
            if (settings.CinemaMode && settings.CinemaAutoPlay) homeCinema.PlayAtLaunch();
            if (!Visible && !homeCinema.Active) CinemaReadyHint();
        }

        /// <summary>Started in the tray without the automatic start, the cinema waits for a click.</summary>
        void CinemaReadyHint()
        {
            if (settings.CinemaHintShown || !settings.CinemaMode || homeCinema.OutputCount == 0) return;
            settings.CinemaHintShown = true;
            settings.Save();
            tray?.ShowBalloonTip(5000, L.T("nav.cinema"), L.T("tray.cinemaReady", L.T("hc.start")), ToolTipIcon.Info);
        }

        void ShowHomeCinema()
        {
            ShowFromTray();
            ShowPage(CinemaIndex);
        }

        void ExitApp()
        {
            exiting = true;
            Close();
        }

        /// <summary>
        /// True when the close button (or Alt+F4) should only hide the window. Windows shutdown, logoff, "Выход" and a
        /// WM_CLOSE from outside (taskkill, an installer) really close. CloseReason is not used for this: after a
        /// cancelled close WinForms keeps reporting UserClosing for a later external WM_CLOSE.
        /// </summary>
        bool CloseGoesToTray(FormClosingEventArgs e) =>
            closeButton && !exiting && settings.CloseToTray && tray != null;

        protected override void WndProc(ref Message m)
        {
            const int WM_SYSCOMMAND = 0x0112, SC_CLOSE = 0xF060;
            if (m.Msg == WM_SYSCOMMAND && ((int)m.WParam.ToInt64() & 0xFFF0) == SC_CLOSE)
            {
                closeButton = true;
                try { base.WndProc(ref m); }
                finally { closeButton = false; }
                return;
            }
            base.WndProc(ref m);
        }

        void RemoveTray()
        {
            if (tray == null) return;
            trayClickTimer.Stop();
            trayPanel?.Dispose();
            trayPanel = null;
            tray.Visible = false;
            tray.Dispose();
            tray = null;
            trayIcons.Dispose();
        }

        protected override void SetVisibleCore(bool value)
        {
            if (value && startHidden)
            {
                // Application.Run shows the main form; started in the tray, it gets a handle (for BeginInvoke) and stays hidden
                startHidden = false;
                if (!IsHandleCreated) CreateHandle();
                rolesStarted = true;
                BeginInvoke(new Action(() => ApplyRoles()));
                BeginInvoke(new Action(PlayCinemaAtLaunch));
                value = false;
            }
            base.SetVisibleCore(value);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState == FormWindowState.Minimized)
            {
                if (Visible) HideToTray();
            }
            else restoreState = WindowState;
        }
    }
}
