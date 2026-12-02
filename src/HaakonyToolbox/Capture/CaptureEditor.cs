using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using HaakonyToolbox.Clips;

namespace HaakonyToolbox.Capture;

internal sealed class CaptureEditorOptions
{
    /// <summary>Folder every finished capture is saved to when the editor closes; null = don't auto-save.</summary>
    public string? AutoSaveFolder { get; init; }

    public string LastSaveFolder { get; set; } = "";

    public Action<string>? LastSaveFolderChanged { get; init; }

    public Action<string, string, ToolTipIcon>? Notify { get; init; }
}

/// <summary>Window for annotating one screenshot: arrows, boxes, labels, steps, highlight, blur and crop.</summary>
internal sealed class CaptureEditor : Form
{
    private static readonly (AnnotationTool Tool, string Name, Keys Key, string Hint)[] Tools =
    [
        (AnnotationTool.Select, "Select", Keys.V, "Click a mark to select it, drag to move it. Delete removes it; double-click a label to edit it."),
        (AnnotationTool.Arrow, "Arrow", Keys.A, "Drag to draw an arrow. Hold Shift to snap to 45°."),
        (AnnotationTool.Rectangle, "Box", Keys.R, "Drag to draw a box. Hold Shift for a square."),
        (AnnotationTool.Text, "Text", Keys.T, "Click to add a label. Enter finishes it, Shift+Enter starts a new line."),
        (AnnotationTool.Step, "Step", Keys.N, "Click to place the next number: 1, 2, 3…"),
        (AnnotationTool.Highlight, "Highlight", Keys.H, "Drag over what you want to highlight."),
        (AnnotationTool.Blur, "Blur", Keys.B, "Drag over anything you want to hide, like passwords or names."),
        (AnnotationTool.Crop, "Crop", Keys.C, "Drag the area to keep. Ctrl+Z undoes the crop."),
    ];

    private readonly CaptureDocument _doc;
    private readonly CaptureCanvas _canvas;
    private readonly CaptureEditorOptions _options;
    private readonly Dictionary<AnnotationTool, ToolStripButton> _toolButtons = [];
    private readonly ToolStripDropDownButton _colorButton;
    private readonly ToolStripDropDownButton _sizeButton;
    private readonly ToolStripButton _undoButton;
    private readonly ToolStripButton _redoButton;
    private readonly ToolStripStatusLabel _hint;
    private readonly ToolStripStatusLabel _info;
    private readonly int _iconSize;

    public CaptureEditor(Bitmap image, float captureScale, Rectangle capturedArea, Icon icon, CaptureEditorOptions options)
    {
        _options = options;
        _doc = new CaptureDocument(image, captureScale);
        _canvas = new CaptureCanvas(_doc) { Dock = DockStyle.Fill };

        Text = "Screenshot - Haakony Toolbox";
        Icon = icon;
        Ui.Theme.Apply(this);
        AutoScaleMode = AutoScaleMode.Font;
        KeyPreview = true;
        StartPosition = FormStartPosition.Manual;
        _iconSize = LogicalToDeviceUnits(20);

        var toolbar = new ToolStrip
        {
            GripStyle = ToolStripGripStyle.Hidden,
            ImageScalingSize = new Size(_iconSize, _iconSize),
            Padding = new Padding(6, 4, 6, 4),
            CanOverflow = true,
        };

        foreach (var (tool, name, key, _) in Tools)
        {
            var button = new ToolStripButton(name, ToolIcons.For(tool, _iconSize))
            {
                DisplayStyle = ToolStripItemDisplayStyle.ImageAndText,
                TextImageRelation = TextImageRelation.ImageAboveText,
                ToolTipText = $"{name} ({key})",
                Tag = tool,
            };
            button.Click += (_, _) => SelectTool(tool);
            _toolButtons[tool] = button;
            toolbar.Items.Add(button);
            if (tool is AnnotationTool.Select or AnnotationTool.Blur) toolbar.Items.Add(new ToolStripSeparator());
        }
        toolbar.Items.Add(new ToolStripSeparator());

        _colorButton = new ToolStripDropDownButton("Colour")
        {
            DisplayStyle = ToolStripItemDisplayStyle.ImageAndText,
            TextImageRelation = TextImageRelation.ImageAboveText,
            ToolTipText = "Colour (also recolours the selected mark)",
        };
        foreach (var (name, color) in Palette.Colors)
            _colorButton.DropDownItems.Add(new ToolStripMenuItem(name, ToolIcons.Swatch(color, _iconSize), (_, _) => SetColor(color)));
        toolbar.Items.Add(_colorButton);

        _sizeButton = new ToolStripDropDownButton("Size")
        {
            DisplayStyle = ToolStripItemDisplayStyle.ImageAndText,
            TextImageRelation = TextImageRelation.ImageAboveText,
            ToolTipText = "Line and text size (also resizes the selected mark)",
        };
        foreach (var (name, width) in Palette.Sizes)
            _sizeButton.DropDownItems.Add(new ToolStripMenuItem(name, ToolIcons.StrokeSample(width, _iconSize), (_, _) => SetStroke(width)));
        toolbar.Items.Add(_sizeButton);
        toolbar.Items.Add(new ToolStripSeparator());

        _undoButton = new ToolStripButton("Undo", ToolIcons.Undo(_iconSize), (_, _) => _canvas.Undo())
        {
            DisplayStyle = ToolStripItemDisplayStyle.ImageAndText,
            TextImageRelation = TextImageRelation.ImageAboveText,
            ToolTipText = "Undo (Ctrl+Z)",
        };
        _redoButton = new ToolStripButton("Redo", ToolIcons.Redo(_iconSize), (_, _) => _canvas.Redo())
        {
            DisplayStyle = ToolStripItemDisplayStyle.ImageAndText,
            TextImageRelation = TextImageRelation.ImageAboveText,
            ToolTipText = "Redo (Ctrl+Y)",
        };
        toolbar.Items.AddRange([_undoButton, _redoButton]);

        var copy = new ToolStripButton("Copy", ToolIcons.Copy(_iconSize), (_, _) => Copy())
        {
            Alignment = ToolStripItemAlignment.Right,
            DisplayStyle = ToolStripItemDisplayStyle.ImageAndText,
            TextImageRelation = TextImageRelation.ImageAboveText,
            ToolTipText = "Copy to clipboard (Ctrl+C). Enter copies and closes.",
            Font = new Font(Font, FontStyle.Bold),
        };
        var save = new ToolStripButton("Save", ToolIcons.Save(_iconSize), (_, _) => SaveAs())
        {
            Alignment = ToolStripItemAlignment.Right,
            DisplayStyle = ToolStripItemDisplayStyle.ImageAndText,
            TextImageRelation = TextImageRelation.ImageAboveText,
            ToolTipText = "Save as PNG or JPEG (Ctrl+S)",
        };
        toolbar.Items.AddRange([copy, save]); // right-aligned items are laid out right-to-left

        Ui.ThemedRenderer.Apply(toolbar);
        Ui.ThemedRenderer.Apply(_colorButton.DropDown);
        Ui.ThemedRenderer.Apply(_sizeButton.DropDown);
        var status = new StatusStrip { SizingGrip = true };
        _hint = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
        _info = new ToolStripStatusLabel { TextAlign = ContentAlignment.MiddleRight };
        status.Items.AddRange([_hint, _info]);
        Ui.ThemedRenderer.Apply(status);

        Controls.Add(_canvas);
        Controls.Add(toolbar);
        Controls.Add(status);

        _canvas.StateChanged += (_, _) => SyncToolbar();
        SetColor(Palette.Default);
        SetStroke(Palette.Sizes[1].Width);
        SyncToolbar();
        PlaceWindow(image.Size, capturedArea, toolbar, status);
        ActiveControl = _canvas;
    }

    private void PlaceWindow(Size imageSize, Rectangle capturedArea, Control toolbar, Control status)
    {
        var area = Screen.FromRectangle(capturedArea).WorkingArea;
        int chromeWidth = Width - ClientSize.Width;
        int chromeHeight = Height - ClientSize.Height + toolbar.PreferredSize.Height + status.PreferredSize.Height;
        int margin = 2 * 24 + 8;
        int width = Math.Clamp(imageSize.Width + margin + chromeWidth, LogicalToDeviceUnits(760), (int)(area.Width * 0.9));
        int height = Math.Clamp(imageSize.Height + margin + chromeHeight, LogicalToDeviceUnits(460), (int)(area.Height * 0.9));
        Bounds = new Rectangle(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height);
        MinimumSize = new Size(LogicalToDeviceUnits(560), LogicalToDeviceUnits(360));
    }

    // ---- toolbar ----

    private void SelectTool(AnnotationTool tool)
    {
        _canvas.Tool = tool;
        _canvas.Focus();
    }

    private void SetColor(Color color)
    {
        _canvas.DrawColor = color;
        _colorButton.Image?.Dispose();
        _colorButton.Image = ToolIcons.Swatch(color, _iconSize);
        _canvas.ApplyStyleToSelection();
    }

    private void SetStroke(float width)
    {
        _canvas.StrokePreset = width;
        _sizeButton.Image?.Dispose();
        _sizeButton.Image = ToolIcons.StrokeSample(width, _iconSize);
        _canvas.ApplyStyleToSelection();
    }

    private void SyncToolbar()
    {
        foreach (var (tool, button) in _toolButtons) button.Checked = tool == _canvas.Tool;
        _undoButton.Enabled = _doc.CanUndo;
        _redoButton.Enabled = _doc.CanRedo;
        _hint.Text = Tools.First(t => t.Tool == _canvas.Tool).Hint;
        var crop = _doc.Crop;
        _info.Text = $"{crop.Width} × {crop.Height} px";
    }

    // ---- keyboard ----

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (_canvas.IsEditingText) return base.ProcessCmdKey(ref msg, keyData); // keys belong to the label being typed

        switch (keyData)
        {
            case Keys.Control | Keys.Z:
                _canvas.Undo();
                return true;
            case Keys.Control | Keys.Y:
            case Keys.Control | Keys.Shift | Keys.Z:
                _canvas.Redo();
                return true;
            case Keys.Control | Keys.C:
                Copy();
                return true;
            case Keys.Control | Keys.S:
                SaveAs();
                return true;
            case Keys.Delete:
            case Keys.Back:
                _canvas.DeleteSelected();
                return true;
            case Keys.Enter:
                if (Copy()) Close();
                return true;
            case Keys.Escape:
                if (!_canvas.CancelCurrent()) Close();
                return true;
        }

        foreach (var (tool, _, key, _) in Tools)
        {
            if (keyData == key)
            {
                SelectTool(tool);
                return true;
            }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ---- output ----

    private bool Copy()
    {
        _canvas.CommitPending();
        try
        {
            using var image = _doc.Render();
            ClipboardWriter.SetImage(image);
            _hint.Text = "Copied to the clipboard.";
            return true;
        }
        catch (ExternalException ex)
        {
            MessageBox.Show(this, $"The clipboard is busy ({ex.Message}). Try again.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
    }

    private void SaveAs()
    {
        _canvas.CommitPending();
        using var dialog = new SaveFileDialog
        {
            Title = "Save screenshot",
            Filter = "PNG image (*.png)|*.png|JPEG image (*.jpg)|*.jpg",
            FileName = CaptureFiles.FileName(DateTime.Now),
            InitialDirectory = Directory.Exists(_options.LastSaveFolder) ? _options.LastSaveFolder : CaptureFiles.DefaultFolder,
            AddExtension = true,
            OverwritePrompt = true,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            using var image = _doc.Render();
            Save(image, dialog.FileName);
            _hint.Text = $"Saved {Path.GetFileName(dialog.FileName)}.";
            string folder = Path.GetDirectoryName(dialog.FileName) ?? "";
            _options.LastSaveFolder = folder;
            _options.LastSaveFolderChanged?.Invoke(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException)
        {
            MessageBox.Show(this, $"Couldn't save the screenshot: {ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static void Save(Bitmap image, string path)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".jpg" or ".jpeg")
        {
            var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var parameters = new EncoderParameters(1);
            parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 92L);
            image.Save(path, codec, parameters);
        }
        else
        {
            image.Save(path, ImageFormat.Png);
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.Cancel || _options.AutoSaveFolder is not { } folder) return;

        _canvas.CommitPending();
        try
        {
            Directory.CreateDirectory(folder);
            using var image = _doc.Render();
            image.Save(CaptureFiles.UniquePath(folder, DateTime.Now), ImageFormat.Png);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException)
        {
            _options.Notify?.Invoke("Couldn't auto-save the screenshot", $"{folder}: {ex.Message}", ToolTipIcon.Warning);
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        _doc.Dispose();
    }
}
