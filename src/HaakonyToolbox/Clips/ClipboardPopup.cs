using System.Drawing.Drawing2D;
using HaakonyToolbox.Native;
using HaakonyToolbox.Ui;

namespace HaakonyToolbox.Clips;

/// <summary>
/// Borderless picker: the clipboard history (digits 1–9/0 pick directly), and below it a Snippets bar that
/// opens into your snippet folders (Tab). Typing searches both.
/// </summary>
internal sealed class ClipboardPopup : Form
{
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int CS_DROPSHADOW = 0x00020000;

    private readonly ListBox _list;
    private readonly Label _search;
    private readonly HashSet<SnippetFolder> _openFolders = [];
    private List<PopupRow> _rows = [];
    private IReadOnlyList<ClipEntry> _entries = [];
    private SnippetFolder _snippets = new();
    private bool _snippetsOpen;
    private string _filter = "";
    private bool _finishing;
    private Point _cursorAtShow;

    /// <summary>The user picked a history entry. Handlers run while the popup is still visible
    /// (so focus can be handed to the target first); it is hidden afterwards.</summary>
    public event Action<ClipEntry>? Picked;

    /// <summary>The user picked a snippet (same timing as <see cref="Picked"/>).</summary>
    public event Action<Snippet>? SnippetPicked;

    /// <summary>Esc: the user backed out.</summary>
    public event Action? Cancelled;

    public event Action<ClipEntry>? DeleteRequested;

    public ClipboardPopup()
    {
        Text = "Clipboard history";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;
        Font = Fonts.Body;
        Padding = new Padding(6);
        BackColor = Theme.Colors.Surface; // rounded corners and border come from Windows 11 (see OnHandleCreated)

        _list = new ListBox
        {
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None,
            DrawMode = DrawMode.OwnerDrawVariable,
            IntegralHeight = false,
            BackColor = Theme.Colors.Surface,
            ForeColor = Theme.Colors.Text,
        };
        _list.MeasureItem += OnMeasureItem;
        _list.DrawItem += OnDrawItem;
        _list.MouseClick += OnListMouseClick;
        _list.MouseMove += OnListMouseMove;

        _search = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = Font.Height + 14,
            Padding = new Padding(8, 0, 8, 0),
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Theme.Colors.Text,
            BackColor = Theme.Colors.SurfaceHover,
            Visible = false,
        };
        Controls.Add(_list);
        Controls.Add(_search);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.RoundCorners(Handle);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW; // keep it out of Alt+Tab and the taskbar
            cp.ClassStyle |= CS_DROPSHADOW;
            return cp;
        }
    }

    private float UiScale => DeviceDpi / 96f;

    public void ShowAt(IReadOnlyList<ClipEntry> entries, SnippetFolder snippets, Point anchor)
    {
        _cursorAtShow = Cursor.Position;
        _filter = "";
        _snippetsOpen = false;
        _snippets = snippets;
        Location = anchor;
        if (!Visible) Show();
        _entries = entries;
        Rebuild(selectFirst: true);
        PlaceNear(anchor);
        Activate();
        NativeMethods.SetForegroundWindow(Handle);
        _list.Focus();
    }

    /// <summary>The history changed (an entry was deleted): refresh, keeping the selection where it was.</summary>
    public void SetEntries(IReadOnlyList<ClipEntry> entries)
    {
        _entries = entries;
        Rebuild(selectFirst: false);
    }

    public void SelectNext()
    {
        if (_rows.Count == 0) return;
        int i = _list.SelectedIndex;
        for (int step = 0; step < _rows.Count; step++)
        {
            i = (i + 1) % _rows.Count;
            if (_rows[i] is EntryRow) { _list.SelectedIndex = i; return; }
        }
    }

    private void Rebuild(bool selectFirst, PopupRow? keep = null)
    {
        int selected = Math.Max(0, _list.SelectedIndex);
        keep ??= selected < _rows.Count ? _rows[selected] : null;
        _rows = PopupRows.Build(_entries, _snippets, _snippetsOpen, _openFolders, _filter);

        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var row in _rows) _list.Items.Add(row);
        _list.EndUpdate();

        int index = selectFirst ? FirstChoosable() : IndexOfSame(keep) ?? Math.Min(selected, _rows.Count - 1);
        _list.SelectedIndex = index;
        _search.Visible = _filter.Length > 0;
        _search.Text = "Search: " + _filter;
        ResizeToContent();
    }

    /// <summary>The first thing Enter can paste (a copy or, while searching, a snippet), else the first choosable row.</summary>
    private int FirstChoosable()
    {
        int i = _rows.FindIndex(r => r is EntryRow or SnippetRow);
        return i >= 0 ? i : _rows.FindIndex(PopupRows.IsChoosable);
    }

    /// <summary>Rows are rebuilt as new objects; find the one standing for the same thing.</summary>
    private int? IndexOfSame(PopupRow? row)
    {
        if (row == null) return null;
        int i = _rows.FindIndex(r => r switch
        {
            EntryRow a when row is EntryRow b => ReferenceEquals(a.Entry, b.Entry),
            FolderRow a when row is FolderRow b => ReferenceEquals(a.Folder, b.Folder),
            SnippetRow a when row is SnippetRow b => ReferenceEquals(a.Snippet, b.Snippet),
            SnippetsHeaderRow when row is SnippetsHeaderRow => true,
            _ => false,
        });
        return i < 0 ? null : i;
    }

    private void ResizeToContent()
    {
        int height = 0;
        for (int i = 0; i < _list.Items.Count; i++) height += _list.GetItemHeight(i);
        if (_search.Visible) height += _search.Height;
        int maxHeight = (int)(600 * UiScale);
        ClientSize = new Size((int)(460 * UiScale), Math.Min(height, maxHeight) + Padding.Vertical);
    }

    private void PlaceNear(Point anchor)
    {
        var area = Screen.FromPoint(anchor).WorkingArea;
        int x = anchor.X, y = anchor.Y;
        if (x + Width > area.Right) x = area.Right - Width;
        if (x < area.Left) x = area.Left;
        if (y + Height > area.Bottom) y = anchor.Y - Height - (int)(24 * UiScale); // flip above the caret/pointer
        if (y < area.Top) y = area.Top;
        Location = new Point(x, y);
    }

    // ---- choosing ----

    private void Choose(int index)
    {
        if (index < 0 || index >= _rows.Count) return;
        switch (_rows[index])
        {
            case EntryRow entry:
                Finish(() => Picked?.Invoke(entry.Entry));
                break;
            case SnippetRow snippet:
                Finish(() => SnippetPicked?.Invoke(snippet.Snippet));
                break;
            case FolderRow folder:
                ToggleFolder(folder.Folder, !folder.Expanded);
                break;
            case SnippetsHeaderRow header:
                ToggleSnippets(!header.Expanded);
                break;
        }
    }

    private void ToggleSnippets(bool open)
    {
        if (_filter.Length > 0) return; // while searching the matches are always shown
        _snippetsOpen = open;
        var header = _rows.OfType<SnippetsHeaderRow>().FirstOrDefault();
        Rebuild(selectFirst: false, keep: header);
        // Opening moves into the section, so Enter on the first snippet works right away.
        if (open && _list.SelectedIndex >= 0 && _list.SelectedIndex + 1 < _rows.Count) _list.SelectedIndex++;
    }

    private void ToggleFolder(SnippetFolder folder, bool open)
    {
        if (open) _openFolders.Add(folder);
        else _openFolders.Remove(folder);
        Rebuild(selectFirst: false, keep: _rows.OfType<FolderRow>().FirstOrDefault(r => r.Folder == folder));
    }

    private void SetFilter(string filter)
    {
        _filter = filter;
        Rebuild(selectFirst: true);
    }

    private void Cancel() => Finish(() => Cancelled?.Invoke());

    private void Finish(Action raise)
    {
        if (_finishing) return;
        _finishing = true;
        try
        {
            raise();
        }
        finally
        {
            if (Visible) Hide();
            _finishing = false;
        }
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        // Clicked somewhere else: just go away, without pulling focus back.
        if (!_finishing && Visible) BeginInvoke(Hide);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true; // Alt+F4: hide and keep the form for next time
            Cancel();
            return;
        }
        base.OnFormClosing(e);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        Keys key = keyData & Keys.KeyCode;
        var row = _list.SelectedIndex >= 0 && _list.SelectedIndex < _rows.Count ? _rows[_list.SelectedIndex] : null;
        switch (key)
        {
            case Keys.Escape:
                if (_filter.Length > 0) SetFilter("");
                else Cancel();
                return true;
            case Keys.Enter:
                Choose(_list.SelectedIndex);
                return true;
            case Keys.Tab:
                ToggleSnippets(!_snippetsOpen);
                return true;
            case Keys.Back:
                if (_filter.Length > 0) SetFilter(_filter[..^1]);
                return true;
            case Keys.Right when row is FolderRow { Expanded: false } folder:
                ToggleFolder(folder.Folder, true);
                return true;
            case Keys.Right when row is SnippetsHeaderRow { Expanded: false }:
                ToggleSnippets(true);
                return true;
            case Keys.Left when row is FolderRow { Expanded: true } folder:
                ToggleFolder(folder.Folder, false);
                return true;
            case Keys.Left when row is SnippetRow or FolderRow:
                SelectParent(row);
                return true;
            case Keys.Delete:
                if (row is EntryRow entry) DeleteRequested?.Invoke(entry.Entry);
                return true;
        }

        // Digits pick a history entry directly, unless the user is typing a search.
        int digit = key switch
        {
            >= Keys.D0 and <= Keys.D9 when (keyData & (Keys.Shift | Keys.Alt)) == 0 => key - Keys.D0,
            >= Keys.NumPad0 and <= Keys.NumPad9 => key - Keys.NumPad0,
            _ => -1,
        };
        if (digit >= 0 && _filter.Length == 0)
        {
            int number = digit;
            int index = _rows.FindIndex(r => r is EntryRow e && e.Number == number);
            if (index >= 0) Choose(index);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    /// <summary>Typing searches the history and the snippets.</summary>
    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        base.OnKeyPress(e);
        if (char.IsControl(e.KeyChar)) return;
        e.Handled = true; // not the list box's own type-to-jump
        SetFilter(_filter + e.KeyChar);
    }

    /// <summary>Left on a snippet or folder: up to the folder it's in (or the Snippets bar).</summary>
    private void SelectParent(PopupRow row)
    {
        int depth = row switch { SnippetRow s => s.Depth, FolderRow f => f.Depth, _ => 0 };
        for (int i = _list.SelectedIndex - 1; i >= 0; i--)
        {
            if ((_rows[i] is FolderRow f && f.Depth < depth) || (depth == 0 && _rows[i] is SnippetsHeaderRow))
            {
                _list.SelectedIndex = i;
                return;
            }
        }
    }

    private void OnListMouseClick(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) Choose(_list.IndexFromPoint(e.Location));
    }

    private void OnListMouseMove(object? sender, MouseEventArgs e)
    {
        // The popup can open right under a resting pointer; only real movement should move the selection,
        // otherwise Enter would paste whatever row happened to be under the pointer instead of the newest.
        if (Cursor.Position == _cursorAtShow) return;
        int index = _list.IndexFromPoint(e.Location);
        if (index >= 0 && index < _rows.Count && index != _list.SelectedIndex && PopupRows.IsChoosable(_rows[index]))
            _list.SelectedIndex = index;
    }

    // ---- drawing ----

    private int Scaled(float logical) => (int)(logical * UiScale);

    private void OnMeasureItem(object? sender, MeasureItemEventArgs e)
    {
        var row = e.Index >= 0 && e.Index < _rows.Count ? _rows[e.Index] : null;
        e.ItemHeight = row switch
        {
            EntryRow { Entry: ImageEntry } => Scaled(60),
            SnippetsHeaderRow => _list.Font.Height + Scaled(22),
            SnippetRow { Path.Length: > 0 } => _list.Font.Height * 2 + Scaled(12),
            _ => _list.Font.Height + Scaled(16),
        };
    }

    private void OnDrawItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _rows.Count) return;
        var g = e.Graphics;
        var bounds = e.Bounds;
        var c = Theme.Colors;
        const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
                                      TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
        var row = _rows[e.Index];

        using (var back = new SolidBrush(c.Surface)) g.FillRectangle(back, bounds);
        if (row is MessageRow message)
        {
            TextRenderer.DrawText(g, message.Text, _list.Font, bounds, c.SubtleText, flags | TextFormatFlags.HorizontalCenter);
            return;
        }

        var content = bounds;
        if (row is SnippetsHeaderRow)
        {
            // a hairline above the section
            using var line = new Pen(c.Border);
            g.DrawLine(line, bounds.Left + Scaled(6), bounds.Top + Scaled(3), bounds.Right - Scaled(6), bounds.Top + Scaled(3));
            content = Rectangle.FromLTRB(bounds.Left, bounds.Top + Scaled(6), bounds.Right, bounds.Bottom);
        }

        if ((e.State & DrawItemState.Selected) != 0) DrawSelection(g, content);

        int pad = Scaled(8);
        int x = content.Left + pad;
        var icons = Fonts.Icons(9f);
        switch (row)
        {
            case EntryRow entry:
            {
                string label = entry.Number?.ToString() ?? "";
                TextRenderer.DrawText(g, label, _list.Font, new Rectangle(x, content.Top, Scaled(22), content.Height), c.SubtleText, flags);
                x += Scaled(22);
                if (entry.Entry is ImageEntry image)
                {
                    int boxWidth = Scaled(88);
                    var fit = Fit(image.Thumbnail.Size, boxWidth, content.Height - Scaled(8));
                    var dest = new Rectangle(x, content.Top + (content.Height - fit.Height) / 2, fit.Width, fit.Height);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(image.Thumbnail, dest);
                    using (var border = new Pen(c.Border)) g.DrawRectangle(border, dest);
                    x += boxWidth + pad;
                }
                TextRenderer.DrawText(g, entry.Entry.Preview, _list.Font, Rectangle.FromLTRB(x, content.Top, content.Right - pad, content.Bottom), c.Text, flags);
                break;
            }
            case SnippetsHeaderRow header:
            {
                TextRenderer.DrawText(g, header.Expanded ? Glyphs.ChevronDown : Glyphs.ChevronRight, icons,
                                      new Rectangle(x, content.Top, Scaled(16), content.Height), c.SubtleText, flags);
                x += Scaled(22);
                string text = header.Count == 0 ? "Snippets (none yet: add them in the app)" : $"Snippets ({header.Count})";
                TextRenderer.DrawText(g, text, Fonts.BodyStrong, Rectangle.FromLTRB(x, content.Top, content.Right - Scaled(60), content.Bottom), c.Text, flags);
                if (_filter.Length == 0)
                    TextRenderer.DrawText(g, "Tab", Fonts.Small, Rectangle.FromLTRB(content.Right - Scaled(50), content.Top, content.Right - pad, content.Bottom),
                                          c.SubtleText, flags | TextFormatFlags.Right);
                break;
            }
            case FolderRow folder:
            {
                x += Scaled(16) * folder.Depth;
                TextRenderer.DrawText(g, folder.Expanded ? Glyphs.ChevronDown : Glyphs.ChevronRight, icons,
                                      new Rectangle(x, content.Top, Scaled(16), content.Height), c.SubtleText, flags);
                x += Scaled(18);
                TextRenderer.DrawText(g, Glyphs.FolderClosed, Fonts.Icons(10f), new Rectangle(x, content.Top, Scaled(18), content.Height), c.Accent, flags);
                x += Scaled(24);
                TextRenderer.DrawText(g, folder.Folder.Name, _list.Font, Rectangle.FromLTRB(x, content.Top, content.Right - pad, content.Bottom), c.Text, flags);
                break;
            }
            case SnippetRow snippet:
            {
                x += Scaled(16) * snippet.Depth + Scaled(18);
                TextRenderer.DrawText(g, Glyphs.Snippet, Fonts.Icons(10f), new Rectangle(x, content.Top, Scaled(18), content.Height), c.SubtleText,
                                      flags & ~TextFormatFlags.VerticalCenter | (snippet.Path.Length > 0 ? TextFormatFlags.Top : TextFormatFlags.VerticalCenter));
                x += Scaled(24);
                var textArea = Rectangle.FromLTRB(x, content.Top, content.Right - pad, content.Bottom);
                if (snippet.Path.Length > 0)
                {
                    // while searching: the name, and below it where it lives and how it starts
                    var top = textArea with { Height = textArea.Height / 2 + Scaled(2) };
                    var bottom = Rectangle.FromLTRB(textArea.Left, top.Bottom - Scaled(4), textArea.Right, textArea.Bottom);
                    TextRenderer.DrawText(g, snippet.Snippet.Name, _list.Font, top, c.Text, flags);
                    TextRenderer.DrawText(g, snippet.Path + " · " + OneLine(snippet.Snippet.Text), Fonts.Small, bottom, c.SubtleText, flags);
                }
                else
                {
                    int nameWidth = Math.Min(TextRenderer.MeasureText(g, snippet.Snippet.Name, _list.Font).Width, textArea.Width * 2 / 3);
                    TextRenderer.DrawText(g, snippet.Snippet.Name, _list.Font, textArea with { Width = nameWidth }, c.Text, flags);
                    var preview = Rectangle.FromLTRB(textArea.Left + nameWidth + Scaled(10), textArea.Top, textArea.Right, textArea.Bottom);
                    if (preview.Width > Scaled(40))
                        TextRenderer.DrawText(g, OneLine(snippet.Snippet.Text), Fonts.Small, preview, c.SubtleText, flags);
                }
                break;
            }
        }
    }

    private void DrawSelection(Graphics g, Rectangle bounds)
    {
        // Windows 11 list selection: a soft rounded highlight with an accent marker on the left
        var c = Theme.Colors;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var row = new RectangleF(bounds.X + 1, bounds.Y + 1, bounds.Width - 2, bounds.Height - 2);
        using (var path = ModernButton.RoundedRect(row, 5 * UiScale))
        using (var hover = new SolidBrush(c.SurfaceHover))
            g.FillPath(hover, path);
        var pill = new RectangleF(row.X, row.Y + row.Height * 0.3f, 3 * UiScale, row.Height * 0.4f);
        using (var path = ModernButton.RoundedRect(pill, pill.Width / 2))
        using (var accent = new SolidBrush(c.Accent))
            g.FillPath(accent, path);
        g.SmoothingMode = SmoothingMode.None;
    }

    private static string OneLine(string text) => ClipPreview.ForText(text, 80);

    private static Size Fit(Size size, int maxWidth, int maxHeight)
    {
        double scale = Math.Min((double)maxWidth / size.Width, (double)maxHeight / size.Height);
        return new Size(Math.Max(1, (int)(size.Width * scale)), Math.Max(1, (int)(size.Height * scale)));
    }
}
