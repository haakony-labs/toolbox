using System.Collections.Immutable;
using System.Drawing.Imaging;

namespace HaakonyToolbox.Capture;

/// <summary>A screenshot plus its annotations and crop, with undo/redo.</summary>
internal sealed class CaptureDocument : IDisposable
{
    private sealed record State(ImmutableList<Annotation> Annotations, Rectangle Crop);

    private readonly Stack<State> _undo = new();
    private readonly Stack<State> _redo = new();
    private State _state;

    public CaptureDocument(Bitmap image, float scale)
    {
        Image = image;
        Scale = scale;
        _state = new State([], new Rectangle(Point.Empty, image.Size));
    }

    public event EventHandler? Changed;

    public Bitmap Image { get; }

    /// <summary>Display scaling of the monitor it was captured on (1.0 = 100%). Stroke sizes are multiplied by it.</summary>
    public float Scale { get; }

    public IReadOnlyList<Annotation> Annotations => _state.Annotations;

    /// <summary>The part of <see cref="Image"/> that is kept, in image coordinates.</summary>
    public Rectangle Crop => _state.Crop;

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    public int NextStepNumber =>
        _state.Annotations.OfType<StepAnnotation>().Select(s => s.Number).DefaultIfEmpty(0).Max() + 1;

    public void Add(Annotation annotation) => Apply(_state with { Annotations = _state.Annotations.Add(annotation) });

    public void Replace(Annotation existing, Annotation replacement)
    {
        int index = IndexOf(existing);
        if (index >= 0) Apply(_state with { Annotations = _state.Annotations.SetItem(index, replacement) });
    }

    public void Remove(Annotation annotation)
    {
        int index = IndexOf(annotation);
        if (index >= 0) Apply(_state with { Annotations = _state.Annotations.RemoveAt(index) });
    }

    public bool Contains(Annotation annotation) => IndexOf(annotation) >= 0;

    /// <summary>Crops to <paramref name="area"/> (clamped to the image). Ignored if the result is too small to be useful.</summary>
    public bool SetCrop(Rectangle area)
    {
        var clamped = Rectangle.Intersect(area, new Rectangle(Point.Empty, Image.Size));
        if (clamped.Width < 4 || clamped.Height < 4 || clamped == _state.Crop) return false;
        Apply(_state with { Crop = clamped });
        return true;
    }

    public void Undo()
    {
        if (_undo.Count == 0) return;
        _redo.Push(_state);
        _state = _undo.Pop();
        OnChanged();
    }

    public void Redo()
    {
        if (_redo.Count == 0) return;
        _undo.Push(_state);
        _state = _redo.Pop();
        OnChanged();
    }

    /// <summary>The final picture: annotations applied, cropped.</summary>
    public Bitmap Render()
    {
        using var full = AnnotationRenderer.Compose(Image, _state.Annotations);
        return full.Clone(_state.Crop, PixelFormat.Format32bppArgb);
    }

    private int IndexOf(Annotation annotation)
    {
        for (int i = 0; i < _state.Annotations.Count; i++)
            if (ReferenceEquals(_state.Annotations[i], annotation)) return i;
        return -1;
    }

    private void Apply(State next)
    {
        _undo.Push(_state);
        _redo.Clear();
        _state = next;
        OnChanged();
    }

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);

    public void Dispose() => Image.Dispose();
}
