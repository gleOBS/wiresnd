using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using WireSnd.Core.Protocol;
using WireSnd.Platform.Windows;

namespace WireSnd.App.WinForms.Ui
{
    /// <summary>What the wizard needs to know about this PC.</summary>
    sealed class WizardOptions
    {
        public List<AudioDeviceInfo> Devices = new List<AudioDeviceInfo>();
        public string DefaultDeviceId = "";            // the id of the Windows default output ("" if none)
        public bool ProcessModeSupported;
        public string ProcessModeHint = "";
        public string MachineName = "";
        public bool Autostart = true;
        public bool Modern = true;
        public Action<Control> Styler;                 // the style of the window (modern / classic) for a control tree
    }

    /// <summary>What the user chose; null result = skipped.</summary>
    sealed class WizardResult
    {
        public bool Source, Sink;
        public bool ProcessMode;
        public string CaptureId = "";                  // "" = the Windows default device
        public List<string> OutputIds = new List<string>();   // "" = the Windows default device
        public string RoomName = "";
        public string Key = "";
        public bool Autostart;
    }

    /// <summary>
    /// The first-run wizard (can be run again from "Программа"): what this PC does, where the sound comes from, where it
    /// goes, an optional group key, a summary. Only collects the choice; the main window applies it.
    /// </summary>
    sealed class WizardForm : Form
    {
        enum Step { Role, Capture, Outputs, Key, Done }

        sealed class DeviceItem
        {
            public string Id = "", Text = "";
            public override string ToString() => Text;
        }

        readonly WizardOptions opt;
        public WizardResult Result { get; private set; }

        readonly Label lblTitle = new Label { Name = "lblWizTitle", AutoSize = true, Tag = "title" };
        readonly Panel host = new Panel { Name = "panelWizHost", Dock = DockStyle.Fill, Margin = Padding.Empty };
        readonly Button btnBack = new Button { Name = "btnWizBack", Text = "Назад", AutoSize = true };
        readonly Button btnNext = new Button { Name = "btnWizNext", Text = "Далее", AutoSize = true };
        readonly Button btnSkip = new Button { Name = "btnWizSkip", Text = "Пропустить", AutoSize = true };
        readonly Dictionary<Step, Control> pages = new Dictionary<Step, Control>();
        readonly List<Label> wraps = new List<Label>();
        readonly List<Step> sequence = new List<Step>();
        int at;

        RadioButton rbSource, rbSink, rbBoth, rbModeDevice, rbModeProcess;
        ComboBox cmbCapture;
        CheckedListBox clbOutputs;
        TextBox txtRoom, txtKey;
        CheckBox chkShowKey, chkAutostart;
        Label lblLoop, lblKeyWeak, lblSummary, lblReminder, lblRoomNote;
        readonly HashSet<string> checkedIds = new HashSet<string>();
        bool outputsInitialised, rebuilding;

        bool WantSource => rbSource.Checked || rbBoth.Checked;
        bool WantSink => rbSink.Checked || rbBoth.Checked;

        public WizardForm(WizardOptions options)
        {
            opt = options;
            Name = "wizard";
            Text = "WireSnd — мастер настройки";
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(600, 480);   // design units: the form scales them to the DPI
            Icon = AppIcon.Window;
            if (opt.Modern) { BackColor = Theme.Content; Font = Theme.Body; }

            var root = new TableLayoutPanel { Name = "layoutWizard", Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(20, 16, 20, 14) };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            lblTitle.Margin = new Padding(0, 0, 0, 12);
            root.Controls.Add(lblTitle, 0, 0);
            root.Controls.Add(host, 0, 1);

            var bar = new FlowLayoutPanel { Name = "panelWizButtons", AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.RightToLeft, WrapContents = false, Dock = DockStyle.Fill, Margin = new Padding(0, 8, 0, 0) };
            btnNext.Margin = new Padding(8, 0, 0, 0);
            btnBack.Margin = new Padding(8, 0, 0, 0);
            btnSkip.Margin = new Padding(0);
            bar.Controls.Add(btnNext);
            bar.Controls.Add(btnBack);
            bar.Controls.Add(btnSkip);
            root.Controls.Add(bar, 0, 2);
            Controls.Add(root);

            BuildRolePage();
            BuildCapturePage();
            BuildOutputsPage();
            BuildKeyPage();
            BuildDonePage();
            foreach (var p in pages.Values) { p.Dock = DockStyle.Fill; p.Visible = false; host.Controls.Add(p); }
            host.Resize += (s, e) => FitWraps();

            btnNext.Click += (s, e) => Next();
            btnBack.Click += (s, e) => { if (at > 0) { at--; ShowStep(); } };
            btnSkip.Click += (s, e) => { Result = null; DialogResult = DialogResult.Cancel; };
            CancelButton = btnSkip;
            FormClosing += (s, e) => { if (DialogResult != DialogResult.OK) Result = null; };

            Shown += (s, e) => FitWraps();
            Rebuild();
            ShowStep();
            opt.Styler?.Invoke(root);
        }

        // ---- building ---------------------------------------------------------------------------------------------

        TableLayoutPanel NewPage(Step step)
        {
            var t = new TableLayoutPanel { Name = "wizPage" + step, ColumnCount = 1, Padding = Padding.Empty };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            pages[step] = t;
            return t;
        }

        Label Text_(string text, Padding margin, bool grey = false, string name = null, string tag = null)
        {
            var l = new Label { Text = text, AutoSize = true, Margin = margin, Anchor = AnchorStyles.Top | AnchorStyles.Left, Tag = tag };
            if (grey) l.ForeColor = SystemColors.GrayText;
            if (name != null) l.Name = name;
            wraps.Add(l);
            return l;
        }

        /// <summary>A large choice: the radio button and, under it, one line of explanation (a click on it chooses too).</summary>
        RadioButton Option(TableLayoutPanel page, string name, string text, string explain)
        {
            var rb = new RadioButton { Name = name, Text = text, AutoSize = true, Margin = new Padding(0, 14, 0, 0), Anchor = AnchorStyles.Top | AnchorStyles.Left };
            rb.Font = new Font(Font.FontFamily, Font.Size + 2f, FontStyle.Regular);
            var sub = Text_(explain, new Padding(26, 2, 0, 0), true);
            sub.Cursor = Cursors.Hand;
            sub.Click += (s, e) => rb.Checked = true;
            page.Controls.Add(rb);
            page.Controls.Add(sub);
            return rb;
        }

        void BuildRolePage()
        {
            var p = NewPage(Step.Role);
            rbSource = Option(p, "rbWizSource", "Раздаёт звук в другие комнаты (это главный ПК)", "Звук этого компьютера будут слышать в других комнатах.");
            rbSink = Option(p, "rbWizSink", "Играет звук из другого ПК", "Этот компьютер станет колонкой в комнате: звук придёт с главного ПК.");
            rbBoth = Option(p, "rbWizBoth", "И то, и другое", "Звук играет и здесь, и в других комнатах одновременно.");
            foreach (var rb in new[] { rbSource, rbSink, rbBoth }) rb.CheckedChanged += (s, e) => UpdateButtons();
        }

        void BuildCapturePage()
        {
            var p = NewPage(Step.Capture);
            rbModeDevice = new RadioButton { Name = "rbWizModeDevice", Text = "Звук устройства Windows (обычный режим)", AutoSize = true, Checked = true, Margin = new Padding(0, 10, 0, 0), Anchor = AnchorStyles.Top | AnchorStyles.Left };
            p.Controls.Add(rbModeDevice);
            cmbCapture = new ComboBox { Name = "cmbWizCapture", DropDownStyle = ComboBoxStyle.DropDownList, Width = 380, Margin = new Padding(26, 4, 0, 0), Anchor = AnchorStyles.Top | AnchorStyles.Left };
            cmbCapture.Items.Add(new DeviceItem { Id = "", Text = "Устройство Windows по умолчанию" });
            foreach (var d in opt.Devices) cmbCapture.Items.Add(new DeviceItem { Id = d.Id, Text = d.ToString() });
            cmbCapture.SelectedIndex = 0;
            p.Controls.Add(cmbCapture);
            p.Controls.Add(Text_("Тот выход, в который играют ваши программы.", new Padding(26, 2, 0, 0), true));

            rbModeProcess = new RadioButton
            {
                Name = "rbWizModeProcess", Text = "Весь звук ПК, кроме WireSnd", AutoSize = true, Margin = new Padding(0, 16, 0, 0),
                Anchor = AnchorStyles.Top | AnchorStyles.Left, Enabled = opt.ProcessModeSupported,
            };
            p.Controls.Add(rbModeProcess);
            p.Controls.Add(Text_(opt.ProcessModeSupported ? opt.ProcessModeHint : "Недоступно: нужна Windows 10 версии 2004 или новее.", new Padding(26, 2, 0, 0), true, "lblWizProcessHint"));
            rbModeDevice.CheckedChanged += (s, e) => cmbCapture.Enabled = rbModeDevice.Checked;
        }

        void BuildOutputsPage()
        {
            var p = NewPage(Step.Outputs);
            p.RowCount = 5;
            p.Controls.Add(Text_("Отметьте устройства, на которых должен играть звук. Можно несколько — каждое станет отдельным выходом.", new Padding(0, 0, 0, 6)));
            clbOutputs = new CheckedListBox { Name = "clbWizOutputs", CheckOnClick = true, IntegralHeight = false, Dock = DockStyle.None, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, Height = 130, Margin = new Padding(0, 0, 0, 4) };
            clbOutputs.ItemCheck += OutputItemCheck;
            p.Controls.Add(clbOutputs);
            lblLoop = Text_("", new Padding(0, 0, 0, 4), false, "lblWizLoop");
            lblLoop.ForeColor = Color.Firebrick;
            p.Controls.Add(lblLoop);
            var row = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, Margin = new Padding(0, 6, 0, 0), Anchor = AnchorStyles.Top | AnchorStyles.Left };
            row.Controls.Add(new Label { Text = "Название комнаты", AutoSize = true, Margin = new Padding(0, 6, 8, 0), Anchor = AnchorStyles.Left }, 0, 0);
            txtRoom = new TextBox { Name = "txtWizRoom", MaxLength = 32, Width = 220, Text = opt.MachineName, Margin = Padding.Empty };
            row.Controls.Add(txtRoom, 1, 0);
            p.Controls.Add(row);
            lblRoomNote = Text_("Если выходов несколько, их названия берутся из имён устройств.", new Padding(0, 4, 0, 0), true, "lblWizRoomNote");
            p.Controls.Add(lblRoomNote);
        }

        void BuildKeyPage()
        {
            var p = NewPage(Step.Key);
            p.Controls.Add(Text_("Придумайте пароль и введите его же на всех ПК. Можно пропустить.", new Padding(0, 0, 0, 8)));
            txtKey = new TextBox { Name = "txtWizKey", Width = 300, MaxLength = 64, UseSystemPasswordChar = true, Margin = Padding.Empty, Anchor = AnchorStyles.Top | AnchorStyles.Left };
            p.Controls.Add(txtKey);
            chkShowKey = new CheckBox { Name = "chkWizShowKey", Text = "показать", AutoSize = true, Margin = new Padding(0, 6, 0, 0), Anchor = AnchorStyles.Top | AnchorStyles.Left };
            chkShowKey.CheckedChanged += (s, e) => txtKey.UseSystemPasswordChar = !chkShowKey.Checked;
            p.Controls.Add(chkShowKey);
            lblKeyWeak = Text_("", new Padding(0, 8, 0, 0), false, "lblWizKeyWeak");
            lblKeyWeak.ForeColor = Color.FromArgb(140, 95, 0);
            p.Controls.Add(lblKeyWeak);
            p.Controls.Add(Text_("С паролем звук шифруется, и чужие ПК в сети не смогут подключиться к трансляции.", new Padding(0, 10, 0, 0), true));
            txtKey.TextChanged += (s, e) => UpdateKeyHint();
        }

        void BuildDonePage()
        {
            var p = NewPage(Step.Done);
            lblSummary = Text_("", new Padding(0, 0, 0, 10), false, "lblWizSummary");
            p.Controls.Add(lblSummary);
            lblReminder = Text_("", new Padding(0, 0, 0, 10), true, "lblWizReminder");
            p.Controls.Add(lblReminder);
            chkAutostart = new CheckBox { Name = "chkWizAutostart", Text = "Запускать вместе с Windows", AutoSize = true, Checked = opt.Autostart, Margin = new Padding(0, 8, 0, 0), Anchor = AnchorStyles.Top | AnchorStyles.Left };
            p.Controls.Add(chkAutostart);
        }

        // ---- behaviour --------------------------------------------------------------------------------------------

        void FitWraps()
        {
            int w = Math.Max(DeviceDpi / 96 * 200, host.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 8);
            foreach (var l in wraps) if (l.MaximumSize.Width != w) l.MaximumSize = new Size(w, 0);
        }

        string CaptureId => (cmbCapture.SelectedItem as DeviceItem)?.Id ?? "";

        string Resolve(string id) => string.IsNullOrEmpty(id) ? opt.DefaultDeviceId : id;

        /// <summary>The capture device (the loop check applies only when this PC also takes the sound from a device).</summary>
        string LoopDevice => WantSource && WantSink && !rbModeProcess.Checked ? Resolve(CaptureId) : null;

        void Rebuild()
        {
            rebuilding = true;
            try
            {
                clbOutputs.Items.Clear();
                string loop = LoopDevice;
                var all = new List<DeviceItem> { new DeviceItem { Id = "", Text = "Устройство Windows по умолчанию" } };
                foreach (var d in opt.Devices) all.Add(new DeviceItem { Id = d.Id, Text = d.ToString() });
                foreach (var it in all)
                {
                    bool busy = loop != null && Resolve(it.Id) == loop;
                    if (busy) { it.Text += " — занято захватом"; checkedIds.Remove(it.Id); }
                    clbOutputs.Items.Add(it, checkedIds.Contains(it.Id));
                }
            }
            finally { rebuilding = false; }
        }

        void PreselectOutputs()
        {
            if (outputsInitialised) return;
            outputsInitialised = true;
            checkedIds.Clear();
            string loop = LoopDevice;
            if (loop == null || Resolve("") != loop) checkedIds.Add("");
            else
                foreach (var d in opt.Devices)
                    if (Resolve(d.Id) != loop) { checkedIds.Add(d.Id); break; }
        }

        void OutputItemCheck(object sender, ItemCheckEventArgs e)
        {
            if (rebuilding) return;
            var it = (DeviceItem)clbOutputs.Items[e.Index];
            if (e.NewValue == CheckState.Checked)
            {
                string loop = LoopDevice;
                if (loop != null && Resolve(it.Id) == loop)
                {
                    e.NewValue = CheckState.Unchecked;
                    lblLoop.Text = "Это устройство снимает звук для трансляции. Если играть на нём же, звук попадёт обратно в трансляцию (эхо). Выберите другое устройство.";
                    return;
                }
                foreach (string other in checkedIds)
                    if (other != it.Id && Resolve(other) == Resolve(it.Id))
                    {
                        e.NewValue = CheckState.Unchecked;
                        lblLoop.Text = "Это устройство уже отмечено (как устройство по умолчанию).";
                        return;
                    }
                checkedIds.Add(it.Id);
            }
            else checkedIds.Remove(it.Id);
            lblLoop.Text = "";
            // the checked state is applied after the event: look at it next
            BeginInvoke(new Action(UpdateButtons));
        }

        void UpdateKeyHint()
        {
            string k = txtKey.Text.Trim();
            lblKeyWeak.Text = k.Length > 0 && GroupSecurity.IsWeak(k)
                ? "Короткий пароль — его легко подобрать, лучше от " + GroupSecurity.MinPassphraseLength + " символов. Он всё равно будет работать."
                : "";
        }

        void BuildSequence()
        {
            sequence.Clear();
            sequence.Add(Step.Role);
            if (WantSource) sequence.Add(Step.Capture);
            if (WantSink) sequence.Add(Step.Outputs);
            sequence.Add(Step.Key);
            sequence.Add(Step.Done);
        }

        void ShowStep()
        {
            BuildSequence();
            if (at >= sequence.Count) at = sequence.Count - 1;
            Step step = sequence[at];
            foreach (var kv in pages) kv.Value.Visible = kv.Key == step;
            switch (step)
            {
                case Step.Role: lblTitle.Text = "Что делает этот ПК?"; break;
                case Step.Capture: lblTitle.Text = "Откуда брать звук?"; break;
                case Step.Outputs:
                    lblTitle.Text = "Куда выводить звук?";
                    PreselectOutputs();
                    Rebuild();
                    txtRoom.Enabled = checkedIds.Count <= 1;
                    break;
                case Step.Key: lblTitle.Text = "Ключ связки"; UpdateKeyHint(); break;
                default: lblTitle.Text = "Готово"; FillSummary(); break;
            }
            btnNext.Text = step == Step.Done ? "Готово" : "Далее";
            UpdateButtons();
            FitWraps();
            if (step == Step.Done) AcceptButton = btnNext; else AcceptButton = null;
        }

        void UpdateButtons()
        {
            Step step = sequence[at];
            btnBack.Enabled = at > 0;
            bool ok = true;
            if (step == Step.Role) ok = rbSource.Checked || rbSink.Checked || rbBoth.Checked;
            else if (step == Step.Outputs)
            {
                ok = checkedIds.Count > 0;
                txtRoom.Enabled = checkedIds.Count <= 1;
                lblRoomNote.Visible = checkedIds.Count > 1;
            }
            btnNext.Enabled = ok;
        }

        string OutputNames()
        {
            var names = new List<string>();
            foreach (DeviceItem it in clbOutputs.Items) if (checkedIds.Contains(it.Id)) names.Add("«" + it.Text + "»");
            return string.Join(", ", names);
        }

        void FillSummary()
        {
            var lines = new List<string>();
            if (WantSource)
                lines.Add("Этот ПК раздаёт звук в другие комнаты: " + (rbModeProcess.Checked
                    ? "весь звук ПК, кроме WireSnd."
                    : "звук устройства «" + ((cmbCapture.SelectedItem as DeviceItem)?.Text ?? "") + "»."));
            if (WantSink)
                lines.Add("Звук играет на: " + OutputNames() + (checkedIds.Count == 1 ? " (комната «" + RoomName() + "»)." : "."));
            lines.Add(txtKey.Text.Trim().Length > 0 ? "Ключ связки задан." : "Ключ связки не задан.");
            lblSummary.Text = string.Join("\r\n", lines);
            lblReminder.Text = WantSource
                ? "На других ПК запустите WireSnd и выберите «Играет звук из другого ПК»."
                : "На главном ПК включите «Раздаёт звук в другие комнаты». Этот ПК найдёт его сам.";
        }

        string RoomName()
        {
            string t = txtRoom.Text.Trim();
            return t.Length > 0 ? t : opt.MachineName;
        }

        void Next()
        {
            if (sequence[at] != Step.Done) { at++; ShowStep(); return; }
            var r = new WizardResult
            {
                Source = WantSource, Sink = WantSink, ProcessMode = WantSource && rbModeProcess.Checked,
                CaptureId = CaptureId, RoomName = RoomName(), Key = txtKey.Text.Trim(), Autostart = chkAutostart.Checked,
            };
            if (WantSink)
                foreach (DeviceItem it in clbOutputs.Items) if (checkedIds.Contains(it.Id)) r.OutputIds.Add(it.Id);
            Result = r;
            DialogResult = DialogResult.OK;
        }
    }
}
