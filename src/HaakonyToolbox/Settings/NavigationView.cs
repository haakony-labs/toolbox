using System.Drawing.Drawing2D;
using HaakonyToolbox.Ui;

namespace HaakonyToolbox.Settings;

/// <summary>Windows 11 Settings-style navigation: a list of pages on the left, the chosen page on the right.</summary>
internal sealed class NavigationView : Control
{
    private readonly NavList _list;
    private readonly Panel _host = new() { Dock = DockStyle.Fill };
    private readonly List<Page> _pages = [];
    private readonly HashSet<string> _hidden = [];

    /// <summary>A page, or (Panel null) a section heading in the list.</summary>
    private sealed record Page(string Title, string Glyph, Panel? Panel);

    private bool IsHeading(int index) => _pages[index].Panel == null;

    /// <summary>A hidden page takes no room in the list and can't be selected.</summary>
    private bool IsHidden(int index) => _hidden.Contains(_pages[index].Title);

    /// <summary>Shows or hides a page in the list (e.g. one that belongs to a feature that's switched off).
    /// Hiding the selected page selects <paramref name="fallback"/>.</summary>
    public void SetPageVisible(string title, bool visible, string fallback)
    {
        if (visible ? !_hidden.Remove(title) : !_hidden.Add(title)) return;
        if (!visible && SelectedTitle == title) Select(IndexOf(fallback));
        _list.Invalidate();
    }

    public NavigationView()
    {
        _list = new NavList(this) { Dock = DockStyle.Left };
        _host.BackColor = Theme.Colors.Window;
        Controls.Add(_host);
        Controls.Add(_list);
    }

    public event Action? SelectedIndexChanged;

    public int SelectedIndex { get; private set; } = -1;

    /// <summary>A small heading in the list ("Settings") above the pages added after it.</summary>
    public void AddHeading(string title)
    {
        _pages.Add(new Page(title, "", null));
        _list.Invalidate();
    }

    /// <summary>A page whose content fills the area below its title (lists, editors) instead of scrolling as a column.</summary>
    public void AddFillPage(string title, string glyph, Control content)
    {
        var panel = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(LogicalToDeviceUnits(24), LogicalToDeviceUnits(18), LogicalToDeviceUnits(16), LogicalToDeviceUnits(16)),
            BackColor = Theme.Colors.Window,
            Visible = false,
        };
        content.Dock = DockStyle.Fill;
        panel.Controls.Add(content);
        panel.Controls.Add(new Label
        {
            Text = title,
            Font = Fonts.Title,
            UseMnemonic = false,
            AutoSize = false,
            Dock = DockStyle.Top,
            Height = Fonts.Title.Height + LogicalToDeviceUnits(14),
            ForeColor = Theme.Colors.Text,
        });
        _host.Controls.Add(panel);
        _pages.Add(new Page(title, glyph, panel));
        if (SelectedIndex < 0) Select(_pages.Count - 1);
        _list.Invalidate();
    }

    public void AddPage(string title, string glyph, Control content)
    {
        // A page: its title, then the content, scrolling when it doesn't fit.
        var stack = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Location = Point.Empty,
            BackColor = Theme.Colors.Window,
        };
        stack.Controls.Add(new Label
        {
            Text = title,
            Font = Fonts.Title,
            UseMnemonic = false, // "Screenshots & recording" shows its "&"
            AutoSize = true,
            ForeColor = Theme.Colors.Text,
            Margin = new Padding(0, 0, 0, LogicalToDeviceUnits(12)),
        });
        stack.Controls.Add(content);
        var panel = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            Padding = new Padding(LogicalToDeviceUnits(24), LogicalToDeviceUnits(18), LogicalToDeviceUnits(16), LogicalToDeviceUnits(16)),
            BackColor = Theme.Colors.Window,
            Visible = false,
        };
        panel.Controls.Add(stack);
        _host.Controls.Add(panel);
        _pages.Add(new Page(title, glyph, panel));
        if (SelectedIndex < 0) Select(_pages.Count - 1);
        _list.Invalidate();
    }

    public void Select(int index)
    {
        if (index < 0 || index >= _pages.Count || index == SelectedIndex || IsHeading(index) || IsHidden(index)) return;
        if (SelectedIndex >= 0) _pages[SelectedIndex].Panel!.Visible = false;
        SelectedIndex = index;
        _pages[index].Panel!.Visible = true;
        _pages[index].Panel!.BringToFront();
        _list.Invalidate();
        SelectedIndexChanged?.Invoke();
    }

    /// <summary>Shows the page that contains <paramref name="control"/>.</summary>
    public void Reveal(Control control)
    {
        int index = _pages.FindIndex(p => p.Panel?.Contains(control) == true);
        if (index >= 0) Select(index);
    }

    public int IndexOf(string title) => _pages.FindIndex(p => p.Title == title && p.Panel != null);

    public string? SelectedTitle => SelectedIndex >= 0 ? _pages[SelectedIndex].Title : null;

    /// <summary>Whether the selected page comes after <paramref name="heading"/> (e.g. is a settings page).</summary>
    public bool SelectedIsUnder(string heading)
    {
        int h = _pages.FindIndex(p => p.Panel == null && p.Title == heading);
        return h >= 0 && SelectedIndex > h;
    }

    private sealed class NavList : Control
    {
        private readonly NavigationView _owner;
        private int _hover = -1;

        public NavList(NavigationView owner)
        {
            _owner = owner;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint
                     | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            Width = LogicalToDeviceUnits(240);
            TabStop = true;
            Cursor = Cursors.Hand;
        }

        private int ItemHeight => LogicalToDeviceUnits(38);
        private int Top0 => LogicalToDeviceUnits(12);

        private int HeadingHeight => LogicalToDeviceUnits(34);

        /// <summary>Rows stack from the top; headings are shorter and sit lower, like Windows 11 Settings' group labels.</summary>
        private Rectangle ItemRect(int i)
        {
            int y = Top0;
            for (int k = 0; k < i; k++)
                if (!_owner.IsHidden(k)) y += (_owner.IsHeading(k) ? HeadingHeight : ItemHeight) + LogicalToDeviceUnits(2);
            return new Rectangle(LogicalToDeviceUnits(8), y, Width - LogicalToDeviceUnits(16), _owner.IsHeading(i) ? HeadingHeight : ItemHeight);
        }

        private int HitTest(Point p)
        {
            for (int i = 0; i < _owner._pages.Count; i++)
                if (!_owner.IsHeading(i) && !_owner.IsHidden(i) && ItemRect(i).Contains(p)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int hover = HitTest(e.Location);
            if (hover != _hover) { _hover = hover; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = -1; Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            int i = HitTest(e.Location);
            if (i >= 0) _owner.Select(i);
        }

        protected override bool IsInputKey(Keys keyData) => keyData is Keys.Up or Keys.Down || base.IsInputKey(keyData);

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            int step = e.KeyCode == Keys.Up ? -1 : e.KeyCode == Keys.Down ? 1 : 0;
            if (step == 0) return;
            for (int i = _owner.SelectedIndex + step; i >= 0 && i < _owner._pages.Count; i += step)
            {
                if (_owner.IsHeading(i) || _owner.IsHidden(i)) continue; // headings are labels, not stops
                _owner.Select(i);
                return;
            }
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var c = Theme.Colors;
            var g = e.Graphics;
            g.Clear(c.Window);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var icons = Fonts.Icons(12f);
            for (int i = 0; i < _owner._pages.Count; i++)
            {
                if (_owner.IsHidden(i)) continue;
                var page = _owner._pages[i];
                var r = ItemRect(i);
                if (page.Panel == null)
                {
                    var label = Rectangle.FromLTRB(r.X + LogicalToDeviceUnits(12), r.Y + LogicalToDeviceUnits(12), r.Right, r.Bottom);
                    TextRenderer.DrawText(g, page.Title, Fonts.BodyStrong, label, c.SubtleText, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
                    continue;
                }
                bool selected = i == _owner.SelectedIndex;
                if (selected || i == _hover)
                {
                    using var path = ModernButton.RoundedRect(r, LogicalToDeviceUnits(5));
                    using var brush = new SolidBrush(selected ? c.SurfaceHover : Theme.Blend(c.SurfaceHover, c.Window, 0.5));
                    g.FillPath(brush, path);
                }
                if (selected)
                {
                    // the accent pill on the left of the selected item
                    var pill = new RectangleF(r.X, r.Y + r.Height * 0.3f, LogicalToDeviceUnits(3), r.Height * 0.4f);
                    using var path = ModernButton.RoundedRect(pill, pill.Width / 2);
                    using var brush = new SolidBrush(c.Accent);
                    g.FillPath(brush, path);
                    if (Focused && ShowFocusCues)
                    {
                        using var focus = ModernButton.RoundedRect(r, LogicalToDeviceUnits(5));
                        using var pen = new Pen(c.Accent);
                        g.DrawPath(pen, focus);
                    }
                }
                var iconRect = new Rectangle(r.X + LogicalToDeviceUnits(14), r.Y, LogicalToDeviceUnits(20), r.Height);
                TextRenderer.DrawText(g, page.Glyph, icons, iconRect, c.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
                var textRect = new Rectangle(iconRect.Right + LogicalToDeviceUnits(12), r.Y, r.Right - iconRect.Right, r.Height);
                TextRenderer.DrawText(g, page.Title, selected ? Fonts.BodyStrong : Fonts.Body, textRect, c.Text,
                                      TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }
    }
}
