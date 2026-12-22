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
    /// Filters use FilterText (e.g. "peq 1000 -3 1.4; hp 80 lr4"). Bass crossover, LFE gain and Small channels are edited
    /// here too. Apply checks the whole graph first; a running Home Cinema takes it with a crossfade; Undo/Redo step through
    /// applied states; Response plots input→output magnitude. Not verified on Windows.
    /// </summary>
    sealed class RouterPage : UserControl
    {
        static readonly char[] ChannelSeparators = { ' ', ',', ';' };
        readonly Action<string> journal;
        readonly Action<Control> style;
        readonly HomeCinemaProfile profile;
        readonly Func<RouteGraph, BassManagementSettings, string> apply;
        readonly RouteHistory history = new RouteHistory();
        readonly DataGridView grid = new DataGridView
        {
            Width = 860, Height = 320, AllowUserToAddRows = true, AllowUserToDeleteRows = true, RowHeadersWidth = 24,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        };
        readonly Button btnApply = new Button { AutoSize = true }, btnReload = new Button { AutoSize = true },
            btnUndo = new Button { AutoSize = true }, btnRedo = new Button { AutoSize = true }, btnResponse = new Button { AutoSize = true };
        readonly Label lblXover = new Label { AutoSize = true, Anchor = AnchorStyles.Left }, lblLfe = new Label { AutoSize = true, Anchor = AnchorStyles.Left },
            lblSmall = new Label { AutoSize = true, Anchor = AnchorStyles.Left };
        readonly NumericUpDown numXover = new NumericUpDown { Minimum = 0, Maximum = 250, Width = 60 };
        readonly NumericUpDown numLfe = new NumericUpDown { Minimum = -20, Maximum = 15, DecimalPlaces = 1, Increment = 0.5m, Width = 60 };
        readonly TextBox txtSmall = new TextBox { Width = 260 };
        ResponsePage response;
        readonly FlowLayoutPanel responseHost = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        readonly TextBox txtResult = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Width = 860, Height = 90 };
        readonly Label lblHint = new Label { AutoSize = true, MaximumSize = new Size(860, 0) };
        DataGridViewComboBoxColumn colFrom, colTo, colAction;
        DataGridViewTextBoxColumn colLow, colHigh, colGain, colDelay, colFilters;
        DataGridViewCheckBoxColumn colInvert, colMute;

        /// <param name="apply">takes the checked graph and bass settings, returns a message for the user (or null)</param>
        public RouterPage(HomeCinemaProfile profile, Func<RouteGraph, BassManagementSettings, string> apply, Action<string> journal, Action<Control> style)
        {
            this.journal = journal;
            this.style = style;
            this.profile = profile;
            this.apply = apply;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(12);

            colFrom = new DataGridViewComboBoxColumn { DataSource = RouteEditing.Sources(profile.Routing) };
            colAction = new DataGridViewComboBoxColumn { ValueMember = "Key", DisplayMember = "Value" };
            var targets = RouteEditing.Targets(profile.Routing);
            targets.Insert(0, "");
            colTo = new DataGridViewComboBoxColumn
            {
                Width = 230, DropDownWidth = 440, ValueMember = "Key", DisplayMember = "Value",
                DataSource = targets.Select(id => new KeyValuePair<string, string>(id, profile.Routing.Node(id)?.Name ?? id)).ToArray()
            };
            colLow = new DataGridViewTextBoxColumn();
            colHigh = new DataGridViewTextBoxColumn();
            colGain = new DataGridViewTextBoxColumn();
            colInvert = new DataGridViewCheckBoxColumn { FillWeight = 50 };
            colDelay = new DataGridViewTextBoxColumn();
            colMute = new DataGridViewCheckBoxColumn { FillWeight = 50 };
            colFilters = new DataGridViewTextBoxColumn { FillWeight = 220 };
            grid.Width = 720;
            grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
            colFilters.Width = 210;
            grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            grid.Columns.AddRange(colFrom, colAction, colTo, colLow, colHigh, colGain, colInvert, colDelay, colMute, colFilters);
            grid.DataError += (s, e) => e.ThrowException = false;
            grid.DefaultValuesNeeded += (s, e) =>
            {
                e.Row.Cells[colAction.Index].Value = LinkAction.Send.ToString();
                e.Row.Cells[colTo.Index].Value = "";
                e.Row.Cells[colGain.Index].Value = "0";
            };

            var root = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
            var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, MaximumSize = new Size(720, 0) };
            buttons.Controls.AddRange(new Control[] { btnApply, btnUndo, btnRedo, btnReload, btnResponse });
            var bass = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, MaximumSize = new Size(720, 0) };
            bass.Controls.AddRange(new Control[] { lblXover, numXover, lblLfe, numLfe, lblSmall, txtSmall });
            txtResult.Width = 720;
            lblHint.MaximumSize = new Size(720, 0);
            root.Controls.AddRange(new Control[] { lblHint, grid, bass, buttons, txtResult, responseHost });
            Controls.Add(root);

            btnApply.Click += (s, e) => Apply();
            btnReload.Click += (s, e) => LoadRows();
            btnUndo.Click += (s, e) => Step(true);
            btnRedo.Click += (s, e) => Step(false);
            btnResponse.Click += (s, e) => ShowResponse();
            history.Push(profile.Routing, profile.Bass);
            ApplyTexts();
            LoadRows();
        }

        public void ApplyTexts()
        {
            Text = L.T("hc.router.title");
            lblHint.Text = L.T("hc.router.hint");
            colFrom.HeaderText = L.T("hc.router.from");
            colAction.DataSource = new[]
            {
                new KeyValuePair<string, string>("Send", L.T("hc.router.send")),
                new KeyValuePair<string, string>("Redirect", L.T("hc.router.redirect")),
                new KeyValuePair<string, string>("Suppress", L.T("hc.router.suppress"))
            };
            colAction.HeaderText = L.T("hc.router.action");
            colTo.HeaderText = L.T("hc.router.to");
            colLow.HeaderText = L.T("hc.router.low");
            colHigh.HeaderText = L.T("hc.router.high");
            colGain.HeaderText = L.T("hc.router.gain");
            colInvert.HeaderText = L.T("hc.router.invert");
            colDelay.HeaderText = L.T("hc.router.delay");
            colMute.HeaderText = L.T("hc.mute");
            colFilters.HeaderText = L.T("hc.router.filters");
            colFilters.ToolTipText = L.T("hc.router.filtersHelp");
            lblXover.Text = L.T("hc.router.crossover");
            lblLfe.Text = L.T("hc.router.lfeGain");
            lblSmall.Text = L.T("hc.router.small");
            btnUndo.Text = L.T("hc.router.undo");
            btnRedo.Text = L.T("hc.router.redo");
            btnResponse.Text = L.T("hc.router.response");
            response?.ApplyTexts();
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
                row.Cells[colFilters.Index].Value = FilterText.Format(l.Filters);
            }
            var b = profile.Bass;
            numXover.Value = (decimal)Math.Max(0, Math.Min(250, b.CrossoverHz));
            numLfe.Value = (decimal)Math.Max(-20, Math.Min(15, b.LfeGainDb));
            txtSmall.Text = string.Join(" ", b.SmallChannels);
            btnUndo.Enabled = history.CanUndo;
            btnRedo.Enabled = history.CanRedo;
            if (response != null && !response.IsDisposed) response.SetGraph(profile.Routing, false);
            txtResult.Text = "";
        }

        /// <summary>Undo/Redo re-applies an earlier applied state through the same callback.</summary>
        void Step(bool undo)
        {
            if (undo ? !history.CanUndo : !history.CanRedo) return;
            string msg = history.ApplyStep(undo, apply);
            if (msg != null) { txtResult.Text = msg; return; }
            LoadRows();
            txtResult.Text = L.T("hc.router.applied");
        }

        void ShowResponse()
        {
            var built = Build(out var errors, out _);
            if (response == null)
            {
                response = new ResponsePage(journal) { BackColor = BackColor, ForeColor = ForeColor };
                responseHost.Controls.Add(response);
                style(response);
            }
            response.SetGraph(built?.Graph ?? profile.Routing, built == null);
            response.Visible = true;
            response.Select();
            for (Control p = Parent; p != null; p = p.Parent)
                if (p is Ui.ScrollPage page) page.Reveal(response);
                else if (p is ScrollableControl scroll && scroll.AutoScroll) scroll.ScrollControlIntoView(response);
            if (errors.Count > 0) txtResult.Text = string.Join(Environment.NewLine, errors);
            else if (built == null) txtResult.Text = L.T("hc.router.invalid");
        }

        static string Num(double v) => v == 0 ? "" : v.ToString("R", CultureInfo.CurrentCulture);

        static double Parse(object cell, string what, List<string> errors, int row)
        {
            var t = (cell as string ?? cell?.ToString() ?? "").Trim();
            if (t.Length == 0) return 0;
            if ((double.TryParse(t, NumberStyles.Float, CultureInfo.CurrentCulture, out double v) ||
                double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) &&
                !double.IsNaN(v) && !double.IsInfinity(v)) return v;
            errors.Add(L.T("hc.router.badNumber", row + 1, what, t));
            return 0;
        }

        /// <summary>Graph and bass settings from the table and the bass row, or null (reasons in errors).</summary>
        (RouteGraph Graph, BassManagementSettings Bass)? Build(out List<string> errors, out GraphValidation validation)
        {
            grid.EndEdit();
            errors = new List<string>();
            validation = null;
            var links = new List<RouteLink>();
            foreach (DataGridViewRow row in grid.Rows)
            {
                if (row.IsNewRow) continue;
                var from = row.Cells[colFrom.Index].Value as string;
                if (string.IsNullOrEmpty(from)) continue;
                var keep = row.Tag as RouteLink;
                var l = keep != null ? keep.Clone() : new RouteLink();   // keeps family, order, solo and bypass made elsewhere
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
                var ferr = new List<string>();
                l.Filters = FilterText.Parse(row.Cells[colFilters.Index].Value as string, ferr);
                if (ferr.Count > 0)
                {
                    journal(string.Join(", ", ferr));
                    errors.Add(L.T("hc.router.badFilter", row.Index + 1, L.T("hc.router.invalid")));
                }
                if (l.Action != LinkAction.Suppress && l.To == null) errors.Add(L.T("hc.router.noTarget", row.Index + 1));
                links.Add(l);
            }
            var bass = profile.Bass.Clone();
            bass.CrossoverHz = (double)numXover.Value;
            bass.LfeGainDb = (double)numLfe.Value;
            bass.SmallChannels = txtSmall.Text.Split(ChannelSeparators, StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
            var known = new HashSet<string>(RouteEditing.Sources(profile.Routing));
            foreach (var c in bass.SmallChannels) if (!known.Contains(c)) errors.Add(L.T("hc.router.unknownChannel", c));
            if (errors.Count > 0) return null;
            var g = RouteEditing.Rebuild(profile.Routing, links, bass, 48000, out validation);
            return g == null ? ((RouteGraph, BassManagementSettings)?)null : (g, bass);
        }

        void Apply()
        {
            var built = Build(out var errors, out var v);
            if (errors.Count > 0) { txtResult.Text = string.Join(Environment.NewLine, errors); return; }
            var lines = new List<string>();
            if (!v.Ok || v.Warnings.Count > 0) journal(v.ToString());
            if (!v.Ok) lines.Add(L.T("hc.router.invalid"));
            if (built != null)
            {
                string msg = apply(built.Value.Graph, built.Value.Bass);
                if (msg != null) { txtResult.Text = msg; return; }
                history.Push(built.Value.Graph, built.Value.Bass);
                lines.Insert(0, msg ?? L.T("hc.router.applied"));
                LoadRows();
            }
            txtResult.Text = string.Join(Environment.NewLine, lines);
        }
    }

    /// <summary>Magnitude of one input→output path of the router (20 Hz…20 kHz, log axis, ±24 dB view).</summary>
    sealed class ResponsePage : UserControl
    {
        readonly ComboBox cmbIn = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140 };
        readonly ComboBox cmbOut = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140 };
        readonly Label lblNote = new Label { AutoSize = true, Anchor = AnchorStyles.Left };
        readonly Panel plot = new DoubleBufferedPanel { Width = 720, Height = 320, BackColor = SystemColors.Window, BorderStyle = BorderStyle.FixedSingle };
        RouteGraph graph;
        bool applied;
        double[] hz, db;

        sealed class DoubleBufferedPanel : Panel { public DoubleBufferedPanel() { DoubleBuffered = true; ResizeRedraw = true; } }

        readonly Action<string> journal;

        public ResponsePage(Action<string> journal)
        {
            this.journal = journal;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(12);
            var top = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, MaximumSize = new Size(720, 0) };
            top.Controls.AddRange(new Control[] { cmbIn, new Label { Text = "→", AutoSize = true, Anchor = AnchorStyles.Left }, cmbOut, lblNote });
            var root = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
            root.Controls.AddRange(new Control[] { top, plot });
            Controls.Add(root);
            cmbIn.SelectedIndexChanged += (s, e) => Recalc();
            cmbOut.SelectedIndexChanged += (s, e) => Recalc();
            cmbOut.Width = 310;
            cmbOut.FormattingEnabled = true;
            cmbOut.Format += (s, e) =>
            {
                if (e.ListItem is string id) e.Value = graph?.Node(id)?.Name ?? id;
            };
            plot.Paint += Draw;
            ApplyTexts();
        }

        public void ApplyTexts()
        {
            Text = L.T("hc.router.responseTitle");
            lblNote.Text = applied ? L.T("hc.router.responseApplied") : "";
        }

        /// <param name="showingApplied">true when the table had errors and the applied graph is shown instead</param>
        public void SetGraph(RouteGraph g, bool showingApplied)
        {
            graph = g;
            applied = showingApplied;
            string i0 = cmbIn.SelectedItem as string, o0 = cmbOut.SelectedItem as string;
            cmbIn.Items.Clear();
            cmbOut.Items.Clear();
            foreach (var n in g.Nodes)
            {
                if (n.Kind == NodeKind.Input) cmbIn.Items.Add(n.Id);
                else if (n.Kind == NodeKind.Output) cmbOut.Items.Add(n.Id);
            }
            if (cmbIn.Items.Count > 0) cmbIn.SelectedItem = i0 != null && cmbIn.Items.Contains(i0) ? i0 : cmbIn.Items[0];
            if (cmbOut.Items.Count > 0) cmbOut.SelectedItem = o0 != null && cmbOut.Items.Contains(o0) ? o0 : cmbOut.Items[0];
            ApplyTexts();
            Recalc();
        }

        void Recalc()
        {
            hz = db = null;
            if (graph != null && cmbIn.SelectedItem is string i && cmbOut.SelectedItem is string o)
            {
                try { (hz, db) = RouteEditing.ResponseCurve(graph, i, o, 48000); }
                catch (Exception e) { journal(e.Message); lblNote.Text = L.T("hc.router.invalid"); }
            }
            plot.Invalidate();
        }

        void Draw(object sender, PaintEventArgs e)
        {
            var gr = e.Graphics;
            gr.Clear(Ui.Theme.Content);
            gr.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var r = plot.ClientRectangle;
            int left = 40 * DeviceDpi / 96, bottom = 20 * DeviceDpi / 96;
            var area = new Rectangle(left, 6, r.Width - left - 8, r.Height - bottom - 12);
            const double top = 12, floor = -36;
            float X(double f) => area.Left + (float)(Math.Log(f / 20) / Math.Log(1000) * area.Width);
            float Y(double d) => area.Top + (float)((top - Math.Max(floor, Math.Min(top, d))) / (top - floor) * area.Height);
            using (var grid = new Pen(Ui.Theme.Divider))
            using (var text = new SolidBrush(Ui.Theme.TextSub))
            {
                foreach (double f in new double[] { 20, 50, 100, 200, 500, 1000, 2000, 5000, 10000, 20000 })
                {
                    gr.DrawLine(grid, X(f), area.Top, X(f), area.Bottom);
                    gr.DrawString(f >= 1000 ? (f / 1000) + "k" : f.ToString(CultureInfo.InvariantCulture), Font, text, X(f) - 10, area.Bottom + 2);
                }
                for (double d = top; d >= floor; d -= 6)
                {
                    gr.DrawLine(grid, area.Left, Y(d), area.Right, Y(d));
                    gr.DrawString(d.ToString("0", CultureInfo.InvariantCulture), Font, text, 2, Y(d) - 7);
                }
            }
            if (hz == null) return;
            var pts = new PointF[hz.Length];
            for (int k = 0; k < hz.Length; k++) pts[k] = new PointF(X(hz[k]), Y(db[k]));
            using (var pen = new Pen(Ui.Theme.Accent, 2)) gr.DrawLines(pen, pts);
        }
    }
}
