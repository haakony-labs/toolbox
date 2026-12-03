using System.ComponentModel;
using System.Drawing.Drawing2D;
using HaakonyToolbox.Ui;

namespace HaakonyToolbox.Transcription;

/// <summary>
/// The live transcript, drawn as speaker groups: a coloured initial, the name and time, then that
/// speaker's lines; a speaker's draft (what they're saying right now) is shown greyed at the end.
/// Scrolling is animated. While you're at the bottom it follows new text smoothly; once you scroll
/// up it never moves on its own (a "Latest" button appears instead), and lines inserted or removed
/// above keep what you're reading in place.
/// </summary>
internal sealed class TranscriptView : Control
{
    private const int FollowSlack = 24; // px from the bottom that still counts as "at the bottom"

    private readonly List<TranscriptSegment> _segments = [];
    private readonly Dictionary<string, (string? Speaker, TimeSpan Start, string Text, int Chunk)> _drafts = []; // by side
    private readonly List<(TimeSpan Time, string Text)> _notes = [];
    private readonly Dictionary<string, int> _speakerColors = [];
    private readonly System.Windows.Forms.Timer _animation = new() { Interval = 15 };
    private readonly ContextMenuStrip _menu = new();
    private List<Block> _blocks = [];
    private int _contentHeight;
    private float _offset;     // what's drawn
    private float _target;     // where the animation is heading
    private bool _follow = true;
    private bool _newBelow;    // text arrived while scrolled up
    private bool _draggingBar;
    private int _dragStartY;
    private float _dragStartOffset;
    private Block? _menuBlock;

    public TranscriptView()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint
                 | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        BackColor = Theme.Colors.Surface;
        _animation.Tick += (_, _) => Animate();
        ThemedRenderer.Apply(_menu);
        _menu.Items.Add("Copy this line", null, (_, _) => { if (_menuBlock is { } b) TryCopy(b.Text); });
        _menu.Items.Add("Copy everything", null, (_, _) => CopyAllRequested?.Invoke());
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Rename this speaker…", null, (_, _) => { if (_menuBlock?.Speaker is { } s) RenameRequested?.Invoke(s); });
    }

    /// <summary>Shown while there is nothing to show.</summary>
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Placeholder { get; set; } = "";

    public event Action? CopyAllRequested;
    /// <summary>The user wants to rename a speaker (clicked the name, or chose Rename).</summary>
    public event Action<string>? RenameRequested;

    /// <summary>Turns a speaker id into the name to show (renames live in the transcript).</summary>
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Func<string?, string?> DisplayName { get; set; } = s => s;

    /// <summary>Redraws after a rename.</summary>
    public void RefreshNames() => Update(() => { });

    // ---- content ----

    public void SetSegments(IReadOnlyList<TranscriptSegment> segments)
    {
        Update(() =>
        {
            _segments.Clear();
            _segments.AddRange(segments);
        });
    }

    public void SetDraft(string side, string? speaker, TimeSpan start, string text, int chunk) =>
        Update(() => _drafts[side] = (speaker, start, text, chunk));

    /// <summary>Drops the side's draft if it belongs to chunk <paramref name="upToChunk"/> or earlier (a newer draft stays).</summary>
    public void ClearDraft(string side, int upToChunk)
    {
        if (_drafts.TryGetValue(side, out var draft) && draft.Chunk <= upToChunk) Update(() => _drafts.Remove(side));
    }

    public void ClearAllDrafts()
    {
        if (_drafts.Count > 0) Update(_drafts.Clear);
    }

    public void AddNote(TimeSpan time, string text) => Update(() => _notes.Add((time, text)));

    public void ScrollToLatest()
    {
        _follow = true;
        _newBelow = false;
        _target = MaxOffset;
        _animation.Start();
    }

    /// <summary>Applies a change while keeping the view steady: following the bottom, or holding the
    /// line at the top of the window where it was.</summary>
    private void Update(Action change)
    {
        var anchor = _follow ? null : FirstVisible();
        float anchorDelta = anchor != null ? anchor.Top - _offset : 0;
        string? anchorKey = anchor?.Key;

        change();
        Relayout();

        if (_follow)
        {
            _target = MaxOffset;
            _animation.Start();
        }
        else
        {
            var same = anchorKey == null ? null : _blocks.FirstOrDefault(b => b.Key == anchorKey);
            if (same != null)
            {
                float shift = same.Top - anchorDelta - _offset;
                _offset = Math.Clamp(_offset + shift, 0, MaxOffset);
                _target = Math.Clamp(_target + shift, 0, MaxOffset);
            }
            _newBelow = true;
        }
        Invalidate();
    }

    // ---- layout ----

    private sealed record Block(string Key, int Top, int Height, string Text, string? Speaker, TimeSpan Time,
                                BlockKind Kind, bool StartsGroup);

    private enum BlockKind { Line, Draft, Note }

    private int Pad(int logical) => LogicalToDeviceUnits(logical);
    private int Avatar => Pad(30);
    private int TextLeft => Pad(16) + Avatar + Pad(12);
    private int TextWidth => Math.Max(Pad(80), ClientSize.Width - TextLeft - Pad(24));
    private int HeaderHeight => Pad(22);

    private void Relayout()
    {
        var items = new List<(string Key, TimeSpan Time, string? Speaker, string Text, BlockKind Kind)>();
        items.AddRange(_segments.Select(s => (Key: "s" + Ids.Get(s), s.Start, s.Speaker, s.Text, BlockKind.Line)));
        items.AddRange(_notes.Select((n, i) => (Key: "n" + i, n.Time, (string?)null, n.Text, BlockKind.Note)));
        var ordered = items.OrderBy(i => i.Time).ToList();
        // Drafts go at the end: they're what's being said now.
        ordered.AddRange(_drafts.OrderBy(d => d.Value.Start).Select(d =>
            (Key: "d" + d.Key, d.Value.Start, Speaker: d.Value.Speaker, Text: d.Value.Text.TrimEnd('.', ' ') + " …", BlockKind.Draft)));

        var blocks = new List<Block>(ordered.Count);
        int y = Pad(14);
        string? lastSpeaker = "\0";
        TimeSpan lastTime = TimeSpan.MinValue;
        foreach (var (key, time, speaker, text, kind) in ordered)
        {
            bool startsGroup = kind == BlockKind.Note || speaker != lastSpeaker || time - lastTime > TimeSpan.FromMinutes(2);
            if (startsGroup && blocks.Count > 0) y += Pad(12);
            int top = y;
            if (startsGroup && kind != BlockKind.Note) y += HeaderHeight;
            var font = kind == BlockKind.Draft ? Fonts.ReadingItalic : Fonts.Reading;
            int textHeight = TextRenderer.MeasureText(text, font, new Size(TextWidth, int.MaxValue),
                                                      TextFormatFlags.WordBreak | TextFormatFlags.NoPadding).Height;
            y += textHeight + Pad(4);
            blocks.Add(new Block(key, top, y - top, text, speaker, time, kind, startsGroup));
            if (kind != BlockKind.Note)
            {
                lastSpeaker = speaker;
                lastTime = time;
            }
        }
        _blocks = blocks;
        _contentHeight = y + Pad(14);
    }

    private static readonly ObjectIds Ids = new();

    /// <summary>Stable ids for segment objects (records compare by value, so two identical lines would clash).</summary>
    private sealed class ObjectIds
    {
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> _table = new();
        private long _next;
        public long Get(object o) => (long)_table.GetValue(o, _ => Interlocked.Increment(ref _next));
    }

    private float MaxOffset => Math.Max(0, _contentHeight - ClientSize.Height);

    private Block? FirstVisible() => _blocks.FirstOrDefault(b => b.Top + b.Height > _offset);

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        bool atBottom = _follow;
        Relayout();
        if (atBottom) _offset = _target = MaxOffset;
        else _offset = _target = Math.Clamp(_offset, 0, MaxOffset);
    }

    // ---- scrolling ----

    private void Animate()
    {
        float diff = _target - _offset;
        if (Math.Abs(diff) < 0.5f)
        {
            _offset = _target;
            _animation.Stop();
        }
        else
        {
            _offset += diff * 0.22f; // ease out
        }
        Invalidate();
    }

    private void ScrollBy(float delta)
    {
        _target = Math.Clamp(_target + delta, 0, MaxOffset);
        _follow = _target >= MaxOffset - FollowSlack;
        if (_follow) _newBelow = false;
        _animation.Start();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        ScrollBy(-e.Delta / 120f * Pad(60));
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Up or Keys.Down or Keys.PageUp or Keys.PageDown or Keys.Home or Keys.End || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.KeyCode)
        {
            case Keys.Up: ScrollBy(-Pad(40)); break;
            case Keys.Down: ScrollBy(Pad(40)); break;
            case Keys.PageUp: ScrollBy(-ClientSize.Height * 0.9f); break;
            case Keys.PageDown: ScrollBy(ClientSize.Height * 0.9f); break;
            case Keys.Home: ScrollBy(-_contentHeight); break;
            case Keys.End: ScrollToLatest(); break;
        }
    }

    private Rectangle ThumbRect()
    {
        if (_contentHeight <= ClientSize.Height) return Rectangle.Empty;
        int track = ClientSize.Height - Pad(8);
        int thumb = Math.Max(Pad(32), (int)(track * (ClientSize.Height / (float)_contentHeight)));
        int top = Pad(4) + (int)((track - thumb) * (_offset / Math.Max(1, MaxOffset)));
        return new Rectangle(ClientSize.Width - Pad(9), top, Pad(5), thumb);
    }

    private Rectangle LatestButtonRect()
    {
        if (!_newBelow || _follow || _offset >= MaxOffset - FollowSlack) return Rectangle.Empty;
        var size = new Size(Pad(104), Pad(30));
        return new Rectangle((ClientSize.Width - size.Width) / 2, ClientSize.Height - size.Height - Pad(14), size.Width, size.Height);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (e.Button == MouseButtons.Left && LatestButtonRect().Contains(e.Location))
        {
            ScrollToLatest();
            return;
        }
        if (e.Button == MouseButtons.Left && SpeakerNameAt(e.Location) is { } speaker)
        {
            RenameRequested?.Invoke(speaker);
            return;
        }
        var thumb = ThumbRect();
        if (e.Button == MouseButtons.Left && thumb != Rectangle.Empty && e.X >= ClientSize.Width - Pad(14))
        {
            if (!thumb.Contains(e.Location)) // click on the track: jump there
                ScrollBy((e.Y - thumb.Top - thumb.Height / 2f) * (_contentHeight / (float)ClientSize.Height));
            _draggingBar = true;
            _dragStartY = e.Y;
            _dragStartOffset = _target;
            return;
        }
        if (e.Button == MouseButtons.Right)
        {
            _menuBlock = _blocks.FirstOrDefault(b => e.Y + _offset >= b.Top && e.Y + _offset < b.Top + b.Height);
            _menu.Items[0].Enabled = _menuBlock != null;
            _menu.Items[3].Enabled = _menuBlock?.Speaker != null;
            _menu.Show(this, e.Location);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_draggingBar)
        {
            float perPixel = _contentHeight / (float)Math.Max(1, ClientSize.Height);
            _target = _offset = Math.Clamp(_dragStartOffset + (e.Y - _dragStartY) * perPixel, 0, MaxOffset);
            _follow = _target >= MaxOffset - FollowSlack;
            if (_follow) _newBelow = false;
            Invalidate();
        }
        Cursor = LatestButtonRect().Contains(e.Location) || SpeakerNameAt(e.Location) != null ? Cursors.Hand : Cursors.Default;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        _draggingBar = false;
    }

    /// <summary>The speaker whose avatar or name is under <paramref name="p"/>, if any.</summary>
    private string? SpeakerNameAt(Point p)
    {
        float y = p.Y + _offset;
        var block = _blocks.FirstOrDefault(b => b.StartsGroup && b.Kind != BlockKind.Note && y >= b.Top && y < b.Top + HeaderHeight + Pad(4));
        if (block?.Speaker == null) return null;
        int nameWidth = TextRenderer.MeasureText(DisplayName(block.Speaker) ?? "", Fonts.BodyStrong).Width;
        return p.X >= Pad(16) && p.X <= TextLeft + nameWidth ? block.Speaker : null;
    }

    // ---- drawing ----

    protected override void OnPaint(PaintEventArgs e)
    {
        var c = Theme.Colors;
        var g = e.Graphics;
        g.Clear(c.Surface);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        if (_blocks.Count == 0)
        {
            TextRenderer.DrawText(g, Placeholder, Fonts.Reading, ClientRectangle, c.SubtleText,
                                  TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
            return;
        }

        int offset = (int)Math.Round(_offset);
        foreach (var block in _blocks)
        {
            int top = block.Top - offset;
            if (top > ClientSize.Height) break;
            if (top + block.Height < 0) continue;
            DrawBlock(g, block, top);
        }

        var thumb = ThumbRect();
        if (thumb != Rectangle.Empty)
        {
            using var brush = new SolidBrush(Color.FromArgb(_draggingBar ? 160 : 90, c.SubtleText));
            using var path = ModernButton.RoundedRect(thumb, thumb.Width / 2f);
            g.FillPath(brush, path);
        }

        var latest = LatestButtonRect();
        if (latest != Rectangle.Empty)
        {
            using (var path = ModernButton.RoundedRect(latest, latest.Height / 2f))
            using (var brush = new SolidBrush(c.Accent))
                g.FillPath(brush, path);
            var icons = Fonts.Icons(9f);
            var iconRect = new Rectangle(latest.X + Pad(12), latest.Y, Pad(16), latest.Height);
            TextRenderer.DrawText(g, Glyphs.Down, icons, iconRect, c.AccentText, TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            TextRenderer.DrawText(g, "Latest", Fonts.BodyStrong, new Rectangle(iconRect.Right + Pad(4), latest.Y, latest.Width, latest.Height),
                                  c.AccentText, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
        }
    }

    private void DrawBlock(Graphics g, Block block, int top)
    {
        var c = Theme.Colors;
        int left = Pad(16);
        if (block.Kind == BlockKind.Note)
        {
            var icons = Fonts.Icons(11f);
            TextRenderer.DrawText(g, Glyphs.Info, icons, new Rectangle(left + Pad(6), top + 1, Avatar, Pad(20)), c.Danger, TextFormatFlags.Left);
            TextRenderer.DrawText(g, block.Text, Fonts.Reading, new Rectangle(TextLeft, top, TextWidth, block.Height), c.Danger,
                                  TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
            return;
        }

        Color speakerColor = SpeakerColor(block.Speaker);
        int textTop = top;
        if (block.StartsGroup)
        {
            // avatar: coloured circle with the initial
            var circle = new Rectangle(left, top, Avatar, Avatar);
            using (var brush = new SolidBrush(Theme.Blend(speakerColor, c.Surface, Theme.IsDark ? 0.55 : 0.82)))
                g.FillEllipse(brush, circle);
            string? display = DisplayName(block.Speaker);
            // "Person 3" shows its number; a real name its first letter.
            string initial = display is { Length: > 0 } s
                ? s.StartsWith("Person ", StringComparison.Ordinal) && int.TryParse(s.AsSpan(7), out int n) ? n.ToString() : s[..1].ToUpperInvariant()
                : "•";
            TextRenderer.DrawText(g, initial, Fonts.BodyStrong, circle, speakerColor,
                                  TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            string name = display ?? "Speaker";
            var nameSize = TextRenderer.MeasureText(g, name, Fonts.BodyStrong, Size.Empty, TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, name, Fonts.BodyStrong, new Point(TextLeft, top + Pad(1)), speakerColor, TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, Transcript.FormatTime(block.Time), Fonts.Small,
                                  new Point(TextLeft + nameSize.Width + Pad(8), top + Pad(3)), c.SubtleText, TextFormatFlags.NoPadding);
            textTop += HeaderHeight;
        }

        bool draft = block.Kind == BlockKind.Draft;
        TextRenderer.DrawText(g, block.Text, draft ? Fonts.ReadingItalic : Fonts.Reading,
                              new Rectangle(TextLeft, textTop, TextWidth, block.Height), draft ? c.SubtleText : c.Text,
                              TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
    }

    /// <summary>Me and Them always get the first two colours; other speakers the next ones in order of appearance.</summary>
    private Color SpeakerColor(string? speaker)
    {
        var palette = Theme.Colors.Speakers;
        if (speaker == Transcript.Me) return palette[0];
        if (speaker == Transcript.Them) return palette[1];
        string key = speaker ?? "";
        if (!_speakerColors.TryGetValue(key, out int index))
            _speakerColors[key] = index = 2 + _speakerColors.Count % (palette.Length - 2);
        return palette[index];
    }

    private static void TryCopy(string text)
    {
        try
        {
            Clipboard.SetText(text.TrimEnd(' ', '…'));
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _animation.Dispose();
            _menu.Dispose();
        }
        base.Dispose(disposing);
    }
}
