using System.Diagnostics;
using HaakonyToolbox.Recording;
using HaakonyToolbox.Ui;

namespace HaakonyToolbox.App;

/// <summary>The Captures page: screenshots and screen recordings, newest first, with thumbnails.</summary>
internal sealed class CapturesPage : UserControl
{
    private readonly AppServices _services;
    private readonly ListView _grid = new()
    {
        Dock = DockStyle.Fill,
        View = View.LargeIcon,
        BorderStyle = BorderStyle.None,
        MultiSelect = true,
        HideSelection = false,
    };
    private readonly ImageList _thumbs = new() { ColorDepth = ColorDepth.Depth32Bit };
    private readonly ComboBox _show = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Label _empty = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter };
    private readonly Label _status = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly ModernButton _open = new("Open", ButtonKind.Standard, Glyphs.OpenFile);
    private readonly ModernButton _copy = new("Copy", ButtonKind.Standard, Glyphs.Copy);
    private readonly ModernButton _gif = new("Make GIF", ButtonKind.Standard, Glyphs.Video);
    private readonly ModernButton _folder = new("", ButtonKind.Ghost, Glyphs.Folder);
    private readonly ModernButton _delete = new("", ButtonKind.Ghost, Glyphs.Delete);
    private readonly ToolTip _tips = new();
    private readonly ShellThumbnails _shell = new();
    private List<CaptureItem> _items = [];
    private int _generation; // thumbnails from an older refresh are dropped

    public CapturesPage(AppServices services)
    {
        _services = services;
        BackColor = Theme.Colors.Window;
        Font = Fonts.Body;

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, BackColor = Theme.Colors.Window, Padding = new Padding(0, 0, 0, LogicalToDeviceUnits(10)) };
        var screenshot = new ModernButton("New screenshot", ButtonKind.Accent, Glyphs.Camera);
        var record = new ModernButton("New recording", ButtonKind.Standard, Glyphs.Record);
        var refresh = new ModernButton("", ButtonKind.Ghost, Glyphs.Refresh);
        _show.Items.AddRange(["All", "Screenshots", "Recordings and GIFs"]);
        _show.SelectedIndex = 0;
        _show.Width = LogicalToDeviceUnits(180);
        _show.Margin = new Padding(LogicalToDeviceUnits(12), LogicalToDeviceUnits(6), 0, 0);
        top.Controls.AddRange([screenshot, record, _show, refresh]);

        var card = new RoundedPanel { Dock = DockStyle.Fill, Padding = new Padding(LogicalToDeviceUnits(10)), Margin = new Padding(0, 0, LogicalToDeviceUnits(12), 0) };
        _thumbs.ImageSize = new Size(LogicalToDeviceUnits(192), LogicalToDeviceUnits(120));
        _grid.LargeImageList = _thumbs;
        _grid.BackColor = _empty.BackColor = Theme.Colors.Surface;
        _grid.ForeColor = Theme.Colors.Text;
        _empty.ForeColor = Theme.Colors.SubtleText;
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, WrapContents = false, BackColor = Theme.Colors.Surface, Padding = new Padding(0, LogicalToDeviceUnits(8), 0, 0) };
        _status.ForeColor = Theme.Colors.SubtleText;
        _status.Margin = new Padding(LogicalToDeviceUnits(12), LogicalToDeviceUnits(9), 0, 0);
        actions.Controls.AddRange([_open, _copy, _gif, _folder, _delete, _status]);
        card.Controls.Add(_grid);
        card.Controls.Add(_empty);
        card.Controls.Add(actions);
        Controls.Add(card);
        Controls.Add(top);

        _tips.SetToolTip(_folder, "Show in Explorer");
        _tips.SetToolTip(_delete, "Move to the Recycle Bin");
        _tips.SetToolTip(_gif, "Turn the recording into an animated GIF for chat and documents");
        _tips.SetToolTip(refresh, "Refresh");
        screenshot.Click += (_, _) => _services.TakeScreenshot();
        record.Click += (_, _) => _services.StartRecording();
        refresh.Click += (_, _) => Reload();
        _show.SelectedIndexChanged += (_, _) => Fill();
        _grid.SelectedIndexChanged += (_, _) => UpdateButtons();
        _grid.ItemActivate += (_, _) => Open();
        _grid.KeyDown += (_, e) => { if (e.KeyCode == Keys.Delete) DeleteSelected(); };
        _open.Click += (_, _) => Open();
        _copy.Click += (_, _) => CopySelected();
        _gif.Click += async (_, _) => await MakeGifAsync();
        _folder.Click += (_, _) => { if (Selected.FirstOrDefault() is { } i) Process.Start("explorer.exe", $"/select,\"{i.Path}\""); };
        _delete.Click += (_, _) => DeleteSelected();
        VisibleChanged += (_, _) => { if (Visible) Reload(); };
    }

    private List<CaptureItem> Selected => _grid.SelectedItems.Cast<ListViewItem>().Select(i => (CaptureItem)i.Tag!).ToList();

    public void Reload()
    {
        _items = CaptureLibrary.Scan(_services.ScreenshotFolder(), _services.RecordingFolder());
        Fill();
    }

    private void Fill()
    {
        int generation = ++_generation;
        var keep = Selected.Select(i => i.Path).ToHashSet();
        var shown = _show.SelectedIndex switch
        {
            1 => _items.Where(i => i.Kind == CaptureKind.Screenshot).ToList(),
            2 => _items.Where(i => i.Kind != CaptureKind.Screenshot).ToList(),
            _ => _items,
        };

        _grid.BeginUpdate();
        _grid.Items.Clear();
        _thumbs.Images.Clear();
        _thumbs.Images.Add(Placeholder(Glyphs.Camera));
        _thumbs.Images.Add(Placeholder(Glyphs.Video));
        foreach (var item in shown)
        {
            var row = new ListViewItem(Label(item), item.Kind == CaptureKind.Screenshot ? 0 : 1) { Tag = item, Selected = keep.Contains(item.Path) };
            _grid.Items.Add(row);
            _shell.Request(item.Path, _thumbs.ImageSize, bmp => OnThumbnail(generation, row, bmp));
        }
        _grid.EndUpdate();

        _empty.Text = _items.Count == 0
            ? "No screenshots or recordings yet.\n\nCtrl+Shift+S takes a screenshot; New recording records the screen.\nAuto-saved screenshots and all recordings show up here."
            : "Nothing of that kind yet.";
        _grid.Visible = shown.Count > 0;
        _empty.Visible = !_grid.Visible;
        UpdateButtons();
    }

    private static string Label(CaptureItem item)
    {
        string kind = item.Kind switch { CaptureKind.Recording => "Video", CaptureKind.Gif => "GIF", _ => "" };
        return (kind.Length > 0 ? kind + " · " : "") + item.Created.ToString("d MMM HH:mm");
    }

    private void OnThumbnail(int generation, ListViewItem row, Bitmap? bitmap)
    {
        if (bitmap == null || IsDisposed) { bitmap?.Dispose(); return; }
        try
        {
            BeginInvoke(() =>
            {
                if (generation != _generation || row.ListView == null) { bitmap.Dispose(); return; }
                _thumbs.Images.Add(Fit(bitmap));
                bitmap.Dispose();
                row.ImageIndex = _thumbs.Images.Count - 1;
            });
        }
        catch (InvalidOperationException)
        {
            bitmap.Dispose(); // the page closed meanwhile
        }
    }

    /// <summary>Centres a thumbnail of any shape on a tile of the grid's size.</summary>
    private Bitmap Fit(Bitmap source)
    {
        var size = _thumbs.ImageSize;
        var tile = new Bitmap(size.Width, size.Height);
        using var g = Graphics.FromImage(tile);
        g.Clear(Theme.Colors.SurfaceHover);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        double scale = Math.Min((double)size.Width / source.Width, (double)size.Height / source.Height);
        int w = (int)(source.Width * scale), h = (int)(source.Height * scale);
        g.DrawImage(source, (size.Width - w) / 2, (size.Height - h) / 2, w, h);
        return tile;
    }

    private Bitmap Placeholder(string glyph)
    {
        var size = _thumbs.ImageSize;
        var tile = new Bitmap(size.Width, size.Height);
        using var g = Graphics.FromImage(tile);
        g.Clear(Theme.Colors.SurfaceHover);
        TextRenderer.DrawText(g, glyph, Fonts.Icons(22f), new Rectangle(Point.Empty, size), Theme.Colors.SubtleText,
                              TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        return tile;
    }

    private void UpdateButtons()
    {
        var selected = Selected;
        _open.Enabled = _folder.Enabled = _delete.Enabled = selected.Count > 0;
        _copy.Enabled = selected.Count == 1 && selected[0].Kind == CaptureKind.Screenshot
                        || selected.Count > 0 && selected.All(i => i.Kind != CaptureKind.Screenshot);
        _gif.Enabled = selected.Count == 1 && selected[0].Kind == CaptureKind.Recording;
        _status.Text = selected.Count switch
        {
            0 => $"{_grid.Items.Count} item(s)",
            1 => $"{selected[0].Bytes / 1_000_000.0:N1} MB · {Path.GetFileName(selected[0].Path)}",
            _ => $"{selected.Count} selected",
        };
    }

    private void Open()
    {
        foreach (var item in Selected.Take(5)) Process.Start(new ProcessStartInfo(item.Path) { UseShellExecute = true });
    }

    /// <summary>A screenshot goes on the clipboard as a picture; videos and GIFs as files, to paste into chats.</summary>
    private void CopySelected()
    {
        var selected = Selected;
        try
        {
            if (selected.Count == 1 && selected[0].Kind == CaptureKind.Screenshot)
            {
                using var image = new Bitmap(selected[0].Path);
                Clips.ClipboardWriter.SetImage(image);
            }
            else
            {
                var files = new System.Collections.Specialized.StringCollection();
                files.AddRange(selected.Select(i => i.Path).ToArray());
                Clipboard.SetFileDropList(files);
            }
            _status.Text = "Copied.";
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or IOException or ArgumentException)
        {
            _status.Text = "Couldn't copy: " + ex.Message;
        }
    }

    private async Task MakeGifAsync()
    {
        if (Selected.FirstOrDefault() is not { Kind: CaptureKind.Recording } item) return;
        string gif = Path.ChangeExtension(item.Path, ".gif");
        _gif.Enabled = false;
        var progress = new Progress<double>(p => _status.Text = $"Making GIF… {p:P0}");
        try
        {
            await Task.Run(() => GifMaker.FromVideo(item.Path, gif, GifOptions.Default, progress));
            _status.Text = $"Saved {Path.GetFileName(gif)} ({new FileInfo(gif).Length / 1_000_000.0:N1} MB).";
            Reload();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            _status.Text = "Couldn't make a GIF: " + ex.Message;
        }
        finally
        {
            UpdateButtons();
        }
    }

    private void DeleteSelected()
    {
        var selected = Selected;
        if (selected.Count == 0) return;
        string what = selected.Count == 1 ? Path.GetFileName(selected[0].Path) : $"these {selected.Count} files";
        if (MessageBox.Show(this, $"Move {what} to the Recycle Bin?", "Delete", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        foreach (var item in selected)
        {
            try
            {
                RecycleBin.Delete(item.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                _status.Text = "Couldn't delete " + Path.GetFileName(item.Path) + ": " + ex.Message;
            }
        }
        Reload();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _shell.Dispose();
            _tips.Dispose();
            _thumbs.Dispose();
        }
        base.Dispose(disposing);
    }
}
