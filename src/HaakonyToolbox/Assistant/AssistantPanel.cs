using System.Drawing.Drawing2D;
using HaakonyToolbox.Ui;

namespace HaakonyToolbox.Assistant;

/// <summary>The right-hand side of the call window: where the assistant runs, then what it made of the
/// call (what we know, suggested fixes with steps, questions to ask next, ticket notes). Scrolls when
/// it doesn't fit.</summary>
internal sealed class AssistantPanel : Panel
{
    private readonly AssistantView _view = new();

    public AssistantPanel()
    {
        AutoScroll = true;
        BackColor = Theme.Colors.Surface;
        Controls.Add(_view);
        _view.Location = Point.Empty;
        _view.HeightChanged += Fit;
    }

    public AssistantView View => _view;

    protected override void OnResize(EventArgs eventargs)
    {
        base.OnResize(eventargs);
        Fit();
    }

    private void Fit()
    {
        // Always leave room for the scroll bar, so showing it never brings a horizontal one.
        int width = Math.Max(LogicalToDeviceUnits(120), Width - SystemInformation.VerticalScrollBarWidth - 2);
        if (_view.Width != width) _view.Width = width;
    }
}

internal sealed class AssistantView : Control
{
    private abstract record Item(Rectangle Bounds);
    private sealed record TextItem(Rectangle Bounds, string Text, Font Font, Color Color) : Item(Bounds);
    private sealed record CardItem(Rectangle Bounds, Color Fill, Color Border) : Item(Bounds);
    private sealed record BadgeItem(Rectangle Bounds, string Text, Color Fill, Color Color) : Item(Bounds);
    private sealed record LinkItem(Rectangle Bounds, string Text, string Copy) : Item(Bounds);

    private const TextFormatFlags Flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.TextBoxControl;

    private readonly List<Item> _items = [];
    private CallInsight _insight = CallInsight.Empty;
    private string _source = "";
    private string _status = "";
    private string _error = "";
    private LinkItem? _hover;

    public AssistantView()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Colors.Surface;
        Height = 100;
    }

    public event Action? HeightChanged;
    /// <summary>Something was copied (or couldn't be): a short note for the window's status line.</summary>
    public event Action<string>? Notice;

    /// <summary>Where the model runs, shown at the top, e.g. "Claude (claude-opus-5-5) · sends the call to Anthropic".</summary>
    public void SetSource(string text) => Change(() => _source = text);
    public void SetStatus(string text) => Change(() => _status = text);
    public void SetError(string text) => Change(() => _error = text);

    public void SetInsight(CallInsight insight) => Change(() =>
    {
        _insight = insight;
        _error = "";
    });

    private void Change(Action change)
    {
        change();
        Relayout();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        Relayout();
    }

    // ---- layout ----

    private int Px(int logical) => LogicalToDeviceUnits(logical);

    private void Relayout()
    {
        _items.Clear();
        var c = Theme.Colors;
        int pad = Px(14);
        int x = pad, width = Math.Max(Px(80), Width - 2 * pad);
        int y = Px(12);

        y = AddText(_source, Fonts.Small, c.SubtleText, x, y, width) + Px(2);
        if (_status.Length > 0) y = AddText(_status, Fonts.Small, c.Accent, x, y, width) + Px(2);
        if (_error.Length > 0) y = AddText(_error, Fonts.Small, c.Danger, x, y, width) + Px(2);
        y += Px(10);

        var i = _insight;
        bool solved = i.Solved && i.TicketNotes.Length > 0;
        if (solved)
        {
            var green = Theme.IsDark ? Color.FromArgb(108, 203, 95) : Color.FromArgb(16, 124, 16);
            y = Card(x, y, width, Theme.Blend(c.Surface, green, 0.12), Theme.Blend(c.Border, green, 0.5), (cx, cy, cw) =>
            {
                cy = AddText("Solved: ticket notes", Fonts.BodyStrong, c.Text, cx, cy, cw) + Px(4);
                cy = AddText(i.TicketNotes, Fonts.Body, c.Text, cx, cy, cw) + Px(6);
                return AddLink("Copy to clipboard", i.TicketNotes, cx, cy);
            }) + Px(12);
        }

        bool knowsAnything = i.Problem.Length + i.Started.Length + i.Affects.Length + i.Tried.Length > 0;
        if (!knowsAnything && i.Fixes.Count == 0 && i.AskNext.Count == 0)
        {
            y = AddText("Suggestions show up here once the caller describes the problem.", Fonts.Body, c.SubtleText, x, y, width);
            SetHeight(y + pad);
            return;
        }

        y = Card(x, y, width, c.Surface, c.Border, (cx, cy, cw) =>
        {
            cy = AddText("WHAT WE KNOW", Fonts.Small, c.SubtleText, cx, cy, cw) + Px(6);
            int labelWidth = Px(64);
            foreach (var (label, value) in new[] { ("Problem", i.Problem), ("Started", i.Started), ("Affects", i.Affects), ("Tried", i.Tried) })
            {
                AddText(label, Fonts.Small, c.SubtleText, cx, cy + Px(1), labelWidth);
                cy = AddText(value.Length > 0 ? value : "—", Fonts.Body, value.Length > 0 ? c.Text : c.SubtleText, cx + labelWidth, cy, cw - labelWidth) + Px(4);
            }
            return cy - Px(4);
        }) + Px(14);

        if (i.Fixes.Count > 0)
        {
            y = AddText("SUGGESTED FIXES", Fonts.Small, c.SubtleText, x + Px(2), y, width) + Px(6);
            foreach (var fix in i.Fixes)
            {
                var (badge, fill, color) = fix.Likelihood switch
                {
                    FixLikelihood.Likely => ("Most likely", Theme.Blend(c.Surface, c.Accent, 0.16), c.Accent),
                    FixLikelihood.Unlikely => ("Less likely", c.SurfaceHover, c.SubtleText),
                    _ => ("Possible", c.SurfaceHover, c.Text),
                };
                y = Card(x, y, width, c.Surface, fix.Likelihood == FixLikelihood.Likely ? c.Accent : c.Border, (cx, cy, cw) =>
                {
                    var badgeSize = TextRenderer.MeasureText(badge, Fonts.Small, Size.Empty, TextFormatFlags.NoPadding);
                    int badgeWidth = badgeSize.Width + Px(14);
                    _items.Add(new BadgeItem(new Rectangle(cx + cw - badgeWidth, cy, badgeWidth, badgeSize.Height + Px(4)), badge, fill, color));
                    cy = AddText(fix.Title, Fonts.BodyStrong, c.Text, cx, cy, cw - badgeWidth - Px(8)) + Px(3);
                    if (fix.Why.Length > 0) cy = AddText(fix.Why, Fonts.Body, c.SubtleText, cx, cy, cw) + Px(4);
                    for (int s = 0; s < fix.Steps.Count; s++)
                    {
                        int number = Px(20);
                        AddText($"{s + 1}.", Fonts.Body, c.SubtleText, cx, cy, number);
                        cy = AddText(fix.Steps[s], Fonts.Body, c.Text, cx + number, cy, cw - number) + Px(2);
                    }
                    return AddLink("Copy steps", fix.StepsAsText(), cx, cy + Px(6));
                }) + Px(8);
            }
            y += Px(6);
        }

        if (i.AskNext.Count > 0)
        {
            y = AddText("ASK NEXT", Fonts.Small, c.SubtleText, x + Px(2), y, width) + Px(6);
            foreach (string question in i.AskNext)
            {
                AddText("•", Fonts.Body, c.Accent, x + Px(4), y, Px(14));
                y = AddText(question, Fonts.Body, c.Text, x + Px(18), y, width - Px(18)) + Px(4);
            }
            y += Px(10);
        }

        if (!solved && i.TicketNotes.Length > 0)
        {
            y = Card(x, y, width, c.Surface, c.Border, (cx, cy, cw) =>
            {
                cy = AddText("TICKET NOTES SO FAR", Fonts.Small, c.SubtleText, cx, cy, cw) + Px(6);
                cy = AddText(i.TicketNotes, Fonts.Body, c.Text, cx, cy, cw) + Px(6);
                return AddLink("Copy to clipboard", i.TicketNotes, cx, cy);
            }) + Px(8);
        }
        SetHeight(y + pad);
    }

    private void SetHeight(int height)
    {
        if (Height != height)
        {
            Height = height;
            HeightChanged?.Invoke();
        }
        Invalidate();
    }

    /// <summary>Adds wrapped text; returns the y below it.</summary>
    private int AddText(string text, Font font, Color color, int x, int y, int width)
    {
        if (text.Length == 0) return y;
        var size = TextRenderer.MeasureText(text, font, new Size(Math.Max(1, width), 0), Flags);
        _items.Add(new TextItem(new Rectangle(x, y, width, size.Height), text, font, color));
        return y + size.Height;
    }

    private int AddLink(string text, string copy, int x, int y)
    {
        var size = TextRenderer.MeasureText(text, Fonts.Small, Size.Empty, TextFormatFlags.NoPadding);
        _items.Add(new LinkItem(new Rectangle(x, y, size.Width, size.Height + Px(2)), text, copy));
        return y + size.Height + Px(2);
    }

    /// <summary>A rounded card around what <paramref name="content"/> adds (it gets the inner x, y and
    /// width and returns the y below its content); returns the y below the card.</summary>
    private int Card(int x, int y, int width, Color fill, Color border, Func<int, int, int, int> content)
    {
        int inner = Px(12);
        int index = _items.Count;
        int bottom = content(x + inner, y + inner, width - 2 * inner) + inner;
        _items.Insert(index, new CardItem(new Rectangle(x, y, width, bottom - y), fill, border));
        return bottom;
    }

    // ---- drawing and links ----

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var c = Theme.Colors;
        g.Clear(c.Surface);
        foreach (var item in _items)
        {
            switch (item)
            {
                case CardItem card:
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var path = ModernButton.RoundedRect(new RectangleF(card.Bounds.X + 0.5f, card.Bounds.Y + 0.5f, card.Bounds.Width - 1, card.Bounds.Height - 1), Px(6)))
                    {
                        using (var brush = new SolidBrush(card.Fill)) g.FillPath(brush, path);
                        using (var pen = new Pen(card.Border)) g.DrawPath(pen, path);
                    }
                    break;
                case BadgeItem badge:
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var path = ModernButton.RoundedRect(badge.Bounds, badge.Bounds.Height / 2f))
                    using (var brush = new SolidBrush(badge.Fill))
                        g.FillPath(brush, path);
                    TextRenderer.DrawText(g, badge.Text, Fonts.Small, badge.Bounds, badge.Color,
                                          TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                    break;
                case TextItem text:
                    TextRenderer.DrawText(g, text.Text, text.Font, text.Bounds, text.Color, Flags);
                    break;
                case LinkItem link:
                    using (var font = new Font(Fonts.Small, link == _hover ? FontStyle.Underline : FontStyle.Regular))
                        TextRenderer.DrawText(g, link.Text, font, link.Bounds, c.Accent, TextFormatFlags.NoPadding);
                    break;
            }
        }
    }

    private LinkItem? LinkAt(Point p) => _items.OfType<LinkItem>().FirstOrDefault(l => l.Bounds.Contains(p));

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var link = LinkAt(e.Location);
        if (link == _hover) return;
        _hover = link;
        Cursor = link != null ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover == null) return;
        _hover = null;
        Invalidate();
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left || LinkAt(e.Location) is not { } link) return;
        try
        {
            Clipboard.SetText(link.Copy);
            Notice?.Invoke("Copied");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            Notice?.Invoke("The clipboard is busy; try again");
        }
    }
}
