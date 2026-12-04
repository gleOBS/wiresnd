using System;
using System.Drawing;
using System.Net;
using System.Windows.Forms;
using WireSnd.App.WinForms.Ui;
using WireSnd.Core.Session;

namespace WireSnd.App.WinForms
{
    // What the whole group shares: the key of the group, how the source was found, the shared delay and the sync-test clicks.
    sealed partial class MainForm
    {
        readonly TextBox txtGroupKey = new TextBox { Name = "txtGroupKey", Width = 240, MaxLength = 64, UseSystemPasswordChar = true };
        readonly CheckBox chkShowGroupKey = new CheckBox { Name = "chkShowGroupKey", Text = "показать", AutoSize = true };
        readonly Label lblGroupKeyHint = new Label
        {
            Name = "lblGroupKeyHint", AutoSize = true, ForeColor = SystemColors.GrayText,
            Text = "Одинаковый ключ на всех ПК. Без ключа любой ПК в сети может подключиться к трансляции и управлять комнатами; с ключом звук шифруется.",
        };
        readonly Label lblGroupKeyWeak = new Label { Name = "lblGroupKeyWeak", AutoSize = true, ForeColor = Color.FromArgb(140, 95, 0), Visible = false };
        readonly Label lblKeyState = new Label { Name = "lblKeyState", AutoSize = true, ForeColor = Color.Firebrick, Visible = false };
        readonly Label lblSourceInfo = new Label { Name = "lblSourceInfo", AutoSize = true, ForeColor = SystemColors.GrayText };
        readonly Label lblSyncHint = new Label { Name = "lblSyncHint", AutoSize = true, ForeColor = SystemColors.GrayText, Text = GroupBlock.SyncHint + "." };
        GroupBlock groupPage, groupFlyout;
        GroupSourceAdapter groupAdapter;
        GroupKeyStatus lastKeyLogged = GroupKeyStatus.Off;
        string appliedGroupKey = "";

        void InitGroup()
        {
            txtGroupKey.Text = settings.GroupKey;
            appliedGroupKey = settings.GroupKey.Trim();
            if (settings.GroupKeyUnreadable)
                Log("Сохранённый ключ связки не удалось расшифровать (файл настроек создан другим пользователем или на другом ПК): ключ пуст, введите его заново.");
            txtGroupKey.TextChanged += (s, e) => UpdateGroupKeyWeak();
            UpdateGroupKeyWeak();
            chkShowGroupKey.CheckedChanged += (s, e) => txtGroupKey.UseSystemPasswordChar = !chkShowGroupKey.Checked;
            txtGroupKey.Leave += (s, e) => ApplyGroupKey();
            txtGroupKey.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; ApplyGroupKey(); } };
            var gs = groupAdapter = new GroupSourceAdapter(this);
            groupPage = new GroupBlock(gs, "", 100);
            groupFlyout = new GroupBlock(gs, "Flyout", 100);
        }

        /// <summary>A hint only (grey-yellow, never a ban): a short pass phrase is easy to guess.</summary>
        void UpdateGroupKeyWeak()
        {
            string k = txtGroupKey.Text.Trim();
            bool weak = k.Length > 0 && WireSnd.Core.Protocol.GroupSecurity.IsWeak(k);
            lblGroupKeyWeak.Text = weak
                ? "Короткий пароль — его легко подобрать, лучше от " + WireSnd.Core.Protocol.GroupSecurity.MinPassphraseLength + " символов. Он всё равно будет работать."
                : "";
            lblGroupKeyWeak.Visible = weak;
        }

        /// <summary>Enter or leaving the field: the source and the sinks take the key on the fly.</summary>
        void ApplyGroupKey()
        {
            if (loading) return;
            string k = txtGroupKey.Text.Trim();
            if (k == appliedGroupKey) return;
            appliedGroupKey = k;
            settings.GroupKey = k;
            settings.Save();
            if (source != null) source.GroupKey = k;
            foreach (var r in outputs) if (r.Sink != null && !r.Sink.IsLocal) r.Sink.GroupKey = k;
            Log(k.Length == 0 ? "Ключ связки снят." : "Ключ связки задан.");
        }

        static string KeyStateText(GroupKeyStatus st)
        {
            switch (st)
            {
                case GroupKeyStatus.Deriving: return "ключ готовится…";
                case GroupKeyStatus.WrongKey: return "неверный ключ связки";
                case GroupKeyStatus.KeyRequired: return "источник защищён ключом — введите ключ связки";
                case GroupKeyStatus.SourceHasNoKey: return "на источнике ключ не задан";
                case GroupKeyStatus.ClockSkew: return "часы этого ПК и источника расходятся больше чем на 2 минуты — проверьте дату, время и часовой пояс";
                default: return "";
            }
        }

        static string OriginText(SourceOrigin o)
        {
            switch (o)
            {
                case SourceOrigin.Manual: return "вручную";
                case SourceOrigin.Beacon: return "по маяку";
                case SourceOrigin.Hint: return "по прежнему адресу";
                case SourceOrigin.Probe: return "опросом сети";
                case SourceOrigin.Group: return "по групповой рассылке";
                default: return "";
            }
        }

        void SourceFoundAt(OutputRow r, SinkNode s, IPEndPoint ep, SourceOrigin origin)
        {
            if (r.Sink != s) return;
            string ip = ep.Address.ToString();
            if (settings.LastSourceIp != ip) { settings.LastSourceIp = ip; settings.Save(); }
            if (s == NetSink())   // one line per source, not one per output
                Log("Источник " + ip + ": найден " + OriginText(origin));
        }

        /// <summary>Four times a second: the source info and the state of the key of the receiving side.</summary>
        void UpdateGroupInfo()
        {
            var net = NetSink();
            string info = "", keyText = "";
            if (net != null)
            {
                info = net.Source == null ? "Источник: не найден"
                    : "Источник: " + net.Source.Address + (net.SourceFoundBy != SourceOrigin.None ? " (найден " + OriginText(net.SourceFoundBy) + ")" : "");
                var st = net.GroupKeyState;
                keyText = KeyStateText(st);
                if (st != lastKeyLogged)
                {
                    if (keyText.Length > 0) Log("Ключ связки: " + keyText + ".");
                    else if (KeyStateText(lastKeyLogged).Length > 0 && lastKeyLogged != GroupKeyStatus.Deriving) Log("Ключ связки: ошибка устранена.");
                    lastKeyLogged = st;
                }
            }
            if (lblSourceInfo.Text != info) lblSourceInfo.Text = info;
            if (lblKeyState.Text != keyText) { lblKeyState.Text = keyText; lblKeyState.Visible = keyText.Length > 0; }
            if (groupPage != null && roomsPage.Visible) groupPage.UpdateState();
            if (groupFlyout != null && flyoutOpen) groupFlyout.UpdateState();
        }

        /// <summary>The group block asks the source of this PC, or (on a receiver) a sink.</summary>
        sealed class GroupSourceAdapter : IGroupSource
        {
            readonly MainForm f;
            public GroupSourceAdapter(MainForm form) { f = form; }
            SinkNode Sink => f.source == null ? f.GroupSink() : null;
            public bool Available => f.source != null || Sink != null;
            public int DelayMs => f.source != null ? f.source.DelayMs : Sink?.GroupDelayMs ?? 0;
            public bool DelayAuto => f.source != null ? f.source.DelayAuto : Sink?.GroupDelayAuto ?? true;
            public bool SyncTest => f.source != null ? f.source.SyncTest : Sink?.SyncTest ?? false;
            public bool Pending => f.source == null && (Sink?.GroupCommandPending ?? false);

            public void SetDelay(bool auto, int ms)
            {
                var src = f.source;
                if (src != null)
                {
                    if (!auto) src.ManualDelayMs = ms;
                    src.DelayAuto = auto;
                    return;
                }
                Sink?.SetGroupDelay(auto, ms);
            }

            public void SetSyncTest(bool on)
            {
                var src = f.source;
                if (src != null) src.SyncTest = on;
                else Sink?.SetSyncTest(on);
            }
        }

        /// <summary>The delay controls of the page "Трансляция" follow the source (a command from a block or from another PC).</summary>
        void SyncDelayFromSource()
        {
            var src = source;
            if (src == null || loading) return;
            if (numDelay.ContainsFocus || chkDelayAuto.Focused) return;
            bool auto = src.DelayAuto;
            int ms = src.DelayMs;
            if (chkDelayAuto.Checked == auto && (int)numDelay.Value == ms) return;
            loading = true;
            try
            {
                chkDelayAuto.Checked = auto;
                numDelay.Value = Math.Max(numDelay.Minimum, Math.Min(numDelay.Maximum, ms));
                numDelay.Enabled = !auto;
            }
            finally { loading = false; }
            settings.DelayAuto = auto;
            if (!auto) settings.DelayMs = ms;
            settings.Save();
        }
    }
}
