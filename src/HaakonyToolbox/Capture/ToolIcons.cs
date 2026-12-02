using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace HaakonyToolbox.Capture;

/// <summary>Toolbar icons drawn in code, so they're crisp at any display scaling.</summary>
internal static class ToolIcons
{
    private static Color Ink => Ui.Theme.Colors.Text; // readable on the light and the dark toolbar

    public static Bitmap For(AnnotationTool tool, int size) => Draw(size, (g, s) =>
    {
        float u = s / 20f;
        using var pen = new Pen(Ink, 1.8f * u) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var ink = new SolidBrush(Ink);
        switch (tool)
        {
            case AnnotationTool.Select:
                g.FillPolygon(ink, Scale(u, (5, 2), (5, 17), (9, 13.5f), (12, 19), (14.5f, 18), (11.5f, 12.5f), (16.5f, 12.5f)));
                break;
            case AnnotationTool.Arrow:
                var arrow = ArrowGeometry.Compute(new PointF(3 * u, 17 * u), new PointF(17 * u, 3 * u), 1.8f * u)!;
                using (var shaft = new Pen(Palette.Default, 2.2f * u) { StartCap = LineCap.Round })
                    g.DrawLine(shaft, arrow.Start, arrow.ShaftEnd);
                using (var head = new SolidBrush(Palette.Default)) g.FillPolygon(head, arrow.Head);
                break;
            case AnnotationTool.Rectangle:
                using (var path = AnnotationRenderer.RoundedRectangle(new RectangleF(3 * u, 5 * u, 14 * u, 10 * u), 2 * u))
                using (var red = new Pen(Palette.Default, 2f * u))
                    g.DrawPath(red, path);
                break;
            case AnnotationTool.Text:
                using (var font = new Font("Segoe UI", 15 * u, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var centered = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString("T", font, ink, new RectangleF(0, 0, s, s), centered);
                break;
            case AnnotationTool.Step:
                using (var fill = new SolidBrush(Palette.Default)) g.FillEllipse(fill, 2.5f * u, 2.5f * u, 15 * u, 15 * u);
                using (var font = new Font("Segoe UI", 10 * u, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var centered = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString("1", font, Brushes.White, new RectangleF(2.5f * u, 3 * u, 15 * u, 15 * u), centered);
                break;
            case AnnotationTool.Highlight:
                using (var marker = new SolidBrush(Color.FromArgb(160, Palette.Colors[2].Color)))
                    g.FillRectangle(marker, 2 * u, 7 * u, 16 * u, 7 * u);
                g.DrawLine(pen, 4 * u, 10.5f * u, 16 * u, 10.5f * u);
                break;
            case AnnotationTool.Blur:
                for (int y = 0; y < 4; y++)
                for (int x = 0; x < 4; x++)
                {
                    int shade = 90 + ((x * 37 + y * 53) % 4) * 40;
                    using var cell = new SolidBrush(Color.FromArgb(shade, shade, shade));
                    g.FillRectangle(cell, (2 + x * 4) * u, (2 + y * 4) * u, 4 * u, 4 * u);
                }
                break;
            case AnnotationTool.Crop:
                g.DrawLines(pen, Scale(u, (6, 2), (6, 14), (18, 14)));
                g.DrawLines(pen, Scale(u, (2, 6), (14, 6), (14, 18)));
                break;
        }
    });

    public static Bitmap Undo(int size) => CurvedArrow(size, mirrored: false);
    public static Bitmap Redo(int size) => CurvedArrow(size, mirrored: true);

    public static Bitmap Copy(int size) => Draw(size, (g, s) =>
    {
        float u = s / 20f;
        using var pen = new Pen(Ink, 1.6f * u) { LineJoin = LineJoin.Round };
        using (var back = AnnotationRenderer.RoundedRectangle(new RectangleF(7 * u, 2.5f * u, 10 * u, 12 * u), 1.5f * u))
            g.DrawPath(pen, back);
        using var front = AnnotationRenderer.RoundedRectangle(new RectangleF(3 * u, 5.5f * u, 10 * u, 12 * u), 1.5f * u);
        g.FillPath(Brushes.White, front);
        g.DrawPath(pen, front);
    });

    public static Bitmap Save(int size) => Draw(size, (g, s) =>
    {
        float u = s / 20f;
        using var pen = new Pen(Ink, 1.6f * u) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLine(pen, 10 * u, 3 * u, 10 * u, 12.5f * u);
        g.DrawLines(pen, Scale(u, (6, 9), (10, 13), (14, 9)));
        g.DrawLines(pen, Scale(u, (3.5f, 13), (3.5f, 17), (16.5f, 17), (16.5f, 13)));
    });

    public static Bitmap Swatch(Color color, int size) => Draw(size, (g, s) =>
    {
        float u = s / 20f;
        var circle = new RectangleF(3 * u, 3 * u, 14 * u, 14 * u);
        using var fill = new SolidBrush(color);
        g.FillEllipse(fill, circle);
        using var outline = new Pen(Color.FromArgb(120, 0, 0, 0), 1f * u);
        g.DrawEllipse(outline, circle);
    });

    public static Bitmap StrokeSample(float width, int size) => Draw(size, (g, s) =>
    {
        float u = s / 20f;
        using var pen = new Pen(Ink, Math.Max(1f, width * 0.75f * u)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(pen, 3 * u, 10 * u, 17 * u, 10 * u);
    });

    private static Bitmap CurvedArrow(int size, bool mirrored) => Draw(size, (g, s) =>
    {
        float u = s / 20f;
        if (mirrored)
        {
            g.TranslateTransform(s, 0);
            g.ScaleTransform(-1, 1);
        }
        using var pen = new Pen(Ink, 1.8f * u) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawArc(pen, 4 * u, 5 * u, 13 * u, 11 * u, 200, 250);
        g.DrawLines(pen, Scale(u, (3, 4.5f), (4, 9.5f), (9, 8.5f)));
    });

    private static PointF[] Scale(float u, params (float X, float Y)[] points) =>
        points.Select(p => new PointF(p.X * u, p.Y * u)).ToArray();

    private static Bitmap Draw(int size, Action<Graphics, int> draw)
    {
        var bitmap = new Bitmap(size, size);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        draw(g, size);
        return bitmap;
    }
}
