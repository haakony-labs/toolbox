using System.Drawing.Drawing2D;

namespace HaakonyToolbox.Ui;

/// <summary>Draws toolbars, status bars and menus (tray menu, right-click menus) in the app's theme:
/// flat surfaces, rounded hover highlights, the accent colour for checked items.</summary>
internal sealed class ThemedRenderer : ToolStripProfessionalRenderer
{
    public ThemedRenderer() : base(new Colors()) => RoundedEdges = false;

    public static void Apply(ToolStrip strip)
    {
        strip.Renderer = new ThemedRenderer();
        strip.BackColor = strip is ToolStripDropDown or StatusStrip ? Theme.Colors.Surface : Theme.Colors.Window;
        strip.ForeColor = Theme.Colors.Text;
        strip.Font = Fonts.Body;
        if (strip is ToolStripDropDownMenu menu) menu.HandleCreated += (_, _) => Theme.RoundCorners(menu.Handle);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        // no borders: Windows 11 draws the menu outline (rounded corners), toolbars are flat
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? Theme.Colors.Text : Theme.Blend(Theme.Colors.Text, Theme.Colors.Surface, 0.55);
        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = Theme.Colors.SubtleText;
        base.OnRenderArrow(e);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e) => RenderHighlight(e, e.Item.Selected && e.Item.Enabled);

    protected override void OnRenderButtonBackground(ToolStripItemRenderEventArgs e)
    {
        bool on = e.Item is ToolStripButton { Checked: true };
        RenderHighlight(e, e.Item.Selected || e.Item.Pressed || on, on);
    }

    protected override void OnRenderDropDownButtonBackground(ToolStripItemRenderEventArgs e) =>
        RenderHighlight(e, e.Item.Selected || e.Item.Pressed);

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        // a check glyph in the accent colour, no box
        var g = e.Graphics;
        var r = e.ImageRectangle;
        var icons = Fonts.Icons(9f);
        TextRenderer.DrawText(g, "", icons, r, Theme.Colors.Accent, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        using var pen = new Pen(Theme.Colors.Border);
        var r = e.Item.ContentRectangle;
        if (e.Vertical) e.Graphics.DrawLine(pen, r.Width / 2, r.Top + 4, r.Width / 2, r.Bottom - 4);
        else e.Graphics.DrawLine(pen, r.Left + 4, r.Height / 2, r.Right - 4, r.Height / 2);
    }

    private static void RenderHighlight(ToolStripItemRenderEventArgs e, bool highlighted, bool accent = false)
    {
        if (!highlighted) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(2, 1, e.Item.Width - 4, e.Item.Height - 2);
        var color = accent ? Theme.Blend(Theme.Colors.Accent, Theme.Colors.Window, Theme.IsDark ? 0.6 : 0.8) : Theme.Colors.SurfaceHover;
        using var path = ModernButton.RoundedRect(r, 4);
        using var brush = new SolidBrush(color);
        g.FillPath(brush, path);
    }

    private sealed class Colors : ProfessionalColorTable
    {
        private static Palette P => Theme.Colors;
        public override Color ToolStripGradientBegin => P.Window;
        public override Color ToolStripGradientMiddle => P.Window;
        public override Color ToolStripGradientEnd => P.Window;
        public override Color ToolStripDropDownBackground => P.Surface;
        public override Color ImageMarginGradientBegin => P.Surface;
        public override Color ImageMarginGradientMiddle => P.Surface;
        public override Color ImageMarginGradientEnd => P.Surface;
        public override Color MenuBorder => P.Border;
        public override Color MenuItemBorder => Color.Transparent;
        public override Color StatusStripGradientBegin => P.Surface;
        public override Color StatusStripGradientEnd => P.Surface;
        public override Color SeparatorDark => P.Border;
        public override Color SeparatorLight => P.Border;
    }
}
