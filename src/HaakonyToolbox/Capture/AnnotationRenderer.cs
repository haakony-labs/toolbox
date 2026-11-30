using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace HaakonyToolbox.Capture;

/// <summary>Draws annotations. Every shape gets a soft drop shadow so it stands out on any background.</summary>
internal static class AnnotationRenderer
{
    private const string FontFamilyName = "Segoe UI";
    private static readonly Color ShadowColor = Color.FromArgb(80, 0, 0, 0);
    private static readonly StringFormat Typographic = CreateTypographic();
    private static readonly Bitmap MeasureBitmap = new(1, 1);

    public static float LabelFontPx(float size) => 10f + size * 2.6f;
    public static float StepRadius(float size) => 10f + size * 1.6f;
    public static float BlurBlock(float size) => Math.Max(8f, size * 2.4f);
    private static float ShadowOffset(float size) => Math.Max(1f, size * 0.35f);

    public static void SetQuality(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
    }

    /// <summary>The image with all annotations applied, in order (a blur also hides marks drawn before it).</summary>
    public static Bitmap Compose(Bitmap image, IEnumerable<Annotation> annotations)
    {
        var full = new Rectangle(0, 0, image.Width, image.Height);
        var result = new Bitmap(image.Width, image.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(result);
        g.CompositingMode = CompositingMode.SourceCopy;
        g.DrawImage(image, full, full, GraphicsUnit.Pixel);
        g.CompositingMode = CompositingMode.SourceOver;
        SetQuality(g);

        foreach (var annotation in annotations)
        {
            if (annotation is BlurAnnotation blur) Pixelate(result, g, blur);
            else Draw(g, annotation);
        }
        return result;
    }

    /// <summary>Draws one annotation. A blur is drawn as a dashed frame here (used while dragging);
    /// <see cref="Compose"/> applies the real pixelation.</summary>
    public static void Draw(Graphics g, Annotation annotation)
    {
        switch (annotation)
        {
            case ArrowAnnotation arrow:
                DrawArrow(g, arrow);
                break;
            case RectangleAnnotation rectangle:
                DrawRectangle(g, rectangle);
                break;
            case HighlightAnnotation highlight:
                using (var brush = new SolidBrush(Color.FromArgb(96, highlight.Color)))
                    g.FillRectangle(brush, highlight.Rect);
                break;
            case TextAnnotation text:
                DrawLabel(g, text);
                break;
            case StepAnnotation step:
                DrawStep(g, step);
                break;
            case BlurAnnotation blur:
                DrawFrame(g, blur.Rect);
                break;
        }
    }

    /// <summary>1-device-pixel dashed frame, whatever the current transform.</summary>
    public static void DrawFrame(Graphics g, RectangleF rect)
    {
        using var white = new Pen(Color.White, 0);
        using var black = new Pen(Color.Black, 0) { DashStyle = DashStyle.Dash };
        g.DrawRectangle(white, rect.X, rect.Y, rect.Width, rect.Height);
        g.DrawRectangle(black, rect.X, rect.Y, rect.Width, rect.Height);
    }

    public static SizeF MeasureLabel(string text, float size)
    {
        using var font = LabelFont(size);
        using var g = Graphics.FromImage(MeasureBitmap);
        var (box, _) = LabelLayout(g, text, font, PointF.Empty);
        return box.Size;
    }

    public static Font LabelFont(float size) => new(FontFamilyName, LabelFontPx(size), FontStyle.Bold, GraphicsUnit.Pixel);

    // ---- shapes ----

    private static void DrawArrow(Graphics g, ArrowAnnotation arrow)
    {
        var geometry = ArrowGeometry.Compute(arrow.Start, arrow.End, arrow.Size);
        if (geometry == null) return;

        WithShadow(g, arrow.Size, color => FillArrow(g, geometry, color, arrow.Size));
        FillArrow(g, geometry, arrow.Color, arrow.Size);
    }

    private static void FillArrow(Graphics g, ArrowGeometry geometry, Color color, float width)
    {
        using var pen = new Pen(color, width) { StartCap = LineCap.Round, EndCap = LineCap.Flat, LineJoin = LineJoin.Round };
        g.DrawLine(pen, geometry.Start, geometry.ShaftEnd);
        using var brush = new SolidBrush(color);
        g.FillPolygon(brush, geometry.Head);
    }

    private static void DrawRectangle(Graphics g, RectangleAnnotation rectangle)
    {
        using var path = RoundedRectangle(rectangle.Rect, Math.Max(2f, rectangle.Size * 1.2f));
        WithShadow(g, rectangle.Size, color =>
        {
            using var shadowPen = new Pen(color, rectangle.Size) { LineJoin = LineJoin.Round };
            g.DrawPath(shadowPen, path);
        });
        using var pen = new Pen(rectangle.Color, rectangle.Size) { LineJoin = LineJoin.Round };
        g.DrawPath(pen, path);
    }

    private static void DrawLabel(Graphics g, TextAnnotation text)
    {
        using var font = LabelFont(text.Size);
        var (box, textOrigin) = LabelLayout(g, text.Text, font, text.Location);
        using var path = RoundedRectangle(box, font.Size * 0.3f);

        WithShadow(g, text.Size, color =>
        {
            using var shadowBrush = new SolidBrush(color);
            g.FillPath(shadowBrush, path);
        });
        using (var background = new SolidBrush(text.Color)) g.FillPath(background, path);
        using var foreground = new SolidBrush(Palette.ContrastText(text.Color));
        g.DrawString(text.Text, font, foreground, textOrigin, Typographic);
    }

    private static (RectangleF Box, PointF TextOrigin) LabelLayout(Graphics g, string text, Font font, PointF location)
    {
        var textSize = g.MeasureString(text.Length == 0 ? " " : text, font, PointF.Empty, Typographic);
        float padX = font.Size * 0.45f, padY = font.Size * 0.25f;
        var box = new RectangleF(location.X, location.Y, textSize.Width + 2 * padX, textSize.Height + 2 * padY);
        return (box, new PointF(location.X + padX, location.Y + padY));
    }

    private static void DrawStep(Graphics g, StepAnnotation step)
    {
        float r = StepRadius(step.Size);
        var circle = new RectangleF(step.Center.X - r, step.Center.Y - r, 2 * r, 2 * r);

        WithShadow(g, step.Size, color =>
        {
            using var shadowBrush = new SolidBrush(color);
            g.FillEllipse(shadowBrush, circle);
        });
        using (var fill = new SolidBrush(step.Color)) g.FillEllipse(fill, circle);

        float ring = Math.Max(1.5f, r * 0.12f);
        using (var ringPen = new Pen(Color.White, ring))
            g.DrawEllipse(ringPen, RectangleF.Inflate(circle, -ring / 2, -ring / 2));

        string number = step.Number.ToString();
        float fontPx = number.Length > 1 ? r * 0.85f : r * 1.05f;
        using var font = new Font(FontFamilyName, fontPx, FontStyle.Bold, GraphicsUnit.Pixel);
        using var textBrush = new SolidBrush(Palette.ContrastText(step.Color));
        using var centered = new StringFormat(Typographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(number, font, textBrush, circle, centered);
    }

    private static void WithShadow(Graphics g, float size, Action<Color> draw)
    {
        float offset = ShadowOffset(size);
        var state = g.Save();
        g.TranslateTransform(offset, offset);
        draw(ShadowColor);
        g.Restore(state);
    }

    private static void Pixelate(Bitmap target, Graphics g, BlurAnnotation blur)
    {
        var rect = Rectangle.Intersect(Rectangle.Round(blur.Rect), new Rectangle(Point.Empty, target.Size));
        if (rect.Width < 1 || rect.Height < 1) return;

        g.Flush(FlushIntention.Sync);
        int block = (int)BlurBlock(blur.Size);
        int w = Math.Max(1, (int)Math.Ceiling(rect.Width / (double)block));
        int h = Math.Max(1, (int)Math.Ceiling(rect.Height / (double)block));

        using var region = target.Clone(rect, PixelFormat.Format32bppArgb);
        using var small = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var gs = Graphics.FromImage(small))
        {
            gs.InterpolationMode = InterpolationMode.HighQualityBilinear; // averages each block
            gs.PixelOffsetMode = PixelOffsetMode.Half;
            gs.DrawImage(region, new Rectangle(0, 0, w, h), 0, 0, rect.Width, rect.Height, GraphicsUnit.Pixel);
        }

        var state = g.Save();
        g.SetClip(rect);
        g.SmoothingMode = SmoothingMode.None;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.CompositingMode = CompositingMode.SourceCopy;
        g.DrawImage(small, new Rectangle(rect.X, rect.Y, w * block, h * block), 0, 0, w, h, GraphicsUnit.Pixel);
        g.Restore(state);
    }

    public static GraphicsPath RoundedRectangle(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        radius = Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2);
        if (radius < 0.5f)
        {
            path.AddRectangle(rect);
            return path;
        }
        float d = radius * 2;
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static StringFormat CreateTypographic()
    {
        var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        return format;
    }
}
