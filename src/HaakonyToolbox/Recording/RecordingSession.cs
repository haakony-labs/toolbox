using System.Globalization;
using System.Runtime.InteropServices;
using HaakonyToolbox.Ui;

namespace HaakonyToolbox.Recording;

/// <summary>
/// One screen recording: the recorder, a red frame around the area and a small control bar with the time,
/// Stop and Discard. The frame and bar are excluded from capture, so they never appear in the video.
/// </summary>
internal sealed partial class RecordingSession : IDisposable
{
    private readonly ScreenRecorder _recorder;
    private readonly RecordingBar _bar;
    private readonly List<Form> _frame = [];
    private bool _stopping;

    /// <summary>The recording ended: the saved file, or null if it was discarded or failed (with the reason).</summary>
    public event Action<string?, string?>? Finished;

    public RecordingSession(Rectangle area, RecordingOptions options, string folder, Icon icon)
    {
        string name = "Recording " + DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture) + ".mp4";
        _recorder = new ScreenRecorder(area, Path.Combine(folder, name), options);
        _bar = new RecordingBar(icon, () => _recorder.Elapsed);
        _bar.StopClicked += () => _ = StopAsync(keep: true);
        _bar.DiscardClicked += () => _ = StopAsync(keep: false);
    }

    public bool IsRecording => !_stopping;
    public IReadOnlyList<string> Warnings => _recorder.Warnings;

    public void Start()
    {
        _recorder.Start();
        ShowFrame(_recorder.Area);
        _bar.ShowNear(_recorder.Area);
        foreach (var form in _frame.Append(_bar)) ExcludeFromCapture(form.Handle);
    }

    public async Task StopAsync(bool keep)
    {
        if (_stopping) return;
        _stopping = true;
        _bar.SetFinishing();
        string? path = null, error = null;
        try
        {
            path = await Task.Run(_recorder.Stop); // finishing the file can take a moment
            if (!keep)
            {
                File.Delete(path);
                path = null;
            }
        }
        catch (Exception ex) when (ex is IOException or COMException or UnauthorizedAccessException)
        {
            error = ex.Message;
        }
        foreach (var form in _frame) form.Close();
        _bar.Close();
        Finished?.Invoke(path, error);
    }

    private void ShowFrame(Rectangle area)
    {
        const int thickness = 3;
        var outer = Rectangle.Inflate(area, thickness, thickness);
        foreach (var edge in new[]
                 {
                     new Rectangle(outer.Left, outer.Top, outer.Width, thickness),
                     new Rectangle(outer.Left, area.Bottom, outer.Width, thickness),
                     new Rectangle(outer.Left, area.Top, thickness, area.Height),
                     new Rectangle(area.Right, area.Top, thickness, area.Height),
                 })
        {
            var bar = new FrameEdge { Bounds = edge };
            bar.Show();
            bar.Bounds = edge; // Show can move a form; put it back exactly
            _frame.Add(bar);
        }
    }

    /// <summary>Windows 10 2004+ leaves the window out of screenshots and recordings (older ones show it).</summary>
    private static void ExcludeFromCapture(nint hwnd) => SetWindowDisplayAffinity(hwnd, 0x11); // WDA_EXCLUDEFROMCAPTURE

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowDisplayAffinity(nint hwnd, uint affinity);

    public void Dispose()
    {
        _recorder.Dispose();
        foreach (var form in _frame) form.Dispose();
        _bar.Dispose();
    }

    /// <summary>A red line of the frame: always on top, never takes clicks or focus.</summary>
    private sealed class FrameEdge : Form
    {
        public FrameEdge()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = Color.FromArgb(232, 17, 35);
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80 | 0x20 | 0x08000000; // WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE
                return cp;
            }
        }
    }
}

/// <summary>The floating bar during a recording: a red dot, the time, Stop and Discard.</summary>
internal sealed class RecordingBar : Form
{
    private readonly Func<TimeSpan> _elapsed;
    private readonly Label _time = new() { AutoSize = true, Font = Fonts.BodyStrong, Margin = new Padding(4, 9, 10, 0) };
    private readonly Label _dot = new() { AutoSize = true, Text = "●", Font = new Font(Fonts.Body.FontFamily, 12f), ForeColor = Color.FromArgb(232, 17, 35), Margin = new Padding(8, 5, 0, 0) };
    private readonly ModernButton _stop = new("Stop", ButtonKind.Danger, Glyphs.Stop);
    private readonly ModernButton _discard = new("", ButtonKind.Ghost, Glyphs.Delete);
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 500 };
    private readonly ToolTip _tips = new();
    private bool _blink;

    public event Action? StopClicked;
    public event Action? DiscardClicked;

    public RecordingBar(Icon icon, Func<TimeSpan> elapsed)
    {
        _elapsed = elapsed;
        Text = "Recording - Haakony Toolbox";
        Icon = icon;
        Theme.Apply(this);
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = Theme.Colors.Surface;
        Padding = new Padding(6);

        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Theme.Colors.Surface, Location = new Point(6, 6) };
        _time.ForeColor = Theme.Colors.Text;
        row.Controls.AddRange([_dot, _time, _stop, _discard]);
        Controls.Add(row);
        _tips.SetToolTip(_stop, "Stop and save (or press the recording shortcut again)");
        _tips.SetToolTip(_discard, "Stop and throw the recording away");
        _stop.Click += (_, _) => StopClicked?.Invoke();
        _discard.Click += (_, _) => DiscardClicked?.Invoke();
        _tick.Tick += (_, _) => UpdateTime();
        UpdateTime();
        _tick.Start();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80; // WS_EX_TOOLWINDOW: not in Alt+Tab
            cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.RoundCorners(Handle);
    }

    /// <summary>Just below the area, or above it, or inside its bottom edge when the area fills the screen.</summary>
    public void ShowNear(Rectangle area)
    {
        Show();
        var screen = Screen.FromRectangle(area).WorkingArea;
        int x = Math.Clamp(area.Left + (area.Width - Width) / 2, screen.Left, screen.Right - Width);
        int y = area.Bottom + 12 + Height <= screen.Bottom ? area.Bottom + 12
              : area.Top - 12 - Height >= screen.Top ? area.Top - 12 - Height
              : area.Bottom - Height - 24;
        Location = new Point(x, Math.Clamp(y, screen.Top, screen.Bottom - Height));
    }

    public void SetFinishing()
    {
        _stop.Enabled = _discard.Enabled = false;
        _stop.Text = "Saving…";
        _tick.Stop();
    }

    private void UpdateTime()
    {
        var t = _elapsed();
        _time.Text = t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
        _blink = !_blink;
        _dot.ForeColor = _blink ? Color.FromArgb(232, 17, 35) : Theme.Blend(Color.FromArgb(232, 17, 35), Theme.Colors.Surface, 0.6);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _tick.Dispose();
        _tips.Dispose();
        base.OnFormClosed(e);
    }
}

internal static class RecordingFiles
{
    public static string DefaultFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Haakony Toolbox");

    public static string ResolveFolder(string? configured) =>
        string.IsNullOrWhiteSpace(configured) ? DefaultFolder : Environment.ExpandEnvironmentVariables(configured.Trim());
}
