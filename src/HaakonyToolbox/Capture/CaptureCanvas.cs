using System.Drawing.Drawing2D;

namespace HaakonyToolbox.Capture;

/// <summary>Shows a <see cref="CaptureDocument"/> scaled to fit and turns mouse input into annotations.</summary>
internal sealed class CaptureCanvas : Control
{
    private const int ViewMargin = 24;

    private readonly CaptureDocument _doc;
    private Bitmap? _composite;   // document rendered at full size (without the annotation being moved/edited)
    private Bitmap? _view;        // _composite's crop scaled to the screen; null at 100%
    private float _scale = 1f;
    private PointF _origin;       // client position of the crop's top-left corner

    private AnnotationTool _tool = AnnotationTool.Arrow;
    private AnnotationTool _toolBeforeCrop = AnnotationTool.Arrow;
    private bool _dragging;
    private PointF _dragStart;
    private Annotation? _live;
    private RectangleF? _cropPreview;

    private Annotation? _selected;
    private Annotation? _excluded;   // left out of _composite while it's being moved or edited
    private bool _moving;
    private PointF _moveStart;
    private SizeF _moveDelta;

    private TextBox? _textBox;
    private PointF _textLocation;
    private TextAnnotation? _editingText;

    public CaptureCanvas(CaptureDocument doc)
    {
        _doc = doc;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        BackColor = Ui.Theme.IsDark ? Color.FromArgb(28, 28, 28) : Color.FromArgb(222, 222, 222); // around the image
        TabStop = true;
        Cursor = Cursors.Cross;
        _doc.Changed += (_, _) =>
        {
            if (_selected != null && !_doc.Contains(_selected)) _selected = null;
            RebuildComposite();
            StateChanged?.Invoke(this, EventArgs.Empty);
        };
        RebuildComposite();
    }

    /// <summary>Tool, selection or undo state changed: refresh the toolbar.</summary>
    public event EventHandler? StateChanged;

    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Color DrawColor { get; set; } = Palette.Default;

    /// <summary>Stroke width at 100% scaling; multiplied by the capture's scale.</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public float StrokePreset { get; set; } = Palette.Sizes[1].Width;

    private float Stroke => StrokePreset * _doc.Scale;

    public bool IsEditingText => _textBox != null;

    public bool HasSelection => _selected != null;

    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public AnnotationTool Tool
    {
        get => _tool;
        set
        {
            CommitText();
            CancelDrag();
            if (value == AnnotationTool.Crop && _tool != AnnotationTool.Crop) _toolBeforeCrop = _tool;
            if (value != AnnotationTool.Select) SetSelected(null);
            _tool = value;
            Cursor = value switch
            {
                AnnotationTool.Select => Cursors.Default,
                AnnotationTool.Text => Cursors.IBeam,
                _ => Cursors.Cross,
            };
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Applies the colour/size to the selected annotation, if any (as an undoable change).</summary>
    public void ApplyStyleToSelection()
    {
        if (_selected == null) return;
        var restyled = _selected with { Color = DrawColor, Size = Stroke };
        if (restyled == _selected) return;
        var old = _selected;
        _selected = restyled;
        _doc.Replace(old, restyled);
    }

    // ---- commands ----

    /// <summary>Esc: cancels typing, a drag, or the selection. False when there was nothing to cancel.</summary>
    public bool CancelCurrent()
    {
        if (_textBox != null)
        {
            CancelText();
            return true;
        }
        if (_dragging || _moving)
        {
            CancelDrag();
            return true;
        }
        if (_selected != null)
        {
            SetSelected(null);
            return true;
        }
        return false;
    }

    public void DeleteSelected()
    {
        if (_selected == null) return;
        var victim = _selected;
        _selected = null;
        _doc.Remove(victim);
    }

    public void Undo()
    {
        CommitText();
        CancelDrag();
        _doc.Undo();
    }

    public void Redo()
    {
        CommitText();
        CancelDrag();
        _doc.Redo();
    }

    /// <summary>Finishes any label being typed (so a copy/save includes it).</summary>
    public void CommitPending() => CommitText();

    // ---- layout ----

    private PointF ToImage(Point p)
    {
        var crop = _doc.Crop;
        return new PointF(crop.X + (p.X - _origin.X) / _scale, crop.Y + (p.Y - _origin.Y) / _scale);
    }

    private PointF ToClient(PointF p)
    {
        var crop = _doc.Crop;
        return new PointF(_origin.X + (p.X - crop.X) * _scale, _origin.Y + (p.Y - crop.Y) * _scale);
    }

    private RectangleF ToClient(RectangleF r)
    {
        var topLeft = ToClient(r.Location);
        return new RectangleF(topLeft, new SizeF(r.Width * _scale, r.Height * _scale));
    }

    private void RebuildComposite()
    {
        _composite?.Dispose();
        _composite = AnnotationRenderer.Compose(_doc.Image, _doc.Annotations.Where(a => !ReferenceEquals(a, _excluded)));
        UpdateLayout();
    }

    private void UpdateLayout()
    {
        if (_composite == null) return;
        var crop = _doc.Crop;
        float availableWidth = Math.Max(1, ClientSize.Width - 2 * ViewMargin);
        float availableHeight = Math.Max(1, ClientSize.Height - 2 * ViewMargin);
        _scale = Math.Clamp(Math.Min(availableWidth / crop.Width, availableHeight / crop.Height), 0.05f, 1f);

        int width = Math.Max(1, (int)Math.Round(crop.Width * _scale));
        int height = Math.Max(1, (int)Math.Round(crop.Height * _scale));
        _origin = new PointF((ClientSize.Width - width) / 2, (ClientSize.Height - height) / 2);

        _view?.Dispose();
        _view = null;
        if (_scale < 0.999f)
        {
            _view = new Bitmap(width, height);
            using var g = Graphics.FromImage(_view);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(_composite, new Rectangle(0, 0, width, height), crop, GraphicsUnit.Pixel);
        }
        Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        CommitText(); // the text box is positioned for the old layout
        UpdateLayout();
    }

    // ---- painting ----

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        if (_composite == null) return;

        var crop = _doc.Crop;
        var dest = new RectangleF(_origin.X, _origin.Y, crop.Width * _scale, crop.Height * _scale);
        using (var shadow = new SolidBrush(Color.FromArgb(70, 0, 0, 0)))
            g.FillRectangle(shadow, dest.X + 3, dest.Y + 3, dest.Width, dest.Height);

        if (_view != null)
        {
            g.DrawImage(_view, new Rectangle((int)dest.X, (int)dest.Y, _view.Width, _view.Height));
        }
        else
        {
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(_composite, Rectangle.Round(dest), crop, GraphicsUnit.Pixel);
        }

        // Live shapes are drawn in image coordinates so they look exactly like the final result.
        var state = g.Save();
        g.SetClip(dest);
        g.TranslateTransform(_origin.X, _origin.Y);
        g.ScaleTransform(_scale, _scale);
        g.TranslateTransform(-crop.X, -crop.Y);
        AnnotationRenderer.SetQuality(g);
        if (_moving && _excluded != null) AnnotationRenderer.Draw(g, _excluded.Offset(_moveDelta.Width, _moveDelta.Height));
        if (_live != null) AnnotationRenderer.Draw(g, _live);
        g.Restore(state);

        if (_selected != null && !_moving)
        {
            var bounds = RectangleF.Inflate(ToClient(_selected.Bounds), 4, 4);
            AnnotationRenderer.DrawFrame(g, bounds);
        }

        if (_cropPreview is { } crop2)
        {
            var keep = ToClient(crop2);
            using var shade = new SolidBrush(Color.FromArgb(140, 0, 0, 0));
            using var outside = new Region(dest);
            outside.Exclude(keep);
            g.FillRegion(shade, outside);
            AnnotationRenderer.DrawFrame(g, keep);
        }
    }

    // ---- mouse ----

    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus();
        if (_textBox != null)
        {
            CommitText(); // a click outside the label finishes it
            return;
        }
        if (e.Button == MouseButtons.Right)
        {
            CancelCurrent();
            return;
        }
        if (e.Button != MouseButtons.Left) return;

        var p = ToImage(e.Location);
        switch (_tool)
        {
            case AnnotationTool.Select:
                var hit = HitTest(p);
                SetSelected(hit);
                if (hit != null)
                {
                    _moving = true;
                    _moveStart = p;
                    _moveDelta = SizeF.Empty;
                    _excluded = hit;
                    RebuildComposite();
                }
                break;
            case AnnotationTool.Text:
                BeginText(p, null);
                break;
            case AnnotationTool.Step:
                _doc.Add(new StepAnnotation(DrawColor, Stroke, p, _doc.NextStepNumber));
                break;
            default:
                _dragging = true;
                _dragStart = p;
                _live = null;
                _cropPreview = null;
                Capture = true;
                break;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = ToImage(e.Location);
        if (_moving)
        {
            _moveDelta = new SizeF(p.X - _moveStart.X, p.Y - _moveStart.Y);
            Invalidate();
            return;
        }
        if (_dragging)
        {
            bool constrain = (ModifierKeys & Keys.Shift) != 0;
            if (_tool == AnnotationTool.Arrow)
            {
                var end = constrain ? Geometry.SnapAngle(_dragStart, p) : p;
                _live = new ArrowAnnotation(DrawColor, Stroke, _dragStart, end);
            }
            else
            {
                var corner = constrain ? Geometry.SquareCorner(_dragStart, p) : p;
                var rect = Geometry.FromPoints(_dragStart, corner);
                _live = _tool switch
                {
                    AnnotationTool.Rectangle => new RectangleAnnotation(DrawColor, Stroke, rect),
                    AnnotationTool.Highlight => new HighlightAnnotation(DrawColor, Stroke, rect),
                    AnnotationTool.Blur => new BlurAnnotation(DrawColor, Stroke, rect),
                    _ => null,
                };
                if (_tool == AnnotationTool.Crop) _cropPreview = rect;
            }
            Invalidate();
            return;
        }
        if (_tool == AnnotationTool.Select) Cursor = HitTest(p) != null ? Cursors.SizeAll : Cursors.Default;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (_moving)
        {
            _moving = false;
            var original = _excluded!;
            _excluded = null;
            if (Math.Abs(_moveDelta.Width) >= 0.5f || Math.Abs(_moveDelta.Height) >= 0.5f)
            {
                var moved = original.Offset(_moveDelta.Width, _moveDelta.Height);
                _selected = moved;
                _doc.Replace(original, moved);
            }
            else
            {
                RebuildComposite();
            }
            return;
        }
        if (!_dragging) return;
        _dragging = false;
        Capture = false;

        if (_tool == AnnotationTool.Crop)
        {
            var area = _cropPreview;
            _cropPreview = null;
            if (area is { } r && _doc.SetCrop(Rectangle.Round(r))) Tool = _toolBeforeCrop;
            Invalidate();
            return;
        }

        var shape = _live;
        _live = null;
        if (shape != null && IsBigEnough(shape)) _doc.Add(shape);
        else Invalidate();
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (_tool == AnnotationTool.Select && HitTest(ToImage(e.Location)) is TextAnnotation text)
            BeginText(text.Location, text);
    }

    private bool IsBigEnough(Annotation shape)
    {
        float min = 4f / _scale;
        return shape switch
        {
            ArrowAnnotation a => Geometry.DistanceToSegment(a.End, a.Start, a.Start) >= min,
            _ => shape.Bounds.Width >= min && shape.Bounds.Height >= min,
        };
    }

    private Annotation? HitTest(PointF p)
    {
        float tolerance = 4f / _scale;
        for (int i = _doc.Annotations.Count - 1; i >= 0; i--)
            if (_doc.Annotations[i].HitTest(p, tolerance)) return _doc.Annotations[i];
        return null;
    }

    private void SetSelected(Annotation? annotation)
    {
        if (ReferenceEquals(_selected, annotation)) return;
        _selected = annotation;
        Invalidate();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void CancelDrag()
    {
        bool rebuild = _moving;
        _dragging = false;
        _moving = false;
        _live = null;
        _cropPreview = null;
        Capture = false;
        if (rebuild)
        {
            _excluded = null;
            RebuildComposite();
        }
        Invalidate();
    }

    // ---- text labels ----

    private void BeginText(PointF location, TextAnnotation? existing)
    {
        _editingText = existing;
        _textLocation = location;
        var color = existing?.Color ?? DrawColor;
        float size = existing?.Size ?? Stroke;
        if (existing != null)
        {
            _excluded = existing;
            RebuildComposite();
        }

        var box = new TextBox
        {
            Multiline = true,
            AcceptsReturn = true,
            WordWrap = false,
            BorderStyle = BorderStyle.None,
            BackColor = color,
            ForeColor = Palette.ContrastText(color),
            Font = new Font("Segoe UI", Math.Max(6f, AnnotationRenderer.LabelFontPx(size) * _scale), FontStyle.Bold, GraphicsUnit.Pixel),
            Text = existing?.Text ?? "",
        };
        var client = ToClient(location);
        box.Location = Point.Round(client);
        box.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && !e.Shift)
            {
                e.SuppressKeyPress = true;
                CommitText();
            }
            else if (e.KeyCode == Keys.Escape)
            {
                e.SuppressKeyPress = true;
                CancelText();
            }
        };
        box.TextChanged += (_, _) => FitTextBox(box);
        box.LostFocus += (_, _) => BeginInvoke(CommitText);
        _textBox = box;
        FitTextBox(box);
        Controls.Add(box);
        box.Focus();
        box.SelectAll();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private static void FitTextBox(TextBox box)
    {
        var size = TextRenderer.MeasureText(box.Text + "W", box.Font, Size.Empty, TextFormatFlags.TextBoxControl);
        box.Size = new Size(Math.Max(size.Width + 8, 40), Math.Max(size.Height + 4, box.Font.Height + 4));
    }

    private void CommitText()
    {
        if (_textBox == null) return;
        var box = _textBox;
        _textBox = null;
        string text = box.Text.TrimEnd();
        Controls.Remove(box);
        box.Dispose();

        var editing = _editingText;
        _editingText = null;
        _excluded = null;
        if (editing != null)
        {
            if (text.Length == 0) _doc.Remove(editing);
            else if (text != editing.Text) _doc.Replace(editing, editing with { Text = text });
            else RebuildComposite();
        }
        else if (text.Length > 0)
        {
            _doc.Add(new TextAnnotation(DrawColor, Stroke, _textLocation, text));
        }
        Focus();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void CancelText()
    {
        if (_textBox == null) return;
        var box = _textBox;
        _textBox = null;
        Controls.Remove(box);
        box.Dispose();
        bool rebuild = _editingText != null;
        _editingText = null;
        _excluded = null;
        if (rebuild) RebuildComposite();
        Focus();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _composite?.Dispose();
            _view?.Dispose();
        }
        base.Dispose(disposing);
    }
}
