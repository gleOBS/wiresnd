using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using WireSnd.App.WinForms.Ui;
using WireSnd.Core.Inputs;
using WireSnd.Platform.Windows;

namespace WireSnd.App.WinForms
{
    // The "Плееры" page: phones and players that use this PC as a speaker (AirPlay, DLNA, Bluetooth).
    // Only a view over InputsHost / InputGate: every value shown is read from there, every user action goes there.
    // The top of the page is what a person needs (the switch, what plays, three services, the devices); everything else
    // is in the collapsible section "Дополнительно" (its state is kept in the settings).
    sealed partial class MainForm
    {
        sealed class BufferedListView : ListView
        {
            public BufferedListView() { DoubleBuffered = true; }
        }

        /// <summary>A row of the list of devices: a device the gate knows, and/or a paired Bluetooth device.</summary>
        sealed class DeviceVm
        {
            public string Id = "", Title = "", Service = "", Rule = "", Last = "", Tip = "";
            public bool Known;
            public DeviceRule RuleValue;
        }

        InputsHost inputs;

        CheckBox btnInputsEnabled;   // created on first use (NewToggle is an instance method)
        readonly CheckBox chkAirPlay = new CheckBox { Name = "chkAirPlay", Text = "AirPlay (iPhone, iPad, Mac)", AutoSize = true };
        readonly CheckBox chkDlna = new CheckBox { Name = "chkDlna", Text = "DLNA (Android, Samsung, Windows)", AutoSize = true };
        readonly CheckBox chkBluetooth = new CheckBox { Name = "chkBluetooth", Text = "Bluetooth", AutoSize = true };
        readonly Label lblAirPlayStatus = new Label { Name = "lblAirPlayStatus", AutoSize = true, ForeColor = SystemColors.GrayText };
        readonly Label lblDlnaStatus = new Label { Name = "lblDlnaStatus", AutoSize = true, ForeColor = SystemColors.GrayText };
        readonly Label lblBluetoothStatus = new Label { Name = "lblBluetoothStatus", AutoSize = true, ForeColor = SystemColors.GrayText };
        readonly TextBox txtSpeakerName = new TextBox { Name = "txtSpeakerName", MaxLength = 40 };
        readonly ComboBox cmbInputOutput = new ComboBox { Name = "cmbInputOutput", DropDownStyle = ComboBoxStyle.DropDownList };
        readonly RadioButton rbAllExceptBlocked = new RadioButton { Name = "rbAllExceptBlocked", Text = "Все, кроме заблокированных", AutoSize = true };
        readonly RadioButton rbOnlyAllowed = new RadioButton { Name = "rbOnlyAllowed", Text = "Только разрешённые устройства", AutoSize = true };
        readonly BufferedListView lvDevices = new BufferedListView
        {
            Name = "lvDevices", View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false, ShowItemToolTips = true,
        };
        readonly Button btnAllow = new Button { Name = "btnAllow", Text = "Разрешить", AutoSize = true, Enabled = false };
        readonly Button btnBlock = new Button { Name = "btnBlock", Text = "Заблокировать", AutoSize = true, Enabled = false };
        readonly Button btnRenameDevice = new Button { Name = "btnRenameDevice", Text = "Переименовать…", AutoSize = true, Enabled = false };
        readonly Button btnResetRule = new Button { Name = "btnResetRule", Text = "Сбросить правило", AutoSize = true, Enabled = false };
        readonly Button btnPairing = new Button { Name = "btnPairing", Text = "Добавить устройство", AutoSize = true, Enabled = false };
        readonly Label lblPairing = new Label { Name = "lblPairing", AutoSize = true, Visible = false, Tag = "bold" };
        readonly Label lblPairingHint = new Label
        {
            Name = "lblPairingHint", AutoSize = true, ForeColor = SystemColors.GrayText, Visible = false,
            Text = "В режиме «Только разрешённые» этот ПК не виден телефонам, пока нет разрешённых устройств. Нажмите «Добавить устройство», " +
                   "выберите этот ПК на телефоне — он появится в списке как «отказано», затем нажмите «Разрешить».",
        };
        readonly Label lblNowPlaying = new Label { Name = "lblNowPlaying", Text = "Сейчас играет: ничего", AutoSize = true };
        // the short hint stays on the page; the long one (Spotify, Chromecast, where the sound goes) is under "Дополнительно"
        readonly Label lblPlayersHint = new Label
        {
            Name = "lblPlayersHint", AutoSize = true, ForeColor = SystemColors.GrayText,
            Text = "Android: плееры с DLNA (BubbleUPnP, VLC) или Bluetooth. iPhone: AirPlay. Spotify: приложение Spotify на этом ПК.",
        };
        readonly Label lblPlayersMoreHint = new Label
        {
            Name = "lblPlayersMoreHint", AutoSize = true, ForeColor = SystemColors.GrayText,
            Text = "Spotify Connect и Chromecast не поддерживаются — это закрытые протоколы. Чтобы музыка шла во все комнаты, включите на этом ПК трансляцию " +
                   "и выводите плееры на устройство, с которого идёт захват.",
        };
        // the warning about the open access mode (yellow, one line) with the way out
        readonly FlowLayoutPanel panelPlayersWarn = new FlowLayoutPanel
        {
            Name = "panelPlayersWarn", AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Visible = false, Tag = "keepback",
            BackColor = Color.FromArgb(255, 244, 206), WrapContents = true,
        };
        readonly Label lblPlayersWarn = new Label
        {
            Name = "lblPlayersWarn", Text = "Включить музыку может любое устройство в сети.", AutoSize = true,
            ForeColor = Color.FromArgb(102, 72, 0), BackColor = Color.Transparent,
        };
        readonly LinkLabel linkOnlyAllowed = new LinkLabel
        {
            Name = "linkOnlyAllowed", Text = "Только разрешённые", AutoSize = true, BackColor = Color.Transparent,
            LinkColor = Color.FromArgb(0, 70, 160), ActiveLinkColor = Color.FromArgb(0, 40, 110),
        };
        readonly LinkLabel linkPlayersAdvanced = new LinkLabel { Name = "linkPlayersAdvanced", AutoSize = true };
        Panel panelPlayersAdvanced;
        bool playersAdvancedOpen;

        bool playersSyncing;                                   // the program writes the controls, not the user
        readonly Dictionary<string, ListViewItem> deviceItems = new Dictionary<string, ListViewItem>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, DeviceRule> deviceRules = new Dictionary<string, DeviceRule>(StringComparer.OrdinalIgnoreCase);
        bool deviceColumnsAdded;

        void EnsurePlayersControls()
        {
            if (btnInputsEnabled == null)
                btnInputsEnabled = NewToggle("Показывать этот ПК как колонку для телефонов и плееров", "btnInputsEnabled");
            if (!deviceColumnsAdded)
            {
                deviceColumnsAdded = true;
                lvDevices.Columns.Add("Устройство", LogicalToDeviceUnits(160));
                lvDevices.Columns.Add("Служба", LogicalToDeviceUnits(80));
                lvDevices.Columns.Add("Правило", LogicalToDeviceUnits(110));
                lvDevices.Columns.Add("Последняя попытка", LogicalToDeviceUnits(120));
            }
        }

        /// <summary>Call once from the constructor, with <c>loading</c> set.</summary>
        void InitPlayers()
        {
            EnsurePlayersControls();
            inputs = new InputsHost(settings, Log);
            playersAdvancedOpen = settings.PlayersAdvanced;

            playersSyncing = true;
            cmbInputOutput.Items.Add(new DeviceChoice { Text = "Устройство Windows по умолчанию" });
            try
            {
                foreach (var d in WasapiDevices.RenderDevices())
                    cmbInputOutput.Items.Add(new DeviceChoice { Id = d.Id, Text = d.ToString() });
            }
            catch (Exception ex) { Log("Плееры: не удалось получить список устройств: " + ex.Message); }
            Select(cmbInputOutput, inputs.OutputId);
            txtSpeakerName.Text = inputs.SpeakerName;
            playersSyncing = false;

            btnInputsEnabled.CheckedChanged += (s, e) => PlayersGateChanged(() => inputs.Gate.Enabled = btnInputsEnabled.Checked);
            chkAirPlay.CheckedChanged += (s, e) => PlayersGateChanged(() => inputs.Gate.SetService(InputService.AirPlay, chkAirPlay.Checked));
            chkDlna.CheckedChanged += (s, e) => PlayersGateChanged(() => inputs.Gate.SetService(InputService.Dlna, chkDlna.Checked));
            chkBluetooth.CheckedChanged += (s, e) => PlayersGateChanged(() => inputs.Gate.SetService(InputService.Bluetooth, chkBluetooth.Checked));
            rbAllExceptBlocked.CheckedChanged += (s, e) =>
            {
                if (rbAllExceptBlocked.Checked) PlayersGateChanged(() => inputs.Gate.Mode = InputAccessMode.AllExceptBlocked);
            };
            rbOnlyAllowed.CheckedChanged += (s, e) =>
            {
                if (rbOnlyAllowed.Checked) PlayersGateChanged(() => inputs.Gate.Mode = InputAccessMode.OnlyAllowed);
            };
            // the way out of the warning is a user's click; nothing is switched by itself
            linkOnlyAllowed.LinkClicked += (s, e) => PlayersGateChanged(() => inputs.Gate.Mode = InputAccessMode.OnlyAllowed);
            linkPlayersAdvanced.LinkClicked += (s, e) =>
            {
                playersAdvancedOpen = !playersAdvancedOpen;
                settings.PlayersAdvanced = playersAdvancedOpen;
                settings.Save();
                ApplyPlayersAdvanced();
            };
            cmbInputOutput.SelectionChangeCommitted += (s, e) => PlayersGateChanged(() => inputs.OutputId = SelectedId(cmbInputOutput));
            txtSpeakerName.Leave += (s, e) => ApplySpeakerName();
            txtSpeakerName.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; ApplySpeakerName(); } };
            lvDevices.SelectedIndexChanged += (s, e) => UpdatePlayersButtons();
            lvDevices.Resize += (s, e) => FitDeviceColumns();
            btnAllow.Click += (s, e) => SetSelectedDeviceRule(DeviceRule.Allowed);
            btnBlock.Click += (s, e) => SetSelectedDeviceRule(DeviceRule.Blocked);
            btnResetRule.Click += (s, e) => SetSelectedDeviceRule(DeviceRule.None);
            btnRenameDevice.Click += (s, e) => RenameSelectedDevice();
            btnPairing.Click += (s, e) =>
            {
                if (loading || inputs == null || !inputs.Gate.Enabled) return;
                inputs.StartPairing();   // the host opens the window; the UI changes no access rule by itself
                UpdatePlayers();
            };

            UpdatePlayers();
        }

        /// <summary>The section "Дополнительно" is open or closed (the same in both views).</summary>
        void ApplyPlayersAdvanced()
        {
            linkPlayersAdvanced.Text = (playersAdvancedOpen ? "▾  " : "▸  ") + "Дополнительно";
            if (panelPlayersAdvanced != null && panelPlayersAdvanced.Visible != playersAdvancedOpen) panelPlayersAdvanced.Visible = playersAdvancedOpen;
            FitPlayersLayout();
        }

        /// <summary>A user action: runs it, saves, and re-reads everything.</summary>
        void PlayersGateChanged(Action apply)
        {
            if (loading || playersSyncing || inputs == null) return;
            apply();
            inputs.Save();
            UpdatePlayers();
        }

        void ApplySpeakerName()
        {
            if (loading || playersSyncing || inputs == null) return;
            string t = txtSpeakerName.Text.Trim();
            if (t.Length == 0 || t == inputs.SpeakerName)
            {
                playersSyncing = true;
                txtSpeakerName.Text = inputs.SpeakerName;   // empty is not accepted: back to the previous one
                playersSyncing = false;
                return;
            }
            inputs.SpeakerName = t;
            inputs.Save();
        }

        string SelectedDeviceId => lvDevices.SelectedItems.Count > 0 ? lvDevices.SelectedItems[0].Tag as string : null;

        void SetSelectedDeviceRule(DeviceRule rule)
        {
            if (loading || playersSyncing || inputs == null || !inputs.Gate.Enabled) return;
            string id = SelectedDeviceId;
            if (id == null) return;
            inputs.Gate.SetRule(id, rule);
            inputs.Save();
            UpdatePlayers();
        }

        /// <summary>A title the user gives to a device; it is shown instead of the name the device reported. Empty removes it.</summary>
        void RenameSelectedDevice()
        {
            if (loading || playersSyncing || inputs == null) return;
            string id = SelectedDeviceId;
            if (id == null) return;
            KnownDevice dev = null;
            foreach (var d in inputs.Gate.GetDevices()) if (string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase)) dev = d;
            if (dev == null) return;
            string title = PromptText("Переименовать устройство", "Название для «" + (dev.Name.Length > 0 ? dev.Name : dev.Id) + "» (пусто — вернуть имя устройства):", dev.Alias);
            if (title == null) return;
            inputs.Gate.SetAlias(id, title);
            inputs.Save();
            UpdatePlayers();
        }

        /// <summary>A small input box (no extra dependencies). Returns null on Cancel.</summary>
        string PromptText(string caption, string prompt, string initial)
        {
            using (var f = new Form
            {
                Text = caption, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
                MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false, AutoScaleMode = AutoScaleMode.Dpi,
                ClientSize = new Size(LogicalToDeviceUnits(420), LogicalToDeviceUnits(120)),
            })
            {
                var l = new Label { Text = prompt, Left = LogicalToDeviceUnits(12), Top = LogicalToDeviceUnits(10), Width = LogicalToDeviceUnits(396), Height = LogicalToDeviceUnits(36) };
                var t = new TextBox { Name = "txtPrompt", Left = LogicalToDeviceUnits(12), Top = LogicalToDeviceUnits(50), Width = LogicalToDeviceUnits(396), MaxLength = 60, Text = initial ?? "" };
                var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Left = LogicalToDeviceUnits(232), Top = LogicalToDeviceUnits(84), Width = LogicalToDeviceUnits(84) };
                var cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel, Left = LogicalToDeviceUnits(324), Top = LogicalToDeviceUnits(84), Width = LogicalToDeviceUnits(84) };
                f.Controls.AddRange(new Control[] { l, t, ok, cancel });
                f.AcceptButton = ok;
                f.CancelButton = cancel;
                f.Shown += (s, e) => { t.SelectAll(); t.Focus(); };
                return f.ShowDialog(this) == DialogResult.OK ? t.Text : null;
            }
        }

        void UpdatePlayersButtons()
        {
            if (inputs == null) return;
            bool on = inputs.Gate.Enabled;
            string id = SelectedDeviceId;
            bool known = id != null && deviceRules.ContainsKey(id);
            SetEnabled(btnRenameDevice, known);
            DeviceRule rule = DeviceRule.None;
            bool has = id != null && deviceRules.TryGetValue(id, out rule);
            SetEnabled(btnAllow, on && has && rule != DeviceRule.Allowed);
            SetEnabled(btnBlock, on && has && rule != DeviceRule.Blocked);
            SetEnabled(btnResetRule, on && has && rule != DeviceRule.None);
        }

        static void SetEnabled(Control c, bool on) { if (c.Enabled != on) c.Enabled = on; }
        static void SetText(Label l, string t) { if (l.Text != t) l.Text = t; }

        /// <summary>Call from Tick (UI thread). Everything is re-read from the gate; nothing here changes it.</summary>
        void UpdatePlayers()
        {
            var host = inputs;
            if (host == null || IsDisposed) return;
            var gate = host.Gate;
            bool on = gate.Enabled;

            playersSyncing = true;
            try
            {
                if (btnInputsEnabled.Checked != on) btnInputsEnabled.Checked = on;
                SyncCheck(chkAirPlay, gate.GetService(InputService.AirPlay));
                SyncCheck(chkDlna, gate.GetService(InputService.Dlna));
                SyncCheck(chkBluetooth, gate.GetService(InputService.Bluetooth));
                SetText(lblAirPlayStatus, host.StatusOf(InputService.AirPlay));
                SetText(lblDlnaStatus, host.StatusOf(InputService.Dlna));
                bool btOk = host.BluetoothSupported;
                SetText(lblBluetoothStatus, btOk ? host.StatusOf(InputService.Bluetooth) : host.BluetoothUnsupportedReason);

                bool onlyAllowed = gate.Mode == InputAccessMode.OnlyAllowed;
                SyncRadio(rbOnlyAllowed, onlyAllowed);
                SyncRadio(rbAllExceptBlocked, !onlyAllowed);
                bool warn = on && !onlyAllowed;
                if (panelPlayersWarn.Visible != warn) { panelPlayersWarn.Visible = warn; FitPlayersLayout(); }

                if (!txtSpeakerName.Focused && txtSpeakerName.Text != host.SpeakerName) txtSpeakerName.Text = host.SpeakerName;

                foreach (Control c in new Control[] { chkAirPlay, chkDlna, txtSpeakerName, cmbInputOutput, rbAllExceptBlocked, rbOnlyAllowed, lvDevices, linkOnlyAllowed })
                    SetEnabled(c, on);
                SetEnabled(chkBluetooth, on && btOk);   // not supported here: the reason is in the status, the box is off

                string np = host.NowPlaying;
                SetText(lblNowPlaying, "Сейчас играет: " + (string.IsNullOrEmpty(np) ? "ничего" : np));

                SetEnabled(btnPairing, on);
                bool pairing = on && host.PairingActive;
                SetText(lblPairing, pairing ? "Жду устройство… осталось " + host.PairingSecondsLeft + " с" : "");
                if (lblPairing.Visible != pairing) lblPairing.Visible = pairing;
                if (lblPairingHint.Visible != pairing) lblPairingHint.Visible = pairing;

                SyncDevices(CollectDevices(host));
                UpdatePlayersButtons();
            }
            finally { playersSyncing = false; }
            FitPlayersLayout();
        }

        static void SyncCheck(CheckBox c, bool v) { if (c.Checked != v) c.Checked = v; }
        static void SyncRadio(RadioButton r, bool v) { if (r.Checked != v) r.Checked = v; }

        /// <summary>The devices the gate knows, with the state of the paired Bluetooth devices put on top; Bluetooth devices the gate does not know yet follow.</summary>
        static List<DeviceVm> CollectDevices(InputsHost host)
        {
            var peers = new Dictionary<string, BluetoothPeer>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in host.BluetoothPeers) peers[p.Id] = p;
            var list = new List<DeviceVm>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in host.Gate.GetDevices())
            {
                bool shown = d.LastSeenUtc != default(DateTime);
                string when = "—";
                if (shown)
                {
                    var t = d.LastSeenUtc.ToLocalTime();
                    when = t.Date == DateTime.Today ? t.ToString("HH:mm:ss") : t.ToString("dd.MM HH:mm");
                }
                var vm = new DeviceVm
                {
                    Id = d.Id, Known = true, RuleValue = d.Rule,
                    Title = d.DisplayName.Length > 0 ? d.DisplayName : "без имени",
                    Service = shown ? InputsHost.ServiceName(d.LastService) : "—",
                    Rule = d.Rule == DeviceRule.Allowed ? "разрешено" : d.Rule == DeviceRule.Blocked ? "заблокировано" : "без правила",
                    Last = shown ? (d.LastAllowed ? "пропущено" : "отказано") : "—",
                };
                BluetoothPeer peer;
                if (peers.TryGetValue(d.Id, out peer))
                {
                    vm.Service = InputsHost.ServiceName(InputService.Bluetooth);
                    vm.Last = peer.State;
                    if (d.DisplayName.Length == 0 && peer.Name.Length > 0) vm.Title = peer.Name;
                }
                vm.Tip = vm.Title + (d.Alias.Length > 0 && d.Name.Length > 0 ? " (устройство сообщает: " + d.Name + ")" : "")
                    + Environment.NewLine + "Идентификатор: " + d.Id + Environment.NewLine + "Служба: " + vm.Service
                    + Environment.NewLine + "Замечено: " + when + Environment.NewLine + "Правило: " + vm.Rule + Environment.NewLine + "Последняя попытка: " + vm.Last;
                seen.Add(d.Id);
                list.Add(vm);
            }
            foreach (var p in peers.Values)
            {
                if (seen.Contains(p.Id)) continue;
                string title = p.Name.Length > 0 ? p.Name : p.Id;
                list.Add(new DeviceVm
                {
                    Id = p.Id, Title = title, Service = InputsHost.ServiceName(InputService.Bluetooth), Rule = "—", Last = p.State,
                    Tip = title + Environment.NewLine + "Идентификатор: " + p.Id + Environment.NewLine + "Состояние: " + p.State,
                });
            }
            return list;
        }

        static string[] DeviceCells(DeviceVm d) => new[] { d.Title, d.Service, d.Rule, d.Last };

        /// <summary>Point-wise update by device id: no flicker, selection and scroll position stay.</summary>
        void SyncDevices(List<DeviceVm> list)
        {
            deviceRules.Clear();
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in list) { ids.Add(d.Id); if (d.Known) deviceRules[d.Id] = d.RuleValue; }

            bool structural = lvDevices.Items.Count != list.Count;
            for (int i = 0; !structural && i < list.Count; i++)
                structural = !string.Equals(lvDevices.Items[i].Tag as string, list[i].Id, StringComparison.OrdinalIgnoreCase);

            if (structural)
            {
                string selected = SelectedDeviceId;
                lvDevices.BeginUpdate();
                try
                {
                    for (int i = lvDevices.Items.Count - 1; i >= 0; i--)
                    {
                        var it = lvDevices.Items[i];
                        if (!ids.Contains((string)it.Tag)) { deviceItems.Remove((string)it.Tag); lvDevices.Items.RemoveAt(i); }
                    }
                    for (int i = 0; i < list.Count; i++)
                    {
                        string id = list[i].Id;
                        if (i < lvDevices.Items.Count && string.Equals((string)lvDevices.Items[i].Tag, id, StringComparison.OrdinalIgnoreCase)) continue;
                        if (deviceItems.TryGetValue(id, out var existing)) lvDevices.Items.Remove(existing);   // moved: sort order changed
                        else { existing = new ListViewItem(DeviceCells(list[i])) { Tag = id }; deviceItems[id] = existing; }
                        lvDevices.Items.Insert(Math.Min(i, lvDevices.Items.Count), existing);
                    }
                    if (selected != null && deviceItems.TryGetValue(selected, out var sel)) sel.Selected = true;
                }
                finally { lvDevices.EndUpdate(); }
            }

            foreach (var d in list)
            {
                var item = deviceItems[d.Id];
                var cells = DeviceCells(d);
                for (int c = 0; c < cells.Length; c++)
                    if (item.SubItems[c].Text != cells[c]) item.SubItems[c].Text = cells[c];
                // the tooltip carries the whole row, with what the narrow list does not show
                if (item.ToolTipText != d.Tip) item.ToolTipText = d.Tip;
            }
        }

        Panel playersScroll, playersListHost;
        TableLayoutPanel playersTable;
        bool playersFitting;
        readonly List<Label> playersWraps = new List<Label>();
        readonly List<Label> playersStatusWraps = new List<Label>();
        int playersStatusLeft;

        /// <summary>Content of the page; may be called again after the view is switched (same control instances).</summary>
        Control BuildPlayersPage(bool modern)
        {
            EnsurePlayersControls();
            playersWraps.Clear(); playersStatusWraps.Clear();
            int fieldW = LogicalToDeviceUnits(340);
            int ml = modern ? 0 : 3;   // the left margin of the classic view lines up with the tab page

            var scroll = new Panel { Name = "pagePlayers", Dock = DockStyle.Fill, AutoScroll = true, Margin = Padding.Empty };
            var page = new TableLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, Margin = Padding.Empty,
                Padding = new Padding(0, 0, 0, LogicalToDeviceUnits(8)),
            };
            page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            scroll.Controls.Add(page);
            playersScroll = scroll; playersTable = page;

            // main switch and what is playing right now
            btnInputsEnabled.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            btnInputsEnabled.Margin = modern ? new Padding(0, LogicalToDeviceUnits(8), 0, LogicalToDeviceUnits(4)) : new Padding(3, 3, 3, 6);
            page.Controls.Add(btnInputsEnabled);
            lblNowPlaying.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            lblNowPlaying.Margin = new Padding(ml, 0, 0, LogicalToDeviceUnits(6));
            playersWraps.Add(lblNowPlaying);
            page.Controls.Add(lblNowPlaying);

            // the open access mode: a short yellow line with the way out
            panelPlayersWarn.Controls.Clear();
            panelPlayersWarn.Controls.Add(lblPlayersWarn);
            panelPlayersWarn.Controls.Add(linkOnlyAllowed);
            panelPlayersWarn.Padding = new Padding(LogicalToDeviceUnits(8), LogicalToDeviceUnits(4), LogicalToDeviceUnits(8), LogicalToDeviceUnits(4));
            lblPlayersWarn.Margin = new Padding(0, 0, LogicalToDeviceUnits(8), 0);
            linkOnlyAllowed.Margin = Padding.Empty;
            panelPlayersWarn.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            panelPlayersWarn.Margin = new Padding(ml, 0, 0, LogicalToDeviceUnits(6));
            page.Controls.Add(panelPlayersWarn);

            // three services: a switch and the status on one line
            var services = new TableLayoutPanel { Name = "panelPlayersServices", AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, Margin = Padding.Empty };
            services.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            services.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            int row = 0;
            void Service(CheckBox chk, Label status)
            {
                chk.Anchor = AnchorStyles.Left;
                chk.Margin = new Padding(ml, LogicalToDeviceUnits(3), LogicalToDeviceUnits(16), LogicalToDeviceUnits(3));
                status.Anchor = AnchorStyles.Left;
                status.Margin = new Padding(0, LogicalToDeviceUnits(3), 0, LogicalToDeviceUnits(3));
                playersStatusWraps.Add(status);
                services.Controls.Add(chk, 0, row);
                services.Controls.Add(status, 1, row);
                row++;
            }
            Service(chkAirPlay, lblAirPlayStatus);
            Service(chkDlna, lblDlnaStatus);
            Service(chkBluetooth, lblBluetoothStatus);
            services.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            page.Controls.Add(services);
            playersStatusLeft = LogicalToDeviceUnits(300);

            lblPlayersHint.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            lblPlayersHint.Margin = new Padding(ml, LogicalToDeviceUnits(6), 0, 0);
            playersWraps.Add(lblPlayersHint);
            page.Controls.Add(lblPlayersHint);

            // devices: the list takes the rest of the height (FitPlayersLayout), then the buttons on a row of their own
            page.Controls.Add(new Label
            {
                Text = modern ? "Устройства" : "Устройства:", AutoSize = true, Tag = modern ? "bold" : null, Anchor = AnchorStyles.Top | AnchorStyles.Left,
                Margin = new Padding(ml, LogicalToDeviceUnits(modern ? 14 : 8), 0, LogicalToDeviceUnits(4)),
            });
            var listHost = new Panel
            {
                Dock = DockStyle.Fill, Margin = new Padding(modern ? 0 : 3, 0, modern ? 0 : 3, 0),
                Height = LogicalToDeviceUnits(150),
            };
            lvDevices.Dock = DockStyle.Fill;
            listHost.Controls.Add(lvDevices);
            page.Controls.Add(listHost);
            playersListHost = listHost;

            var buttons = new FlowLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Anchor = AnchorStyles.Top | AnchorStyles.Left,
                Margin = new Padding(modern ? 0 : 3, LogicalToDeviceUnits(8), 0, 0),
            };
            foreach (var b in new[] { btnAllow, btnBlock, btnRenameDevice, btnPairing }) b.Margin = new Padding(0, 0, LogicalToDeviceUnits(8), LogicalToDeviceUnits(4));
            buttons.Controls.Add(btnAllow);
            buttons.Controls.Add(btnBlock);
            buttons.Controls.Add(btnRenameDevice);
            btnPairing.Margin = new Padding(LogicalToDeviceUnits(24), 0, LogicalToDeviceUnits(8), LogicalToDeviceUnits(4));
            buttons.Controls.Add(btnPairing);
            page.Controls.Add(buttons);

            lblPairing.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            lblPairing.Margin = new Padding(ml, LogicalToDeviceUnits(6), 3, 0);
            playersWraps.Add(lblPairing);
            page.Controls.Add(lblPairing);

            lblPairingHint.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            lblPairingHint.Margin = new Padding(ml, LogicalToDeviceUnits(2), 3, 3);
            playersWraps.Add(lblPairingHint);
            page.Controls.Add(lblPairingHint);

            // "Дополнительно": the name of the speaker, where the sound goes, who may connect, reset of a rule, the long hint
            var section = new TableLayoutPanel
            {
                Name = "sectionPlayersAdvanced", AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, Margin = Padding.Empty,
                Anchor = AnchorStyles.Top | AnchorStyles.Left,
            };
            linkPlayersAdvanced.Margin = new Padding(ml, LogicalToDeviceUnits(16), 0, LogicalToDeviceUnits(4));
            linkPlayersAdvanced.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            linkPlayersAdvanced.LinkColor = modern ? Theme.Accent : Color.FromArgb(0, 0, 255);
            linkPlayersAdvanced.ActiveLinkColor = modern ? Theme.AccentHover : Color.Red;
            linkPlayersAdvanced.LinkBehavior = modern ? LinkBehavior.HoverUnderline : LinkBehavior.SystemDefault;
            section.Controls.Add(linkPlayersAdvanced);

            var adv = new TableLayoutPanel { Name = "panelPlayersAdvanced", AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = modern ? 1 : 2, Margin = Padding.Empty, Anchor = AnchorStyles.Top | AnchorStyles.Left };
            adv.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            if (!modern) adv.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            void Field(string caption, Control c)
            {
                var l = new Label { Text = modern ? caption : caption + ":", AutoSize = true };
                c.Width = fieldW;
                if (modern)
                {
                    l.Margin = new Padding(0, LogicalToDeviceUnits(10), 0, LogicalToDeviceUnits(4));
                    l.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                    c.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                    c.Margin = Padding.Empty;
                }
                else
                {
                    l.Margin = new Padding(3, 6, 8, 3);
                    l.Anchor = AnchorStyles.Left;
                    c.Anchor = AnchorStyles.Left;
                    c.Margin = new Padding(3);
                }
                adv.Controls.Add(l);
                adv.Controls.Add(c);
            }
            Field("Имя колонки", txtSpeakerName);
            Field("Воспроизводить на", cmbInputOutput);

            var modes = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = Padding.Empty };
            rbAllExceptBlocked.Margin = new Padding(0, 2, 0, 0);
            rbOnlyAllowed.Margin = new Padding(0, 0, 0, 2);
            modes.Controls.Add(rbAllExceptBlocked);
            modes.Controls.Add(rbOnlyAllowed);
            var modeCaption = new Label { Text = modern ? "Кто может подключаться" : "Кто может подключаться:", AutoSize = true };
            modeCaption.Margin = modern ? new Padding(0, LogicalToDeviceUnits(10), 0, LogicalToDeviceUnits(4)) : new Padding(3, 6, 8, 3);
            modeCaption.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            modes.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            adv.Controls.Add(modeCaption);
            adv.Controls.Add(modes);

            btnResetRule.Margin = new Padding(modern ? 0 : 3, LogicalToDeviceUnits(10), 0, 0);
            btnResetRule.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            adv.Controls.Add(btnResetRule);
            if (!modern) adv.SetColumnSpan(btnResetRule, 2);

            lblPlayersMoreHint.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            lblPlayersMoreHint.Margin = new Padding(ml, LogicalToDeviceUnits(12), 0, 0);
            playersWraps.Add(lblPlayersMoreHint);
            adv.Controls.Add(lblPlayersMoreHint);
            if (!modern) adv.SetColumnSpan(lblPlayersMoreHint, 2);

            section.Controls.Add(adv);
            panelPlayersAdvanced = adv;
            page.Controls.Add(section);
            adv.Visible = playersAdvancedOpen;
            linkPlayersAdvanced.Text = (playersAdvancedOpen ? "▾  " : "▸  ") + "Дополнительно";

            scroll.Resize += (s, e) => FitPlayersLayout();
            scroll.VisibleChanged += (s, e) => FitPlayersLayout();
            return scroll;
        }

        /// <summary>Wrapping widths, the height of the list and its columns follow the size of the page.</summary>
        void FitPlayersLayout()
        {
            var scroll = playersScroll;
            var page = playersTable;
            if (playersFitting || scroll == null || page == null || scroll.IsDisposed || !scroll.Visible || scroll.ClientSize.Width <= 0) return;
            playersFitting = true;
            try
            {
                float k = DeviceDpi / 96f;
                int w = Math.Max((int)(200 * k), Math.Min(scroll.ClientSize.Width - LogicalToDeviceUnits(4), (int)(640 * k)));

                foreach (var l in playersWraps)
                    if (l.MaximumSize.Width != w) l.MaximumSize = new Size(w, 0);
                foreach (var l in playersStatusWraps)
                {
                    int sw = Math.Max((int)(100 * k), w - playersStatusLeft);
                    if (l.MaximumSize.Width != sw) l.MaximumSize = new Size(sw, 0);
                }
                if (panelPlayersWarn.MaximumSize.Width != w) panelPlayersWarn.MaximumSize = new Size(w, 0);

                if (playersListHost != null)
                {
                    int others = page.GetPreferredSize(new Size(page.Width, 0)).Height - playersListHost.Height;
                    int h = Math.Max(LogicalToDeviceUnits(110), scroll.ClientSize.Height - others - LogicalToDeviceUnits(4));
                    if (playersListHost.Height != h) playersListHost.Height = h;
                }
                FitDeviceColumns();
            }
            finally { playersFitting = false; }
        }

        static readonly int[] DeviceColumnWeights = { 38, 18, 20, 24 };

        /// <summary>The columns share the width of the list, so it never needs a horizontal scroll bar.</summary>
        void FitDeviceColumns()
        {
            int total = lvDevices.ClientSize.Width - SystemInformation.VerticalScrollBarWidth;
            if (total < 100 || lvDevices.Columns.Count != DeviceColumnWeights.Length) return;
            int sum = 0;
            foreach (int x in DeviceColumnWeights) sum += x;
            int used = 0;
            for (int i = 0; i < DeviceColumnWeights.Length; i++)
            {
                int cw = i == DeviceColumnWeights.Length - 1 ? total - used - 2 : total * DeviceColumnWeights[i] / sum;
                used += cw;
                if (lvDevices.Columns[i].Width != cw) lvDevices.Columns[i].Width = cw;
            }
        }

        /// <summary>Call on the real exit.</summary>
        void DisposePlayers() { inputs?.Dispose(); inputs = null; }
    }
}
