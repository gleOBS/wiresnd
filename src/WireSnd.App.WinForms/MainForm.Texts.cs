using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using WireSnd.App.WinForms.Ui;
using WireSnd.Core.Localization;

namespace WireSnd.App.WinForms
{
    // The language of the window: the choice (settings.ini, "Language") and the one place that puts every text of the
    // controls that are made once (ApplyTexts). The texts of the controls that ApplyView makes anew come with the rebuild.
    sealed partial class MainForm
    {
        sealed class LanguageChoice
        {
            public string Code;   // "auto", "en", "ru", "uk", "es", "de"
            // the languages are named in themselves, whatever the current language is
            public string Text => Code == L.Auto ? L.T("lang.auto") : L.In(Code, "lang.name");
            public override string ToString() => Text;
        }

        readonly ComboBox cmbLanguage = new ComboBox { Name = "cmbLanguage", DropDownStyle = ComboBoxStyle.DropDownList, Width = 240 };

        /// <summary>Call once from the constructor with <c>loading</c> set.</summary>
        void InitLanguage()
        {
            cmbLanguage.Items.Add(new LanguageChoice { Code = L.Auto });
            foreach (string code in L.Languages) cmbLanguage.Items.Add(new LanguageChoice { Code = code });
            SelectLanguage(settings.Language);
            cmbLanguage.SelectionChangeCommitted += (s, e) =>
            {
                var c = cmbLanguage.SelectedItem as LanguageChoice;
                if (c != null) ChangeLanguage(c.Code);
            };
        }

        void SelectLanguage(string code)
        {
            foreach (LanguageChoice c in cmbLanguage.Items)
                if (c.Code == code) { cmbLanguage.SelectedItem = c; return; }
            cmbLanguage.SelectedIndex = 0;
        }

        /// <summary>The user chose a language: it is saved and every text is made again, without a restart.</summary>
        void ChangeLanguage(string code)
        {
            code = L.Normalize(code);
            if (code == settings.Language) return;
            settings.Language = code;
            settings.Save();
            L.Use(code);
            // not inside the event of the combo box: ApplyView moves it to a new container
            BeginInvoke(new Action(() =>
            {
                bool was = loading;
                loading = true;
                try { ApplyTexts(); homeCinema.TranslateSetup(); }
                finally { loading = was; }
                RefreshDevices();   // the device lists hold translated words: "(default)", "disconnected"
                ApplyView();
                cmbLanguage.Focus();
                AppLog.Write(L.T("log.language", L.Language));
            }));
        }

        /// <summary>Items that show their texts through ToString: re-set so the combo box draws the new ones.</summary>
        static void RefreshItems(ComboBox cmb)
        {
            int i = cmb.SelectedIndex;
            var items = cmb.Items.Cast<object>().ToArray();
            cmb.BeginUpdate();
            try
            {
                cmb.Items.Clear();
                cmb.Items.AddRange(items);
                cmb.SelectedIndex = i;
            }
            finally { cmb.EndUpdate(); }
        }

        void ApplyRowTexts(OutputRow r)
        {
            r.Mute.Text = L.T("common.mute");
            r.Enabled.Text = L.T("out.enabled");
            r.Remove.Text = L.T("common.remove");
            r.LblName.Text = L.T("out.name");
            r.LblVolume.Text = L.T("out.volume");
            r.LblTrim.Text = L.T("out.trim");
            AlignRowLabels();
        }

        /// <summary>The three captions of an output row are as wide as the longest of them, so the fields line up in every language.</summary>
        void AlignRowLabels()
        {
            var f = settings.LegacyUi ? Control.DefaultFont : Theme.Body;
            int w = 0;
            foreach (var r in outputs)
                foreach (var l in new[] { r.LblName, r.LblVolume, r.LblTrim })
                    if (l != null) w = Math.Max(w, TextRenderer.MeasureText(l.Text, f, Size.Empty, TextFormatFlags.NoPadding).Width + 4);
            foreach (var r in outputs)
                foreach (var l in new[] { r.LblName, r.LblVolume, r.LblTrim })
                    if (l != null) l.MinimumSize = new Size(w, 0);
        }

        /// <summary>
        /// Every text of the controls made once, in the current language. The caller keeps <c>loading</c> set (the handlers
        /// stay quiet); ApplyView follows it, because the captions made inside the pages are made there.
        /// </summary>
        void ApplyTexts()
        {
            Text = L.T("app.title");
            chkSource.Text = L.T("src.toggle");
            chkSink.Text = L.T("sink.toggle");
            chkAutostart.Text = L.T("app.autostart");
            chkCloseToTray.Text = L.T("app.closeToTray");
            chkLegacyUi.Text = L.T("app.classic");
            chkDelayAuto.Text = L.T("common.auto");
            btnCalibrate.Text = L.T("btn.calibrate");
            searchLabel.Text = searchLog.AccessibleName = L.T("log.search");
            errorsOnly.Text = L.T("log.errors");
            clearLog.Text = L.T("log.clear");
            exportSummary.Text = L.T("log.export");
            btnOpenLogs.Text = L.T("btn.openLogs");
            btnCopyLog.Text = L.T("btn.copyLog");
            btnWizard.Text = L.T("app.wizard");
            btnAddOutput.Text = L.T("out.add");
            lblVersion.Text = L.T("app.version", AppVersion);

            RefreshItems(cmbBitrate);
            RefreshItems(cmbCaptureMode);
            RefreshItems(cmbCapture);
            RefreshItems(cmbInputOutput);
            RefreshItems(cmbLanguage);
            foreach (var r in outputs) { ApplyRowTexts(r); RefreshItems(r.Device); }

            chkMute.Text = L.T("common.mute");
            lblRoomsHint.Text = L.T("rooms.hint", L.T("common.mute"));
            lblSinkRoomHint.Text = L.T("rooms.sinkHint", L.T("nav.rooms"));
            lblFlyoutTitle.Text = L.T("nav.rooms");
            lblFlyoutHint.Text = L.T("rooms.flyoutHint");
            groupPage.ApplyTexts();
            groupFlyout.ApplyTexts();
            lblSyncHint.Text = GroupBlock.SyncHint + ".";
            roomsPage.Retranslate();
            roomsFlyoutList.Retranslate();

            chkShowGroupKey.Text = L.T("common.show");
            lblGroupKeyHint.Text = L.T("grp.hint");
            UpdateGroupKeyWeak();

            ApplyPlayersTexts();

            miOpen.Text = L.T("tray.open");
            miSource.Text = L.T("src.toggle");
            miSink.Text = L.T("sink.toggle");
            miRooms.Text = L.T("tray.rooms");
            miSync.Text = L.T("grp.syncBtn");
            miExit.Text = L.T("tray.exit");
            miHomeCinema.Text = L.T("hc.menu");
            if (homeCinema != null && !homeCinema.IsDisposed) homeCinema.ApplyTexts();
            trayPanel.ApplyTexts();

            // the texts that are rewritten by the timer: at once, not at the next tick
            UpdateControls();
            UpdateCaptureUi();
            statusBarText = "";
            if (IsHandleCreated) { UpdateStateSummary(NowMs); UpdateStatusBar(); UpdateTrayText(); }
        }

        void ApplyPlayersTexts()
        {
            btnInputsEnabled.Text = L.T("pl.show");
            rbAllExceptBlocked.Text = L.T("pl.allExceptBlocked");
            rbOnlyAllowed.Text = L.T("pl.onlyAllowed");
            btnAllow.Text = L.T("pl.allow");
            btnBlock.Text = L.T("pl.block");
            btnRenameDevice.Text = L.T("pl.rename");
            btnResetRule.Text = L.T("pl.resetRule");
            btnPairing.Text = L.T("pl.addDevice");
            lblPairingHint.Text = L.T("pl.pairingHint", L.T("pl.onlyAllowedLink"), L.T("pl.addDevice"), L.T("pl.refusedWord"), L.T("pl.allow"));
            lblPlayersHint.Text = L.T("pl.hint");
            lblPlayersMoreHint.Text = L.T("pl.moreHint");
            lblPlayersWarn.Text = L.T("pl.warn");
            linkOnlyAllowed.Text = L.T("pl.onlyAllowedLink");
            string[] cols = { "pl.col.device", "pl.col.service", "pl.col.rule", "pl.col.last" };
            for (int i = 0; i < cols.Length && i < lvDevices.Columns.Count; i++) lvDevices.Columns[i].Text = L.T(cols[i]);
            ApplyPlayersAdvanced();
        }
    }
}
