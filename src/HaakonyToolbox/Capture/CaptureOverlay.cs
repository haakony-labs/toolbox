using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace HaakonyToolbox.Capture;

/// <summary>
/// Full-screen overlay over a frozen screenshot of all monitors. Drag to select a region, click to take
/// the window under the pointer, Enter for the whole monitor, Esc or right-click to cancel.
/// </summary>
internal sealed class CaptureOverlay : Form
{
    private const int WM_DPICHANGED = 0x02E0;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int DragThreshold = 4;
    private const int MagnifierSource = 17;   // pixels shown in the loupe (odd, so there's a centre pixel)
    private const int MagnifierZoom = 8;

    private static readonly Color Accent = Color.FromArgb(0, 120, 215);

    private readonly Bitmap _screen;
    private readonly Bitmap _dimmed;
    private readonly Rectangle _virtual;
    private readonly List<Rectangle> _windows;     // client coordinates, topmost first
    private readonly List<Rectangle> _monitors;    // client coordinates
    private readonly Font _font;

    private Point _cursor = new(-1000, -1000);
    private Point _downAt;
    private bool _mouseDown;
    private bool _dragging;
    private Rectangle _selection;
    private Rectangle? _hover;
    private Rectangle _lastDirty;
    private bool _finished;

    /// <summary>Raised with the cropped image and its screen rectangle. The overlay closes right after.</summary>
    public event Action<Bitmap, Rectangle>? Captured;

    private readonly string? _purpose;

    /// <param name="purpose">Shown before the help text, e.g. "Screen recording" when picking an area to record.</param>
    public CaptureOverlay(Bitmap screen, Rectangle virtualBounds, IEnumerable<Rectangle> windows, string? purpose = null)
    {
        _purpose = purpose;
        _screen = screen;
        _virtual = virtualBounds;
        _windows = windows
            .Select(w => Rectangle.Intersect(ToClient(w), new Rectangle(Point.Empty, virtualBounds.Size)))
            .Where(w => w.Width > 0 && w.Height > 0)
            .ToList();
        _monitors = Screen.AllScreens.Select(s => ToClient(s.Bounds)).ToList();
        _dimmed = CreateDimmed(screen);
        _font = new Font("Segoe UI", 13f, FontStyle.Regular, GraphicsUnit.Pixel);

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        Bounds = virtualBounds;
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;
        Cursor = Cursors.Cross;
        Text = "Screen capture";
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.Opaque, true);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        // The overlay spans monitors with different scaling; Windows would otherwise resize it
        // when it decides the window "moved" to another DPI. Its size must stay in exact pixels.
        if (m.Msg == WM_DPICHANGED) return;
        base.WndProc(ref m);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Bounds = _virtual; // in case anything nudged it while showing
        _cursor = PointToClient(Cursor.Position);
        UpdateHover();
        Invalidate();
    }

    private Point ToClient(Point screen) => new(screen.X - _virtual.X, screen.Y - _virtual.Y);
    private Rectangle ToClient(Rectangle screen) => screen with { X = screen.X - _virtual.X, Y = screen.Y - _virtual.Y };

    // ---- input ----

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right)
        {
            Cancel();
            return;
        }
        if (e.Button != MouseButtons.Left) return;
        _mouseDown = true;
        _dragging = false;
        _downAt = e.Location;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_finished) return;
        _cursor = e.Location;
        if (_mouseDown && !_dragging &&
            (Math.Abs(e.X - _downAt.X) > DragThreshold || Math.Abs(e.Y - _downAt.Y) > DragThreshold))
        {
            _dragging = true;
        }
        if (_dragging) _selection = Geometry.FromPoints(_downAt, e.Location);
        else if (!_mouseDown) UpdateHover();
        InvalidateChanged();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || !_mouseDown) return;
        _mouseDown = false;
        if (_dragging)
        {
            _dragging = false;
            if (_selection.Width >= 2 && _selection.Height >= 2) Finish(_selection); // closes (and may dispose) the form
            else InvalidateChanged();
            return;
        }
        Finish(_hover ?? MonitorAt(e.Location)); // a click takes the window under the pointer
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Escape:
                Cancel();
                return true;
            case Keys.Enter:
            case Keys.Space:
                Finish(MonitorAt(_cursor));
                return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (!_finished) BeginInvoke(Cancel); // switched away (e.g. Alt+Tab): give up rather than linger on top
    }

    private void UpdateHover()
    {
        _hover = null;
        foreach (var window in _windows)
        {
            if (window.Contains(_cursor))
            {
                _hover = window;
                break;
            }
        }
    }

    private Rectangle MonitorAt(Point p) =>
        _monitors.FirstOrDefault(m => m.Contains(p), _monitors.Count > 0 ? _monitors[0] : ClientRectangle);

    private void Finish(Rectangle area)
    {
        if (_finished) return;
        area = Rectangle.Intersect(area, new Rectangle(Point.Empty, _screen.Size));
        if (area.Width < 1 || area.Height < 1) return;
        _finished = true;
        var image = _screen.Clone(area, PixelFormat.Format32bppArgb);
        Hide();
        Captured?.Invoke(image, area with { X = area.X + _virtual.X, Y = area.Y + _virtual.Y });
        Close();
    }

    private void Cancel()
    {
        if (_finished) return;
        _finished = true;
        Close();
    }

    // ---- painting ----

    private Rectangle? ActiveArea => _dragging ? _selection : _mouseDown ? null : _hover;

    private void InvalidateChanged()
    {
        if (_finished || IsDisposed) return; // already captured or cancelled: nothing left to draw
        var dirty = CurrentDirty();
        Invalidate(_lastDirty);
        Invalidate(dirty);
        _lastDirty = dirty;
    }

    private Rectangle CurrentDirty()
    {
        var dirty = MagnifierBounds();
        if (ActiveArea is { } area)
        {
            var withLabel = Rectangle.Union(Rectangle.Inflate(area, 4, 4), SizeLabelBounds(area));
            dirty = Rectangle.Union(dirty, withLabel);
        }
        return Rectangle.Inflate(dirty, 2, 2);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var clip = e.ClipRectangle;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.CompositingMode = CompositingMode.SourceCopy;
        g.DrawImage(_dimmed, clip, clip, GraphicsUnit.Pixel);

        if (ActiveArea is { } area)
        {
            var bright = Rectangle.Intersect(area, clip);
            if (bright.Width > 0 && bright.Height > 0) g.DrawImage(_screen, bright, bright, GraphicsUnit.Pixel);
        }

        g.CompositingMode = CompositingMode.SourceOver;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        if (ActiveArea is { } active)
        {
            using var pen = new Pen(Accent, 2) { Alignment = PenAlignment.Inset };
            g.DrawRectangle(pen, active);
            DrawPill(g, $"{active.Width} × {active.Height}", SizeLabelBounds(active));
        }

        foreach (var monitor in _monitors)
        {
            string help = (_purpose != null ? _purpose + ":  " : "") + "Drag to select  ·  Click a window  ·  Enter: whole screen  ·  Esc: cancel";
            var size = TextRenderer.MeasureText(help, _font);
            var box = new Rectangle(monitor.X + (monitor.Width - size.Width - 24) / 2, monitor.Y + 16, size.Width + 24, size.Height + 12);
            if (box.IntersectsWith(clip)) DrawPill(g, help, box);
        }

        DrawMagnifier(g);
    }

    private Rectangle SizeLabelBounds(Rectangle area)
    {
        var size = TextRenderer.MeasureText("0000 × 0000", _font);
        var box = new Rectangle(area.X, area.Y - size.Height - 14, size.Width + 16, size.Height + 8);
        if (box.Y < 0) box.Y = area.Y + 6; // no room above: put it inside
        return box;
    }

    private Rectangle MagnifierBounds()
    {
        int size = MagnifierSource * MagnifierZoom;
        int labelHeight = _font.Height + 8;
        var box = new Rectangle(_cursor.X + 24, _cursor.Y + 24, size, size + labelHeight);
        var monitor = MonitorAt(_cursor);
        if (box.Right > monitor.Right) box.X = _cursor.X - 24 - size;
        if (box.Bottom > monitor.Bottom) box.Y = _cursor.Y - 24 - box.Height;
        return box;
    }

    private void DrawMagnifier(Graphics g)
    {
        if (_cursor.X < 0) return;
        var box = MagnifierBounds();
        int size = MagnifierSource * MagnifierZoom;
        var view = new Rectangle(box.X, box.Y, size, size);
        int half = MagnifierSource / 2;
        var source = new Rectangle(_cursor.X - half, _cursor.Y - half, MagnifierSource, MagnifierSource);

        g.FillRectangle(Brushes.Black, view);
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(_screen, view, source, GraphicsUnit.Pixel);

        // Crosshair around the centre pixel.
        var centre = new Rectangle(view.X + half * MagnifierZoom, view.Y + half * MagnifierZoom, MagnifierZoom, MagnifierZoom);
        using (var cross = new Pen(Color.FromArgb(160, Accent), MagnifierZoom))
        {
            g.DrawLine(cross, view.X, centre.Y + MagnifierZoom / 2, centre.X, centre.Y + MagnifierZoom / 2);
            g.DrawLine(cross, centre.Right, centre.Y + MagnifierZoom / 2, view.Right, centre.Y + MagnifierZoom / 2);
            g.DrawLine(cross, centre.X + MagnifierZoom / 2, view.Y, centre.X + MagnifierZoom / 2, centre.Y);
            g.DrawLine(cross, centre.X + MagnifierZoom / 2, centre.Bottom, centre.X + MagnifierZoom / 2, view.Bottom);
        }
        g.DrawRectangle(Pens.White, centre);
        g.DrawRectangle(Pens.White, view);

        var screenPoint = new Point(_cursor.X + _virtual.X, _cursor.Y + _virtual.Y);
        DrawPill(g, $"{screenPoint.X}, {screenPoint.Y}", new Rectangle(box.X, view.Bottom + 4, size, _font.Height + 4));
    }

    private void DrawPill(Graphics g, string text, Rectangle box)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var path = AnnotationRenderer.RoundedRectangle(box, 6))
        using (var background = new SolidBrush(Color.FromArgb(215, 24, 24, 24)))
            g.FillPath(background, path);
        g.SmoothingMode = SmoothingMode.None;
        TextRenderer.DrawText(g, text, _font, box, Color.White,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
    }

    private static Bitmap CreateDimmed(Bitmap source)
    {
        var dimmed = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(dimmed);
        var full = new Rectangle(0, 0, source.Width, source.Height);
        g.CompositingMode = CompositingMode.SourceCopy;
        g.DrawImage(source, full, full, GraphicsUnit.Pixel);
        g.CompositingMode = CompositingMode.SourceOver;
        using var shade = new SolidBrush(Color.FromArgb(110, 0, 0, 0));
        g.FillRectangle(shade, full);
        return dimmed;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _screen.Dispose();
            _dimmed.Dispose();
            _font.Dispose();
        }
        base.Dispose(disposing);
    }
}
