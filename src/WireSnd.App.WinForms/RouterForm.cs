using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using WireSnd.Core.HomeCinema;
using WireSnd.Core.Localization;

namespace WireSnd.App.WinForms
{
    /// <summary>
    /// Frequency Router editor (§11): one row per hand-made link (Send / Redirect / Suppress with band, gain, polarity,
    /// delay, mute). Bass-management links are made from the profile's bass settings and are not listed.
    /// Apply checks the whole graph first; a running Home Cinema takes it with a crossfade. Not verified on Windows.
    /// </summary>
    sealed class RouterForm : Form
    {
        readonly HomeCinemaProfile profile;
        readonly Func<RouteGraph, string> apply;
        readonly DataGridView grid = new DataGridView
        {
            Width = 860, Height = 320, AllowUserToAddRows = true, AllowUserToDeleteRows = true, RowHeadersWidth = 24,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        };
        readonly Button btnApply = new Button { AutoSize = true }, btnReload = new Button { AutoSize = true };
        readonly TextBox txtResult = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Width = 860, Height = 90 };
        readonly Label lblHint = new Label { AutoSize = true, MaximumSize = new Size(860, 0) };
        DataGridViewComboBoxColumn colFrom, colTo, colAction;
        DataGridViewTextBoxColumn colLow, colHigh, colGain, colDelay;
        DataGridViewCheckBoxColumn colInvert, colMute;

        /// <param name="apply">takes the checked graph, returns a message for the user (or null)</param>
        public RouterForm(HomeCinemaProfile profile, Func<RouteGraph, string> apply)
        {
            this.profile = profile;
            this.apply = apply;
            Font = SystemFonts.MessageBoxFont;
            AutoScaleMode = AutoScaleMode.Dpi;
            StartPosition = FormStartPosition.CenterParent;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(12);
            MinimizeBox = false;
            Icon = AppIcon.Window;

            colFrom = new DataGridViewComboBoxColumn { DataSource = RouteEditing.Sources(profile.Routing) };
            colAction = new DataGridViewComboBoxColumn { DataSource = Enum.GetNames(typeof(LinkAction)) };
            var targets = RouteEditing.Targets(profile.Routing);
            targets.Insert(0, "");
            colTo = new DataGridViewComboBoxColumn { DataSource = targets };
            colLow = new DataGridViewTextBoxColumn();
            colHigh = new DataGridViewTextBoxColumn();
            colGain = new DataGridViewTextBoxColumn();
            colInvert = new DataGridViewCheckBoxColumn { FillWeight = 50 };
            colDelay = new DataGridViewTextBoxColumn();
            colMute = new DataGridViewCheckBoxColumn { FillWeight = 50 };
            grid.Columns.AddRange(colFrom, colAction, colTo, colLow, colHigh, colGain, colInvert, colDelay, colMute);
            grid.DataError += (s, e) => e.ThrowException = false;
            grid.DefaultValuesNeeded += (s, e) =>
            {
                e.Row.Cells[colAction.Index].Value = LinkAction.Send.ToString();
                e.Row.Cells[colTo.Index].Value = "";
                e.Row.Cells[colGain.Index].Value = "0";
            };

            var root = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
            var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false };
            buttons.Controls.AddRange(new Control[] { btnApply, btnReload });
            root.Controls.AddRange(new Control[] { lblHint, grid, buttons, txtResult });
            Controls.Add(root);

            btnApply.Click += (s, e) => Apply();
            btnReload.Click += (s, e) => LoadRows();
            ApplyTexts();
            LoadRows();
        }

        public void ApplyTexts()
        {
            Text = L.T("hc.router.title");
            lblHint.Text = L.T("hc.router.hint");
            colFrom.HeaderText = L.T("hc.router.from");
            colAction.HeaderText = L.T("hc.router.action");
            colTo.HeaderText = L.T("hc.router.to");
            colLow.HeaderText = L.T("hc.router.low");
            colHigh.HeaderText = L.T("hc.router.high");
            colGain.HeaderText = L.T("hc.router.gain");
            colInvert.HeaderText = L.T("hc.router.invert");
            colDelay.HeaderText = L.T("hc.router.delay");
            colMute.HeaderText = L.T("hc.mute");
            btnApply.Text = L.T("hc.router.apply");
            btnReload.Text = L.T("hc.router.reload");
        }

        void LoadRows()
        {
            grid.Rows.Clear();
            foreach (var l in RouteEditing.UserLinks(profile.Routing))
            {
                int r = grid.Rows.Add();
                var row = grid.Rows[r];
                row.Tag = l;
                row.Cells[colFrom.Index].Value = l.From;
                row.Cells[colAction.Index].Value = l.Action.ToString();
                row.Cells[colTo.Index].Value = l.To ?? "";
                row.Cells[colLow.Index].Value = Num(l.BandLowHz);
                row.Cells[colHigh.Index].Value = Num(l.BandHighHz);
                row.Cells[colGain.Index].Value = Num(l.GainDb);
                row.Cells[colInvert.Index].Value = l.Invert;
                row.Cells[colDelay.Index].Value = Num(l.DelayMs);
                row.Cells[colMute.Index].Value = l.Mute;
            }
            txtResult.Text = "";
        }

        static string Num(double v) => v == 0 ? "" : v.ToString("0.##", CultureInfo.CurrentCulture);

        static double Parse(object cell, string what, List<string> errors, int row)
        {
            var t = (cell as string ?? cell?.ToString() ?? "").Trim();
            if (t.Length == 0) return 0;
            if (double.TryParse(t, NumberStyles.Float, CultureInfo.CurrentCulture, out double v) ||
                double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return v;
            errors.Add(L.T("hc.router.badNumber", row + 1, what, t));
            return 0;
        }

        void Apply()
        {
            grid.EndEdit();
            var errors = new List<string>();
            var links = new List<RouteLink>();
            foreach (DataGridViewRow row in grid.Rows)
            {
                if (row.IsNewRow) continue;
                var from = row.Cells[colFrom.Index].Value as string;
                if (string.IsNullOrEmpty(from)) continue;
                var keep = row.Tag as RouteLink;
                var l = keep != null ? keep.Clone() : new RouteLink();   // keeps filters, family and order made elsewhere
                l.From = from;
                l.Action = Enum.TryParse(row.Cells[colAction.Index].Value as string, out LinkAction a) ? a : LinkAction.Send;
                var to = row.Cells[colTo.Index].Value as string;
                l.To = string.IsNullOrEmpty(to) ? null : to;
                l.BandLowHz = Parse(row.Cells[colLow.Index].Value, colLow.HeaderText, errors, row.Index);
                l.BandHighHz = Parse(row.Cells[colHigh.Index].Value, colHigh.HeaderText, errors, row.Index);
                l.GainDb = Parse(row.Cells[colGain.Index].Value, colGain.HeaderText, errors, row.Index);
                l.DelayMs = Parse(row.Cells[colDelay.Index].Value, colDelay.HeaderText, errors, row.Index);
                l.Invert = row.Cells[colInvert.Index].Value as bool? ?? false;
                l.Mute = row.Cells[colMute.Index].Value as bool? ?? false;
                if (l.Action != LinkAction.Suppress && l.To == null) errors.Add(L.T("hc.router.noTarget", row.Index + 1));
                links.Add(l);
            }
            if (errors.Count > 0) { txtResult.Text = string.Join(Environment.NewLine, errors); return; }

            var g = RouteEditing.Rebuild(profile.Routing, links, profile.Bass, 48000, out var v);
            var lines = v.Errors.Concat(v.Warnings).ToList();
            if (g != null)
            {
                string msg = apply(g);
                lines.Insert(0, msg ?? L.T("hc.router.applied"));
                LoadRows();
            }
            txtResult.Text = string.Join(Environment.NewLine, lines);
        }
    }
}
