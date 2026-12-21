using System.Runtime.InteropServices;
using HaakonyToolbox.App;
using HaakonyToolbox.Assistant;
using HaakonyToolbox.Capture;
using HaakonyToolbox.Clips;
using HaakonyToolbox.Config;
using HaakonyToolbox.HelpDesk;
using HaakonyToolbox.Native;
using HaakonyToolbox.Recording;
using HaakonyToolbox.Settings;
using HaakonyToolbox.Switching;
using HaakonyToolbox.Transcription;

namespace HaakonyToolbox;

/// <summary>The app itself: tray icon and menu, hotkeys, and the wiring between the features.</summary>
internal sealed class TrayContext : ApplicationContext
{
    private readonly ConfigStore _store = new(ConfigStore.DefaultPath);
    private readonly MessageWindow _window = new();
    private readonly HotkeyManager _hotkeys;
    private readonly Icon _appIcon;
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _switchingItem;
    private readonly ToolStripMenuItem _clipboardItem;
    private readonly ToolStripMenuItem _captureItem;
    private readonly ToolStripMenuItem _takeScreenshotItem;
    private readonly ToolStripMenuItem _transcriptionItem;
    private readonly ToolStripMenuItem _transcribeItem;
    private readonly ToolStripMenuItem _recordingItem;
    private readonly ToolStripMenuItem _recordItem;
    private readonly ToolStripMenuItem _startupItem;
    private readonly SameAppSwitcher _switcher = new();
    private readonly ClipboardHistory _history;
    private readonly ClipboardMonitor _monitor;
    private readonly ClipboardPopup _popup = new();
    private readonly SnippetStore _snippetStore = new(SnippetStore.DefaultPath);
    private SnippetFolder _snippets;
    private readonly Paster _paster;
    private readonly SpeechAssets _speech = new(SpeechAssets.DefaultRoot);
    private readonly HelpDeskService _helpDesk;

    private AppConfig _config;
    private AppWindow? _settings;
    private AboutForm? _about;
    private CaptureOverlay? _overlay;
    private TranscriptWindow? _transcriptWindow;
    private RecordingSession? _recording;
    private nint _pasteTarget;
    private bool _listening;
    private bool _hotkeysSuspended;

    public TrayContext()
    {
        MigrateFromOldName();
        var loaded = _store.Load();
        _config = loaded.Config;
        _snippets = _snippetStore.Load();

        _hotkeys = new HotkeyManager(_window.Handle);
        _history = new ClipboardHistory(_config.HistorySize);
        _monitor = new ClipboardMonitor(_history, _window.Handle);
        _paster = new Paster(_monitor);
        _appIcon = LoadIcon(null);
        _helpDesk = new HelpDeskService(() => _config, UpdateHelpDeskSettings);

        _switchingItem = new ToolStripMenuItem("Window switching", null,
            (_, _) => ToggleFeature(c => c.WindowSwitchingEnabled, (c, on) => c.WindowSwitchingEnabled = on));
        _clipboardItem = new ToolStripMenuItem("Clipboard history", null,
            (_, _) => ToggleFeature(c => c.ClipboardHistoryEnabled, (c, on) => c.ClipboardHistoryEnabled = on));
        _captureItem = new ToolStripMenuItem("Screen capture", null,
            (_, _) => ToggleFeature(c => c.ScreenCaptureEnabled, (c, on) => c.ScreenCaptureEnabled = on));
        _transcriptionItem = new ToolStripMenuItem("Transcription", null,
            (_, _) => ToggleFeature(c => c.TranscriptionEnabled, (c, on) => c.TranscriptionEnabled = on));
        _transcribeItem = new ToolStripMenuItem("Start transcription", null, (_, _) => ToggleTranscription());
        _recordingItem = new ToolStripMenuItem("Screen recording", null,
            (_, _) => ToggleFeature(c => c.ScreenRecordingEnabled, (c, on) => c.ScreenRecordingEnabled = on));
        _recordItem = new ToolStripMenuItem("Record screen", null, (_, _) => BeginInvokeRecording());
        _startupItem = new ToolStripMenuItem("Start with Windows", null, (_, _) => ToggleStartup());
        _takeScreenshotItem = new ToolStripMenuItem("Take screenshot", null, (_, _) => BeginInvokeCapture());
        var openItem = new ToolStripMenuItem("Open Haakony Toolbox", null, (_, _) => OpenApp(null));
        var settingsItem = new ToolStripMenuItem("Settings…", null, (_, _) => OpenSettings());

        var menu = new ContextMenuStrip();
        Ui.ThemedRenderer.Apply(menu);
        menu.Items.AddRange(
        [
            openItem,
            _takeScreenshotItem,
            _recordItem,
            _transcribeItem,
            new ToolStripSeparator(),
            _switchingItem,
            _clipboardItem,
            _captureItem,
            _recordingItem,
            _transcriptionItem,
            new ToolStripMenuItem("Clear clipboard history", null, (_, _) => _history.Clear()),
            new ToolStripSeparator(),
            _startupItem,
            settingsItem,
            new ToolStripSeparator(),
            new ToolStripMenuItem("About Haakony Toolbox", null, (_, _) => OpenAbout()),
            new ToolStripMenuItem("Exit", null, (_, _) => Exit()),
        ]);
        openItem.Font = new Font(menu.Font, FontStyle.Bold);
        menu.Opening += (_, _) => RefreshMenu();

        _tray = new NotifyIcon
        {
            Icon = LoadIcon(SystemInformation.SmallIconSize),
            Text = "Haakony Toolbox",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) OpenApp(null);
        };

        _window.HotkeyPressed += OnHotkey;
        _window.ClipboardUpdated += _monitor.OnClipboardUpdate;
        _window.ShowSettingsRequested += OpenSettings;
        _popup.Picked += OnPicked;
        _popup.SnippetPicked += OnSnippetPicked;
        _popup.Cancelled += () =>
        {
            if (NativeMethods.IsWindow(_pasteTarget)) WindowActivator.Activate(_pasteTarget);
        };
        _popup.DeleteRequested += entry =>
        {
            _history.Remove(entry);
            _popup.SetEntries(_history.Items);
        };
        Application.ThreadException += OnThreadException;

        ApplyRuntimeSettings();
        var failures = _hotkeys.RegisterAll(_config);

        var problems = new List<string>();
        if (loaded.Error != null) problems.Add(loaded.Error);
        problems.AddRange(failures.Select(f => $"{HotkeyManager.Describe(f.Key)}: {f.Value}"));
        if (problems.Count > 0)
            Notify(failures.Count > 0 ? "Some shortcuts aren't active" : "Settings problem",
                   string.Join("\n", problems) + (failures.Count > 0 ? "\nChange them in Settings." : ""),
                   ToolTipIcon.Warning);
        else
            WarnIfPrintScreenTaken();
    }

    /// <summary>The app used to be called UnshitWindows: carry its settings and startup entry over once.</summary>
    private static void MigrateFromOldName()
    {
        try
        {
            ConfigStore.MigrateLegacy(ConfigStore.LegacyPath, ConfigStore.DefaultPath);
            StartupRegistration.MigrateLegacy();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Not fatal: the app just starts with default settings.
        }
    }

    /// <summary>Print Screen is the capture shortcut but Windows also sends it to its Snipping Tool.</summary>
    private void WarnIfPrintScreenTaken()
    {
        if (_config.ScreenCaptureEnabled && _config.CaptureHotkey == Defaults.PrintScreen && WindowsShortcuts.PrintScreenOpensSnippingTool())
            Notify("Print Screen also opens Snipping Tool",
                   "Turn off \"Use the Print screen key to open screen capture\" in Windows Settings > Accessibility > Keyboard, or pick another shortcut in Haakony Toolbox Settings.",
                   ToolTipIcon.Info);
    }

    // ---- hotkeys ----

    private void OnHotkey(int id)
    {
        switch ((HotkeyAction)id)
        {
            case HotkeyAction.NextWindow:
                _switcher.OnHotkey(forward: true, _config.NextWindowHotkey.Modifiers);
                break;
            case HotkeyAction.PreviousWindow:
                _switcher.OnHotkey(forward: false, _config.PreviousWindowHotkey.Modifiers);
                break;
            case HotkeyAction.ClipboardPopup:
                ShowClipboardPopup();
                break;
            case HotkeyAction.ScreenCapture:
                StartCapture();
                break;
            case HotkeyAction.Transcription:
                ToggleTranscription();
                break;
            case HotkeyAction.ScreenRecording:
                ToggleRecording();
                break;
        }
    }

    // ---- screen capture ----

    /// <summary>From the tray menu: wait for the menu to close so it isn't in the screenshot.</summary>
    private async void BeginInvokeCapture()
    {
        await Task.Delay(250);
        StartCapture();
    }

    private void StartCapture()
    {
        if (_config.ScreenCaptureEnabled) SelectArea(null, OpenEditor);
    }

    /// <summary>Freezes the screen and lets the user pick a region, window or monitor.</summary>
    private void SelectArea(string? purpose, Action<Bitmap, Rectangle> selected)
    {
        if (_overlay != null) return;
        if (_popup.Visible) _popup.Hide();

        var screen = ScreenCapturer.CaptureVirtualScreen(out var bounds);
        var overlay = new CaptureOverlay(screen, bounds, ScreenCapturer.GetWindowRectangles(), purpose);
        overlay.Captured += selected;
        overlay.FormClosed += (_, _) =>
        {
            _overlay = null;
            overlay.Dispose();
        };
        _overlay = overlay;
        overlay.Show();
        overlay.Activate();
        NativeMethods.SetForegroundWindow(overlay.Handle);
    }

    // ---- screen recording ----

    /// <summary>From a menu or button: wait for it to close so it isn't in the frozen picture.</summary>
    private async void BeginInvokeRecording()
    {
        await Task.Delay(250);
        ToggleRecording();
    }

    private void ToggleRecording()
    {
        if (_recording != null)
        {
            _ = _recording.StopAsync(keep: true);
            return;
        }
        if (_config.ScreenRecordingEnabled) SelectArea("Screen recording", (image, area) =>
        {
            image.Dispose(); // only the area is needed
            StartRecording(area);
        });
    }

    private void StartRecording(Rectangle area)
    {
        var options = new RecordingOptions(_config.RecordingFps, _config.RecordCursor, _config.RecordMicrophone,
                                           _config.MicrophoneId, _config.RecordComputerSound);
        var session = new RecordingSession(area, options, RecordingFiles.ResolveFolder(_config.RecordingFolder), _appIcon);
        session.Finished += (path, error) =>
        {
            _recording = null;
            session.Dispose();
            _tray.Text = "Haakony Toolbox";
            if (error != null) Notify("The recording failed", error, ToolTipIcon.Error);
            else if (path != null)
            {
                Notify("Recording saved", Path.GetFileName(path) + "\nFind it under Captures in the app.", ToolTipIcon.Info);
                OpenApp(AppWindow.CapturesPage);
            }
        };
        try
        {
            session.Start();
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or ExternalException)
        {
            session.Dispose();
            Notify("Couldn't start recording", ex.Message, ToolTipIcon.Error);
            return;
        }
        _recording = session;
        _tray.Text = "Haakony Toolbox - recording";
        foreach (string warning in session.Warnings) Notify("Recording", warning, ToolTipIcon.Warning);
    }

    private void OpenEditor(Bitmap image, Rectangle area)
    {
        var center = new Point(area.X + area.Width / 2, area.Y + area.Height / 2);
        var options = new CaptureEditorOptions
        {
            AutoSaveFolder = _config.AutoSaveCaptures ? CaptureFiles.ResolveFolder(_config.CaptureFolder) : null,
            LastSaveFolder = _config.LastSaveFolder,
            LastSaveFolderChanged = folder =>
            {
                _config.LastSaveFolder = folder;
                Save();
            },
            Notify = Notify,
        };
        var editor = new CaptureEditor(image, ScreenCapturer.ScaleAt(center), area, _appIcon, options);
        editor.Show();
        editor.Activate();
        NativeMethods.SetForegroundWindow(editor.Handle);
    }

    // ---- transcription ----

    private bool IsTranscribing => _transcriptWindow is { IsFinished: false };

    private async void ToggleTranscription()
    {
        if (_transcriptWindow is { } window && !window.IsDisposed)
        {
            if (!window.IsStopped) await window.StopAsync();
            else window.Activate(); // still finishing, or stopped and left open
            return;
        }
        StartTranscription();
    }

    private void StartTranscription()
    {
        if (!_config.TranscriptionEnabled) return;
        var model = SpeechModels.Find(_config.SpeechModel);
        bool speakers = _config.SpeakerRecognition;
        var finalModel = _config.BestAccuracy ? SpeechModels.Accurate : null;
        bool ready() => _speech.IsReady(model) && (!speakers || _speech.IsSpeakerRecognitionInstalled)
                        && (finalModel == null || _speech.IsModelInstalled(finalModel));
        if (!ready())
        {
            // Nothing is downloaded without asking: the dialog only downloads when Download is clicked.
            using var setup = new SpeechSetupForm(_speech, model, _appIcon, includeSpeakers: speakers, extraModel: finalModel);
            if (setup.ShowDialog() != DialogResult.OK || !ready()) return;
        }
        bool withAssistant = _config.AssistantEnabled;
        if (withAssistant && _config.AssistantProvider == AssistantProvider.Local && !_speech.IsReady(AssistantBackends.LocalModel))
        {
            using var setup = new SpeechSetupForm(_speech, AssistantBackends.LocalModel, _appIcon);
            withAssistant = setup.ShowDialog() == DialogResult.OK && _speech.IsReady(AssistantBackends.LocalModel);
        }

        var session = new TranscriptionSession(new TranscriptionOptions(
            _speech, model, _config.SpeechDevice, _config.SpeechLanguage, _config.MicrophoneId,
            _config.RecordComputerAudio, TranscriptFiles.ResolveFolder(_config.TranscriptFolder), _config.SaveRecordings, _config.LiveDrafts, speakers, finalModel,
            _config.ComputerAudioId));
        try
        {
            session.Start();
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or COMException
                                       or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _ = session.DisposeAsync().AsTask();
            Notify("Couldn't start transcription", ex.Message, ToolTipIcon.Warning);
            return;
        }

        CallAssistant? assistant = null;
        if (withAssistant)
        {
            try
            {
                assistant = new CallAssistant(AssistantBackends.Create(_config, _speech), session.Transcript, _config.KnowledgeFolder);
            }
            catch (Exception ex) when (ex is AssistantException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Notify("The call assistant is off for this call", ex.Message, ToolTipIcon.Warning);
            }
        }

        // With HelpDesk on, the transcription is also a call there.
        var call = _helpDesk.SendsCalls ? new HelpDeskCall(_helpDesk, session, _config.SpeechLanguage, _config.RecordComputerAudio) : null;
        var window = new TranscriptWindow(session, _appIcon, assistant, _helpDesk, call);
        window.StopFinished += () => _tray.Text = "Haakony Toolbox";
        window.FormClosed += async (_, _) =>
        {
            if (_transcriptWindow == window) _transcriptWindow = null;
            await session.DisposeAsync();
            if (assistant != null) await assistant.DisposeAsync();
            call?.End(); // if the window closed before it finished
            window.Dispose();
        };
        _transcriptWindow = window;
        _tray.Text = "Haakony Toolbox - transcribing";
        window.Show();
        window.Activate();
    }

    /// <summary>Exit from the tray: finish a running transcription first so nothing is lost.</summary>
    private async void Exit()
    {
        if (_transcriptWindow is { IsFinished: false } window)
        {
            window.Activate();
            await window.StopAsync();
        }
        if (_recording != null) await _recording.StopAsync(keep: true); // save it rather than lose it
        await _helpDesk.Link.FlushAsync(TimeSpan.FromSeconds(2)); // let HelpDesk confirm the end of the call
        ExitThread();
    }

    private void SetHotkeysSuspended(bool suspended)
    {
        if (suspended == _hotkeysSuspended) return;
        _hotkeysSuspended = suspended;
        if (suspended) _hotkeys.UnregisterAll();
        else _hotkeys.RegisterAll(_config);
    }

    // ---- clipboard ----

    private void ShowClipboardPopup()
    {
        if (!_config.ClipboardHistoryEnabled) return;
        if (_popup.Visible)
        {
            _popup.SelectNext(); // pressing the shortcut again steps down the list
            return;
        }
        _pasteTarget = NativeMethods.GetForegroundWindow();
        _popup.ShowAt(_history.Items, _snippets, GetPopupAnchor(_pasteTarget));
    }

    private Point GetPopupAnchor(nint target)
    {
        if (_config.PopupPosition == PopupPosition.Caret && target != 0)
        {
            uint thread = NativeMethods.GetWindowThreadProcessId(target, out _);
            var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
            if (NativeMethods.GetGUIThreadInfo(thread, ref info) && info.hwndCaret != 0
                && (info.flags & NativeMethods.GUI_CARETBLINKING) != 0)
            {
                var point = new POINT { X = info.rcCaret.Left, Y = info.rcCaret.Bottom };
                if (NativeMethods.ClientToScreen(info.hwndCaret, ref point))
                    return new Point(point.X, point.Y + 2);
            }
        }
        return Cursor.Position;
    }

    private async void OnPicked(ClipEntry entry)
    {
        _history.MoveToTop(entry);
        try
        {
            await _paster.PasteAsync(entry, _pasteTarget, _config.PasteAfterPick);
        }
        catch (ExternalException ex)
        {
            Notify("Couldn't paste", $"The clipboard is busy ({ex.Message}). Try again.", ToolTipIcon.Warning);
        }
    }

    private async void OnSnippetPicked(Snippet snippet)
    {
        string? clipboard = null;
        try
        {
            if (snippet.Text.Contains("{clipboard", StringComparison.OrdinalIgnoreCase) && Clipboard.ContainsText())
                clipboard = Clipboard.GetText();
        }
        catch (ExternalException)
        {
            // busy: {clipboard} becomes empty rather than failing the paste
        }
        var (text, cursorBack) = SnippetText.Expand(snippet.Text, DateTime.Now, clipboard);
        try
        {
            await _paster.PasteSnippetAsync(text, cursorBack, _pasteTarget);
        }
        catch (ExternalException ex)
        {
            Notify("Couldn't paste", $"The clipboard is busy ({ex.Message}). Try again.", ToolTipIcon.Warning);
        }
    }

    /// <summary>Snippets were changed in the app window: keep them and save.</summary>
    private void SaveSnippets(SnippetFolder snippets)
    {
        _snippets = snippets;
        try
        {
            _snippetStore.Save(snippets);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notify("Couldn't save snippets", ex.Message, ToolTipIcon.Error);
        }
    }

    private void SetClipboardListening(bool listen)
    {
        if (listen == _listening) return;
        if (listen)
        {
            _listening = NativeMethods.AddClipboardFormatListener(_window.Handle);
        }
        else
        {
            NativeMethods.RemoveClipboardFormatListener(_window.Handle);
            _listening = false;
        }
    }

    // ---- settings ----

    /// <summary>Pushes the non-hotkey parts of <see cref="_config"/> into the running features.</summary>
    private void ApplyRuntimeSettings()
    {
        _switcher.IncludeMinimized = _config.IncludeMinimizedWindows;
        if (!_config.WindowSwitchingEnabled) _switcher.EndSession();

        _history.Capacity = _config.HistorySize;
        _monitor.KeepImages = _config.KeepImages;
        _monitor.KeepFiles = _config.KeepFiles;
        SetClipboardListening(_config.ClipboardHistoryEnabled);
        if (!_config.ClipboardHistoryEnabled)
        {
            _history.Clear(); // turning it off shouldn't leave old copies lying around in memory
            if (_popup.Visible) _popup.Hide();
        }
        _helpDesk.Apply();
    }

    /// <summary>HelpDesk's Connect (or HelpDesk itself, naming the agent) changed what's saved: save it, and
    /// show it in the app window.</summary>
    private void UpdateHelpDeskSettings(Action<AppConfig> change)
    {
        change(_config);
        Save();
        _settings?.HelpDeskSaved(_config);
    }

    private IReadOnlyDictionary<HotkeyAction, string> ApplySettings(AppConfig next, bool startWithWindows)
    {
        next.Normalize();
        next.LastSaveFolder = _config.LastSaveFolder; // may have changed in an editor since Settings opened
        // Saved by Connect on the HelpDesk page, which may have happened since Settings opened.
        next.HelpDeskUrl = _config.HelpDeskUrl;
        next.HelpDeskAgent = _config.HelpDeskAgent;
        next.HelpDeskName = _config.HelpDeskName;
        var problems = _hotkeys.TryApply(next, _config);
        if (problems.Count > 0)
        {
            if (_hotkeysSuspended) _hotkeys.UnregisterAll();
            return problems;
        }
        if (_hotkeysSuspended) _hotkeys.UnregisterAll();

        _config = next;
        Save();
        ApplyRuntimeSettings();
        try
        {
            if (startWithWindows != StartupRegistration.IsEnabled()) StartupRegistration.SetEnabled(startWithWindows);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            Notify("Couldn't change \"Start with Windows\"", ex.Message, ToolTipIcon.Warning);
        }
        return problems;
    }

    private void Save()
    {
        try
        {
            _store.Save(_config);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notify("Couldn't save settings", ex.Message, ToolTipIcon.Error);
        }
    }

    private void OpenSettings() => OpenApp("General");

    /// <summary>Opens (or brings back) the app window, on <paramref name="page"/> when given.</summary>
    private void OpenApp(string? page)
    {
        if (_settings is not { IsDisposed: false })
        {
            var services = new AppServices(
                History: _history,
                CopyToClipboard: _paster.CopyToClipboard,
                Snippets: () => _snippets,
                SaveSnippets: SaveSnippets,
                TranscriptFolder: () => TranscriptFiles.ResolveFolder(_config.TranscriptFolder),
                ScreenshotFolder: () => CaptureFiles.ResolveFolder(_config.CaptureFolder),
                RecordingFolder: () => RecordingFiles.ResolveFolder(_config.RecordingFolder),
                TakeScreenshot: BeginInvokeCapture,
                StartRecording: BeginInvokeRecording,
                StartTranscription: ToggleTranscription);
            _settings = new AppWindow(_config, StartupRegistration.IsEnabled(), _appIcon, ApplySettings, SetHotkeysSuspended,
                                      _speech, () => IsTranscribing, services, _helpDesk);
            _settings.FormClosed += (_, _) =>
            {
                _settings = null;
                SetHotkeysSuspended(false);
            };
            _settings.Show();
        }
        if (_settings.WindowState == FormWindowState.Minimized) _settings.WindowState = FormWindowState.Normal;
        if (page != null) _settings.ShowPage(page);
        _settings.Activate();
    }

    private void OpenAbout()
    {
        if (_about is { IsDisposed: false })
        {
            _about.Activate();
            return;
        }
        _about = new AboutForm(_appIcon);
        _about.FormClosed += (_, _) => _about = null;
        _about.Show();
        _about.Activate();
    }

    // ---- tray menu ----

    private void RefreshMenu()
    {
        _switchingItem.Checked = _config.WindowSwitchingEnabled;
        _clipboardItem.Checked = _config.ClipboardHistoryEnabled;
        _captureItem.Checked = _config.ScreenCaptureEnabled;
        _transcriptionItem.Checked = _config.TranscriptionEnabled;
        // The Settings window holds its own copy of these; avoid two sources of truth while it's open.
        _recordingItem.Checked = _config.ScreenRecordingEnabled;
        _takeScreenshotItem.Enabled = _config.ScreenCaptureEnabled;
        _recordItem.Text = _recording != null ? "Stop recording" : "Record screen";
        _recordItem.Enabled = _config.ScreenRecordingEnabled || _recording != null;
        _recordItem.ShortcutKeyDisplayString = _config.RecordingHotkey.IsEmpty ? "" : _config.RecordingHotkey.ToDisplayString();
        _takeScreenshotItem.ShortcutKeyDisplayString = _config.CaptureHotkey.IsEmpty ? "" : _config.CaptureHotkey.ToDisplayString();
        _transcribeItem.Text = IsTranscribing ? "Stop transcription" : "Start transcription";
        _transcribeItem.Enabled = _config.TranscriptionEnabled || IsTranscribing;
        _transcribeItem.ShortcutKeyDisplayString = _config.TranscriptionHotkey.IsEmpty ? "" : _config.TranscriptionHotkey.ToDisplayString();
        _startupItem.Checked = StartupRegistration.IsEnabled();
    }

    private void ToggleFeature(Func<AppConfig, bool> isOn, Action<AppConfig, bool> set)
    {
        var next = _config.Clone();
        set(next, !isOn(next));

        var problems = _hotkeys.TryApply(next, _config);
        if (problems.Count > 0)
        {
            Notify("Couldn't turn it on",
                   string.Join("\n", problems.Select(p => $"{HotkeyManager.Describe(p.Key)}: {p.Value}")),
                   ToolTipIcon.Warning);
            return;
        }
        _config = next;
        Save();
        ApplyRuntimeSettings();
        _settings?.ReloadSettings(_config, StartupRegistration.IsEnabled()); // the app window shows the change too
    }

    private void ToggleStartup()
    {
        try
        {
            StartupRegistration.SetEnabled(!StartupRegistration.IsEnabled());
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            Notify("Couldn't change \"Start with Windows\"", ex.Message, ToolTipIcon.Warning);
        }
    }

    // ---- misc ----

    private void Notify(string title, string text, ToolTipIcon icon) =>
        _tray.ShowBalloonTip(8000, title, text, icon);

    private void OnThreadException(object sender, ThreadExceptionEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(ConfigStore.DefaultDirectory);
            File.AppendAllText(Path.Combine(ConfigStore.DefaultDirectory, "error.log"),
                               $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {e.Exception}\n\n");
        }
        catch (Exception logEx) when (logEx is IOException or UnauthorizedAccessException)
        {
            // nothing more we can do
        }
        Notify("Something went wrong", e.Exception.Message + "\nDetails are in error.log next to config.json.", ToolTipIcon.Error);
    }

    private static Icon LoadIcon(Size? size)
    {
        using var stream = typeof(TrayContext).Assembly.GetManifestResourceStream("HaakonyToolbox.app.ico")
                           ?? throw new InvalidOperationException("The app icon resource is missing.");
        return size is { } s ? new Icon(stream, s) : new Icon(stream);
    }

    protected override void ExitThreadCore()
    {
        _settings?.Close();
        _about?.Close();
        _overlay?.Close();
        foreach (var editor in Application.OpenForms.OfType<CaptureEditor>().ToList()) editor.Close(); // auto-saves
        _transcriptWindow?.Close(); // already stopped by Exit(); the file is saved as it goes
        _recording?.Dispose();
        _helpDesk.Dispose();
        Application.ThreadException -= OnThreadException;
        _switcher.Dispose();
        _hotkeys.UnregisterAll();
        SetClipboardListening(false);
        _popup.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _window.Dispose();
        base.ExitThreadCore();
    }
}
