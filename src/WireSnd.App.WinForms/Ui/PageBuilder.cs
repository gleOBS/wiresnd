using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace WireSnd.App.WinForms.Ui
{
    /// <summary>
    /// Lays the (already existing) controls of one section out in a scrolling page. Modern: caption above its control,
    /// one column. Classic: caption left, control right, like a dialog. Only containers and captions are created here.
    /// </summary>
    sealed class PageBuilder : Panel
    {
        readonly bool modern;
        readonly Func<int, int> S;
        readonly List<Label> wraps = new List<Label>();
        public readonly TableLayoutPanel Table;

        public PageBuilder(string name, bool modern, Func<int, int> scale)
        {
            this.modern = modern;
            S = scale;
            Name = name;
            Dock = DockStyle.Fill;
            AutoScroll = true;
            Margin = Padding.Empty;
            Table = new TableLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, GrowStyle = TableLayoutPanelGrowStyle.AddRows,
                ColumnCount = modern ? 1 : 2, Margin = Padding.Empty,
                Padding = modern ? new Padding(S(24), 0, S(24), S(24)) : new Padding(S(8)),
            };
            if (modern) Table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            else
            {
                Table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(215)));   // captions line up across the page
                Table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            }
            Controls.Add(Table);
            Resize += (s, e) => UpdateWraps();
        }

        void UpdateWraps()
        {
            if (Table.IsDisposed) return;
            float k = DeviceDpi / 96f;
            int w = ClientSize.Width - Table.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth;
            if (modern) w = Math.Min(w, (int)(640 * k));
            w = Math.Max(w, (int)(200 * k));
            foreach (var l in wraps) l.MaximumSize = new Size(w, 0);
        }

        void AddSpan(Control c)
        {
            Table.Controls.Add(c);
            if (!modern) Table.SetColumnSpan(c, 2);
        }

        /// <summary>A main on/off switch.</summary>
        public void Toggle(Control c)
        {
            c.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            c.Margin = modern ? new Padding(0, S(8), 0, S(8)) : new Padding(3, 3, 3, 6);
            AddSpan(c);
        }

        /// <summary>A caption and its control; a control that needs a width gets it from the caller.</summary>
        public void Field(string caption, Control c)
        {
            var l = new Label { Text = modern ? caption : caption + ":", AutoSize = true };
            if (modern)
            {
                l.Margin = new Padding(0, S(16), 0, S(4));
                l.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                c.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                c.Margin = Padding.Empty;
            }
            else
            {
                l.Margin = new Padding(3);
                l.Anchor = AnchorStyles.Left;
                c.Anchor = AnchorStyles.Left;
                c.Margin = new Padding(3);
            }
            Table.Controls.Add(l);
            Table.Controls.Add(c);
        }

        /// <summary>Several controls in one line, vertically centred.</summary>
        public Control Strip(params Control[] cs)
        {
            var t = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = cs.Length, RowCount = 1, Margin = Padding.Empty };
            for (int i = 0; i < cs.Length; i++)
            {
                t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                cs[i].Anchor = AnchorStyles.Left;
                cs[i].Margin = new Padding(i == 0 ? 0 : S(12), 0, 0, 0);
                t.Controls.Add(cs[i], i, 0);
            }
            return t;
        }

        /// <summary>A paragraph of explanation that wraps at the width of the page.</summary>
        public void Note(Label l)
        {
            l.AutoSize = true;
            l.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            l.Margin = modern ? new Padding(0, S(24), 0, 0) : new Padding(3, S(12), 3, 3);
            wraps.Add(l);
            AddSpan(l);
        }

        /// <summary>A caption of a block of controls, bold, across the page.</summary>
        public void Heading(string text)
        {
            var l = new Label { Text = text, AutoSize = true, Tag = "bold" };
            l.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            l.Margin = modern ? new Padding(0, S(12), 0, S(4)) : new Padding(3, S(8), 3, 3);
            AddSpan(l);
        }

        /// <summary>A short grey line of explanation right under the control above it.</summary>
        public void Hint(Label l)
        {
            l.AutoSize = true;
            l.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            l.Margin = modern ? new Padding(0, S(6), 0, 0) : new Padding(3, 0, 3, 3);
            wraps.Add(l);
            AddSpan(l);
        }

        /// <summary>A control as wide as the page.</summary>
        public void Wide(Control c)
        {
            c.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            c.Margin = new Padding(0, S(8), 0, 0);
            AddSpan(c);
        }
    }
}
