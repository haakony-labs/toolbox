using HaakonyToolbox.Capture;

namespace HaakonyToolbox.Tests;

public class GeometryTests
{
    [Fact]
    public void FromPoints_NormalisesAnyDragDirection()
    {
        var r = Geometry.FromPoints(new PointF(50, 40), new PointF(10, 90));
        Assert.Equal(RectangleF.FromLTRB(10, 40, 50, 90), r);
    }

    [Fact]
    public void FromPoints_PixelVersionIsInclusive()
    {
        var r = Geometry.FromPoints(new Point(5, 5), new Point(2, 9));
        Assert.Equal(Rectangle.FromLTRB(2, 5, 6, 10), r);
    }

    [Theory]
    [InlineData(100, 10, 100, 0)]   // almost horizontal -> horizontal
    [InlineData(100, 90, 70.71, 70.71)] // almost diagonal -> 45°
    [InlineData(5, 100, 0, 100)]    // almost vertical -> vertical
    public void SnapAngle_SnapsTo45Degrees(float x, float y, float expectedX, float expectedY)
    {
        var snapped = Geometry.SnapAngle(PointF.Empty, new PointF(x, y));
        float length = MathF.Sqrt(x * x + y * y);
        float scale = length / MathF.Sqrt(expectedX * expectedX + expectedY * expectedY);
        Assert.Equal(expectedX * scale, snapped.X, 1);
        Assert.Equal(expectedY * scale, snapped.Y, 1);
    }

    [Fact]
    public void SquareCorner_KeepsDirection()
    {
        Assert.Equal(new PointF(-30, 30), Geometry.SquareCorner(PointF.Empty, new PointF(-30, 10)));
        Assert.Equal(new PointF(20, -20), Geometry.SquareCorner(PointF.Empty, new PointF(5, -20)));
    }

    [Fact]
    public void DistanceToSegment()
    {
        var a = new PointF(0, 0);
        var b = new PointF(10, 0);
        Assert.Equal(5, Geometry.DistanceToSegment(new PointF(5, 5), a, b), 3);
        Assert.Equal(5, Geometry.DistanceToSegment(new PointF(13, 4), a, b), 3); // beyond the end
        Assert.Equal(3, Geometry.DistanceToSegment(new PointF(0, 3), a, a), 3);  // zero-length segment
    }

    [Fact]
    public void Arrow_HeadSitsAtTheEndAndShaftStopsInsideIt()
    {
        var geometry = ArrowGeometry.Compute(new PointF(0, 0), new PointF(200, 0), 5)!;
        Assert.Equal(new PointF(200, 0), geometry.Head[0]);
        Assert.InRange(geometry.ShaftEnd.X, 150, 199);
        Assert.Equal(0, geometry.ShaftEnd.Y, 3);
        // Wings are symmetric around the shaft.
        Assert.Equal(-geometry.Head[1].Y, geometry.Head[3].Y, 3);
    }

    [Fact]
    public void Arrow_ShortArrowsGetASmallerHead()
    {
        var geometry = ArrowGeometry.Compute(new PointF(0, 0), new PointF(20, 0), 8)!;
        Assert.True(geometry.ShaftEnd.X >= 20 - 20 * 0.6f, "head must not be longer than 60% of the arrow");
    }

    [Fact]
    public void Arrow_TooShortIsNull() =>
        Assert.Null(ArrowGeometry.Compute(new PointF(5, 5), new PointF(5.2f, 5.2f), 5));
}

public class AnnotationTests
{
    private static readonly Color Red = Color.Red;

    [Fact]
    public void Rectangle_OnlyTheOutlineIsHit()
    {
        var box = new RectangleAnnotation(Red, 4, new RectangleF(100, 100, 200, 100));
        Assert.True(box.HitTest(new PointF(100, 150), 2));   // on the left edge
        Assert.False(box.HitTest(new PointF(200, 150), 2));  // middle
        Assert.False(box.HitTest(new PointF(50, 50), 2));    // outside
    }

    [Fact]
    public void Arrow_HitAlongTheLine()
    {
        var arrow = new ArrowAnnotation(Red, 4, new PointF(0, 0), new PointF(100, 100));
        Assert.True(arrow.HitTest(new PointF(50, 52), 2));
        Assert.False(arrow.HitTest(new PointF(50, 80), 2));
    }

    [Fact]
    public void Offset_MovesEveryKind()
    {
        Annotation[] all =
        [
            new ArrowAnnotation(Red, 4, new PointF(0, 0), new PointF(10, 10)),
            new RectangleAnnotation(Red, 4, new RectangleF(0, 0, 10, 10)),
            new HighlightAnnotation(Red, 4, new RectangleF(0, 0, 10, 10)),
            new BlurAnnotation(Red, 4, new RectangleF(0, 0, 10, 10)),
            new StepAnnotation(Red, 4, new PointF(20, 20), 1),
            new TextAnnotation(Red, 4, new PointF(0, 0), "Hi"),
        ];
        foreach (var a in all)
        {
            var moved = a.Offset(5, 7);
            Assert.Equal(a.Bounds.X + 5, moved.Bounds.X, 3);
            Assert.Equal(a.Bounds.Y + 7, moved.Bounds.Y, 3);
            Assert.Equal(a.Bounds.Size, moved.Bounds.Size);
        }
    }

    [Fact]
    public void Text_BoundsGrowWithTheText()
    {
        var shortLabel = new TextAnnotation(Red, 5, PointF.Empty, "Hi");
        var longLabel = new TextAnnotation(Red, 5, PointF.Empty, "A much longer label");
        var twoLines = new TextAnnotation(Red, 5, PointF.Empty, "Hi\nthere");
        Assert.True(longLabel.Bounds.Width > shortLabel.Bounds.Width);
        Assert.True(twoLines.Bounds.Height > shortLabel.Bounds.Height);
    }

    [Fact]
    public void ContrastText_DarkOnLightColours()
    {
        Assert.Equal(Color.White.ToArgb(), Palette.ContrastText(Palette.Default).ToArgb());
        Assert.NotEqual(Color.White.ToArgb(), Palette.ContrastText(Color.FromArgb(253, 216, 53)).ToArgb()); // yellow
    }
}

public sealed class CaptureDocumentTests : IDisposable
{
    private readonly CaptureDocument _doc = new(new Bitmap(200, 100), 1f);

    public void Dispose() => _doc.Dispose();

    private static ArrowAnnotation Arrow(int n) => new(Color.Red, 4, new PointF(n, n), new PointF(n + 50, n + 20));

    [Fact]
    public void StartsUncroppedAndEmpty()
    {
        Assert.Equal(new Rectangle(0, 0, 200, 100), _doc.Crop);
        Assert.Empty(_doc.Annotations);
        Assert.False(_doc.CanUndo);
        Assert.False(_doc.CanRedo);
    }

    [Fact]
    public void UndoRedo_WalksBackAndForth()
    {
        var a = Arrow(1);
        var b = Arrow(2);
        _doc.Add(a);
        _doc.Add(b);

        _doc.Undo();
        Assert.Equal([a], _doc.Annotations);
        _doc.Undo();
        Assert.Empty(_doc.Annotations);
        Assert.False(_doc.CanUndo);

        _doc.Redo();
        _doc.Redo();
        Assert.Equal([a, b], _doc.Annotations);
        Assert.False(_doc.CanRedo);
    }

    [Fact]
    public void NewChangeAfterUndo_ClearsRedo()
    {
        _doc.Add(Arrow(1));
        _doc.Undo();
        _doc.Add(Arrow(2));
        Assert.False(_doc.CanRedo);
    }

    [Fact]
    public void ReplaceAndRemove_AreUndoable()
    {
        var a = Arrow(1);
        _doc.Add(a);
        var moved = a.Offset(10, 0);
        _doc.Replace(a, moved);
        Assert.Same(moved, _doc.Annotations[0]);

        _doc.Remove(moved);
        Assert.Empty(_doc.Annotations);

        _doc.Undo();
        _doc.Undo();
        Assert.Same(a, _doc.Annotations[0]);
    }

    [Fact]
    public void Replace_TargetsTheExactInstance()
    {
        var a = Arrow(1);
        var twin = a with { };          // equal by value, different object
        _doc.Add(a);
        _doc.Add(twin);
        var moved = twin.Offset(5, 5);
        _doc.Replace(twin, moved);
        Assert.Same(a, _doc.Annotations[0]);
        Assert.Same(moved, _doc.Annotations[1]);
    }

    [Fact]
    public void StepNumbers_FollowTheHighestStillPresent()
    {
        Assert.Equal(1, _doc.NextStepNumber);
        _doc.Add(new StepAnnotation(Color.Red, 4, new PointF(10, 10), _doc.NextStepNumber));
        _doc.Add(new StepAnnotation(Color.Red, 4, new PointF(30, 10), _doc.NextStepNumber));
        Assert.Equal(3, _doc.NextStepNumber);
        _doc.Undo();
        Assert.Equal(2, _doc.NextStepNumber);
    }

    [Fact]
    public void Crop_IsClampedAndUndoable()
    {
        Assert.True(_doc.SetCrop(new Rectangle(150, 50, 100, 100)));
        Assert.Equal(new Rectangle(150, 50, 50, 50), _doc.Crop);
        _doc.Undo();
        Assert.Equal(new Rectangle(0, 0, 200, 100), _doc.Crop);
    }

    [Fact]
    public void Crop_TinyOrOutsideIsIgnored()
    {
        Assert.False(_doc.SetCrop(new Rectangle(10, 10, 2, 2)));
        Assert.False(_doc.SetCrop(new Rectangle(500, 500, 50, 50)));
        Assert.False(_doc.CanUndo);
    }

    [Fact]
    public void Render_IsCroppedAndShowsAnnotations()
    {
        using (var g = Graphics.FromImage(_doc.Image)) g.Clear(Color.White);
        _doc.Add(new RectangleAnnotation(Color.FromArgb(229, 57, 53), 6, new RectangleF(20, 20, 60, 40)));
        _doc.SetCrop(new Rectangle(10, 10, 100, 60));

        using var result = _doc.Render();

        Assert.Equal(new Size(100, 60), result.Size);
        var edge = result.GetPixel(10, 30);          // the box's left edge (image x=20) at crop offset 10
        Assert.True(edge.R > 180 && edge.G < 120, $"expected red outline, got {edge}");
        Assert.Equal(Color.White.ToArgb(), result.GetPixel(40, 30).ToArgb()); // inside the box: untouched
    }

    [Fact]
    public void Render_BlurReplacesDetailWithBlocks()
    {
        using (var g = Graphics.FromImage(_doc.Image))
        {
            g.Clear(Color.White);
            for (int x = 0; x < 200; x += 2) g.DrawLine(Pens.Black, x, 0, x, 100); // fine stripes
        }
        _doc.Add(new BlurAnnotation(Color.Red, 5, new RectangleF(0, 0, 100, 100)));

        using var result = _doc.Render();

        // Neighbouring pixels inside a block are identical; the stripes outside still alternate.
        Assert.Equal(result.GetPixel(20, 20).ToArgb(), result.GetPixel(21, 20).ToArgb());
        Assert.NotEqual(result.GetPixel(150, 20).ToArgb(), result.GetPixel(151, 20).ToArgb());
    }
}

public sealed class CaptureFilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "HaakonyToolboxCapture-" + Guid.NewGuid().ToString("N"));

    public CaptureFilesTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void FileName_IsTimestamped()
    {
        Assert.Equal("Screenshot 2026-11-30 14.05.09.png", CaptureFiles.FileName(new DateTime(2026, 11, 30, 14, 5, 9)));
    }

    [Fact]
    public void UniquePath_AddsANumberOnClash()
    {
        var time = new DateTime(2026, 11, 30, 14, 5, 9);
        string first = CaptureFiles.UniquePath(_dir, time);
        File.WriteAllText(first, "");
        string second = CaptureFiles.UniquePath(_dir, time);
        File.WriteAllText(second, "");
        string third = CaptureFiles.UniquePath(_dir, time);

        Assert.EndsWith("Screenshot 2026-11-30 14.05.09.png", first);
        Assert.EndsWith("Screenshot 2026-11-30 14.05.09 (2).png", second);
        Assert.EndsWith("Screenshot 2026-11-30 14.05.09 (3).png", third);
    }

    [Fact]
    public void ResolveFolder_EmptyMeansDefault_AndExpandsVariables()
    {
        Assert.Equal(CaptureFiles.DefaultFolder, CaptureFiles.ResolveFolder(""));
        Assert.Equal(CaptureFiles.DefaultFolder, CaptureFiles.ResolveFolder("   "));
        Assert.Equal(Path.Combine(Environment.GetEnvironmentVariable("TEMP")!, "Shots"), CaptureFiles.ResolveFolder(@"%TEMP%\Shots"));
    }
}
