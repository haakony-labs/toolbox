using System.Diagnostics;
using System.Drawing.Drawing2D;
using HaakonyToolbox.Transcription;
using HaakonyToolbox.Ui;

namespace HaakonyToolbox.App;

/// <summary>The Transcriptions page: search and browse saved transcripts, read one, open its file or audio.</summary>
internal sealed class TranscriptionsPage : UserControl
{
    private readonly AppServices _services;
    private readonly TextBox _search = new() { PlaceholderText = "Search all transcripts", Width = 280 };
    private readonly ListBox _list = new()
    {
        Dock = DockStyle.Fill,
        BorderStyle = BorderStyle.None,
        DrawMode = DrawMode.OwnerDrawFixed,
        IntegralHeight = false,
    };
    private readonly Label _empty = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter };
    private readonly RichTextBox _preview = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        BorderStyle = BorderStyle.None,
        DetectUrls = false,
    };
    private readonly Label _title = new() { Dock = DockStyle.Top, AutoSize = false };
    private readonly Label _meta = new() { Dock = DockStyle.Top, AutoSize = false };
    private readonly ModernButton _open = new("Open", ButtonKind.Standard, Glyphs.OpenFile);
    private readonly ModernButton _play = new("Play audio", ButtonKind.Standard, Glyphs.Play);
    private readonly ModernButton _folder = new("", ButtonKind.Ghost, Glyphs.Folder);
    private readonly ModernButton _delete = new("", ButtonKind.Ghost, Glyphs.Delete);
    private readonly System.Windows.Forms.Timer _searchDelay = new() { Interval = 200 };
    private readonly ToolTip _tips = new();
    private List<TranscriptInfo> _all = [];

    public TranscriptionsPage(AppServices services)
    {
        _services = services;
        BackColor = Theme.Colors.Window;
        Font = Fonts.Body;

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, BackColor = Theme.Colors.Window, Padding = new Padding(0, 0, 0, LogicalToDeviceUnits(10)) };
        var start = new ModernButton("New transcription", ButtonKind.Accent, Glyphs.Microphone);
        var refresh = new ModernButton("", ButtonKind.Ghost, Glyphs.Refresh);
        _search.Margin = new Padding(0, LogicalToDeviceUnits(6), LogicalToDeviceUnits(10), 0);
        _search.Width = LogicalToDeviceUnits(300);
        top.Controls.AddRange([_search, start, refresh]);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 38));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 62));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(BuildList(), 0, 0);
        layout.Controls.Add(BuildReader(), 1, 0);
        Controls.Add(layout);
        Controls.Add(top);

        _tips.SetToolTip(_folder, "Show in Explorer");
        _tips.SetToolTip(_delete, "Move to the Recycle Bin");
        _tips.SetToolTip(refresh, "Refresh");
        start.Click += (_, _) => _services.StartTranscription();
        refresh.Click += (_, _) => Reload();
        _search.TextChanged += (_, _) => { _searchDelay.Stop(); _searchDelay.Start(); };
        _searchDelay.Tick += (_, _) => { _searchDelay.Stop(); ApplyFilter(); };
        _list.SelectedIndexChanged += (_, _) => ShowSelected();
        _list.DoubleClick += (_, _) => Open(Selected?.Path);
        _open.Click += (_, _) => Open(Selected?.Path);
        _play.Click += (_, _) => Open(Selected?.AudioPath);
        _folder.Click += (_, _) => { if (Selected is { } t) Process.Start("explorer.exe", $"/select,\"{t.Path}\""); };
        _delete.Click += (_, _) => DeleteSelected();
        VisibleChanged += (_, _) => { if (Visible) Reload(); }; // pick up transcripts made since
    }

    private TranscriptInfo? Selected => _list.SelectedItem as TranscriptInfo;

    private Control BuildList()
    {
        var card = new RoundedPanel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, LogicalToDeviceUnits(12), 0) };
        _list.BackColor = _empty.BackColor = Theme.Colors.Surface;
        _list.ForeColor = Theme.Colors.Text;
        _empty.ForeColor = Theme.Colors.SubtleText;
        _list.ItemHeight = Fonts.BodyStrong.Height + Fonts.Small.Height * 2 + LogicalToDeviceUnits(20);
        _list.DrawItem += DrawItem;
        card.Controls.Add(_list);
        card.Controls.Add(_empty);
        return card;
    }

    private Control BuildReader()
    {
        var card = new RoundedPanel { Dock = DockStyle.Fill, Padding = new Padding(LogicalToDeviceUnits(16)), Margin = new Padding(0, 0, LogicalToDeviceUnits(12), 0) };
        _title.Font = Fonts.Subtitle;
        _title.Height = Fonts.Subtitle.Height + LogicalToDeviceUnits(6);
        _meta.Height = Fonts.Body.Height + LogicalToDeviceUnits(12);
        _title.ForeColor = Theme.Colors.Text;
        _meta.ForeColor = Theme.Colors.SubtleText;
        _title.BackColor = _meta.BackColor = _preview.BackColor = Theme.Colors.Surface;
        _preview.ForeColor = Theme.Colors.Text;
        _preview.Font = Fonts.Reading;
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, WrapContents = false, BackColor = Theme.Colors.Surface, Padding = new Padding(0, LogicalToDeviceUnits(10), 0, 0) };
        actions.Controls.AddRange([_open, _play, _folder, _delete]);
        card.Controls.Add(_preview);
        card.Controls.Add(_meta);
        card.Controls.Add(_title);
        card.Controls.Add(actions);
        return card;
    }

    public void Reload()
    {
        string folder = _services.TranscriptFolder();
        string? keep = Selected?.Path;
        _all = TranscriptLibrary.Scan(folder);
        ApplyFilter(keep);
    }

    private void ApplyFilter(string? keep = null)
    {
        keep ??= Selected?.Path;
        string query = _search.Text.Trim();
        var shown = query.Length == 0 ? _all : _all.Where(t => TranscriptLibrary.Matches(t, query)).ToList();
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var t in shown) _list.Items.Add(t);
        _list.EndUpdate();
        int index = keep == null ? -1 : shown.FindIndex(t => t.Path == keep);
        _list.SelectedIndex = index >= 0 ? index : shown.Count > 0 ? 0 : -1;
        _empty.Text = _all.Count == 0
            ? $"No transcripts yet.\nPress Ctrl+Alt+T, or New transcription, to make one.\n\nThey're saved in {_services.TranscriptFolder()}."
            : $"Nothing matches \"{query}\".";
        _list.Visible = shown.Count > 0;
        _empty.Visible = !_list.Visible;
        ShowSelected();
    }

    private void ShowSelected()
    {
        var t = Selected;
        _open.Enabled = _folder.Enabled = _delete.Enabled = t != null;
        _play.Enabled = t?.AudioPath != null;
        if (t == null)
        {
            _title.Text = _meta.Text = _preview.Text = "";
            return;
        }
        _title.Text = t.Started.ToString("dddd d MMMM yyyy, HH:mm");
        _meta.Text = Describe(t) + (t.AudioPath != null ? "  ·  audio saved" : "");
        // Skip the header lines; show the conversation.
        int body = t.Text.IndexOf("\n[", StringComparison.Ordinal);
        _preview.Text = (body >= 0 ? t.Text[(body + 1)..] : t.Text).ReplaceLineEndings("\n");
        HighlightSearch();
    }

    private void HighlightSearch()
    {
        string query = _search.Text.Trim();
        if (query.Length == 0) return;
        var mark = Theme.Blend(Theme.Colors.Accent, Theme.Colors.Surface, Theme.IsDark ? 0.55 : 0.75);
        foreach (string word in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int at = 0;
            while ((at = _preview.Find(word, at, RichTextBoxFinds.None)) >= 0)
            {
                _preview.SelectionBackColor = mark;
                at += word.Length;
                if (at >= _preview.TextLength) break;
            }
        }
        _preview.Select(0, 0);
    }

    private static string Describe(TranscriptInfo t)
    {
        var parts = new List<string> { Transcript.FormatTime(t.Length), $"{t.Lines} lines" };
        if (t.Speakers.Count > 0) parts.Add(string.Join(", ", t.Speakers.Take(4)) + (t.Speakers.Count > 4 ? "…" : ""));
        return string.Join("  ·  ", parts);
    }

    private void DrawItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _list.Items.Count) return;
        var g = e.Graphics;
        var c = Theme.Colors;
        var b = e.Bounds;
        using (var back = new SolidBrush(c.Surface)) g.FillRectangle(back, b);
        if ((e.State & DrawItemState.Selected) != 0)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var row = new RectangleF(b.X + 4, b.Y + 2, b.Width - 8, b.Height - 4);
            using (var path = ModernButton.RoundedRect(row, LogicalToDeviceUnits(6)))
            using (var brush = new SolidBrush(c.SurfaceHover))
                g.FillPath(brush, path);
            var pill = new RectangleF(row.X, row.Y + row.Height * 0.3f, LogicalToDeviceUnits(3), row.Height * 0.4f);
            using (var path = ModernButton.RoundedRect(pill, pill.Width / 2))
            using (var brush = new SolidBrush(c.Accent))
                g.FillPath(brush, path);
            g.SmoothingMode = SmoothingMode.None;
        }
        var t = (TranscriptInfo)_list.Items[e.Index];
        const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
        int x = b.X + LogicalToDeviceUnits(16), y = b.Y + LogicalToDeviceUnits(9), w = b.Width - LogicalToDeviceUnits(28);
        TextRenderer.DrawText(g, t.Started.ToString("ddd d MMM yyyy, HH:mm"), Fonts.BodyStrong, new Rectangle(x, y, w, Fonts.BodyStrong.Height), c.Text, flags);
        y += Fonts.BodyStrong.Height + LogicalToDeviceUnits(2);
        TextRenderer.DrawText(g, Describe(t), Fonts.Small, new Rectangle(x, y, w, Fonts.Small.Height), c.SubtleText, flags);
        y += Fonts.Small.Height + LogicalToDeviceUnits(1);
        TextRenderer.DrawText(g, t.FirstLine.Length > 0 ? t.FirstLine : "(empty)", Fonts.Small, new Rectangle(x, y, w, Fonts.Small.Height), c.SubtleText, flags);
    }

    private static void Open(string? path)
    {
        if (path != null && File.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    private void DeleteSelected()
    {
        if (Selected is not { } t) return;
        string what = t.AudioPath != null ? "this transcript and its audio" : "this transcript";
        if (MessageBox.Show(this, $"Move {what} to the Recycle Bin?", "Delete transcript", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        try
        {
            RecycleBin.Delete(t.Path);
            if (t.AudioPath != null) RecycleBin.Delete(t.AudioPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            MessageBox.Show(this, "Couldn't delete it: " + ex.Message, "Haakony Toolbox", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        Reload();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _searchDelay.Dispose();
            _tips.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>Deleting to the Recycle Bin, so a mistake can be undone.</summary>
internal static class RecycleBin
{
    public static void Delete(string path) =>
        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                                                           Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
}
