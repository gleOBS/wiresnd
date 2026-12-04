using System;
using WireSnd.Core.Localization;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using WireSnd.Core.Profiling;

namespace WireSnd.App.WinForms.Ui
{
    /// <summary>What the group block shows and where its commands go: the source of this PC, or (on a receiver) a sink.</summary>
    interface IGroupSource
    {
        bool Available { get; }
        int DelayMs { get; }
        bool DelayAuto { get; }
        bool SyncTest { get; }
        /// <summary>A command is on its way to the source and not yet confirmed: the values are not overwritten.</summary>
        bool Pending { get; }
        void SetDelay(bool auto, int ms);
        void SetSyncTest(bool on);
    }

    /// <summary>
    /// "Общая задержка: [Авто] [N мс]" and the button of the sync-test clicks, for any PC of the group. Two copies live
    /// (the page "Комнаты" and the flyout); both read the same <see cref="IGroupSource"/>.
    /// </summary>
    sealed class GroupBlock : TableLayoutPanel
    {
        public static string SyncHint => L.T("grp.syncHint");
        const long HoldMs = 700;

        readonly IGroupSource src;
        readonly Label caption = new Label { AutoSize = true, Margin = new Padding(0, 5, 6, 0) };
        readonly Label unit = new Label { AutoSize = true, Margin = new Padding(3, 5, 0, 0) };
        public readonly CheckBox ChkAuto = new CheckBox { AutoSize = true, Margin = new Padding(0, 3, 8, 0) };
        public readonly NumericUpDown NumDelay = new NumericUpDown
        {
            Minimum = DelayPolicy.MinDelayMs, Maximum = DelayPolicy.MaxDelayMs, Value = DelayPolicy.DefaultDelayMs, Increment = 10, Width = 66,
        };
        public readonly Button BtnSync = new Button { AutoSize = true };
        readonly ToolTip tip = new ToolTip();
        bool syncing, testShown;
        long userAtMs = long.MinValue / 2;

        public GroupBlock(IGroupSource source, string nameSuffix, int dpiScale100)
        {
            src = source;
            ColumnCount = 1;
            RowCount = 2;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Margin = Padding.Empty;
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            Name = "groupBlock" + nameSuffix;
            ChkAuto.Name = "chkGroupDelayAuto" + nameSuffix;
            NumDelay.Name = "numGroupDelay" + nameSuffix;
            BtnSync.Name = "btnSyncTest" + nameSuffix;
            NumDelay.Width = NumDelay.Width * dpiScale100 / 100;
            NumDelay.Margin = new Padding(0, 0, 0, 0);

            var line = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty };
            line.Controls.Add(caption);
            line.Controls.Add(ChkAuto);
            line.Controls.Add(NumDelay);
            line.Controls.Add(unit);
            Controls.Add(line, 0, 0);
            BtnSync.Margin = new Padding(0, 8 * dpiScale100 / 100, 0, 0);
            BtnSync.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            Controls.Add(BtnSync, 0, 1);
            ApplyTexts();

            ChkAuto.CheckedChanged += (s, e) => UserDelay();
            NumDelay.ValueChanged += (s, e) => UserDelay();
            BtnSync.Click += (s, e) =>
            {
                if (!src.Available) return;
                userAtMs = Now;
                testShown = !testShown;
                ShowTest();
                src.SetSyncTest(testShown);
            };
            Enabled = false;
        }

        /// <summary>The texts in the current language (called once and again when the language changes).</summary>
        public void ApplyTexts()
        {
            caption.Text = L.T("grp.delayLabel");
            unit.Text = L.T("common.ms");
            ChkAuto.Text = L.T("common.auto");
            tip.SetToolTip(BtnSync, SyncHint);
            BtnSync.Text = L.T(testShown ? "grp.syncStop" : "grp.syncBtn");
        }

        static long Now => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

        public bool Modern { get; set; } = true;

        void UserDelay()
        {
            if (syncing) return;
            userAtMs = Now;
            NumDelay.Enabled = !ChkAuto.Checked && src.Available;
            if (src.Available) src.SetDelay(ChkAuto.Checked, (int)NumDelay.Value);
        }

        void ShowTest()
        {
            string t = L.T(testShown ? "grp.syncStop" : "grp.syncBtn");
            if (BtnSync.Text != t) BtnSync.Text = t;
            // modern flat buttons get their colour from the styler; the pressed state is shown by the accent colour
            if (Modern)
            {
                var back = testShown ? Theme.Accent : Theme.ButtonBack;
                var fore = testShown ? Color.White : Theme.Text;
                if (BtnSync.BackColor != back) BtnSync.BackColor = back;
                if (BtnSync.ForeColor != fore) BtnSync.ForeColor = fore;
            }
        }

        /// <summary>Four times a second (UI thread): takes the state of the group; does not overwrite what the user has just set.</summary>
        public void UpdateState()
        {
            bool avail = src.Available;
            if (Enabled != avail) Enabled = avail;
            long now = Now;
            bool hold = !avail || src.Pending || now - userAtMs < HoldMs || NumDelay.ContainsFocus;
            syncing = true;
            try
            {
                if (!hold)
                {
                    if (ChkAuto.Checked != src.DelayAuto) ChkAuto.Checked = src.DelayAuto;
                    int ms = Math.Max(DelayPolicy.MinDelayMs, Math.Min(DelayPolicy.MaxDelayMs, src.DelayMs));
                    if (NumDelay.Value != ms) NumDelay.Value = ms;
                    testShown = src.SyncTest;
                }
                bool numOn = avail && !ChkAuto.Checked;
                if (NumDelay.Enabled != numOn) NumDelay.Enabled = numOn;
            }
            finally { syncing = false; }
            ShowTest();
        }
    }
}
