using System.Diagnostics;
using HaakonyToolbox.Capture;
using HaakonyToolbox.Config;
using HaakonyToolbox.App;
using HaakonyToolbox.Assistant;
using HaakonyToolbox.Transcription;
using HaakonyToolbox.Ui;

namespace HaakonyToolbox.Settings;

/// <summary>
/// The app's main window: Clipboard (history and snippets), Transcriptions and Captures, and below a
/// "Settings" heading a page per feature. Settings take effect when Save succeeds.
/// </summary>
internal sealed partial class AppWindow : Form
{
    public delegate IReadOnlyDictionary<HotkeyAction, string> ApplyHandler(AppConfig config, bool startWithWindows);

    public const string ClipboardPage = "Clipboard";
    public const string TranscriptionsPage = "Transcriptions";
    public const string CapturesPage = "Captures";
    private const string SettingsHeading = "Settings";

    private readonly ApplyHandler _apply;
    private readonly Action<bool> _setHotkeysSuspended;
    private readonly SpeechAssets _speech;
    private readonly Func<bool> _isTranscribing;
    private readonly Icon _icon;
    private readonly AppServices _services;
    private readonly Panel _footer = new();
    private readonly ModernButton _save = new("Save", ButtonKind.Accent);
    private AppConfig _base;
    private bool _baseStartWithWindows;

    private readonly NavigationView _nav = new();

    private readonly HotkeyBox _nextBox = new() { Width = 200 };
    private readonly HotkeyBox _previousBox = new() { Width = 200 };
    private readonly HotkeyBox _clipboardBox = new() { Width = 200 };
    private readonly HotkeyBox _captureBox = new() { Width = 200 };
    private readonly HotkeyBox _transcriptionBox = new() { Width = 200 };
    private readonly HotkeyBox _recordingBox = new() { Width = 200 };

    // Screen recording
    private readonly CheckBox _recordingEnabled = new ToggleSwitch("Screen recording");
    private readonly TextBox _recordingFolder = new() { Width = 280, Anchor = AnchorStyles.Left };
    private readonly ModernButton _recordingBrowse = new("Browse…") { Anchor = AnchorStyles.Left };
    private readonly CheckBox _recordMicrophone = NewCheck("Record the microphone", indent: true);
    private readonly CheckBox _recordComputerSound = NewCheck("Record the computer's sound", indent: true);
    private readonly CheckBox _recordCursor = NewCheck("Show the mouse pointer", indent: true);
    private readonly ComboBox _recordingFps = NewCombo(300);

    // General
    private readonly CheckBox _startWithWindows = new ToggleSwitch("Start Haakony Toolbox when I sign in to Windows");

    // Window switching
    private readonly CheckBox _switchingEnabled = new ToggleSwitch("Same-app window switching");
    private readonly CheckBox _includeMinimized = NewCheck("Include minimized windows", indent: true);

    // Clipboard history
    private readonly CheckBox _clipboardEnabled = new ToggleSwitch("Clipboard history");
    private readonly NumericUpDown _historySize = new()
    {
        Minimum = AppConfig.MinHistorySize,
        Maximum = AppConfig.MaxHistorySize,
        Width = 56,
        Anchor = AnchorStyles.Left,
    };
    private readonly CheckBox _keepImages = NewCheck("Keep copied images", indent: true);
    private readonly CheckBox _keepFiles = NewCheck("Keep copied files", indent: true);
    private readonly RadioButton _atCaret = NewRadio("At the text cursor when the app reports one");
    private readonly RadioButton _atMouse = NewRadio("Always at the mouse pointer");
    private readonly CheckBox _pasteAfterPick = NewCheck("Paste right away when an entry is picked", indent: true);

    // Screenshots
    private readonly CheckBox _captureEnabled = new ToggleSwitch("Screen capture");
    private readonly CheckBox _autoSave = NewCheck("Also save every screenshot to a folder", indent: true);
    private readonly TextBox _captureFolder = new() { Width = 280, Anchor = AnchorStyles.Left };
    private readonly ModernButton _captureBrowse = new("Browse…") { Anchor = AnchorStyles.Left };
    private readonly LinkLabel _printScreenNote = new()
    {
        LinkColor = Theme.Colors.Accent,
        ActiveLinkColor = Theme.Colors.Accent,
        AutoSize = true,
        MaximumSize = new Size(440, 0),
        Margin = new Padding(20, 6, 3, 3),
        Visible = false,
    };

    // Transcription
    private readonly CheckBox _transcriptionEnabled = new ToggleSwitch("Transcription");
    private readonly ComboBox _model = NewCombo(240);
    private readonly Label _modelStatus = new() { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(8, 7, 3, 3) };
    private readonly ModernButton _download = new("Download…", ButtonKind.Accent, Glyphs.Download) { Anchor = AnchorStyles.Left };
    private readonly ModernButton _remove = new("Remove", ButtonKind.Standard, Glyphs.Delete) { Anchor = AnchorStyles.Left };
    private readonly Label _modelInfo = new() { AutoSize = true, MaximumSize = new Size(440, 0), ForeColor = SystemColors.GrayText, Margin = new Padding(20, 0, 3, 6) };
    private readonly ComboBox _language = NewCombo(240);
    private readonly ComboBox _microphone = NewCombo(300);
    private readonly CheckBox _computerAudio = NewCheck("Also record the computer's sound (calls, videos) as \"Them\"", indent: true);
    private readonly ComboBox _device = NewCombo(300);
    private readonly CheckBox _bestAccuracy = NewCheck($"Best accuracy: finished sentences by Whisper {SpeechModels.Accurate.Name}", indent: true);
    private readonly CheckBox _speakerRecognition = NewCheck("Tell speakers apart by voice (\"Person 1\", \"Person 2\"…; you can rename them)", indent: true);
    private readonly CheckBox _liveDrafts = NewCheck("Show live text while people talk (replaced by the finished sentence)", indent: true);
    private readonly CheckBox _saveRecordings = NewCheck("Save the audio recording too (.m4a, about 14 MB an hour)", indent: true);
    private readonly TextBox _transcriptFolder = new() { Width = 280, Anchor = AnchorStyles.Left };
    private readonly ModernButton _transcriptBrowse = new("Browse…") { Anchor = AnchorStyles.Left };
    private readonly Label _diskUse = new() { AutoSize = true, MaximumSize = new Size(470, 0), ForeColor = SystemColors.GrayText, Margin = new Padding(20, 3, 3, 3) };
    private readonly ModernButton _removeAll = new("Remove all speech files", ButtonKind.Standard, Glyphs.Delete) { Anchor = AnchorStyles.Left };

    // Call assistant
    private readonly CheckBox _assistantEnabled = new ToggleSwitch("Call assistant");
    private readonly RadioButton _useLocal = NewRadio($"On this PC ({AssistantBackends.LocalModel.Name})");
    private readonly RadioButton _useOllama = NewRadio("Ollama, on this PC or a server on your network");
    private readonly RadioButton _useClaude = NewRadio("Claude (Anthropic)");
    private readonly RadioButton _useOpenAi = NewRadio("OpenAI");
    private readonly Label _localStatus = new() { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(8, 7, 3, 3) };
    private readonly ModernButton _localDownload = new("Download…", ButtonKind.Accent, Glyphs.Download) { Anchor = AnchorStyles.Left };
    private readonly ModernButton _localRemove = new("Remove", ButtonKind.Standard, Glyphs.Delete) { Anchor = AnchorStyles.Left };
    private readonly TextBox _ollamaUrl = new() { Width = 300, Anchor = AnchorStyles.Left };
    private readonly ComboBox _ollamaModel = NewEditableCombo();
    private readonly TextBox _claudeKey = new() { Width = 300, Anchor = AnchorStyles.Left, UseSystemPasswordChar = true };
    private readonly ComboBox _claudeModel = NewEditableCombo();
    private readonly TextBox _openAiKey = new() { Width = 300, Anchor = AnchorStyles.Left, UseSystemPasswordChar = true };
    private readonly ComboBox _openAiModel = NewEditableCombo();
    private readonly ModernButton _forgetClaudeKey = new("Forget key") { Anchor = AnchorStyles.Left };
    private readonly ModernButton _forgetOpenAiKey = new("Forget key") { Anchor = AnchorStyles.Left };
    private readonly TextBox _knowledgeFolder = new() { Width = 280, Anchor = AnchorStyles.Left };
    private readonly ModernButton _knowledgeBrowse = new("Browse…") { Anchor = AnchorStyles.Left };
    private readonly ModernButton _tryAssistant = new("Try it", ButtonKind.Standard, Glyphs.Play) { Anchor = AnchorStyles.Left };
    private readonly Label _tryResult = new() { AutoSize = true, MaximumSize = new Size(450, 0), Margin = new Padding(20, 3, 3, 8) };
    private readonly List<Control> _localControls = [], _ollamaControls = [], _claudeControls = [], _openAiControls = [];

    private readonly Label _status = new() { AutoSize = true, Margin = new Padding(3, 8, 3, 0) };
    private readonly ErrorProvider _errors;
    private readonly ToolTip _toolTip = new();

    private bool _isActive;
    private bool _hotkeyBoxFocused;

    public AppWindow(AppConfig config, bool startWithWindows, Icon icon, ApplyHandler apply, Action<bool> setHotkeysSuspended,
                     SpeechAssets speech, Func<bool> isTranscribing, AppServices services, HelpDesk.HelpDeskService helpDesk)
    {
        _helpDesk = helpDesk;
        _apply = apply;
        _setHotkeysSuspended = setHotkeysSuspended;
        _speech = speech;
        _isTranscribing = isTranscribing;
        _icon = icon;
        _services = services;
        _base = config.Clone();
        _baseStartWithWindows = startWithWindows;
        _errors = new ErrorProvider(this) { BlinkStyle = ErrorBlinkStyle.NeverBlink };

        Text = "Haakony Toolbox";
        Icon = icon;
        Theme.Apply(this);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.Sizable;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(LogicalToDeviceUnits(1040), LogicalToDeviceUnits(700));
        MinimumSize = new Size(LogicalToDeviceUnits(780), LogicalToDeviceUnits(480));

        BuildLayout();
        LoadValues(config, startWithWindows);
        WireEvents();
        // Not a shortcut box: focusing one suspends the global hotkeys.
        ActiveControl = _nav;
    }

    /// <summary>Opens Settings on the Transcription page, e.g. when its files are missing.</summary>
    public void ShowTranscriptionTab() => _nav.Select(_nav.IndexOf("Transcription"));

    /// <summary>Shows a page by its title (an app page or a settings page).</summary>
    public void ShowPage(string title) => _nav.Select(_nav.IndexOf(title));

    /// <summary>The tray changed a setting (turned a feature on or off): show it, unless the user has
    /// unsaved changes here, which stay as they are.</summary>
    public void ReloadSettings(AppConfig config, bool startWithWindows)
    {
        if (HasUnsavedChanges()) return;
        _base = config.Clone();
        _baseStartWithWindows = startWithWindows;
        LoadValues(config, startWithWindows);
    }

    // ---- layout ----

    private void BuildLayout()
    {
        _nav.AddFillPage(ClipboardPage, Glyphs.Paste, new ClipboardPage(_services));
        _nav.AddFillPage(TranscriptionsPage, Glyphs.Microphone, new TranscriptionsPage(_services));
        _nav.AddFillPage(CapturesPage, Glyphs.Camera, new CapturesPage(_services));
        _nav.AddHeading(SettingsHeading);
        _nav.AddPage("General", Glyphs.Settings, BuildGeneral());
        _nav.AddPage("Window switching", Glyphs.SwitchApps, BuildSwitching());
        _nav.AddPage("Clipboard history", Glyphs.Paste, BuildClipboard());
        _nav.AddPage("Screenshots & recording", Glyphs.Camera, BuildScreenshots());
        _nav.AddPage("Transcription", Glyphs.Microphone, BuildTranscription());
        _nav.AddPage("Call assistant", Glyphs.Info, BuildAssistant());
        _nav.AddPage(HelpDeskPage, Glyphs.Headset, BuildHelpDesk());

        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            Dock = DockStyle.Right,
            AutoSize = true,
            WrapContents = false,
            Margin = new Padding(0),
        };
        var revert = new ModernButton("Revert");
        buttons.Controls.AddRange([_save, revert]);
        _status.Dock = DockStyle.Fill;
        _status.AutoSize = false;
        _status.TextAlign = ContentAlignment.MiddleLeft;

        // Footer (settings pages only): status on the left, buttons on the right, on a slightly raised bar.
        _footer.Dock = DockStyle.Bottom;
        _footer.Height = LogicalToDeviceUnits(58);
        _footer.Padding = new Padding(LogicalToDeviceUnits(20), LogicalToDeviceUnits(12), LogicalToDeviceUnits(14), LogicalToDeviceUnits(12));
        _footer.BackColor = Theme.Colors.Surface;
        _footer.Controls.Add(_status);
        _footer.Controls.Add(buttons);
        _nav.Dock = DockStyle.Fill;

        Controls.Add(_nav);
        Controls.Add(_footer);

        _save.Click += (_, _) =>
        {
            if (TryApply()) ShowStatus("Settings saved.", error: false);
        };
        revert.Click += (_, _) =>
        {
            _errors.Clear();
            LoadValues(_base, _baseStartWithWindows);
            ShowStatus("Changes undone.", error: false);
        };
        _nav.SelectedIndexChanged += UpdateFooter;
        UpdateFooter();
    }

    /// <summary>Save/Revert only belong to the settings pages; Enter saves only there too.</summary>
    private void UpdateFooter()
    {
        bool settings = _nav.SelectedIsUnder(SettingsHeading);
        _footer.Visible = settings;
        AcceptButton = settings ? _save : null;
        if (settings && _helpDeskTarget.Focused) AcceptButton = _helpDeskConnect; // Enter in the HelpDesk field connects
    }

    private bool HasUnsavedChanges() =>
        _startWithWindows.Checked != _baseStartWithWindows
        || _claudeKey.Text.Trim().Length > 0 || _openAiKey.Text.Trim().Length > 0
        || System.Text.Json.JsonSerializer.Serialize(Collect(), ConfigJsonContext.Default.AppConfig)
           != System.Text.Json.JsonSerializer.Serialize(_base, ConfigJsonContext.Default.AppConfig);

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && HasUnsavedChanges())
        {
            var answer = MessageBox.Show(this, "Save your changes to the settings?", "Haakony Toolbox",
                                         MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (answer == DialogResult.Cancel || (answer == DialogResult.Yes && !TryApply()))
            {
                e.Cancel = true;
                if (answer == DialogResult.Yes) _nav.Reveal(_status); // show the problem
                return;
            }
        }
        base.OnFormClosing(e);
    }

    private Control BuildGeneral()
    {
        var stack = NewStack();
        stack.Controls.Add(_startWithWindows);

        stack.Controls.Add(Heading("HelpDesk"));
        stack.Controls.Add(_helpDeskFeatures);
        stack.Controls.Add(Hint("For support teams with a HelpDesk server: adds a HelpDesk page here, where you link this PC, and sends the calls you transcribe to HelpDesk, which shows suggested answers, solutions and a chat. While off, nothing is sent to HelpDesk and its settings are hidden.", indent: 20));

        stack.Controls.Add(Heading("Shortcuts"));
        stack.Controls.Add(Hint("Every feature has its shortcuts on its own tab. Click a shortcut box and press the new keys; Backspace clears it."));
        var reset = new ModernButton("Reset all shortcuts to defaults") { Margin = new Padding(3, 6, 3, 3) };
        reset.Click += (_, _) =>
        {
            _nextBox.Value = Defaults.NextWindow;
            _previousBox.Value = Defaults.PreviousWindow;
            _clipboardBox.Value = Defaults.ClipboardPopup;
            _captureBox.Value = Defaults.ScreenCapture;
            _transcriptionBox.Value = Defaults.Transcription;
            _recordingBox.Value = Defaults.ScreenRecording;
            _errors.Clear();
            UpdatePrintScreenNote();
        };
        stack.Controls.Add(reset);

        stack.Controls.Add(Heading("Settings file"));
        stack.Controls.Add(Hint("Everything here is stored in " + ConfigStore.DefaultPath + "."));
        var openFolder = new LinkLabel { Text = "Open the settings folder", AutoSize = true, Margin = new Padding(3, 3, 3, 3), LinkColor = Theme.Colors.Accent, ActiveLinkColor = Theme.Colors.Accent, VisitedLinkColor = Theme.Colors.Accent };
        openFolder.LinkClicked += (_, _) => OpenFolder(ConfigStore.DefaultDirectory);
        stack.Controls.Add(openFolder);
        return stack;
    }

    private Control BuildSwitching()
    {
        var stack = NewStack();
        stack.Controls.Add(Hint("Cycles through the windows of the app you're in, like Alt+Tab but only for that app."));
        stack.Controls.Add(_switchingEnabled);
        stack.Controls.Add(HotkeyTable((HotkeyAction.NextWindow, _nextBox), (HotkeyAction.PreviousWindow, _previousBox)));
        stack.Controls.Add(_includeMinimized);
        return stack;
    }

    private Control BuildClipboard()
    {
        var stack = NewStack();
        stack.Controls.Add(Hint("Remembers what you copy so you can paste something you copied earlier."));
        stack.Controls.Add(_clipboardEnabled);
        stack.Controls.Add(HotkeyTable((HotkeyAction.ClipboardPopup, _clipboardBox)));
        var sizeRow = Row(20);
        sizeRow.Controls.Add(new Label { Text = "Entries to keep:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 6, 0) });
        sizeRow.Controls.Add(_historySize);
        var positionLabel = new Label { Text = "Show the picker:", AutoSize = true, Margin = new Padding(20, 8, 3, 0) };
        stack.Controls.AddRange([sizeRow, _keepImages, _keepFiles, positionLabel, _atCaret, _atMouse, _pasteAfterPick]);
        stack.Controls.Add(Hint("History is kept in memory only and is gone when the app exits. Password managers that mark their copies as private are skipped.", indent: 20));
        return stack;
    }

    private Control BuildScreenshots()
    {
        var stack = NewStack();
        stack.Controls.Add(Hint("Grab a region, a window or the whole screen, then add arrows, boxes, text, numbered steps and blur."));
        stack.Controls.Add(_captureEnabled);
        stack.Controls.Add(HotkeyTable((HotkeyAction.ScreenCapture, _captureBox)));
        stack.Controls.Add(_autoSave);
        var folderRow = Row(36);
        folderRow.Controls.AddRange([_captureFolder, _captureBrowse]);
        _captureFolder.PlaceholderText = CaptureFiles.DefaultFolder;
        _toolTip.SetToolTip(_captureFolder, "Leave empty to use " + CaptureFiles.DefaultFolder);
        stack.Controls.AddRange([folderRow, _printScreenNote]);

        stack.Controls.Add(Heading("Screen recording"));
        stack.Controls.Add(Hint("Record a region, a window or the whole screen to an MP4, with sound if you like. Turn a recording into a GIF on the Captures page."));
        stack.Controls.Add(_recordingEnabled);
        stack.Controls.Add(HotkeyTable((HotkeyAction.ScreenRecording, _recordingBox)));
        var recordingFolderRow = Row(20);
        recordingFolderRow.Controls.AddRange([_recordingFolder, _recordingBrowse]);
        _recordingFolder.PlaceholderText = Recording.RecordingFiles.DefaultFolder;
        _toolTip.SetToolTip(_recordingFolder, "Leave empty to use " + Recording.RecordingFiles.DefaultFolder);
        stack.Controls.Add(recordingFolderRow);
        stack.Controls.AddRange([_recordMicrophone, _recordComputerSound, _recordCursor]);
        stack.Controls.Add(Labelled("Frame rate:", _recordingFps));
        _recordingFps.Items.AddRange(["15 frames a second (smallest files)", "30 frames a second", "60 frames a second (smoothest)"]);
        stack.Controls.Add(Hint("The microphone is the one chosen on the Transcription page. The control bar and red frame never show up in the video.", indent: 20));
        return stack;
    }

    private Control BuildTranscription()
    {
        var stack = NewStack();
        stack.Controls.Add(Hint("Writes down what's said, live, on this PC: your microphone as \"Me\", the computer's sound as \"Them\". Nothing is downloaded until you choose Download."));
        stack.Controls.Add(_transcriptionEnabled);
        stack.Controls.Add(HotkeyTable((HotkeyAction.Transcription, _transcriptionBox)));

        stack.Controls.Add(Heading("Speech model", indent: 20));
        var modelRow = Row(20);
        modelRow.Controls.AddRange([_model, _modelStatus]);
        var modelButtons = Row(20);
        modelButtons.Controls.AddRange([_download, _remove]);
        stack.Controls.AddRange([modelRow, _modelInfo, _bestAccuracy]);
        stack.Controls.Add(Hint($"The model above shows the live text; the full Whisper {SpeechModels.Accurate.Name} then writes each finished sentence, which is slower but more accurate, especially for Norwegian. Runs on the GPU as a second engine: about {SpeechModels.Accurate.SizeMB / 1000.0:N1} GB more to download and more memory while transcribing (probably 1–2 GB). Finished sentences can take a few seconds longer to appear.", indent: 36));
        stack.Controls.Add(modelButtons);
        _model.Items.AddRange([.. SpeechModels.All]);

        stack.Controls.Add(Heading("Recording", indent: 20));
        stack.Controls.Add(Labelled("Spoken language:", _language));
        _language.Items.AddRange([.. SpeechLanguage.All]);
        string? windowsLanguage = SpeechPrompt.WindowsLanguage();
        stack.Controls.Add(Hint(windowsLanguage != null
            ? $"Detection leans towards {SpeechLanguage.Find(windowsLanguage).Name} (your Windows language) and still understands other languages. If only one language will be spoken, choosing it gives the best result."
            : "If only one language will be spoken, choosing it gives the best result.", indent: 36));
        stack.Controls.Add(Labelled("Microphone:", _microphone));
        stack.Controls.Add(_computerAudio);
        stack.Controls.Add(Labelled("Sound from:", _computerAudioDevice, 36));
        stack.Controls.Add(_liveDrafts);
        stack.Controls.Add(_speakerRecognition);
        stack.Controls.Add(Hint("Uses WeSpeaker's voice model (a 31 MB download, asked for when needed). Works best for clearly different voices; people talking over each other may be mixed up.", indent: 36));
        stack.Controls.Add(Hint("Bluetooth headsets such as AirPods switch to a lower-quality \"headset\" mode while their microphone is in use.", indent: 36));
        stack.Controls.Add(Labelled("Run on:", _device));
        _device.Items.AddRange(["Automatic", "NPU (low power; first start can take a long time)", "GPU (quick to start)", "CPU"]);
        stack.Controls.Add(Hint("Automatic uses the NPU when a language is chosen above and the model has been prepared for it (choose NPU here once: about 45 minutes and 2.7 GB of disk for the big model, the first time only). With \"Detect automatically\" it uses the GPU, because only there can detection be steered towards your Windows language.", indent: 36));

        stack.Controls.Add(Heading("Transcripts", indent: 20));
        var folderRow = Row(20);
        folderRow.Controls.AddRange([_transcriptFolder, _transcriptBrowse]);
        _transcriptFolder.PlaceholderText = TranscriptFiles.DefaultFolder;
        _toolTip.SetToolTip(_transcriptFolder, "Leave empty to use " + TranscriptFiles.DefaultFolder);
        stack.Controls.Add(folderRow);
        stack.Controls.Add(_saveRecordings);
        stack.Controls.Add(Hint("This is what \"Save audio\" starts as in the transcription window, where you can change it at any time during a recording. Let people know when you record them.", indent: 36));

        stack.Controls.Add(Heading("Downloaded files", indent: 20));
        stack.Controls.Add(_diskUse);
        _removeAll.Margin = new Padding(20, 3, 3, 3);
        stack.Controls.Add(_removeAll);
        return stack;
    }

    private Control BuildAssistant()
    {
        var stack = NewStack();
        stack.Controls.Add(Hint("For helpdesk calls: while you transcribe a call, the right side of the window suggests likely fixes with steps to read out, questions to ask next and notes for the ticket. They're updated after every finished sentence and aren't saved."));
        stack.Controls.Add(_assistantEnabled);

        stack.Controls.Add(Heading("Where the language model runs", indent: 20));

        stack.Controls.Add(_useLocal);
        var localRow = Row(52);
        localRow.Controls.AddRange([_localDownload, _localRemove, _localStatus]);
        var localHint = Hint($"Nothing leaves the PC. Runs with the same Intel OpenVINO runtime as Whisper, on the graphics chip: a {AssistantBackends.LocalModel.SizeMB / 1000.0:N1} GB download and about 3 GB of memory during a call. Slower and less knowledgeable than the cloud models.", indent: 52);
        stack.Controls.AddRange([localHint, localRow]);
        _localControls.AddRange([localHint, localRow]);

        stack.Controls.Add(_useOllama);
        var ollamaUrl = Labelled("Server:", _ollamaUrl, 52);
        var ollamaModel = ModelRow(_ollamaModel, AssistantProvider.Ollama);
        _ollamaUrl.PlaceholderText = AssistantBackends.DefaultOllamaUrl;
        var ollamaHint = Hint("Your own Ollama. On another machine the call is sent there over your network, in plain text unless the address starts with https. Ollama only listens to this PC unless it's started with OLLAMA_HOST=0.0.0.0.", indent: 52);
        stack.Controls.AddRange([ollamaUrl, ollamaModel, ollamaHint]);
        _ollamaControls.AddRange([ollamaUrl, ollamaModel, ollamaHint]);

        stack.Controls.Add(_useClaude);
        var claudeKey = KeyRow(_claudeKey, _forgetClaudeKey);
        var claudeModel = ModelRow(_claudeModel, AssistantProvider.Claude);
        var claudeHint = Hint("The transcript of the call is sent to Anthropic while the assistant is on. Create an API key at console.anthropic.com; it's kept in Windows Credential Manager.", indent: 52);
        stack.Controls.AddRange([claudeKey, claudeModel, claudeHint]);
        _claudeControls.AddRange([claudeKey, claudeModel, claudeHint]);

        stack.Controls.Add(_useOpenAi);
        var openAiKey = KeyRow(_openAiKey, _forgetOpenAiKey);
        var openAiModel = ModelRow(_openAiModel, AssistantProvider.OpenAi);
        var openAiHint = Hint("The transcript of the call is sent to OpenAI while the assistant is on. Create an API key at platform.openai.com; it's kept in Windows Credential Manager.", indent: 52);
        stack.Controls.AddRange([openAiKey, openAiModel, openAiHint]);
        _openAiControls.AddRange([openAiKey, openAiModel, openAiHint]);

        stack.Controls.Add(Hint("In a call you can switch the assistant off with the Assistant switch at the top of the window, for example while the caller gives personal details: nothing is sent while it's off.", indent: 20));

        stack.Controls.Add(Heading("Your help articles", indent: 20));
        var folderRow = Row(20);
        folderRow.Controls.AddRange([_knowledgeFolder, _knowledgeBrowse]);
        _knowledgeFolder.PlaceholderText = "No folder";
        stack.Controls.Add(folderRow);
        stack.Controls.Add(Hint("Optional: a folder of your own .md and .txt articles. The sections that best match the call go to the model with the transcript, so suggestions follow your own routines.", indent: 36));

        stack.Controls.Add(Heading("Check it", indent: 20));
        _tryAssistant.Margin = new Padding(20, 3, 3, 3);
        stack.Controls.Add(_tryAssistant);
        stack.Controls.Add(_tryResult);
        stack.Controls.Add(Hint("Sends a short made-up call (Outlook asking for a password after a password change) with the settings above, saved or not.", indent: 20));
        return stack;
    }

    private FlowLayoutPanel KeyRow(TextBox key, ModernButton forget)
    {
        var row = Labelled("API key:", key, 52);
        row.Controls.Add(forget);
        _toolTip.SetToolTip(forget, "Delete the saved key from Windows Credential Manager");
        return row;
    }

    private FlowLayoutPanel ModelRow(ComboBox combo, AssistantProvider provider)
    {
        var row = Labelled("Model:", combo, 52);
        var load = new ModernButton("Load list", ButtonKind.Standard, Glyphs.Refresh) { Anchor = AnchorStyles.Left };
        _toolTip.SetToolTip(load, "Fetch the models you can use");
        load.Click += async (_, _) => await LoadModelListAsync(provider, combo, load);
        row.Controls.Add(load);
        return row;
    }

    private async Task LoadModelListAsync(AssistantProvider provider, ComboBox combo, Button button)
    {
        string input = provider switch
        {
            AssistantProvider.Claude => KeyFor(_claudeKey, CredentialStore.ClaudeKey),
            AssistantProvider.OpenAi => KeyFor(_openAiKey, CredentialStore.OpenAiKey),
            _ => _ollamaUrl.Text.Trim().Length > 0 ? _ollamaUrl.Text.Trim() : AssistantBackends.DefaultOllamaUrl,
        };
        if (input.Length == 0)
        {
            ShowTryResult("Enter the API key first.", error: true);
            return;
        }
        button.Enabled = false;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var models = await AssistantBackends.ListModelsAsync(provider, input, cts.Token);
            string current = combo.Text;
            combo.Items.Clear();
            combo.Items.AddRange([.. models]);
            combo.Text = current;
            combo.DroppedDown = models.Count > 0;
            ShowTryResult(models.Count > 0 ? "" : "No models found.", error: models.Count == 0);
        }
        catch (Exception ex) when (ex is AssistantException or HttpRequestException or OperationCanceledException
                                       or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException
                                       or Anthropic.Exceptions.AnthropicException)
        {
            ShowTryResult("Couldn't fetch the models: " + ex.Message, error: true);
        }
        finally
        {
            button.Enabled = true;
        }
    }

    /// <summary>The key typed in the box, else the saved one.</summary>
    private static string KeyFor(TextBox box, string target) =>
        box.Text.Trim().Length > 0 ? box.Text.Trim() : CredentialStore.Read(target) ?? "";

    private async Task TryAssistantAsync()
    {
        var config = Collect();
        if (config.AssistantProvider == AssistantProvider.Local && !_speech.IsReady(AssistantBackends.LocalModel))
        {
            ShowTryResult("Download the model first.", error: true);
            return;
        }
        _tryAssistant.Enabled = false;
        ShowTryResult(config.AssistantProvider == AssistantProvider.Local ? "Loading the model and asking it (the first time takes a minute or two)…" : "Asking…", error: false);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await using var backend = AssistantBackends.Create(config, _speech, KeyFor(_claudeKey, CredentialStore.ClaudeKey), KeyFor(_openAiKey, CredentialStore.OpenAiKey));
            var sample = AssistantPrompt.SampleCall();
            var knowledge = await Task.Run(() => KnowledgeBase.Load(config.KnowledgeFolder));
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            string answer = await Task.Run(() => backend.CompleteAsync(AssistantPrompt.System,
                AssistantPrompt.BuildUser(sample, knowledge.Search(AssistantPrompt.RecentText(sample))), cts.Token));
            var insight = CallInsight.Parse(answer);
            string top = insight.Fixes.Count > 0 ? $"first suggestion: \"{insight.Fixes[0].Title}\"" : "no fixes suggested";
            string articles = knowledge.FileCount > 0 ? $" Read {knowledge.FileCount} help articles." : "";
            ShowTryResult($"✓ Works: {backend.Name} answered in {watch.Elapsed.TotalSeconds:N0} s, {top}.{articles}", error: false);
        }
        catch (Exception ex) when (ex is AssistantException or InvalidOperationException or OperationCanceledException
                                       or System.ComponentModel.Win32Exception or Anthropic.Exceptions.AnthropicException)
        {
            ShowTryResult("Didn't work: " + ex.Message, error: true);
        }
        finally
        {
            _tryAssistant.Enabled = true;
        }
    }

    private void ShowTryResult(string text, bool error)
    {
        _tryResult.ForeColor = error ? Theme.Colors.Danger : SystemColors.GrayText;
        _tryResult.Text = text;
    }

    private AssistantProvider SelectedProvider =>
        _useOllama.Checked ? AssistantProvider.Ollama
        : _useClaude.Checked ? AssistantProvider.Claude
        : _useOpenAi.Checked ? AssistantProvider.OpenAi
        : AssistantProvider.Local;

    private void UpdateAssistantState()
    {
        bool on = _assistantEnabled.Checked;
        foreach (var radio in new[] { _useLocal, _useOllama, _useClaude, _useOpenAi }) radio.Enabled = on;
        _knowledgeFolder.Enabled = _knowledgeBrowse.Enabled = on;
        var provider = SelectedProvider;
        foreach (var (controls, p) in new[] { (_localControls, AssistantProvider.Local), (_ollamaControls, AssistantProvider.Ollama),
                                              (_claudeControls, AssistantProvider.Claude), (_openAiControls, AssistantProvider.OpenAi) })
            foreach (var control in controls) control.Visible = provider == p;

        bool ready = _speech.IsReady(AssistantBackends.LocalModel);
        bool onDisk = _speech.IsModelInstalled(AssistantBackends.LocalModel);
        long needMB = (_speech.IsRuntimeInstalled ? 0 : SpeechAssets.RuntimeDownloadBytes / 1_000_000) + (onDisk ? 0 : AssistantBackends.LocalModel.SizeMB);
        _localStatus.Text = ready ? "✓ Downloaded" : $"Not downloaded ({needMB:N0} MB)";
        _localStatus.ForeColor = ready ? Color.ForestGreen : SystemColors.GrayText;
        _localDownload.Visible = !ready;
        _localRemove.Visible = onDisk;
        _localRemove.Enabled = !_isTranscribing();

        bool claudeSaved = CredentialStore.Exists(CredentialStore.ClaudeKey);
        bool openAiSaved = CredentialStore.Exists(CredentialStore.OpenAiKey);
        _claudeKey.PlaceholderText = claudeSaved ? "Saved (type to replace)" : "sk-ant-…";
        _openAiKey.PlaceholderText = openAiSaved ? "Saved (type to replace)" : "sk-…";
        _forgetClaudeKey.Visible = claudeSaved;
        _forgetOpenAiKey.Visible = openAiSaved;
    }

    /// <summary>Typed keys go to Windows Credential Manager when the settings are saved.</summary>
    private void SaveKeys()
    {
        foreach (var (box, target) in new[] { (_claudeKey, CredentialStore.ClaudeKey), (_openAiKey, CredentialStore.OpenAiKey) })
        {
            string key = box.Text.Trim();
            if (key.Length == 0) continue;
            CredentialStore.Write(target, key);
            box.Clear();
        }
        UpdateAssistantState();
    }

    private void ForgetKey(string target, string name)
    {
        if (MessageBox.Show(this, $"Delete the saved {name} API key from this PC?", "Call assistant",
                            MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        CredentialStore.Delete(target);
        UpdateAssistantState();
    }

    private void DownloadAssistantModel()
    {
        using var setup = new SpeechSetupForm(_speech, AssistantBackends.LocalModel, _icon);
        setup.ShowDialog(this);
        UpdateAssistantState();
        UpdateModelStatus();
    }

    private void RemoveAssistantModel()
    {
        var model = AssistantBackends.LocalModel;
        if (MessageBox.Show(this, $"Delete the {model.Name} assistant model ({model.SizeMB:N0} MB)? You can download it again later.",
                            "Remove assistant model", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        TryDelete(() => _speech.RemoveModel(model));
        UpdateAssistantState();
    }

    private static ComboBox NewEditableCombo() => new()
    {
        DropDownStyle = ComboBoxStyle.DropDown,
        Width = 300,
        Anchor = AnchorStyles.Left,
    };

    private TableLayoutPanel HotkeyTable(params (HotkeyAction Action, HotkeyBox Box)[] rows)
    {
        var table = new TableLayoutPanel
        {
            ColumnCount = 2,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(20, 2, 3, 6),
        };
        foreach (var (action, box) in rows)
        {
            table.Controls.Add(new Label
            {
                Text = HotkeyManager.Describe(action) + ":",
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 3, 12, 3),
            });
            box.Margin = new Padding(3, 3, 20, 3); // room for the error icon
            _toolTip.SetToolTip(box, "Click here and press the new shortcut. Backspace clears it.");
            table.Controls.Add(box);
        }
        return table;
    }

    private static FlowLayoutPanel NewStack() => new()
    {
        FlowDirection = FlowDirection.TopDown,
        WrapContents = false,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        Location = Point.Empty,
    };

    private static FlowLayoutPanel Row(int indent) => new()
    {
        AutoSize = true,
        WrapContents = false,
        Margin = new Padding(indent, 2, 3, 2),
    };

    private static FlowLayoutPanel Labelled(string text, Control control, int indent = 20)
    {
        var row = Row(indent);
        row.Controls.Add(new Label { Text = text, AutoSize = true, MinimumSize = new Size(130, 0), Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 6, 0) });
        row.Controls.Add(control);
        return row;
    }

    private static Label Heading(string text, int indent = 3) => new()
    {
        Text = text,
        AutoSize = true,
        Font = new Font(SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont, FontStyle.Bold),
        Margin = new Padding(indent, 12, 3, 3),
    };

    private static Label Hint(string text, int indent = 3) => new()
    {
        Text = text,
        AutoSize = true,
        MaximumSize = new Size(470 - indent, 0),
        ForeColor = SystemColors.GrayText,
        Margin = new Padding(indent, 3, 3, 8),
    };

    private static CheckBox NewCheck(string text, bool indent = false) => new()
    {
        Text = text,
        AutoSize = true,
        Margin = new Padding(indent ? 20 : 3, 3, 3, 3),
    };

    private static RadioButton NewRadio(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Margin = new Padding(36, 2, 3, 2),
    };

    private static ComboBox NewCombo(int width) => new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList,
        Width = width,
        Anchor = AnchorStyles.Left,
    };

    // ---- values ----

    private void LoadValues(AppConfig c, bool startWithWindows)
    {
        _nextBox.Value = c.NextWindowHotkey;
        _previousBox.Value = c.PreviousWindowHotkey;
        _clipboardBox.Value = c.ClipboardHotkey;
        _captureBox.Value = c.CaptureHotkey;
        _transcriptionBox.Value = c.TranscriptionHotkey;
        _recordingBox.Value = c.RecordingHotkey;
        _recordingEnabled.Checked = c.ScreenRecordingEnabled;
        _recordingFolder.Text = c.RecordingFolder;
        _recordMicrophone.Checked = c.RecordMicrophone;
        _recordComputerSound.Checked = c.RecordComputerSound;
        _recordCursor.Checked = c.RecordCursor;
        _recordingFps.SelectedIndex = Math.Max(0, Array.IndexOf(Recording.RecordingOptions.FrameRates, c.RecordingFps));
        _switchingEnabled.Checked = c.WindowSwitchingEnabled;
        _includeMinimized.Checked = c.IncludeMinimizedWindows;
        _clipboardEnabled.Checked = c.ClipboardHistoryEnabled;
        _historySize.Value = Math.Clamp(c.HistorySize, AppConfig.MinHistorySize, AppConfig.MaxHistorySize);
        _keepImages.Checked = c.KeepImages;
        _keepFiles.Checked = c.KeepFiles;
        _atCaret.Checked = c.PopupPosition == PopupPosition.Caret;
        _atMouse.Checked = c.PopupPosition == PopupPosition.Mouse;
        _pasteAfterPick.Checked = c.PasteAfterPick;
        _captureEnabled.Checked = c.ScreenCaptureEnabled;
        _autoSave.Checked = c.AutoSaveCaptures;
        _captureFolder.Text = c.CaptureFolder;

        _transcriptionEnabled.Checked = c.TranscriptionEnabled;
        _model.SelectedItem = SpeechModels.Find(c.SpeechModel);
        _language.SelectedItem = SpeechLanguage.Find(c.SpeechLanguage);
        _device.SelectedIndex = (int)c.SpeechDevice is >= 0 and <= 3 ? (int)c.SpeechDevice : 0;
        LoadMicrophones(c.MicrophoneId);
        LoadOutputs(c.ComputerAudioId);
        _computerAudio.Checked = c.RecordComputerAudio;
        _transcriptFolder.Text = c.TranscriptFolder;
        _saveRecordings.Checked = c.SaveRecordings;
        _liveDrafts.Checked = c.LiveDrafts;
        _speakerRecognition.Checked = c.SpeakerRecognition;
        _bestAccuracy.Checked = c.BestAccuracy;

        _assistantEnabled.Checked = c.AssistantEnabled;
        _useLocal.Checked = c.AssistantProvider == AssistantProvider.Local;
        _useOllama.Checked = c.AssistantProvider == AssistantProvider.Ollama;
        _useClaude.Checked = c.AssistantProvider == AssistantProvider.Claude;
        _useOpenAi.Checked = c.AssistantProvider == AssistantProvider.OpenAi;
        _ollamaUrl.Text = c.OllamaUrl;
        _ollamaModel.Text = c.OllamaModel;
        _claudeModel.Text = c.ClaudeModel;
        _openAiModel.Text = c.OpenAiModel;
        _claudeKey.Clear();
        _openAiKey.Clear();
        _knowledgeFolder.Text = c.KnowledgeFolder;
        UpdateAssistantState();

        _helpDeskFeatures.Checked = c.HelpDeskFeatures;
        _helpDeskEnabled.Checked = c.HelpDeskEnabled;
        LoadPhones();
        UpdateHelpDeskPage();

        _startWithWindows.Checked = startWithWindows;
        UpdateEnabledState();
        UpdatePrintScreenNote();
        UpdateModelStatus();
    }

    private sealed record MicItem(string Id, string Name)
    {
        public override string ToString() => Name;
    }

    private void LoadMicrophones(string selectedId) =>
        LoadDevices(_microphone, "Windows default microphone", AudioSource.ListMicrophones(), selectedId);

    private void LoadOutputs(string selectedId) =>
        LoadDevices(_computerAudioDevice, "Windows default speakers or headphones", AudioSource.ListOutputs(), selectedId);

    private static void LoadDevices(ComboBox combo, string defaultName, List<(string Id, string Name)> devices, string selectedId)
    {
        combo.Items.Clear();
        combo.Items.Add(new MicItem("", defaultName));
        foreach (var (id, name) in devices) combo.Items.Add(new MicItem(id, name));
        SelectDevice(combo, selectedId);
    }

    /// <summary>Selects a device by id, adding it as "not connected" when it isn't there now.</summary>
    private static void SelectDevice(ComboBox combo, string id)
    {
        var selected = combo.Items.Cast<MicItem>().FirstOrDefault(m => m.Id == id);
        if (selected == null && id.Length > 0)
        {
            selected = new MicItem(id, "Saved device (not connected)");
            combo.Items.Add(selected);
        }
        combo.SelectedItem = selected ?? combo.Items[0];
    }

    private AppConfig Collect()
    {
        var c = _base.Clone();
        c.NextWindowHotkey = _nextBox.Value;
        c.PreviousWindowHotkey = _previousBox.Value;
        c.ClipboardHotkey = _clipboardBox.Value;
        c.CaptureHotkey = _captureBox.Value;
        c.TranscriptionHotkey = _transcriptionBox.Value;
        c.RecordingHotkey = _recordingBox.Value;
        c.ScreenRecordingEnabled = _recordingEnabled.Checked;
        c.RecordingFolder = _recordingFolder.Text.Trim();
        c.RecordMicrophone = _recordMicrophone.Checked;
        c.RecordComputerSound = _recordComputerSound.Checked;
        c.RecordCursor = _recordCursor.Checked;
        c.RecordingFps = Recording.RecordingOptions.FrameRates[Math.Max(0, _recordingFps.SelectedIndex)];
        c.WindowSwitchingEnabled = _switchingEnabled.Checked;
        c.IncludeMinimizedWindows = _includeMinimized.Checked;
        c.ClipboardHistoryEnabled = _clipboardEnabled.Checked;
        c.HistorySize = (int)_historySize.Value;
        c.KeepImages = _keepImages.Checked;
        c.KeepFiles = _keepFiles.Checked;
        c.PopupPosition = _atMouse.Checked ? PopupPosition.Mouse : PopupPosition.Caret;
        c.PasteAfterPick = _pasteAfterPick.Checked;
        c.ScreenCaptureEnabled = _captureEnabled.Checked;
        c.AutoSaveCaptures = _autoSave.Checked;
        c.CaptureFolder = _captureFolder.Text.Trim();
        c.TranscriptionEnabled = _transcriptionEnabled.Checked;
        c.SpeechModel = SelectedModel.Id;
        c.SpeechLanguage = (_language.SelectedItem as SpeechLanguage)?.Code ?? SpeechLanguage.Auto;
        c.SpeechDevice = (SpeechDevice)Math.Max(0, _device.SelectedIndex);
        c.MicrophoneId = (_microphone.SelectedItem as MicItem)?.Id ?? "";
        c.RecordComputerAudio = _computerAudio.Checked;
        c.ComputerAudioId = (_computerAudioDevice.SelectedItem as MicItem)?.Id ?? "";
        c.TranscriptFolder = _transcriptFolder.Text.Trim();
        c.SaveRecordings = _saveRecordings.Checked;
        c.LiveDrafts = _liveDrafts.Checked;
        c.SpeakerRecognition = _speakerRecognition.Checked;
        c.BestAccuracy = _bestAccuracy.Checked;
        c.AssistantEnabled = _assistantEnabled.Checked;
        c.AssistantProvider = SelectedProvider;
        c.OllamaUrl = _ollamaUrl.Text.Trim();
        c.OllamaModel = _ollamaModel.Text.Trim();
        c.ClaudeModel = _claudeModel.Text.Trim();
        c.OpenAiModel = _openAiModel.Text.Trim();
        c.KnowledgeFolder = _knowledgeFolder.Text.Trim();
        c.HelpDeskFeatures = _helpDeskFeatures.Checked;
        c.HelpDeskEnabled = _helpDeskEnabled.Checked;
        return c;
    }

    private SpeechModel SelectedModel => _model.SelectedItem as SpeechModel ?? SpeechModels.LargeV3Turbo;

    private bool TryApply()
    {
        _errors.Clear();
        var next = Collect();
        var problems = _apply(next, _startWithWindows.Checked);
        if (problems.Count == 0)
        {
            try
            {
                SaveKeys();
            }
            catch (IOException ex)
            {
                ShowStatus(ex.Message, error: true);
                return false;
            }
            _base = next.Clone(); // what's saved now; Revert and the unsaved-changes check compare against it
            _baseStartWithWindows = _startWithWindows.Checked;
            return true;
        }

        foreach (var (action, message) in problems) _errors.SetError(BoxFor(action), message);
        var first = problems.First();
        _nav.Reveal(BoxFor(first.Key));
        ShowStatus($"Not saved — {HotkeyManager.Describe(first.Key)}: {first.Value}", error: true);
        return false;
    }

    private HotkeyBox BoxFor(HotkeyAction action) => action switch
    {
        HotkeyAction.NextWindow => _nextBox,
        HotkeyAction.PreviousWindow => _previousBox,
        HotkeyAction.ScreenCapture => _captureBox,
        HotkeyAction.Transcription => _transcriptionBox,
        HotkeyAction.ScreenRecording => _recordingBox,
        _ => _clipboardBox,
    };

    private void ShowStatus(string text, bool error)
    {
        _status.ForeColor = error ? Theme.Colors.Danger : SystemColors.GrayText;
        _status.Text = text;
    }

    private void UpdateEnabledState()
    {
        _includeMinimized.Enabled = _nextBox.Enabled = _previousBox.Enabled = _switchingEnabled.Checked;
        foreach (Control c in new Control[] { _clipboardBox, _historySize, _keepImages, _keepFiles, _atCaret, _atMouse, _pasteAfterPick })
            c.Enabled = _clipboardEnabled.Checked;
        _captureBox.Enabled = _autoSave.Enabled = _captureEnabled.Checked;
        _captureFolder.Enabled = _captureBrowse.Enabled = _captureEnabled.Checked && _autoSave.Checked;
        foreach (Control c in new Control[] { _recordingBox, _recordingFolder, _recordingBrowse, _recordMicrophone, _recordComputerSound, _recordCursor, _recordingFps })
            c.Enabled = _recordingEnabled.Checked;
        foreach (Control c in new Control[] { _transcriptionBox, _language, _microphone, _computerAudio, _device, _transcriptFolder, _transcriptBrowse, _saveRecordings, _liveDrafts, _speakerRecognition, _bestAccuracy })
            c.Enabled = _transcriptionEnabled.Checked;
        _computerAudioDevice.Enabled = _transcriptionEnabled.Checked && _computerAudio.Checked;
    }

    /// <summary>Shows whether the chosen model is on disk and offers Download / Remove for it.</summary>
    private void UpdateModelStatus()
    {
        var model = SelectedModel;
        bool speakersMissing = _speakerRecognition.Checked && !_speech.IsSpeakerRecognitionInstalled;
        bool accurateMissing = _bestAccuracy.Checked && !_speech.IsModelInstalled(SpeechModels.Accurate);
        bool ready = _speech.IsReady(model) && !speakersMissing && !accurateMissing;
        bool modelOnDisk = _speech.IsModelInstalled(model);
        long needMB = (_speech.IsRuntimeInstalled ? 0 : SpeechAssets.RuntimeDownloadBytes / 1_000_000) + (modelOnDisk ? 0 : model.SizeMB)
                      + (speakersMissing ? (SpeechAssets.SpeakerDownloadBytes + SpeechAssets.OnnxReaderDownloadBytes) / 1_000_000 : 0)
                      + (accurateMissing ? SpeechModels.Accurate.SizeMB : 0);
        _modelStatus.Text = ready ? "✓ Downloaded" : $"Not downloaded ({needMB:N0} MB)";
        _modelStatus.ForeColor = ready ? Color.ForestGreen : SystemColors.GrayText;
        _modelInfo.Text = model.Description;
        _download.Visible = !ready;
        _remove.Visible = modelOnDisk;
        bool busy = _isTranscribing();
        _remove.Enabled = _removeAll.Enabled = !busy;
        if (busy) _toolTip.SetToolTip(_remove, "Stop transcribing first.");

        long bytes = _speech.SizeOnDisk();
        _diskUse.Text = bytes > 0 ? $"Using {bytes / 1_000_000.0:N0} MB in {_speech.Root}" : "Nothing downloaded.";
        _removeAll.Visible = bytes > 0;
    }

    private void DownloadModel()
    {
        using var setup = new SpeechSetupForm(_speech, SelectedModel, _icon, includeSpeakers: _speakerRecognition.Checked,
                                              extraModel: _bestAccuracy.Checked ? SpeechModels.Accurate : null);
        setup.ShowDialog(this);
        UpdateModelStatus();
    }

    private void RemoveModel()
    {
        var model = SelectedModel;
        if (MessageBox.Show(this, $"Delete the Whisper {model.Name} model ({model.SizeMB} MB)? You can download it again later.",
                            "Remove speech model", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        TryDelete(() => _speech.RemoveModel(model));
    }

    private void RemoveAll()
    {
        if (MessageBox.Show(this, $"Delete the speech runtime, all models and caches in {_speech.Root}? Transcription needs a new download before it can be used again.",
                            "Remove all speech files", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        TryDelete(_speech.RemoveAll);
    }

    private void TryDelete(Action delete)
    {
        try
        {
            delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowStatus("Couldn't delete everything: " + ex.Message, error: true);
        }
        UpdateModelStatus();
    }

    /// <summary>Windows 11 can claim Print Screen for its own Snipping Tool; say how to turn that off.</summary>
    private void UpdatePrintScreenNote()
    {
        bool conflict = _captureEnabled.Checked && _captureBox.Value == Defaults.PrintScreen
                        && WindowsShortcuts.PrintScreenOpensSnippingTool();
        _printScreenNote.Visible = conflict;
        if (!conflict) return;
        const string link = "Open keyboard settings";
        _printScreenNote.Text = "Windows also opens its Snipping Tool on Print Screen. Turn off \"Use the Print screen key to open screen capture\" there. " + link;
        _printScreenNote.LinkArea = new LinkArea(_printScreenNote.Text.Length - link.Length, link.Length);
    }

    private void BrowseForFolder(TextBox box, string description, string current)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = description,
            UseDescriptionForTitle = true,
            InitialDirectory = current,
        };
        if (dialog.ShowDialog(this) == DialogResult.OK) box.Text = dialog.SelectedPath;
    }

    private static void OpenFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
    }

    // ---- events and hotkey capture ----

    private void WireEvents()
    {
        _switchingEnabled.CheckedChanged += (_, _) => UpdateEnabledState();
        _clipboardEnabled.CheckedChanged += (_, _) => UpdateEnabledState();
        _transcriptionEnabled.CheckedChanged += (_, _) => UpdateEnabledState();
        _computerAudio.CheckedChanged += (_, _) => UpdateEnabledState();
        WireHelpDesk();
        _captureEnabled.CheckedChanged += (_, _) =>
        {
            UpdateEnabledState();
            UpdatePrintScreenNote();
        };
        _autoSave.CheckedChanged += (_, _) => UpdateEnabledState();
        _captureBrowse.Click += (_, _) => BrowseForFolder(_captureFolder, "Folder for saved screenshots", CaptureFiles.ResolveFolder(_captureFolder.Text));
        _transcriptBrowse.Click += (_, _) => BrowseForFolder(_transcriptFolder, "Folder for transcripts", TranscriptFiles.ResolveFolder(_transcriptFolder.Text));
        _printScreenNote.LinkClicked += (_, _) => WindowsShortcuts.OpenKeyboardSettings();
        _model.SelectedIndexChanged += (_, _) => UpdateModelStatus();
        _speakerRecognition.CheckedChanged += (_, _) => UpdateModelStatus();
        _bestAccuracy.CheckedChanged += (_, _) => UpdateModelStatus();
        _download.Click += (_, _) => DownloadModel();
        _remove.Click += (_, _) => RemoveModel();
        _removeAll.Click += (_, _) => RemoveAll();

        _assistantEnabled.CheckedChanged += (_, _) => UpdateAssistantState();
        foreach (var radio in new[] { _useLocal, _useOllama, _useClaude, _useOpenAi })
            radio.CheckedChanged += (_, _) => { if (radio.Checked) { UpdateAssistantState(); ShowTryResult("", error: false); } };
        _localDownload.Click += (_, _) => DownloadAssistantModel();
        _localRemove.Click += (_, _) => RemoveAssistantModel();
        _forgetClaudeKey.Click += (_, _) => ForgetKey(CredentialStore.ClaudeKey, "Anthropic");
        _forgetOpenAiKey.Click += (_, _) => ForgetKey(CredentialStore.OpenAiKey, "OpenAI");
        _knowledgeBrowse.Click += (_, _) => BrowseForFolder(_knowledgeFolder, "Folder with your help articles",
            _knowledgeFolder.Text.Trim().Length > 0 ? _knowledgeFolder.Text.Trim() : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        _tryAssistant.Click += async (_, _) => await TryAssistantAsync();

        _recordingEnabled.CheckedChanged += (_, _) => UpdateEnabledState();
        _recordingBrowse.Click += (_, _) => BrowseForFolder(_recordingFolder, "Folder for screen recordings", Recording.RecordingFiles.ResolveFolder(_recordingFolder.Text));
        foreach (var box in new[] { _nextBox, _previousBox, _clipboardBox, _captureBox, _transcriptionBox, _recordingBox })
        {
            box.Enter += (_, _) => { _hotkeyBoxFocused = true; UpdateSuspension(); };
            box.Leave += (_, _) => { _hotkeyBoxFocused = false; UpdateSuspension(); };
            box.ValueChanged += (s, _) =>
            {
                _errors.SetError((Control)s!, "");
                _status.Text = "";
                UpdatePrintScreenNote();
            };
        }
    }

    // While a shortcut box has focus the global hotkeys are released, otherwise pressing the
    // current shortcut would trigger it instead of reaching the box.
    private void UpdateSuspension() => _setHotkeysSuspended(_isActive && _hotkeyBoxFocused);

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        _isActive = true;
        UpdateSuspension();
        UpdatePrintScreenNote(); // may have changed it in Windows settings meanwhile
        UpdateModelStatus();
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        _isActive = false;
        UpdateSuspension();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        UnwireHelpDesk();
        _isActive = false;
        UpdateSuspension();
        _toolTip.Dispose();
        _errors.Dispose();
        base.OnFormClosed(e);
    }
}
