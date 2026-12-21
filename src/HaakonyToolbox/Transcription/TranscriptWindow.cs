using System.Diagnostics;
using HaakonyToolbox.Ui;

namespace HaakonyToolbox.Transcription;

/// <summary>The live transcript: a header with the recording state and actions, and the transcript below.</summary>
internal sealed class TranscriptWindow : Form
{
    private readonly TranscriptionSession _session;
    private readonly TranscriptView _view = new() { Dock = DockStyle.Fill };
    private readonly Label _title = new() { AutoSize = true, Font = Fonts.Subtitle, Margin = new Padding(0) };
    private readonly Label _detail = new() { AutoSize = true, Font = Fonts.Small, Margin = new Padding(0, 2, 0, 0) };
    private readonly RecordingDot _dot = new();
    private readonly ModernButton _stop = new("Stop", ButtonKind.Danger, Glyphs.Stop);
    private readonly ModernButton _copy = new("", ButtonKind.Ghost, Glyphs.Copy);
    private readonly ModernButton _open = new("", ButtonKind.Ghost, Glyphs.OpenFile);
    private readonly ModernButton _folder = new("", ButtonKind.Ghost, Glyphs.Folder);
    private readonly ToggleSwitch _saveAudio = new("Save audio");
    private readonly ToolTip _toolTip = new();
    private readonly Assistant.CallAssistant? _assistant;
    private readonly Assistant.AssistantPanel _assistantPanel = new();
    private readonly ToggleSwitch _assistantOn = new("Assistant");
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 250 };
    private readonly HelpDesk.HelpDeskService? _helpDesk;
    private readonly HelpDesk.HelpDeskCall? _call;
    private readonly Label _helpDeskState = new() { AutoSize = true, Font = Fonts.Small, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 8, 0) };
    private readonly ModernButton _openHelpDesk = new("Open in HelpDesk", ButtonKind.Standard, Glyphs.Globe);
    private readonly ToggleSwitch _pauseAI = new("Pause AI");
    private string _engineStatus = "Starting the speech engine…";
    private string _flash = "";
    private DateTime _flashUntil;
    private bool _stopped;   // Stop pressed
    private bool _finished;  // and everything transcribed and saved
    private bool _closeAfterStop;

    public event Action? StopFinished;

    public TranscriptWindow(TranscriptionSession session, Icon icon, Assistant.CallAssistant? assistant = null,
                            HelpDesk.HelpDeskService? helpDesk = null, HelpDesk.HelpDeskCall? call = null)
    {
        _session = session;
        _assistant = assistant;
        if (call?.Id != null)
        {
            _helpDesk = helpDesk;
            _call = call;
        }
        Text = assistant != null ? "Call - Haakony Toolbox" : "Transcription - Haakony Toolbox";
        Icon = icon;
        Theme.Apply(this);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.Manual;
        Size = assistant != null
            ? new Size(LogicalToDeviceUnits(1060), LogicalToDeviceUnits(700))
            : new Size(LogicalToDeviceUnits(560), LogicalToDeviceUnits(620));
        MinimumSize = new Size(LogicalToDeviceUnits(420), LogicalToDeviceUnits(320));
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 800);
        Location = new Point(area.Right - Width - 24, area.Bottom - Height - 24);

        Controls.Add(BuildBody());
        Controls.Add(BuildHeader());

        _view.Placeholder = "Listening…\nText appears as people talk.";
        _view.CopyAllRequested += CopyAll;
        _stop.Click += async (_, _) => await StopAsync();
        _copy.Click += (_, _) => CopyAll();
        _open.Click += (_, _) => OpenFile();
        _folder.Click += (_, _) => ShowInFolder();
        _saveAudio.Checked = session.SaveAudio;
        _saveAudio.CheckedChanged += (_, _) => _session.SaveAudio = _saveAudio.Checked;
        _toolTip.SetToolTip(_copy, "Copy the whole transcript");
        _toolTip.SetToolTip(_open, "Open the transcript file");
        _toolTip.SetToolTip(_folder, "Show the files in Explorer");
        _toolTip.SetToolTip(_saveAudio, "Keep the audio as an .m4a next to the transcript. The whole conversation is kept, even if you turn this on near the end.");
        _tick.Tick += (_, _) => UpdateStatus();

        session.SegmentAdded += (_, _) => _view.SetSegments(_session.Transcript.Segments);
        session.DraftChanged += (side, speaker, start, text, chunk) => _view.SetDraft(side, speaker, start, text, chunk);
        session.SentenceFinished += (side, chunk) => _view.ClearDraft(side, chunk);
        session.SpeakersChanged += _view.RefreshNames;
        _view.DisplayName = _session.Transcript.DisplayName;
        _view.RenameRequested += Rename;
        session.StatusChanged += text =>
        {
            _engineStatus = text;
            UpdateStatus();
        };
        if (assistant != null) WireAssistant(assistant);
        if (_helpDesk != null) WireHelpDesk(_helpDesk);
        session.Problem += text =>
        {
            _engineStatus = "";
            _view.AddNote(_session.Elapsed, text);
        };
        UpdateStatus();
        _tick.Start();
        ActiveControl = _view;
    }

    public bool IsStopped => _stopped;
    public bool IsFinished => _finished;

    private Control BuildHeader()
    {
        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 3,
            RowCount = 2,
            Padding = new Padding(LogicalToDeviceUnits(16), LogicalToDeviceUnits(12), LogicalToDeviceUnits(12), LogicalToDeviceUnits(8)),
            BackColor = Theme.Colors.Window,
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _dot.Margin = new Padding(0, LogicalToDeviceUnits(4), LogicalToDeviceUnits(10), 0);
        var titles = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        titles.Controls.AddRange([_title, _detail]);
        _stop.Anchor = AnchorStyles.Right | AnchorStyles.Top;

        var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Right, Margin = new Padding(0, LogicalToDeviceUnits(8), 0, 0) };
        _saveAudio.Margin = new Padding(LogicalToDeviceUnits(8), LogicalToDeviceUnits(4), 0, 0);
        actions.Controls.AddRange([_copy, _open, _folder, _saveAudio]);
        if (_assistant != null)
        {
            _assistantOn.Margin = new Padding(LogicalToDeviceUnits(8), LogicalToDeviceUnits(4), 0, 0);
            actions.Controls.Add(_assistantOn);
        }

        header.Controls.Add(_dot, 0, 0);
        header.Controls.Add(titles, 1, 0);
        header.Controls.Add(_stop, 2, 0);
        header.Controls.Add(actions, 0, 1);
        header.SetColumnSpan(actions, 3);
        if (_helpDesk != null)
        {
            // The call also goes to HelpDesk: where it stands, its page there, and Pause AI.
            header.RowCount = 3;
            var bar = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Left, Margin = new Padding(0, LogicalToDeviceUnits(6), 0, 0) };
            _pauseAI.Margin = new Padding(LogicalToDeviceUnits(8), LogicalToDeviceUnits(4), 0, 0);
            bar.Controls.AddRange([_helpDeskState, _openHelpDesk, _pauseAI]);
            header.Controls.Add(bar, 0, 2);
            header.SetColumnSpan(bar, 3);
        }
        return header;
    }

    private Control BuildBody()
    {
        // The transcript sits on a card with a little space around it.
        var host = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(LogicalToDeviceUnits(12), 0, LogicalToDeviceUnits(12), LogicalToDeviceUnits(12)),
            BackColor = Theme.Colors.Window,
        };
        var card = new RoundedPanel { Dock = DockStyle.Fill };
        card.Controls.Add(_view);
        if (_assistant == null)
        {
            host.Controls.Add(card);
            return host;
        }

        // On a call: the transcript on the left, the assistant on the right.
        var columns = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.Colors.Window, Margin = new Padding(0) };
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        columns.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        card.Margin = new Padding(0, 0, LogicalToDeviceUnits(6), 0);
        var assistantCard = new RoundedPanel { Dock = DockStyle.Fill, Margin = new Padding(LogicalToDeviceUnits(6), 0, 0, 0) };
        _assistantPanel.Dock = DockStyle.Fill;
        assistantCard.Controls.Add(_assistantPanel);
        columns.Controls.Add(card, 0, 0);
        columns.Controls.Add(assistantCard, 1, 0);
        host.Controls.Add(columns);
        return host;
    }

    private void UpdateStatus()
    {
        var c = Theme.Colors;
        string time = Transcript.FormatTime(_session.Elapsed);
        _dot.Recording = !_stopped;
        _title.Text = _finished ? $"Done · {time}" : _stopped ? $"Finishing… · {time}" : $"Recording · {time}";
        _title.ForeColor = c.Text;

        var parts = new List<string>();
        if (DateTime.Now < _flashUntil) parts.Add(_flash);
        else
        {
            if (_session.DeviceInUse != null) parts.Add(_session.DeviceInUse);
            if (_session.FinalEngineInUse != null) parts.Add("final text: " + _session.FinalEngineInUse);
            if (_engineStatus.Length > 0 && !_stopped) parts.Add(_engineStatus);
            if (_session.Waiting > 0) parts.Add($"{_session.Waiting} waiting");
            if (_finished) parts.Add(_session.AudioPath != null ? "audio saved as " + Path.GetFileName(_session.AudioPath) : "transcript saved");
            else if (_stopped && _session.SaveAudio) parts.Add("saving audio…");
            if (parts.Count == 0) parts.Add("Listening");
        }
        _detail.Text = string.Join("  ·  ", parts);
        _detail.ForeColor = c.SubtleText;
    }

    private void WireAssistant(Assistant.CallAssistant assistant)
    {
        var view = _assistantPanel.View;
        var backend = assistant.Backend;
        view.SetSource(backend.Name + (backend.SendsTo != null ? $" · the transcript is sent to {backend.SendsTo}" : " · stays on this PC"));
        _assistantOn.Checked = true;
        _toolTip.SetToolTip(_assistantOn, backend.SendsTo != null
            ? $"Turn off to stop sending the call to {backend.SendsTo}, for example while the caller gives personal details."
            : "Turn off to pause the suggestions.");
        _assistantOn.CheckedChanged += (_, _) => assistant.Paused = !_assistantOn.Checked;
        _session.SegmentAdded += (_, _) => assistant.TranscriptChanged();
        _session.SpeakersChanged += assistant.TranscriptChanged;
        assistant.Updated += view.SetInsight;
        assistant.StatusChanged += view.SetStatus;
        assistant.Failed += view.SetError;
        view.Notice += Flash;
    }

    private void WireHelpDesk(HelpDesk.HelpDeskService helpDesk)
    {
        _toolTip.SetToolTip(_openHelpDesk, "Open this call in HelpDesk: suggested answers, solutions and the chat");
        _toolTip.SetToolTip(_pauseAI, "While on, HelpDesk still shows what's said but doesn't send it to its language model, for example while the caller gives personal details.");
        _openHelpDesk.Click += (_, _) =>
        {
            if (!helpDesk.OpenScreen()) Flash("HelpDesk hasn't sent the call's page yet");
        };
        _pauseAI.CheckedChanged += (_, _) => helpDesk.Link.PauseAI(_pauseAI.Checked);
        helpDesk.Changed += UpdateHelpDesk;
        UpdateHelpDesk();
    }

    private void UpdateHelpDesk()
    {
        if (_helpDesk == null || IsDisposed) return;
        var status = _helpDesk.Status;
        bool live = status.Call != null && status.Call == _call?.Id;
        string state = status.State switch
        {
            HelpDesk.HelpDeskState.Connected => "connected",
            HelpDesk.HelpDeskState.Connecting => "connecting…",
            HelpDesk.HelpDeskState.Disconnected => "disconnected",
            _ => "off",
        };
        var parts = new List<string> { "HelpDesk: " + state };
        if (status.Pending > 0 && status.State != HelpDesk.HelpDeskState.Connected) parts.Add($"{status.Pending} waiting");
        if (!live) parts.Add(_finished ? "call ended" : "not sending");
        else if (status.Paused) parts.Add("AI paused");
        _helpDeskState.Text = string.Join("  ·  ", parts);
        _helpDeskState.ForeColor = status.State == HelpDesk.HelpDeskState.Disconnected ? Theme.Colors.Danger : Theme.Colors.SubtleText;
        _toolTip.SetToolTip(_helpDeskState, status.Error.Length > 0 ? status.Error
            : status.Pending > 0 ? $"{status.Pending} messages waiting for HelpDesk to confirm them" : "Only text is sent to HelpDesk, never audio.");
        _openHelpDesk.Enabled = status.Screen.Length > 0;
        _pauseAI.Enabled = live;
        if (live && _pauseAI.Checked != status.Paused) _pauseAI.Checked = status.Paused;
    }

    private void Flash(string text)
    {
        _flash = text;
        _flashUntil = DateTime.Now.AddSeconds(2.5);
        UpdateStatus();
    }

    public async Task StopAsync()
    {
        if (_stopped) return;
        _stopped = true;
        _stop.Enabled = false;
        _saveAudio.Enabled = false; // decided now: what happens to the audio when the last text is in
        UpdateStatus();
        await _session.StopAsync();
        _view.ClearAllDrafts();
        _stop.Visible = false;
        _engineStatus = "";
        _finished = true;
        _tick.Stop();
        UpdateStatus();
        _call?.End();
        UpdateHelpDesk();
        if (_session.Transcript.Segments.Count == 0) _view.Placeholder = "Nothing was transcribed.";
        _view.Invalidate();
        StopFinished?.Invoke();
        if (_closeAfterStop) Close();
    }

    private void Rename(string speaker)
    {
        using var dialog = new RenameSpeakerDialog(speaker, _session.Transcript.DisplayName(speaker) ?? speaker);
        if (dialog.ShowDialog(this) == DialogResult.OK) _session.RenameSpeaker(speaker, dialog.SpeakerName);
    }

    private void CopyAll()
    {
        try
        {
            Clipboard.SetText(_session.Transcript.ToText(_session.Started, _session.Details()));
            Flash("Copied the transcript");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            Flash("The clipboard is busy; try again");
        }
    }

    private void OpenFile()
    {
        if (File.Exists(_session.FilePath))
            Process.Start(new ProcessStartInfo(_session.FilePath) { UseShellExecute = true });
    }

    private void ShowInFolder()
    {
        string? file = _session.AudioPath ?? (File.Exists(_session.FilePath) ? _session.FilePath : null);
        if (file != null) Process.Start("explorer.exe", $"/select,\"{file}\"");
    }

    protected override async void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (_finished) return;
        // Closing the window stops the recording; finish transcribing first so nothing is lost.
        e.Cancel = true;
        _closeAfterStop = true;
        if (!_stopped) await StopAsync(); // closes the window when done
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        if (_helpDesk != null) _helpDesk.Changed -= UpdateHelpDesk;
        _call?.Dispose();
        _tick.Dispose();
        _toolTip.Dispose();
        base.OnFormClosed(e);
    }

    /// <summary>A red dot that gently pulses while recording, grey when stopped.</summary>
    private sealed class RecordingDot : Control
    {
        private readonly System.Windows.Forms.Timer _pulse = new() { Interval = 50 };
        private double _phase;
        private bool _recording = true;

        public RecordingDot()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            Size = new Size(LogicalToDeviceUnits(14), LogicalToDeviceUnits(14));
            _pulse.Tick += (_, _) => { _phase += 0.12; Invalidate(); };
            _pulse.Start();
        }

        [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public bool Recording
        {
            get => _recording;
            set
            {
                if (_recording == value) return;
                _recording = value;
                if (value) _pulse.Start(); else _pulse.Stop();
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var c = Theme.Colors;
            e.Graphics.Clear(Parent?.BackColor ?? c.Window);
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            int alpha = _recording ? 150 + (int)(105 * (0.5 + 0.5 * Math.Sin(_phase))) : 255;
            using var brush = new SolidBrush(Color.FromArgb(alpha, _recording ? c.Danger : c.SubtleText));
            e.Graphics.FillEllipse(brush, 1, 1, Width - 3, Height - 3);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _pulse.Dispose();
            base.Dispose(disposing);
        }
    }
}
