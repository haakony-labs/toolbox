namespace HaakonyToolbox.Capture;

internal static class Geometry
{
    public static RectangleF FromPoints(PointF a, PointF b) =>
        RectangleF.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));

    /// <summary>Pixel rectangle covering both points, inclusive.</summary>
    public static Rectangle FromPoints(Point a, Point b) =>
        Rectangle.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X) + 1, Math.Max(a.Y, b.Y) + 1);

    public static PointF Offset(this PointF p, float dx, float dy) => new(p.X + dx, p.Y + dy);

    /// <summary>Moves <paramref name="end"/> so the line from <paramref name="start"/> snaps to the nearest multiple of <paramref name="stepDegrees"/>.</summary>
    public static PointF SnapAngle(PointF start, PointF end, float stepDegrees = 45f)
    {
        float dx = end.X - start.X, dy = end.Y - start.Y;
        float length = MathF.Sqrt(dx * dx + dy * dy);
        if (length < 0.001f) return end;
        float step = stepDegrees * MathF.PI / 180f;
        float angle = MathF.Round(MathF.Atan2(dy, dx) / step) * step;
        return new PointF(start.X + MathF.Cos(angle) * length, start.Y + MathF.Sin(angle) * length);
    }

    /// <summary>Moves <paramref name="end"/> so the rectangle it spans with <paramref name="start"/> is a square.</summary>
    public static PointF SquareCorner(PointF start, PointF end)
    {
        float dx = end.X - start.X, dy = end.Y - start.Y;
        float side = Math.Max(Math.Abs(dx), Math.Abs(dy));
        return new PointF(start.X + (dx < 0 ? -side : side), start.Y + (dy < 0 ? -side : side));
    }

    public static float DistanceToSegment(PointF p, PointF a, PointF b)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y;
        float lengthSquared = dx * dx + dy * dy;
        float t = lengthSquared < 0.0001f ? 0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lengthSquared, 0, 1);
        float cx = a.X + t * dx - p.X, cy = a.Y + t * dy - p.Y;
        return MathF.Sqrt(cx * cx + cy * cy);
    }
}

/// <summary>Shape of an arrow: a shaft ending in a swept-back head.</summary>
internal sealed record ArrowGeometry(PointF Start, PointF ShaftEnd, PointF[] Head)
{
    public static float HeadLength(float width) => 4f * width + 8f;
    public static float HeadHalfWidth(float width) => 2.2f * width + 5f;

    public static ArrowGeometry? Compute(PointF start, PointF end, float width)
    {
        float dx = end.X - start.X, dy = end.Y - start.Y;
        float length = MathF.Sqrt(dx * dx + dy * dy);
        if (length < 1f) return null;

        float ux = dx / length, uy = dy / length; // along the arrow
        float nx = -uy, ny = ux;                  // across it
        float headLength = HeadLength(width), halfWidth = HeadHalfWidth(width);
        float limit = length * 0.6f;              // short arrows get a proportionally smaller head
        if (headLength > limit)
        {
            float k = limit / headLength;
            headLength *= k;
            halfWidth *= k;
        }

        var back = new PointF(end.X - ux * headLength, end.Y - uy * headLength);
        var notch = new PointF(end.X - ux * headLength * 0.78f, end.Y - uy * headLength * 0.78f);
        PointF[] head =
        [
            end,
            new PointF(back.X + nx * halfWidth, back.Y + ny * halfWidth),
            notch,
            new PointF(back.X - nx * halfWidth, back.Y - ny * halfWidth),
        ];
        return new ArrowGeometry(start, notch, head);
    }
}
