using System.Drawing.Drawing2D;
using HaakonyToolbox.Ui;

namespace HaakonyToolbox.Settings;

/// <summary>Windows 11 Settings-style navigation: a list of pages on the left, the chosen page on the right.</summary>
internal sealed class NavigationView : Control
{
    private readonly NavList _list;
    private readonly Panel _host = new() { Dock = DockStyle.Fill };
    private readonly List<Page> _pages = [];

    private sealed record Page(string Title, string Glyph, Panel Panel);

    public NavigationView()
    {
        _list = new NavList(this) { Dock = DockStyle.Left };
        _host.BackColor = Theme.Colors.Window;
        Controls.Add(_host);
        Controls.Add(_list);
    }

    public event Action? SelectedIndexChanged;

    public int SelectedIndex { get; private set; } = -1;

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
        if (SelectedIndex < 0) Select(0);
        _list.Invalidate();
    }

    public void Select(int index)
    {
        if (index < 0 || index >= _pages.Count || index == SelectedIndex) return;
        if (SelectedIndex >= 0) _pages[SelectedIndex].Panel.Visible = false;
        SelectedIndex = index;
        _pages[index].Panel.Visible = true;
        _pages[index].Panel.BringToFront();
        _list.Invalidate();
        SelectedIndexChanged?.Invoke();
    }

    /// <summary>Shows the page that contains <paramref name="control"/>.</summary>
    public void Reveal(Control control)
    {
        int index = _pages.FindIndex(p => p.Panel.Contains(control));
        if (index >= 0) Select(index);
    }

    public int IndexOf(string title) => _pages.FindIndex(p => p.Title == title);

    private sealed class NavList : Control
    {
        private readonly NavigationView _owner;
        private int _hover = -1;

        public NavList(NavigationView owner)
        {
            _owner = owner;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint
                     | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            Width = LogicalToDeviceUnits(200);
            TabStop = true;
            Cursor = Cursors.Hand;
        }

        private int ItemHeight => LogicalToDeviceUnits(38);
        private int Top0 => LogicalToDeviceUnits(12);

        private Rectangle ItemRect(int i) =>
            new(LogicalToDeviceUnits(8), Top0 + i * (ItemHeight + LogicalToDeviceUnits(2)), Width - LogicalToDeviceUnits(16), ItemHeight);

        private int HitTest(Point p)
        {
            for (int i = 0; i < _owner._pages.Count; i++)
                if (ItemRect(i).Contains(p)) return i;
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
            if (e.KeyCode == Keys.Up) _owner.Select(Math.Max(0, _owner.SelectedIndex - 1));
            if (e.KeyCode == Keys.Down) _owner.Select(Math.Min(_owner._pages.Count - 1, _owner.SelectedIndex + 1));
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
                var page = _owner._pages[i];
                var r = ItemRect(i);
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
                                      TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            }
        }
    }
}
