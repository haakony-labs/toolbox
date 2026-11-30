namespace HaakonyToolbox.Capture;

internal enum AnnotationTool
{
    Select,
    Arrow,
    Rectangle,
    Text,
    Step,
    Highlight,
    Blur,
    Crop,
}

/// <summary>
/// One mark on a screenshot, in image pixel coordinates. Immutable, so undo can keep cheap snapshots.
/// <see cref="Size"/> is the stroke width in image pixels; text and step sizes are derived from it.
/// </summary>
internal abstract record Annotation(Color Color, float Size)
{
    public abstract RectangleF Bounds { get; }

    public abstract Annotation Offset(float dx, float dy);

    public virtual bool HitTest(PointF p, float tolerance) =>
        RectangleF.Inflate(Bounds, tolerance, tolerance).Contains(p);
}

internal sealed record ArrowAnnotation(Color Color, float Size, PointF Start, PointF End) : Annotation(Color, Size)
{
    public override RectangleF Bounds
    {
        get
        {
            float pad = ArrowGeometry.HeadHalfWidth(Size) + Size;
            return RectangleF.Inflate(Geometry.FromPoints(Start, End), pad, pad);
        }
    }

    public override Annotation Offset(float dx, float dy) => this with { Start = Start.Offset(dx, dy), End = End.Offset(dx, dy) };

    public override bool HitTest(PointF p, float tolerance) =>
        Geometry.DistanceToSegment(p, Start, End) <= tolerance + Size;
}

internal sealed record RectangleAnnotation(Color Color, float Size, RectangleF Rect) : Annotation(Color, Size)
{
    public override RectangleF Bounds => Rect;

    public override Annotation Offset(float dx, float dy) => this with { Rect = Rect with { X = Rect.X + dx, Y = Rect.Y + dy } };

    /// <summary>Only the outline is clickable, so marks inside the box can still be selected.</summary>
    public override bool HitTest(PointF p, float tolerance)
    {
        float band = tolerance + Size / 2;
        var outer = RectangleF.Inflate(Rect, band, band);
        var inner = RectangleF.Inflate(Rect, -band, -band);
        return outer.Contains(p) && (inner.Width <= 0 || inner.Height <= 0 || !inner.Contains(p));
    }
}

internal sealed record HighlightAnnotation(Color Color, float Size, RectangleF Rect) : Annotation(Color, Size)
{
    public override RectangleF Bounds => Rect;

    public override Annotation Offset(float dx, float dy) => this with { Rect = Rect with { X = Rect.X + dx, Y = Rect.Y + dy } };
}

internal sealed record BlurAnnotation(Color Color, float Size, RectangleF Rect) : Annotation(Color, Size)
{
    public override RectangleF Bounds => Rect;

    public override Annotation Offset(float dx, float dy) => this with { Rect = Rect with { X = Rect.X + dx, Y = Rect.Y + dy } };
}

internal sealed record TextAnnotation(Color Color, float Size, PointF Location, string Text) : Annotation(Color, Size)
{
    public override RectangleF Bounds => new(Location, AnnotationRenderer.MeasureLabel(Text, Size));

    public override Annotation Offset(float dx, float dy) => this with { Location = Location.Offset(dx, dy) };
}

internal sealed record StepAnnotation(Color Color, float Size, PointF Center, int Number) : Annotation(Color, Size)
{
    public override RectangleF Bounds
    {
        get
        {
            float r = AnnotationRenderer.StepRadius(Size);
            return new RectangleF(Center.X - r, Center.Y - r, 2 * r, 2 * r);
        }
    }

    public override Annotation Offset(float dx, float dy) => this with { Center = Center.Offset(dx, dy) };
}

internal static class Palette
{
    public static readonly (string Name, Color Color)[] Colors =
    [
        ("Red", Color.FromArgb(229, 57, 53)),
        ("Orange", Color.FromArgb(251, 140, 0)),
        ("Yellow", Color.FromArgb(253, 216, 53)),
        ("Green", Color.FromArgb(67, 160, 71)),
        ("Blue", Color.FromArgb(30, 136, 229)),
        ("Purple", Color.FromArgb(142, 36, 170)),
        ("Black", Color.FromArgb(33, 33, 33)),
        ("White", Color.FromArgb(255, 255, 255)),
    ];

    public static Color Default => Colors[0].Color;

    /// <summary>Stroke widths at 100% display scaling; multiplied by the captured monitor's scale.</summary>
    public static readonly (string Name, float Width)[] Sizes =
    [
        ("Thin", 3f),
        ("Medium", 5f),
        ("Thick", 8f),
    ];

    /// <summary>Text colour that reads on top of <paramref name="background"/>.</summary>
    public static Color ContrastText(Color background) =>
        0.299 * background.R + 0.587 * background.G + 0.114 * background.B > 170
            ? Color.FromArgb(32, 32, 32)
            : Color.White;
}
