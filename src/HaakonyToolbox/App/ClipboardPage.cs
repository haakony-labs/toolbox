using System.Drawing.Drawing2D;
using HaakonyToolbox.Clips;
using HaakonyToolbox.Ui;

namespace HaakonyToolbox.App;

/// <summary>The Clipboard page: the recent copies on the left, the snippet folders and editor on the right.</summary>
internal sealed class ClipboardPage : UserControl
{
    private readonly AppServices _services;
    private readonly ListBox _history = new()
    {
        Dock = DockStyle.Fill,
        BorderStyle = BorderStyle.None,
        DrawMode = DrawMode.OwnerDrawVariable,
        IntegralHeight = false,
    };
    private readonly Label _historyEmpty = new()
    {
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleCenter,
        Text = "Nothing copied yet.\nCopies show up here while the app runs.\nThey're kept in memory only, never on disk.",
    };
    private readonly TreeView _tree = new()
    {
        Dock = DockStyle.Fill,
        BorderStyle = BorderStyle.None,
        HideSelection = false,
        AllowDrop = true,
        ShowLines = false,
        FullRowSelect = true,
        ItemHeight = 26,
    };
    private readonly TextBox _name = new() { Dock = DockStyle.Top };
    private readonly TextBox _text = new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        AcceptsReturn = true,
        ScrollBars = ScrollBars.Vertical,
        Font = Fonts.Mono,
    };
    private readonly Label _editorHint = new() { Dock = DockStyle.Bottom, AutoSize = false };
    private readonly Panel _editor = new() { Dock = DockStyle.Fill };
    private readonly Label _editorEmpty = new()
    {
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleCenter,
        Text = "Pick a snippet to edit it, or make a new one.\n\nSnippets show up at the bottom of the clipboard popup\n(Ctrl+Shift+V, then Tab).",
    };
    private readonly ModernButton _copy = new("Copy", ButtonKind.Standard, Glyphs.Copy);
    private readonly ModernButton _toSnippet = new("Save as snippet", ButtonKind.Standard, Glyphs.Pin);
    private readonly ModernButton _deleteEntry = new("", ButtonKind.Ghost, Glyphs.Delete);
    private readonly ModernButton _clear = new("Clear", ButtonKind.Standard);
    private readonly ModernButton _newSnippet = new("New snippet", ButtonKind.Accent, Glyphs.Add);
    private readonly ModernButton _newFolder = new("", ButtonKind.Standard, Glyphs.NewFolder);
    private readonly ModernButton _deleteNode = new("", ButtonKind.Ghost, Glyphs.Delete);
    private readonly System.Windows.Forms.Timer _saveTimer = new() { Interval = 500 };
    private readonly ToolTip _tips = new();
    private SnippetFolder _root;
    private bool _loading;

    public ClipboardPage(AppServices services)
    {
        _services = services;
        _root = services.Snippets();
        BackColor = Theme.Colors.Window;
        Font = Fonts.Body;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = Padding.Empty };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 60));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(Card("Recent copies", [], BuildHistory(), footer: [_copy, _toSnippet, _clear, _deleteEntry]), 0, 0);
        layout.Controls.Add(Card("Snippets", [_newSnippet, _newFolder, _deleteNode], BuildSnippets()), 1, 0);
        Controls.Add(layout);

        _tips.SetToolTip(_deleteEntry, "Remove from the history");
        _tips.SetToolTip(_newFolder, "New folder");
        _tips.SetToolTip(_deleteNode, "Delete the selected snippet or folder");
        _tips.SetToolTip(_toSnippet, "Keep this text as a snippet");

        services.History.Changed += OnHistoryChanged;
        _copy.Click += (_, _) => CopySelected();
        _history.DoubleClick += (_, _) => CopySelected();
        _deleteEntry.Click += (_, _) => { if (_history.SelectedItem is ClipEntry e) _services.History.Remove(e); };
        _clear.Click += (_, _) => _services.History.Clear();
        _toSnippet.Click += (_, _) => SaveEntryAsSnippet();
        _history.SelectedIndexChanged += (_, _) => UpdateButtons();
        _newSnippet.Click += (_, _) => AddSnippet(new Snippet { Name = "New snippet" });
        _newFolder.Click += (_, _) => AddFolder();
        _deleteNode.Click += (_, _) => DeleteSelectedNode();
        _tree.AfterSelect += (_, _) => ShowEditor();
        _tree.ItemDrag += (_, e) => DoDragDrop(e.Item!, DragDropEffects.Move);
        _tree.DragOver += OnTreeDragOver;
        _tree.DragDrop += OnTreeDragDrop;
        _tree.KeyDown += (_, e) => { if (e.KeyCode == Keys.Delete) DeleteSelectedNode(); };
        _name.TextChanged += (_, _) => OnEdited();
        _text.TextChanged += (_, _) => OnEdited();
        _saveTimer.Tick += (_, _) => SaveNow();

        RefreshHistory();
        RebuildTree(null);
    }

    // ---- layout ----

    /// <summary>A card with a title, actions on the title row (or in a footer, for narrow cards) and content.</summary>
    private Control Card(string title, Control[] actions, Control content, Control[]? footer = null)
    {
        var card = new RoundedPanel { Dock = DockStyle.Fill, Padding = new Padding(LogicalToDeviceUnits(14)), Margin = new Padding(0, 0, LogicalToDeviceUnits(12), 0) };
        var header = new Panel { Dock = DockStyle.Top, Height = LogicalToDeviceUnits(40), BackColor = Theme.Colors.Surface };
        header.Controls.Add(new Label { Text = title, Font = Fonts.Subtitle, AutoSize = true, Location = new Point(0, LogicalToDeviceUnits(4)), ForeColor = Theme.Colors.Text });
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, FlowDirection = FlowDirection.RightToLeft, BackColor = Theme.Colors.Surface };
        foreach (var action in actions.Reverse()) buttons.Controls.Add(action);
        header.Controls.Add(buttons);
        content.Dock = DockStyle.Fill;
        card.Controls.Add(content);
        card.Controls.Add(header);
        if (footer != null)
        {
            var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, WrapContents = true, BackColor = Theme.Colors.Surface, Padding = new Padding(0, LogicalToDeviceUnits(8), 0, 0) };
            bar.Controls.AddRange(footer);
            card.Controls.Add(bar);
        }
        return card;
    }

    private Control BuildHistory()
    {
        var host = new Panel { BackColor = Theme.Colors.Surface, Padding = new Padding(0, LogicalToDeviceUnits(6), 0, 0) };
        _history.BackColor = _historyEmpty.BackColor = Theme.Colors.Surface;
        _history.ForeColor = Theme.Colors.Text;
        _historyEmpty.ForeColor = Theme.Colors.SubtleText;
        _history.MeasureItem += (_, e) =>
            e.ItemHeight = e.Index >= 0 && e.Index < _history.Items.Count && _history.Items[e.Index] is ImageEntry
                ? LogicalToDeviceUnits(64) : _history.Font.Height + LogicalToDeviceUnits(18);
        _history.DrawItem += DrawHistoryItem;
        host.Controls.Add(_history);
        host.Controls.Add(_historyEmpty);
        return host;
    }

    private Control BuildSnippets()
    {
        var split = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, BackColor = Theme.Colors.Surface, Padding = new Padding(0, LogicalToDeviceUnits(6), 0, 0) };
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        split.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        _tree.BackColor = Theme.Colors.Surface;
        _tree.ForeColor = Theme.Colors.Text;
        _tree.ItemHeight = LogicalToDeviceUnits(26);
        _tree.ImageList = Icons();
        _tree.Dock = DockStyle.Fill;
        _tree.Margin = new Padding(0, 0, LogicalToDeviceUnits(12), 0);
        split.Controls.Add(_tree, 0, 0);

        _editorHint.Text = "Placeholders, filled in when pasted:\n" + SnippetText.Help;
        _editorHint.ForeColor = Theme.Colors.SubtleText;
        _editorHint.Font = Fonts.Small;
        _editorHint.Height = LogicalToDeviceUnits(124);
        _editorHint.Padding = new Padding(0, LogicalToDeviceUnits(8), 0, 0);

        var insert = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, WrapContents = true, BackColor = Theme.Colors.Surface, Padding = new Padding(0, LogicalToDeviceUnits(6), 0, 0) };
        insert.Controls.Add(new Label { Text = "Insert:", AutoSize = true, ForeColor = Theme.Colors.SubtleText, Margin = new Padding(0, LogicalToDeviceUnits(8), LogicalToDeviceUnits(4), 0) });
        foreach (string placeholder in new[] { "{date}", "{time}", "{clipboard}", "{cursor}" })
        {
            var button = new ModernButton(placeholder, ButtonKind.Ghost) { Margin = new Padding(0, 0, LogicalToDeviceUnits(2), 0) };
            button.Size = new Size(TextRenderer.MeasureText(placeholder, button.Font).Width + LogicalToDeviceUnits(16), button.Height); // a chip, not a full-width button
            button.Click += (_, _) => InsertPlaceholder(placeholder);
            insert.Controls.Add(button);
        }

        var nameLabel = new Label { Text = "Name", Dock = DockStyle.Top, Height = LogicalToDeviceUnits(22), ForeColor = Theme.Colors.SubtleText };
        var textLabel = new Label { Text = "Text", Dock = DockStyle.Top, Height = LogicalToDeviceUnits(30), ForeColor = Theme.Colors.SubtleText, TextAlign = ContentAlignment.BottomLeft };
        var textHost = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Colors.Surface };
        textHost.Controls.Add(_text);
        _editor.BackColor = _editorEmpty.BackColor = Theme.Colors.Surface;
        _editorEmpty.ForeColor = Theme.Colors.SubtleText;
        _editor.Controls.Add(textHost);
        _editor.Controls.Add(textLabel);
        _editor.Controls.Add(_name);
        _editor.Controls.Add(nameLabel);
        _editor.Controls.Add(insert);
        _editor.Controls.Add(_editorHint);

        var right = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Colors.Surface };
        right.Controls.Add(_editor);
        right.Controls.Add(_editorEmpty);
        split.Controls.Add(right, 1, 0);
        return split;
    }

    /// <summary>Folder and snippet icons for the tree, drawn from the icon font in the theme's colours.</summary>
    private ImageList Icons()
    {
        int size = LogicalToDeviceUnits(16);
        var list = new ImageList { ImageSize = new Size(size, size), ColorDepth = ColorDepth.Depth32Bit };
        foreach (var (glyph, color) in new[] { (Glyphs.FolderClosed, Theme.Colors.Accent), (Glyphs.Snippet, Theme.Colors.SubtleText) })
        {
            var bmp = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bmp))
            {
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                using var brush = new SolidBrush(color);
                using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString(glyph, Fonts.Icons(10f), brush, new RectangleF(0, 0, size, size), format);
            }
            list.Images.Add(bmp);
        }
        return list;
    }

    // ---- history ----

    private void OnHistoryChanged(object? sender, EventArgs e)
    {
        if (IsDisposed) return;
        if (InvokeRequired) BeginInvoke(RefreshHistory);
        else RefreshHistory();
    }

    private void RefreshHistory()
    {
        var selected = _history.SelectedItem;
        _history.BeginUpdate();
        _history.Items.Clear();
        foreach (var entry in _services.History.Items) _history.Items.Add(entry);
        _history.EndUpdate();
        if (selected != null && _history.Items.Contains(selected)) _history.SelectedItem = selected;
        else if (_history.Items.Count > 0) _history.SelectedIndex = 0;
        _history.Visible = _history.Items.Count > 0;
        _historyEmpty.Visible = !_history.Visible;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var entry = _history.SelectedItem as ClipEntry;
        _copy.Enabled = _deleteEntry.Enabled = entry != null;
        _toSnippet.Enabled = entry is TextEntry;
        _clear.Enabled = _history.Items.Count > 0;
    }

    private void CopySelected()
    {
        if (_history.SelectedItem is not ClipEntry entry) return;
        try
        {
            _services.CopyToClipboard(entry);
            _services.History.MoveToTop(entry);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            MessageBox.Show(this, "The clipboard is busy. Try again.", "Haakony Toolbox", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private void SaveEntryAsSnippet()
    {
        if (_history.SelectedItem is not TextEntry text) return;
        string firstLine = text.Text.Trim().Split('\n')[0].Trim();
        AddSnippet(new Snippet { Name = firstLine.Length > 40 ? firstLine[..40] + "…" : firstLine, Text = text.Text });
    }

    private void DrawHistoryItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _history.Items.Count) return;
        var g = e.Graphics;
        var c = Theme.Colors;
        var bounds = e.Bounds;
        using (var back = new SolidBrush(c.Surface)) g.FillRectangle(back, bounds);
        if ((e.State & DrawItemState.Selected) != 0)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var path = ModernButton.RoundedRect(new RectangleF(bounds.X + 1, bounds.Y + 1, bounds.Width - 3, bounds.Height - 2), LogicalToDeviceUnits(5));
            using var brush = new SolidBrush(c.SurfaceHover);
            g.FillPath(brush, path);
            g.SmoothingMode = SmoothingMode.None;
        }
        const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
        int pad = LogicalToDeviceUnits(10);
        int x = bounds.Left + pad;
        string number = e.Index < 9 ? (e.Index + 1).ToString() : e.Index == 9 ? "0" : "";
        TextRenderer.DrawText(g, number, _history.Font, new Rectangle(x, bounds.Top, LogicalToDeviceUnits(20), bounds.Height), c.SubtleText, flags);
        x += LogicalToDeviceUnits(22);
        var entry = (ClipEntry)_history.Items[e.Index];
        if (entry is ImageEntry image)
        {
            int box = LogicalToDeviceUnits(90);
            double scale = Math.Min((double)box / image.Thumbnail.Width, (bounds.Height - LogicalToDeviceUnits(10)) / (double)image.Thumbnail.Height);
            var dest = new Rectangle(x, bounds.Top + (bounds.Height - (int)(image.Thumbnail.Height * scale)) / 2,
                                     (int)(image.Thumbnail.Width * scale), (int)(image.Thumbnail.Height * scale));
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(image.Thumbnail, dest);
            x += box + pad;
        }
        TextRenderer.DrawText(g, entry.Preview, _history.Font, Rectangle.FromLTRB(x, bounds.Top, bounds.Right - pad, bounds.Bottom), c.Text, flags);
    }

    // ---- snippets ----

    private void RebuildTree(object? select)
    {
        _tree.BeginUpdate();
        _tree.Nodes.Clear();
        AddNodes(_tree.Nodes, _root);
        _tree.EndUpdate();
        var node = select == null ? null : Find(_tree.Nodes, select);
        if (node != null)
        {
            node.EnsureVisible();
            _tree.SelectedNode = node;
        }
        ShowEditor();
    }

    private static void AddNodes(TreeNodeCollection nodes, SnippetFolder folder)
    {
        foreach (var sub in folder.Folders)
        {
            var node = new TreeNode(sub.Name) { Tag = sub, ImageIndex = 0, SelectedImageIndex = 0 };
            AddNodes(node.Nodes, sub);
            node.Expand();
            nodes.Add(node);
        }
        foreach (var snippet in folder.Snippets)
            nodes.Add(new TreeNode(snippet.Name) { Tag = snippet, ImageIndex = 1, SelectedImageIndex = 1 });
    }

    private static TreeNode? Find(TreeNodeCollection nodes, object tag)
    {
        foreach (TreeNode node in nodes)
        {
            if (ReferenceEquals(node.Tag, tag)) return node;
            if (Find(node.Nodes, tag) is { } found) return found;
        }
        return null;
    }

    /// <summary>New items go into the selected folder (or the folder of the selected snippet).</summary>
    private SnippetFolder TargetFolder() => _tree.SelectedNode?.Tag switch
    {
        SnippetFolder folder => folder,
        Snippet snippet => _root.FolderOf(snippet) ?? _root,
        _ => _root,
    };

    private void AddSnippet(Snippet snippet)
    {
        TargetFolder().Snippets.Add(snippet);
        SaveNow();
        RebuildTree(snippet);
        _name.Focus();
        _name.SelectAll();
    }

    private void AddFolder()
    {
        var folder = new SnippetFolder { Name = "New folder" };
        var target = _tree.SelectedNode?.Tag is SnippetFolder f ? f : _root;
        target.Folders.Add(folder);
        SaveNow();
        RebuildTree(folder);
        _name.Focus();
        _name.SelectAll();
    }

    private void DeleteSelectedNode()
    {
        switch (_tree.SelectedNode?.Tag)
        {
            case Snippet snippet:
                (_root.FolderOf(snippet) ?? _root).Snippets.Remove(snippet);
                break;
            case SnippetFolder folder:
                int count = folder.All().Count();
                if (count > 0 && MessageBox.Show(this, $"Delete the folder \"{folder.Name}\" and the {count} snippet(s) in it?", "Delete folder",
                                                 MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
                _root.ParentOf(folder)?.Folders.Remove(folder);
                break;
            default:
                return;
        }
        SaveNow();
        RebuildTree(null);
    }

    private void ShowEditor()
    {
        var tag = _tree.SelectedNode?.Tag;
        _loading = true;
        switch (tag)
        {
            case Snippet snippet:
                _name.Text = snippet.Name;
                _text.Text = snippet.Text.ReplaceLineEndings("\r\n");
                _text.Visible = _editorHint.Visible = true;
                break;
            case SnippetFolder folder:
                _name.Text = folder.Name;
                _text.Text = "";
                _text.Visible = _editorHint.Visible = false; // a folder only has a name
                break;
        }
        _loading = false;
        _editor.Visible = tag != null;
        _editorEmpty.Visible = tag == null;
        _deleteNode.Enabled = tag != null;
        foreach (Control c in _editor.Controls)
            if (c is FlowLayoutPanel insert) insert.Visible = tag is Snippet;
    }

    private void OnEdited()
    {
        if (_loading) return;
        switch (_tree.SelectedNode?.Tag)
        {
            case Snippet snippet:
                snippet.Name = _name.Text;
                snippet.Text = _text.Text.ReplaceLineEndings("\n");
                break;
            case SnippetFolder folder:
                folder.Name = _name.Text;
                break;
            default:
                return;
        }
        if (_tree.SelectedNode != null) _tree.SelectedNode.Text = _name.Text;
        _saveTimer.Stop();
        _saveTimer.Start(); // save once typing pauses
    }

    private void InsertPlaceholder(string placeholder)
    {
        int at = _text.SelectionStart;
        _text.SelectedText = placeholder;
        _text.SelectionStart = at + placeholder.Length;
        _text.Focus();
    }

    private void SaveNow()
    {
        _saveTimer.Stop();
        _services.SaveSnippets(_root);
    }

    private void OnTreeDragOver(object? sender, DragEventArgs e)
    {
        var dragged = e.Data?.GetData(typeof(TreeNode)) as TreeNode;
        var target = _tree.GetNodeAt(_tree.PointToClient(new Point(e.X, e.Y)));
        var folder = target?.Tag as SnippetFolder ?? (target?.Tag is Snippet s ? _root.FolderOf(s) : _root);
        // A folder can't go inside itself.
        bool allowed = dragged != null && folder != null && !(dragged.Tag is SnippetFolder f && f.Contains(folder));
        e.Effect = allowed ? DragDropEffects.Move : DragDropEffects.None;
    }

    private void OnTreeDragDrop(object? sender, DragEventArgs e)
    {
        if (e.Data?.GetData(typeof(TreeNode)) is not TreeNode dragged) return;
        var target = _tree.GetNodeAt(_tree.PointToClient(new Point(e.X, e.Y)));
        var folder = target?.Tag as SnippetFolder ?? (target?.Tag is Snippet s ? _root.FolderOf(s) : _root) ?? _root;
        switch (dragged.Tag)
        {
            case Snippet snippet when _root.FolderOf(snippet) is { } from && from != folder:
                from.Snippets.Remove(snippet);
                folder.Snippets.Add(snippet);
                break;
            case SnippetFolder moving when !moving.Contains(folder) && _root.ParentOf(moving) is { } parent && parent != folder:
                parent.Folders.Remove(moving);
                folder.Folders.Add(moving);
                break;
            default:
                return;
        }
        SaveNow();
        RebuildTree(dragged.Tag);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_saveTimer.Enabled) SaveNow(); // don't lose the last edit
            _services.History.Changed -= OnHistoryChanged;
            _saveTimer.Dispose();
            _tips.Dispose();
        }
        base.Dispose(disposing);
    }
}
