using HaakonyToolbox.Clips;

namespace HaakonyToolbox.App;

/// <summary>What the app window's pages need from the running app.</summary>
internal sealed record AppServices(
    ClipboardHistory History,
    Action<ClipEntry> CopyToClipboard,
    Func<SnippetFolder> Snippets,
    Action<SnippetFolder> SaveSnippets,
    Func<string> TranscriptFolder,
    Func<string> ScreenshotFolder,
    Func<string> RecordingFolder,
    Action TakeScreenshot,
    Action StartRecording,
    Action StartTranscription);
