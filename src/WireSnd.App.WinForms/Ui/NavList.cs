using System;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace WireSnd.App.WinForms.Ui
{
    /// <summary>
    /// The section list on the left of the modern window (like the Windows 10 "Settings" pane): one row per section,
    /// the selected row has an accent bar on the left. Mouse, Up/Down/Home/End; sizes follow the DPI of the control.
    /// </summary>
    sealed class NavList : Control
    {
        string[] texts = Array.Empty<string>(), glyphs = Array.Empty<string>();
        int selected = -1, hot = -1;

        public event EventHandler SelectedIndexChanged;

        public NavList()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
            BackColor = Theme.Nav;
            ForeColor = Theme.Text;
            Font = Theme.Nav10;
            AccessibleName = L.T("nav.sections");
        }

        public int Count => texts.Length;

        public int SelectedIndex
        {
            get => selected;
            set
            {
                if (value < 0 || value >= texts.Length || value == selected) return;
                selected = value;
                Invalidate();
                SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public void SetItems(IEnumerable<string> items, IEnumerable<string> glyphChars)
        {
            texts = new List<string>(items).ToArray();
            glyphs = new List<string>(glyphChars).ToArray();
            if (selected >= texts.Length) selected = -1;
            Invalidate();
        }

        /// <summary>Selects a row without raising the event (the caller is restoring a state).</summary>
        public void SelectSilently(int index)
        {
            if (index >= 0 && index < texts.Length) { selected = index; Invalidate(); }
        }

        float Factor => DeviceDpi / 96f;
        int Px(float v) => (int)Math.Round(v * Factor);
        int ItemHeight => Math.Max(1, Math.Min(Px(44), Height / Math.Max(1, texts.Length)));

        Rectangle ItemRect(int i) => new Rectangle(0, i * ItemHeight, Width, ItemHeight);

        int HitTest(Point p) { int i = p.Y / ItemHeight; return p.Y >= 0 && i < texts.Length ? i : -1; }

        const TextFormatFlags TextFlags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine
            | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            using (var back = new SolidBrush(BackColor)) g.FillRectangle(back, ClientRectangle);
            int h = ItemHeight;
            var glyphFont = Theme.Glyphs;
            for (int i = 0; i < texts.Length; i++)
            {
                var r = ItemRect(i);
                if (r.Bottom < e.ClipRectangle.Top || r.Top > e.ClipRectangle.Bottom) continue;
                if (i == selected || i == hot)
                    using (var b = new SolidBrush(i == selected ? Theme.NavSelected : Theme.NavHover)) g.FillRectangle(b, r);
                if (i == selected)
                    using (var b = new SolidBrush(Theme.Accent)) g.FillRectangle(b, 0, r.Top + h / 4, Math.Max(2, Px(3)), h / 2);

                int x = Px(16);
                if (glyphFont != null && i < glyphs.Length && glyphs[i].Length > 0)
                {
                    var gr = new Rectangle(x, r.Top, Px(24), h);
                    TextRenderer.DrawText(g, glyphs[i], glyphFont, gr, Theme.Text,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                    x += Px(24 + 12);
                }
                TextRenderer.DrawText(g, texts[i], Font, new Rectangle(x, r.Top, Math.Max(0, Width - x - Px(8)), h), Theme.Text, TextFlags);
                if (i == selected && Focused && ShowFocusCues)
                    ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(r, -Px(3), -Px(3)), Theme.Text, Theme.NavSelected);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int i = HitTest(e.Location);
            if (i != hot) { hot = i; Invalidate(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) { hot = -1; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            Focus();
            int i = HitTest(e.Location);
            if (e.Button == MouseButtons.Left && i >= 0) SelectedIndex = i;
            base.OnMouseDown(e);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            switch (keyData & Keys.KeyCode)
            {
                case Keys.Up: case Keys.Down: case Keys.Home: case Keys.End: case Keys.PageUp: case Keys.PageDown: return true;
            }
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            switch (e.KeyCode)
            {
                case Keys.Up: case Keys.PageUp: SelectedIndex = Math.Max(0, selected - 1); e.Handled = true; break;
                case Keys.Down: case Keys.PageDown: SelectedIndex = Math.Min(texts.Length - 1, selected + 1); e.Handled = true; break;
                case Keys.Home: SelectedIndex = 0; e.Handled = true; break;
                case Keys.End: SelectedIndex = texts.Length - 1; e.Handled = true; break;
            }
            base.OnKeyDown(e);
        }

        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        protected override AccessibleObject CreateAccessibilityInstance() => new ListAccessible(this);

        sealed class ListAccessible : ControlAccessibleObject
        {
            readonly NavList owner;
            public ListAccessible(NavList owner) : base(owner) { this.owner = owner; }
            public override AccessibleRole Role => AccessibleRole.List;
            public override int GetChildCount() => owner.Count;
            public override AccessibleObject GetChild(int index) => index >= 0 && index < owner.Count ? new ItemAccessible(this, owner, index) : null;
        }

        sealed class ItemAccessible : AccessibleObject
        {
            readonly AccessibleObject parent;
            readonly NavList owner;
            readonly int index;
            public ItemAccessible(AccessibleObject parent, NavList owner, int index) { this.parent = parent; this.owner = owner; this.index = index; }
            public override AccessibleObject Parent => parent;
            public override string Name { get => owner.texts[index]; set { } }
            public override AccessibleRole Role => AccessibleRole.ListItem;
            public override AccessibleStates State => AccessibleStates.Selectable | AccessibleStates.Focusable
                | (owner.selected == index ? AccessibleStates.Selected | AccessibleStates.Focused : 0);
            public override Rectangle Bounds => owner.RectangleToScreen(owner.ItemRect(index));
            public override string DefaultAction => L.T("nav.select");
            public override void DoDefaultAction() { owner.SelectedIndex = index; }
        }
    }
}
