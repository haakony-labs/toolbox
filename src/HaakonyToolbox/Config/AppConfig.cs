using System.Text.Json.Serialization;
using HaakonyToolbox.Native;

namespace HaakonyToolbox.Config;

internal enum PopupPosition
{
    /// <summary>At the text caret when the target app exposes one, otherwise at the mouse.</summary>
    Caret,
    Mouse,
}

/// <summary>Everything the user can configure. Missing JSON fields keep these defaults.</summary>
internal sealed class AppConfig
{
    public const int MinHistorySize = 5;
    public const int MaxHistorySize = 30;

    public Hotkey NextWindowHotkey { get; set; } = Defaults.NextWindow;
    public Hotkey PreviousWindowHotkey { get; set; } = Defaults.PreviousWindow;
    public Hotkey ClipboardHotkey { get; set; } = Defaults.ClipboardPopup;

    public bool WindowSwitchingEnabled { get; set; } = true;
    public bool IncludeMinimizedWindows { get; set; } = true;

    public bool ClipboardHistoryEnabled { get; set; } = true;
    public int HistorySize { get; set; } = 10;
    public bool KeepImages { get; set; } = true;
    public bool KeepFiles { get; set; } = true;
    public PopupPosition PopupPosition { get; set; } = PopupPosition.Caret;
    public bool PasteAfterPick { get; set; } = true;

    public Hotkey CaptureHotkey { get; set; } = Defaults.ScreenCapture;
    public bool ScreenCaptureEnabled { get; set; } = true;
    public bool AutoSaveCaptures { get; set; } = true;
    /// <summary>Auto-save folder; empty means Pictures\Screenshots\Haakony Toolbox.</summary>
    public string CaptureFolder { get; set; } = "";
    /// <summary>Where "Save as" last saved, to start the dialog there next time.</summary>
    public string LastSaveFolder { get; set; } = "";

    public Hotkey TranscriptionHotkey { get; set; } = Defaults.Transcription;
    public bool TranscriptionEnabled { get; set; } = true;
    /// <summary>Id from <see cref="Transcription.SpeechModels"/>.</summary>
    public string SpeechModel { get; set; } = Transcription.SpeechModels.LargeV3Turbo.Id;
    /// <summary>Whisper language code, or "auto".</summary>
    public string SpeechLanguage { get; set; } = Transcription.SpeechLanguage.Auto;
    public Transcription.SpeechDevice SpeechDevice { get; set; } = Transcription.SpeechDevice.Auto;
    /// <summary>Windows audio endpoint id; empty means the default communications microphone.</summary>
    public string MicrophoneId { get; set; } = "";
    public bool RecordComputerAudio { get; set; } = true;
    /// <summary>Windows audio output recorded as "Them" (a headset or phone adapter); empty means the default speakers.</summary>
    public string ComputerAudioId { get; set; } = "";
    /// <summary>Empty means Documents\Transcripts\Haakony Toolbox.</summary>
    public string TranscriptFolder { get; set; } = "";
    /// <summary>Start each transcription with "Save audio" ticked (it can be changed in the window).</summary>
    public bool SaveRecordings { get; set; }
    /// <summary>Show what's being said as greyed draft text before each sentence is finished.</summary>
    public bool LiveDrafts { get; set; } = true;
    /// <summary>Label sentences by voice ("Person 1", "Person 2"…) instead of just Me and Them.</summary>
    public bool SpeakerRecognition { get; set; } = true;
    /// <summary>Finished sentences by the full Whisper Large v3 (a second engine) while the chosen model does the live drafts.</summary>
    public bool BestAccuracy { get; set; }

    /// <summary>Show the call assistant (suggested fixes, questions, ticket notes) beside the live transcript.</summary>
    public bool AssistantEnabled { get; set; }
    public Assistant.AssistantProvider AssistantProvider { get; set; } = Assistant.AssistantProvider.Local;
    /// <summary>Ollama server: "http://host:11434", or just a host name or address.</summary>
    public string OllamaUrl { get; set; } = Assistant.AssistantBackends.DefaultOllamaUrl;
    public string OllamaModel { get; set; } = Assistant.AssistantBackends.DefaultOllamaModel;
    public string ClaudeModel { get; set; } = Assistant.AssistantBackends.DefaultClaudeModel;
    public string OpenAiModel { get; set; } = Assistant.AssistantBackends.DefaultOpenAiModel;
    /// <summary>Folder of the user's own .md/.txt help articles; empty for none.</summary>
    public string KnowledgeFolder { get; set; } = "";

    /// <summary>"Activate HelpDesk features": the HelpDesk page in Settings and the HelpDesk bar in calls. While
    /// off, nothing about HelpDesk is shown and nothing is sent to it.</summary>
    public bool HelpDeskFeatures { get; set; }
    /// <summary>Send calls to HelpDesk (needs <see cref="HelpDeskFeatures"/> and a key from Connect).</summary>
    public bool HelpDeskEnabled { get; set; }
    /// <summary>The link address Connect saved, e.g. wss://helpdesk.example/ws/toolbox. The key is in Windows Credential Manager.</summary>
    public string HelpDeskUrl { get; set; } = "";
    /// <summary>The HelpDesk agent the key belongs to, and their name, as HelpDesk told it.</summary>
    public string HelpDeskAgent { get; set; } = "";
    public string HelpDeskName { get; set; } = "";

    public Hotkey RecordingHotkey { get; set; } = Defaults.ScreenRecording;
    public bool ScreenRecordingEnabled { get; set; } = true;
    /// <summary>Empty means Videos\Haakony Toolbox.</summary>
    public string RecordingFolder { get; set; } = "";
    public bool RecordMicrophone { get; set; }
    public bool RecordComputerSound { get; set; } = true;
    public int RecordingFps { get; set; } = 30;
    public bool RecordCursor { get; set; } = true;

    public AppConfig Clone() => (AppConfig)MemberwiseClone();

    public void Normalize()
    {
        HistorySize = Math.Clamp(HistorySize, MinHistorySize, MaxHistorySize);
        if (!Recording.RecordingOptions.FrameRates.Contains(RecordingFps)) RecordingFps = 30;
    }
}

internal static class Defaults
{
    /// <summary>The key physically above Tab (scan code 0x29) in the current layout:
    /// VK_OEM_5 ('|') on Norwegian, VK_OEM_3 ('`') on US.</summary>
    public static Keys AboveTabKey { get; } = ResolveAboveTabKey();

    public static Hotkey NextWindow => new(HotkeyModifiers.Alt, AboveTabKey);
    public static Hotkey PreviousWindow => new(HotkeyModifiers.Alt | HotkeyModifiers.Shift, AboveTabKey);
    public static Hotkey ClipboardPopup => new(HotkeyModifiers.Control | HotkeyModifiers.Shift, Keys.V);
    // Not Print Screen: Windows 11 sends that to its own Snipping Tool by default.
    public static Hotkey ScreenCapture => new(HotkeyModifiers.Control | HotkeyModifiers.Shift, Keys.S);
    public static Hotkey PrintScreen => new(HotkeyModifiers.None, Keys.PrintScreen);
    // Not Ctrl+Shift+T: browsers use that to reopen a closed tab.
    public static Hotkey Transcription => new(HotkeyModifiers.Control | HotkeyModifiers.Alt, Keys.T);
    // Not Ctrl+Shift+R: browsers use that to reload; Win+Alt+R is the Xbox Game Bar's.
    public static Hotkey ScreenRecording => new(HotkeyModifiers.Control | HotkeyModifiers.Alt, Keys.R);

    private static Keys ResolveAboveTabKey()
    {
        uint vk = NativeMethods.MapVirtualKeyEx(0x29, NativeMethods.MAPVK_VSC_TO_VK, NativeMethods.GetKeyboardLayout(0));
        return vk != 0 ? (Keys)vk : Keys.Oem3;
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppConfig))]
internal sealed partial class ConfigJsonContext : JsonSerializerContext;
