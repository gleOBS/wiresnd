using System;
using System.Windows.Forms;
using WireSnd.Core.HomeCinema;
using WireSnd.Core.Localization;

namespace WireSnd.App.WinForms
{
    sealed partial class MainForm
    {
        const int CinemaIndex = 4;
        RadioButton multiMode, cinemaMode;
        PlaybackMode Mode => settings.CinemaMode ? PlaybackMode.Cinema : PlaybackMode.Multiroom;

        bool CanPlayCinema() => PlaybackRules.CanStart(Mode, PlaybackMode.Cinema,
            chkSource.Checked || source != null, chkSink.Checked || sinkActive, false);
        bool CanPlayMultiroom() => PlaybackRules.CanStart(Mode, PlaybackMode.Multiroom,
            false, false, homeCinema?.Active == true);

        Panel WithModeBar(TableLayoutPanel body)
        {
            var root = new Panel();
            var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(S(16), S(8), S(8), S(8)) };
            multiMode = new RadioButton { Text = L.T("mode.multi"), AutoSize = true, Tag = "bold" };
            cinemaMode = new RadioButton { Text = L.T("nav.cinema"), AutoSize = true, Tag = "bold" };
            bar.Controls.AddRange(new Control[] { multiMode, cinemaMode,
                new Label { Text = L.T("mode.explain"), AutoSize = true, Margin = new Padding(S(18), S(5), 0, 0) } });
            body.Dock = DockStyle.Fill;
            root.Controls.Add(body);
            root.Controls.Add(bar);
            SyncModes();
            multiMode.Click += (s, e) => SwitchMode(false);
            cinemaMode.Click += (s, e) => SwitchMode(true);
            return root;
        }

        void SyncModes()
        {
            bool cinema = settings.CinemaMode;
            cinemaMode.Checked = cinema;
            multiMode.Checked = !cinema;
            chkSource.Enabled = chkSink.Enabled = miSource.Enabled = miSink.Enabled = btnWizard.Enabled = !cinema;
            homeCinema.ModeChanged(cinema);
        }

        void SwitchMode(bool cinema)
        {
            if (cinema == settings.CinemaMode) return;
            var next = cinema ? PlaybackMode.Cinema : PlaybackMode.Multiroom;
            bool discard = !cinema && homeCinema.SettingUp;   // one question, also if the setup is playing its test
            if ((discard || PlaybackRules.NeedsConfirmation(next, chkSource.Checked, chkSink.Checked, homeCinema.Active))
                && MessageBox.Show(this, discard ? L.T("hc.discardSetup") : L.T("mode.confirm", cinema ? multiMode.Text : cinemaMode.Text,
                    cinema ? cinemaMode.Text : multiMode.Text), L.T("app.title"), MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                SyncModes();
                return;
            }
            if (cinema)
            {
                StopMultiroom();
            }
            else if (homeCinema.Active) homeCinema.Stop(L.T("hc.stoppedForMultiroom"));
            settings.CinemaMode = cinema;
            SyncModes();
            SaveSettings();
            ShowPage(cinema ? CinemaIndex : 0);
        }

        void StopMultiroom()
        {
            if (chkSource.Checked || chkSink.Checked)
            {
                settings.ResumeSource = chkSource.Checked;
                settings.ResumeSink = chkSink.Checked;
            }
            SetRoles(false, false);
        }

        void SetRoles(bool send, bool receive)
        {
            loading = true;
            try { chkSource.Checked = send; chkSink.Checked = receive; }
            finally { loading = false; }
            ApplyRoles();
        }
    }
}
