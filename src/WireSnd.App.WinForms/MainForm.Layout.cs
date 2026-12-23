using System;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using WireSnd.App.WinForms.Ui;

namespace WireSnd.App.WinForms
{
    // The two views of the window. Every control is made once (in the field initialisers and the constructor) and keeps
    // its handlers; BuildModern() and BuildLegacy() only create containers and put those controls into them, so the view
    // can be switched in place (ApplyView) without losing a value and without touching the audio.
    sealed partial class MainForm
    {
        readonly Label sourceSignal = new Label { AutoSize = true, Tag = "bold" };
        readonly Label receiveHealth = new Label { AutoSize = true, Tag = "bold" };

        const int NavWidth = 248;

        static string[] PageTitles => new[] { L.T("nav.rooms"), L.T("nav.source"), L.T("nav.sink"), L.T("nav.players"), L.T("nav.cinema"), L.T("nav.app"), L.T("nav.log") };
        static readonly string[] PageNames = { "pageRooms", "pageSource", "pageSink", "pagePlayers", "pageCinema", "pageApp", "pageLog" };
        // Segoe MDL2 Assets (Windows 10): globe, home, headphones, phone, settings, document
        static readonly string[] PageGlyphs = { "", "", "", "", "", "", "" };

        readonly Label lblStatusBar = new Label { AutoEllipsis = true };
        readonly Label lblVersion = new Label { AutoSize = true };
        readonly Label lblPageTitle = new Label { AutoSize = true, Tag = "title" };

        CheckBox chkLegacyUi, chkDark;
        Panel viewRoot, playersRoot;
        NavList nav;
        TabControl tabs;
        readonly List<Control> pageHosts = new List<Control>();
        int pageIndex;
        bool modernView, viewBuilt;
        float uiScale = 1f;   // 1 while the constructor builds (the first layout pass scales it), the DPI factor on every later build

        /// <summary>Pixels of the layout being built.</summary>
        int S(int v) => (int)Math.Round(v * uiScale);

        /// <summary>Device pixels now, for controls made while the program runs.</summary>
        int Dp(int v) => (int)Math.Round(v * DeviceDpi / 96f);

        /// <summary>A main on/off switch: a Windows 10 toggle in the modern view, a plain check box in the classic one.</summary>
        ToggleSwitch NewToggle(string text, string name) =>
            new ToggleSwitch { Text = text, Name = name, AutoSize = true, Modern = !settings.LegacyUi };

        /// <summary>Names for tests and automation.</summary>
        void InitNames()
        {
            cmbCapture.Name = "cmbCapture";
            cmbBitrate.Name = "cmbBitrate";
            chkDelayAuto.Name = "chkDelayAuto";
            numDelay.Name = "numDelay";
            lblDelayHint.Name = "lblDelayHint";
            cmbOutput.Name = "cmbOutput";
            txtSource.Name = "txtSource";
            txtRoom.Name = "txtRoom";
            trkVolume.Name = "trkVolume";
            lblVolume.Name = "lblVolume";
            chkMute.Name = "chkMute";
            numTrim.Name = "numTrim";
            btnCalibrate.Name = "btnCalibrate";
            lblSinkDelay.Name = "lblSinkDelay";
            lblHint.Name = "lblHint";
            lblWarn.Name = "lblWarn";
            lblStatus.Name = "lblStatus";
            log.Name = "txtLog";
            lblStatusBar.Name = "lblStatusBar";
            lblVersion.Name = "lblVersion";
            lblPageTitle.Name = "lblPageTitle";
        }

        /// <summary>Call once with <c>loading</c> set, before the first ApplyView.</summary>
        void InitView()
        {
            chkLegacyUi.Checked = settings.LegacyUi;
            chkLegacyUi.CheckedChanged += (s, e) =>
            {
                if (loading) return;
                settings.LegacyUi = chkLegacyUi.Checked;
                settings.Save();
                // not inside the click that is being handled: the toggle itself moves to the new layout
                BeginInvoke(new Action(() => { ApplyView(); chkLegacyUi.Focus(); }));
            };
            lblStatusBar.TextAlign = ContentAlignment.MiddleLeft;
            lblStatus.Tag = "mono";
            log.Tag = "monoModern";
            lblWarn.Visible = lblWarn.Text.Length > 0;
            lblWarn.TextChanged += (s, e) => lblWarn.Visible = lblWarn.Text.Length > 0;
        }

        static string AppVersion
        {
            get
            {
                var a = typeof(MainForm).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
                string v = a?.InformationalVersion ?? "first";
                int plus = v.IndexOf('+');   // build metadata after the version is not for people
                return plus > 0 ? v.Substring(0, plus) : v;
            }
        }

        /// <summary>Every control that carries state or handlers and must survive a switch of the view.</summary>
        IEnumerable<Control> SharedControls()
        {
            yield return sourceSignal; yield return receiveHealth;
            yield return chkSource; yield return cmbCapture; yield return cmbBitrate;
            yield return chkDelayAuto; yield return numDelay; yield return lblDelayHint;
            yield return lblHint; yield return lblWarn;
            yield return roomsPage; yield return lblRoomsHint; yield return lblSinkRoomHint; yield return btnRoomsMenu;
            yield return searchLabel; yield return searchLog; yield return errorsOnly; yield return clearLog; yield return exportSummary;
            yield return btnOpenLogs; yield return btnCopyLog;
            yield return cmbCaptureMode; yield return lblCaptureHint; yield return meterCapture;
            yield return groupPage; yield return lblSyncHint;
            yield return chkSink; yield return outputsPanel; yield return btnAddOutput; yield return lblOutputsNote;
            yield return txtSource; yield return btnCalibrate; yield return lblSinkDelay;
            yield return lblSourceInfo; yield return lblKeyState;
            yield return txtGroupKey; yield return chkShowGroupKey; yield return lblGroupKeyHint;
            yield return chkAutostart; yield return chkCloseToTray; yield return chkLegacyUi; yield return chkDark; yield return lblVersion;
            yield return btnWizard; yield return lblGroupKeyWeak; yield return cmbLanguage;
            yield return lblStatus; yield return log; yield return lblStatusBar; yield return lblPageTitle;
            yield return playersRoot;
            yield return homeCinema;
        }

        /// <summary>
        /// (Re)builds the layout for <c>settings.LegacyUi</c> in place: the shared controls are taken out of the old
        /// containers, the old containers go away, new ones are built around the same controls. Nothing is stopped
        /// or restarted, no value is rewritten; <c>loading</c> keeps the handlers quiet meanwhile.
        /// </summary>
        void ApplyView()
        {
            bool modern = !settings.LegacyUi;
            Theme.Dark = modern && settings.DarkTheme;
            chkDark.Enabled = modern;
            chkDark.Text = L.T("app.dark");
            bool wasLoading = loading;
            loading = true;
            SuspendLayout();
            try
            {
                foreach (var c in SharedControls()) c?.Parent?.Controls.Remove(c);
                if (viewRoot != null) { Controls.Remove(viewRoot); viewRoot.Dispose(); viewRoot = null; }
                nav = null; tabs = null; pageHosts.Clear();
                if (btnRoomsMenu.Parent != null) btnRoomsMenu.Parent.Controls.Remove(btnRoomsMenu);

                modernView = modern;
                uiScale = viewBuilt ? DeviceDpi / 96f : 1f;
                Font = modern ? Theme.Body : Control.DefaultFont;
                if (modern) BackColor = Theme.Content; else ResetBackColor();

                viewRoot = WithModeBar(modern ? BuildModern() : BuildLegacy());
                viewRoot.Dock = DockStyle.Fill;
                Controls.Add(viewRoot);
                StylePage(viewRoot, modern);
                viewBuilt = true;
                StylePage(flyout, modern);
                LayoutFlyout();   // after the styling: the heights of the heading and the hint depend on the fonts
                StyleRoomsButton(modern);
                if (trayPanel != null) { trayPanel.Modern = modern; roomsTrayList.Modern = modern; }
            }
            finally
            {
                ResumeLayout(true);
                loading = wasLoading;
            }
            ShowPage(pageIndex);
        }

        /// <summary>A scaled change of the monitor DPI: the layout is rebuilt for the new DPI.</summary>
        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            if (viewBuilt && IsHandleCreated) BeginInvoke(new Action(ApplyView));
        }

        // ---- modern -------------------------------------------------------------------------------------------

        TableLayoutPanel BuildModern()
        {
            var root = new TableLayoutPanel
            {
                Name = "viewModern", ColumnCount = 1, RowCount = 3, BackColor = Theme.Content, Margin = Padding.Empty,
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var body = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(NavWidth)));
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            nav = new NavList { Name = "navMain", Dock = DockStyle.Fill };
            nav.SetItems(PageTitles, PageGlyphs);
            nav.SelectSilently(pageIndex);
            nav.SelectedIndexChanged += (s, e) => ShowPage(nav.SelectedIndex);
            var navPanel = new Panel { Name = "panelNav", Dock = DockStyle.Fill, BackColor = Theme.Nav, Tag = "keepback", Margin = Padding.Empty, Padding = new Padding(0, S(8), 0, 0) };
            navPanel.Controls.Add(nav);
            // the button of the flyout above the sections: docked after the list, so it takes its place first
            btnRoomsMenu.Text = "≡   " + L.T("nav.roomsPanel");
            btnRoomsMenu.AutoSize = false;
            btnRoomsMenu.Dock = DockStyle.Top;
            btnRoomsMenu.Height = S(44);
            navPanel.Controls.Add(btnRoomsMenu);

            var pagesHost = new Panel { Name = "pages", Dock = DockStyle.Fill, Margin = Padding.Empty };
            for (int i = 0; i < PageTitles.Length; i++)
            {
                var host = BuildPage(i, true, PageNames[i]);
                host.Dock = DockStyle.Fill;
                host.Visible = i == pageIndex;
                pageHosts.Add(host);
                pagesHost.Controls.Add(host);
            }

            lblPageTitle.Text = PageTitles[pageIndex];
            lblPageTitle.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            lblPageTitle.Margin = new Padding(S(24), S(16), S(24), S(8));
            var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            content.Controls.Add(lblPageTitle, 0, 0);
            content.Controls.Add(pagesHost, 0, 1);

            body.Resize += (s, e) =>
            {
                int width = body.ClientSize.Width < Dp(940) ? Dp(186) : Dp(NavWidth);
                if (body.ColumnStyles[0].Width != width) body.ColumnStyles[0].Width = width;
            };
            body.Controls.Add(navPanel, 0, 0);
            body.Controls.Add(content, 1, 0);
            root.Controls.Add(body, 0, 0);

            lblWarn.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            lblWarn.Margin = new Padding(S(24), S(8), S(24), S(8));
            root.Controls.Add(lblWarn, 0, 1);
            root.Resize += (s, e) => lblWarn.MaximumSize = new Size(Math.Max(Dp(200), root.ClientSize.Width - Dp(48)), 0);

            root.Controls.Add(StatusBar(true), 0, 2);
            return root;
        }

        // ---- classic ------------------------------------------------------------------------------------------

        TableLayoutPanel BuildLegacy()
        {
            var root = new TableLayoutPanel { Name = "viewLegacy", ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            tabs = new TabControl { Name = "navMain", Dock = DockStyle.Fill, Margin = new Padding(S(4), S(4), S(4), 0) };
            for (int i = 0; i < PageTitles.Length; i++)
            {
                var tab = new TabPage(PageTitles[i]) { Name = PageNames[i], UseVisualStyleBackColor = true };
                var host = BuildPage(i, false, PageNames[i] + "Body");
                host.Dock = DockStyle.Fill;
                host.Visible = true;
                tab.Controls.Add(host);
                pageHosts.Add(host);
                tabs.TabPages.Add(tab);
            }
            tabs.SelectedIndex = pageIndex;
            tabs.SelectedIndexChanged += (s, e) => ShowPage(tabs.SelectedIndex);
            root.Controls.Add(tabs, 0, 0);

            lblWarn.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            lblWarn.Margin = new Padding(S(8));
            root.Controls.Add(lblWarn, 0, 1);
            root.Resize += (s, e) => lblWarn.MaximumSize = new Size(Math.Max(Dp(200), root.ClientSize.Width - Dp(16)), 0);

            root.Controls.Add(StatusBar(false), 0, 2);
            return root;
        }

        /// <summary>The one-line state at the bottom of every page.</summary>
        Panel StatusBar(bool modern)
        {
            var bar = new Panel
            {
                Name = "panelStatus", Dock = DockStyle.Fill, Height = S(modern ? 32 : 26), Margin = Padding.Empty,
                Padding = new Padding(S(modern ? 24 : 8), 0, S(modern ? 24 : 8), 0),
            };
            lblStatusBar.AutoSize = false;
            lblStatusBar.Dock = DockStyle.Fill;
            lblStatusBar.Margin = Padding.Empty;
            bar.Controls.Add(lblStatusBar);
            if (!modern)
            {
                btnRoomsMenu.Text = L.T("nav.roomsPanel") + " ≡";
                btnRoomsMenu.AutoSize = true;
                btnRoomsMenu.Dock = DockStyle.Right;
                bar.Controls.Add(btnRoomsMenu);
            }
            if (modern)
            {
                bar.BackColor = Theme.Nav;
                lblStatusBar.ForeColor = Theme.Text;
                bar.Tag = "keepback";
                bar.Paint += (s, e) => { using (var pen = new Pen(Theme.Divider)) e.Graphics.DrawLine(pen, 0, 0, bar.Width, 0); };
            }
            return bar;
        }

        // ---- pages --------------------------------------------------------------------------------------------

        /// <summary>The page of section <paramref name="i"/>: a panel with the shared controls of that section.</summary>
        Control BuildPage(int i, bool modern, string name)
        {
            if (i == CinemaIndex) { homeCinema.Name = name; return homeCinema; }
            var p = new PageBuilder(name, modern, S);
            switch (i)
            {
                case 1: // Трансляция
                    p.Toggle(chkSource);
                    meterCapture.Width = S(236);
                    meterCapture.Height = S(12);
                    meterCapture.Modern = modern;
                    p.Field(L.T("f.level"), p.Strip(meterCapture, sourceSignal));
                    p.Heading(L.T("section.signal"));
                    cmbCapture.Width = S(340);
                    cmbCaptureMode.Width = S(340);
                    p.Field(L.T("f.captureMode"), cmbCaptureMode);
                    p.Field(L.T("f.captureDevice"), cmbCapture);
                    p.Hint(lblCaptureHint);
                    cmbBitrate.Width = S(340);
                    p.Field(L.T("f.quality"), cmbBitrate);
                    numDelay.Width = S(80);
                    p.Field(L.T("f.delay"), p.Strip(chkDelayAuto, numDelay, lblDelayHint));
                    p.Note(lblHint);
                    break;

                case 0: // Комнаты
                    lblRoomsHint.Margin = Padding.Empty;
                    p.Hint(lblRoomsHint);
                    groupPage.Modern = modern;
                    p.Wide(groupPage);
                    p.Hint(lblSyncHint);
                    p.Wide(roomsPage);
                    break;

                case 2: // Приём
                    p.Toggle(chkSink);
                    p.Hint(receiveHealth);
                    p.Heading(L.T("h.outputs"));
                    p.Wide(outputsPanel);
                    lblOutputsNote.Margin = new Padding(0, S(4), 0, 0);
                    p.Hint(lblOutputsNote);
                    p.Wide(btnAddOutput);
                    btnAddOutput.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                    btnAddOutput.Margin = new Padding(modern ? 0 : 3, S(8), 0, 0);
                    p.Hint(lblSinkRoomHint);
                    p.Heading(L.T("section.network"));
                    txtSource.Width = S(160);
                    p.Field(L.T("f.sourceIp"), txtSource);
                    p.Field(L.T("f.netToSource"), p.Strip(btnCalibrate, lblSinkDelay));
                    p.Hint(lblSourceInfo);
                    p.Hint(lblKeyState);
                    break;

                case 3: // Плееры: the page of its own, made by MainForm.Players.cs
                    var oldPlayers = playersRoot;
                    playersRoot = BuildPlayersPage(modern);
                    oldPlayers?.Dispose();   // emptied: its shared controls have just moved into the new page
                    playersRoot.Dock = DockStyle.Fill;
                    p.AutoScroll = false;
                    p.Controls.Remove(p.Table); p.Table.Dispose();
                    p.Padding = modern ? new Padding(S(24), 0, S(24), S(16)) : new Padding(S(8));
                    p.Controls.Add(playersRoot);
                    break;

                case 5: // Программа
                    p.Heading(L.T("section.start"));
                    p.Toggle(chkAutostart);
                    p.Toggle(chkCloseToTray);
                    p.Heading(L.T("section.appearance"));
                    p.Toggle(chkDark);
                    p.Toggle(chkLegacyUi);
                    cmbLanguage.Width = S(240);
                    p.Field(L.T("f.language"), cmbLanguage);
                    p.Heading(L.T("section.group"));
                    txtGroupKey.Width = S(240);
                    p.Field(L.T("f.groupKey"), p.Strip(txtGroupKey, chkShowGroupKey));
                    p.Hint(lblGroupKeyHint);
                    p.Hint(lblGroupKeyWeak);
                    p.Wide(btnWizard);
                    btnWizard.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                    btnWizard.Margin = modern ? new Padding(0, S(16), 0, 0) : new Padding(3, S(12), 3, 3);
                    lblVersion.Margin = modern ? new Padding(0, S(24), 0, 0) : new Padding(3, S(12), 3, 3);
                    lblVersion.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                    p.Wide(lblVersion);
                    break;

                default: // Журнал
                    {
                        lblStatus.AutoSize = true;
                        lblStatus.Dock = DockStyle.None;
                        lblStatus.Margin = new Padding(0, S(8), 0, S(8));
                        // this page does not scroll as a whole: the log takes the rest of the height
                        p.AutoScroll = false;
                        p.Controls.Remove(p.Table); p.Table.Dispose();
                        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty,
                            Padding = modern ? new Padding(S(24), 0, S(24), S(16)) : new Padding(S(8)) };
                        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                        t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                        t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                        t.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                        lblStatus.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                        t.Controls.Add(lblStatus, 0, 0);
                        var logButtons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Margin = new Padding(0, 0, 0, S(8)), Anchor = AnchorStyles.Top | AnchorStyles.Left };
                        btnOpenLogs.Margin = new Padding(0, 0, S(8), 0);
                        btnCopyLog.Margin = Padding.Empty;
                        searchLog.Width = S(168);
                        logButtons.Controls.AddRange(new Control[] { searchLabel, searchLog, errorsOnly, clearLog, exportSummary });
                        logButtons.SetFlowBreak(clearLog, true);
                        t.Resize += (s, e) => logButtons.MaximumSize = new Size(Math.Max(Dp(180), t.ClientSize.Width - t.Padding.Horizontal), 0);
                        logButtons.Controls.Add(btnOpenLogs);
                        logButtons.Controls.Add(btnCopyLog);
                        t.Controls.Add(logButtons, 0, 1);
                        log.Dock = DockStyle.Fill;
                        log.Margin = Padding.Empty;
                        t.Controls.Add(log, 0, 2);
                        t.Resize += (s, e) => lblStatus.MaximumSize = new Size(Math.Max(Dp(200), t.ClientSize.Width - t.Padding.Horizontal), 0);
                        p.Controls.Add(t);
                        break;
                    }
            }
            return p;
        }

        /// <summary>The page of section <paramref name="index"/> becomes the visible one.</summary>
        void ShowPage(int index)
        {
            if (index < 0 || index >= PageTitles.Length) index = 0;
            pageIndex = index;
            if (index == CinemaIndex) homeCinema.EnsureDevices();
            if (!loading && settings.LastPage != index) { settings.LastPage = index; settings.Save(); }
            if (nav != null)
            {
                nav.SelectSilently(index);
                lblPageTitle.Text = PageTitles[index];
                for (int i = 0; i < pageHosts.Count; i++) pageHosts[i].Visible = i == index;
            }
            else if (tabs != null && tabs.SelectedIndex != index) tabs.SelectedIndex = index;
            if (index == PageTitles.Length - 1 && log.IsHandleCreated)
            {
                log.SelectionStart = log.TextLength;
                log.ScrollToCaret();
            }
        }

        /// <summary>Four times a second: the short state line at the bottom (the words come from UpdateStateSummary).</summary>
        void UpdateStatusBar()
        {
            string summary = settings.CinemaMode ? homeCinema.Summary : statusBarText;
            if (lblStatusBar.Text != summary) lblStatusBar.Text = summary;
        }

        /// <summary>The flyout button looks like a row of the section list (modern) or like a plain button (classic).</summary>
        void StyleRoomsButton(bool modern)
        {
            var b = btnRoomsMenu;
            if (!modern) { b.TextAlign = ContentAlignment.MiddleCenter; return; }
            b.Font = Theme.Nav10;
            b.TextAlign = ContentAlignment.MiddleLeft;
            b.BackColor = Theme.Nav;
            b.FlatAppearance.MouseOverBackColor = Theme.NavHover;
            b.FlatAppearance.MouseDownBackColor = Theme.NavSelected;
            b.Padding = new Padding(S(16), 0, S(8), 0);
            b.MinimumSize = Size.Empty;
        }

        // ---- style --------------------------------------------------------------------------------------------

        /// <summary>
        /// Brings the standard controls under <paramref name="root"/> to the look of the view: modern — Segoe UI, the
        /// colours of the theme, flat buttons; classic — the system defaults. Idempotent; call it after the controls
        /// have been placed. Tags: "title", "bold", "mono" (both views), "monoModern", "keepback" (own background).
        /// </summary>
        void StylePage(Control root, bool modern)
        {
            StyleOne(root, modern);
            foreach (Control c in root.Controls) StylePage(c, modern);
        }

        void StyleOne(Control c, bool modern)
        {
            if (c is NavList) return;
            string tag = c.Tag as string;

            var toggle = c as ToggleSwitch;
            if (toggle != null) toggle.Modern = modern;

            // fonts: everything else inherits the font of the window
            if (tag == "mono" || (modern && tag == "monoModern")) c.Font = Theme.Mono;
            else if (modern && tag == "title") c.Font = Theme.Title;
            else if (tag == "bold") c.Font = modern ? Theme.Bold : Theme.ClassicBold;
            else if (tag == "monoModern") c.ResetFont();

            if (modern) DisabledInk.Attach(c);

            // colours
            if (c is Label || c is CheckBox || c is RadioButton || c is GroupBox)
            {
                Color fc = c.ForeColor;
                if (modern)
                {
                    if (c.Tag as string == "warning" || fc == Color.Firebrick || fc == Theme.Warn)
                    {
                        c.Tag = "warning";
                        c.ForeColor = Theme.Warn;
                    }
                    else if (c.Parent?.Tag as string != "keepback") c.ForeColor = tag == "hint" ? Theme.TextSub : Theme.Text;
                }
                else c.ForeColor = tag == "warning" ? Color.Firebrick : tag == "hint" ? SystemColors.GrayText : SystemColors.ControlText;
            }
            if (c is UserControl || c is TextBoxBase || c is ComboBox || c is ListControl || c is ListView || c is NumericUpDown)
            {
                c.BackColor = modern ? (c is UserControl ? Theme.Content : Theme.ButtonBack)
                    : c is UserControl ? SystemColors.Control : SystemColors.Window;
                c.ForeColor = modern ? Theme.Text : SystemColors.ControlText;
            }
            if (c is DataGridView grid)
            {
                grid.EnableHeadersVisualStyles = !modern;
                grid.BackgroundColor = modern ? Theme.Nav : SystemColors.Control;
                grid.GridColor = modern ? Theme.Divider : SystemColors.ControlDark;
                grid.DefaultCellStyle.BackColor = modern ? Theme.ButtonBack : SystemColors.Window;
                grid.DefaultCellStyle.ForeColor = modern ? Theme.Text : SystemColors.WindowText;
                grid.ColumnHeadersDefaultCellStyle.BackColor = grid.BackgroundColor;
                grid.ColumnHeadersDefaultCellStyle.ForeColor = grid.DefaultCellStyle.ForeColor;
                grid.RowHeadersDefaultCellStyle = grid.ColumnHeadersDefaultCellStyle.Clone();
            }
            if (c is LinkLabel link && c.Parent?.Tag as string != "keepback")
            {
                link.LinkColor = modern ? Theme.Accent : Color.Blue;
                link.ActiveLinkColor = modern ? Theme.AccentHover : Color.Red;
            }
            if (c is LevelMeter meter)
            {
                meter.Modern = modern;
                meter.RefreshPalette();
            }
            if (c is Panel || c is TableLayoutPanel || c is FlowLayoutPanel || c is GroupBox)
            {
                if (tag != "keepback")
                {
                    if (modern) c.BackColor = Theme.Content;
                    else if (c is TabPage) c.ResetBackColor();
                    else c.BackColor = Color.Transparent;   // lets the themed tab page show through
                }
            }
            else if (c is TrackBar)
            {
                if (modern) c.BackColor = c.Parent != null ? c.Parent.BackColor : Theme.Content;
                else c.ResetBackColor();
            }

            var b = c as Button;
            if (b != null)
            {
                if (modern)
                {
                    b.FlatStyle = FlatStyle.Flat;
                    b.UseVisualStyleBackColor = false;
                    b.BackColor = Theme.ButtonBack;
                    b.ForeColor = Theme.Text;
                    b.FlatAppearance.BorderSize = 1;
                    b.FlatAppearance.BorderColor = Theme.Divider;
                    b.FlatAppearance.MouseOverBackColor = Theme.ButtonHover;
                    b.FlatAppearance.MouseDownBackColor = Theme.ButtonDown;
                    b.Padding = new Padding(S(12), S(3), S(12), S(3));
                    b.MinimumSize = new Size(0, S(32));
                    if (tag == "primary")
                    {
                        b.BackColor = b.FlatAppearance.BorderColor = Theme.Action;
                        b.FlatAppearance.MouseOverBackColor = Theme.Blend(Theme.Action, Color.White, 0.1f);
                        b.FlatAppearance.MouseDownBackColor = Theme.Blend(Theme.Action, Color.Black, 0.15f);
                        b.ForeColor = SystemInformation.HighContrast ? SystemColors.HighlightText : Color.White;
                    }
                    b.Cursor = Cursors.Hand;
                }
                else
                {
                    b.Cursor = Cursors.Default;
                    b.FlatStyle = FlatStyle.Standard;
                    b.UseVisualStyleBackColor = true;
                    b.ResetBackColor();
                    b.ResetForeColor();
                    b.Padding = Padding.Empty;
                    b.MinimumSize = Size.Empty;
                }
            }
        }
    }
}
