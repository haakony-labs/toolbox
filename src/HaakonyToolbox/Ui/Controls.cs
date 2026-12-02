using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace HaakonyToolbox.Ui;

internal enum ButtonKind
{
    Standard,  // surface with a border
    Accent,    // filled with the accent colour: the main action
    Danger,    // filled red: Stop
    Ghost,     // no background until hovered: toolbar icons
}

/// <summary>A rounded, flat button in the app's style, optionally with an icon glyph before the text.</summary>
internal sealed class ModernButton : Button
{
    private bool _hover;
    private bool _pressed;

    public ModernButton(string text, ButtonKind kind = ButtonKind.Standard, string? glyph = null)
    {
        Text = text;
        Kind = kind;
        Glyph = glyph;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
        Font = Fonts.Body;
        AutoSize = false;
        Size = PreferredSize;
        Margin = new Padding(3);
    }

    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ButtonKind Kind { get; set; }

    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string? Glyph { get; set; }

    public override Size GetPreferredSize(Size proposedSize)
    {
        int textWidth = Text.Length > 0 ? TextRenderer.MeasureText(Text, Font).Width : 0;
        int glyphWidth = Glyph != null ? LogicalToDeviceUnits(16) + (Text.Length > 0 ? LogicalToDeviceUnits(6) : 0) : 0;
        int padding = LogicalToDeviceUnits(Text.Length > 0 ? 28 : 16);
        return new Size(Math.Max(LogicalToDeviceUnits(Text.Length > 0 ? 80 : 32), textWidth + glyphWidth + padding), LogicalToDeviceUnits(32));
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        Size = PreferredSize;
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { _pressed = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _pressed = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var c = Theme.Colors;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? c.Window);

        (Color fill, Color text, Color? border) = Kind switch
        {
            ButtonKind.Accent => (c.Accent, c.AccentText, (Color?)null),
            ButtonKind.Danger => (Color.FromArgb(196, 43, 28), Color.White, null), // same deep red in both modes: white text stays readable
            ButtonKind.Ghost => (_hover ? c.SurfaceHover : Parent?.BackColor ?? c.Window, c.Text, null),
            _ => (_hover ? c.SurfaceHover : c.Surface, c.Text, c.Border),
        };
        if (Kind is ButtonKind.Accent or ButtonKind.Danger)
        {
            if (_pressed) fill = Theme.Blend(fill, Color.Black, 0.2);
            else if (_hover) fill = Theme.Blend(fill, Color.White, 0.12);
        }
        else if (_pressed)
        {
            fill = Theme.Blend(fill, c.Text, 0.08);
        }
        if (!Enabled)
        {
            fill = Theme.Blend(fill, c.Window, 0.5);
            text = Theme.Blend(text, fill, 0.5);
        }

        var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (var path = RoundedRect(rect, LogicalToDeviceUnits(6)))
        {
            using (var brush = new SolidBrush(fill)) g.FillPath(brush, path);
            if (border is { } b)
                using (var pen = new Pen(b)) g.DrawPath(pen, path);
        }
        if (Focused && ShowFocusCues)
        {
            using var focus = RoundedRect(new RectangleF(2, 2, Width - 5, Height - 5), LogicalToDeviceUnits(4));
            using var pen = new Pen(c.Accent, 1.5f);
            g.DrawPath(pen, focus);
        }

        // icon + text, centred together
        int glyphSize = Glyph != null ? LogicalToDeviceUnits(16) : 0;
        int gap = Glyph != null && Text.Length > 0 ? LogicalToDeviceUnits(6) : 0;
        int textWidth = Text.Length > 0 ? TextRenderer.MeasureText(g, Text, Font).Width : 0;
        int x = (Width - glyphSize - gap - textWidth) / 2;
        if (Glyph != null)
        {
            var icons = Fonts.Icons(10.5f);
            TextRenderer.DrawText(g, Glyph, icons, new Rectangle(x, 0, glyphSize, Height), text,
                                  TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
        if (Text.Length > 0)
            TextRenderer.DrawText(g, Text, Font, new Rectangle(x + glyphSize + gap, 0, textWidth + 2, Height), text,
                                  TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    public static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        float d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

/// <summary>A Windows 11-style on/off switch with its label. Behaves like a CheckBox.</summary>
internal sealed class ToggleSwitch : CheckBox
{
    private bool _hover;

    public ToggleSwitch(string text)
    {
        Text = text;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
        AutoSize = false;
        Font = Fonts.Body;
        Size = PreferredSize;
        Margin = new Padding(3, 4, 3, 4);
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var text = TextRenderer.MeasureText(Text, Font);
        return new Size(LogicalToDeviceUnits(40 + 10) + text.Width + 4, Math.Max(LogicalToDeviceUnits(24), text.Height + 4));
    }

    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Size = PreferredSize; }
    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var c = Theme.Colors;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? c.Window);

        int w = LogicalToDeviceUnits(40), h = LogicalToDeviceUnits(20);
        var track = new RectangleF(0.5f, (Height - h) / 2f, w, h);
        Color on = Enabled ? c.Accent : Theme.Blend(c.Accent, c.Window, 0.6);
        Color off = Enabled ? c.SubtleText : Theme.Blend(c.SubtleText, c.Window, 0.6);
        using (var path = ModernButton.RoundedRect(track, h / 2f))
        {
            if (Checked)
            {
                using var brush = new SolidBrush(_hover && Enabled ? Theme.Blend(on, Color.White, 0.1) : on);
                g.FillPath(brush, path);
            }
            else
            {
                using var brush = new SolidBrush(_hover && Enabled ? c.SurfaceHover : c.Surface);
                g.FillPath(brush, path);
                using var pen = new Pen(off);
                g.DrawPath(pen, path);
            }
        }
        float knob = h - LogicalToDeviceUnits(Checked ? 8 : 10);
        float knobX = Checked ? track.Right - knob - LogicalToDeviceUnits(4) : track.X + LogicalToDeviceUnits(5);
        using (var brush = new SolidBrush(Checked ? c.AccentText : off))
            g.FillEllipse(brush, knobX, track.Y + (h - knob) / 2f, knob, knob);

        var textColor = Enabled ? c.Text : Theme.Blend(c.Text, c.Window, 0.55);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(w + LogicalToDeviceUnits(10), 0, Width - w, Height), textColor,
                              TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.WordBreak);
        if (Focused && ShowFocusCues)
        {
            using var pen = new Pen(c.Accent, 1.5f);
            using var focus = ModernButton.RoundedRect(new RectangleF(track.X - 2, track.Y - 2, w + 4, h + 4), h / 2f + 2);
            g.DrawPath(pen, focus);
        }
    }
}

/// <summary>A card: rounded surface with a hairline border. Give it a Padding of a few pixels so its
/// children (which should use the surface colour too) stay clear of the rounded corners.</summary>
internal sealed class RoundedPanel : Panel
{
    public RoundedPanel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Colors.Surface;
        Padding = new Padding(6);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var c = Theme.Colors;
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? c.Window);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = ModernButton.RoundedRect(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), LogicalToDeviceUnits(8));
        using (var brush = new SolidBrush(c.Surface)) g.FillPath(brush, path);
        using (var pen = new Pen(c.Border)) g.DrawPath(pen, path);
    }
}
