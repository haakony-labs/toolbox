using HaakonyToolbox.Config;

namespace HaakonyToolbox.Tests;

public sealed class ConfigStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "HaakonyToolboxTests-" + Guid.NewGuid().ToString("N"));
    private string ConfigPath => Path.Combine(_dir, "config.json");

    public ConfigStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void MissingFile_GivesDefaults()
    {
        var result = new ConfigStore(Path.Combine(_dir, "nope", "config.json")).Load();
        Assert.Null(result.Error);
        Assert.Equal(Defaults.ClipboardPopup, result.Config.ClipboardHotkey);
        Assert.Equal(10, result.Config.HistorySize);
    }

    [Fact]
    public void SaveThenLoad_RoundTrips()
    {
        var store = new ConfigStore(Path.Combine(_dir, "sub", "config.json")); // directory is created on save
        var config = new AppConfig
        {
            NextWindowHotkey = new Hotkey(HotkeyModifiers.Control | HotkeyModifiers.Alt, Keys.N),
            PreviousWindowHotkey = Hotkey.None,
            ClipboardHotkey = new Hotkey(HotkeyModifiers.Win | HotkeyModifiers.Shift, Keys.C),
            WindowSwitchingEnabled = false,
            IncludeMinimizedWindows = false,
            ClipboardHistoryEnabled = false,
            HistorySize = 25,
            KeepImages = false,
            KeepFiles = false,
            PopupPosition = PopupPosition.Mouse,
            PasteAfterPick = false,
            CaptureHotkey = new Hotkey(HotkeyModifiers.Control | HotkeyModifiers.Alt, Keys.S),
            ScreenCaptureEnabled = false,
            AutoSaveCaptures = false,
            CaptureFolder = @"D:\Shots",
            LastSaveFolder = @"C:\Users\me\Desktop",
            TranscriptionHotkey = new Hotkey(HotkeyModifiers.Win | HotkeyModifiers.Alt, Keys.R),
            TranscriptionEnabled = false,
            SpeechModel = "small",
            SpeechLanguage = "no",
            SpeechDevice = Transcription.SpeechDevice.Gpu,
            MicrophoneId = "{0.0.1.00000000}.{abc}",
            RecordComputerAudio = false,
            TranscriptFolder = @"D:\Notes",
            SaveRecordings = true,
            BestAccuracy = true,
        };

        store.Save(config);
        var loaded = store.Load();

        Assert.Null(loaded.Error);
        var c = loaded.Config;
        Assert.Equal(config.NextWindowHotkey, c.NextWindowHotkey);
        Assert.True(c.PreviousWindowHotkey.IsEmpty);
        Assert.Equal(config.ClipboardHotkey, c.ClipboardHotkey);
        Assert.False(c.WindowSwitchingEnabled);
        Assert.False(c.IncludeMinimizedWindows);
        Assert.False(c.ClipboardHistoryEnabled);
        Assert.Equal(25, c.HistorySize);
        Assert.False(c.KeepImages);
        Assert.False(c.KeepFiles);
        Assert.Equal(PopupPosition.Mouse, c.PopupPosition);
        Assert.False(c.PasteAfterPick);
        Assert.Equal(config.CaptureHotkey, c.CaptureHotkey);
        Assert.False(c.ScreenCaptureEnabled);
        Assert.False(c.AutoSaveCaptures);
        Assert.Equal(@"D:\Shots", c.CaptureFolder);
        Assert.Equal(@"C:\Users\me\Desktop", c.LastSaveFolder);
        Assert.Equal(config.TranscriptionHotkey, c.TranscriptionHotkey);
        Assert.False(c.TranscriptionEnabled);
        Assert.Equal("small", c.SpeechModel);
        Assert.Equal("no", c.SpeechLanguage);
        Assert.Equal(Transcription.SpeechDevice.Gpu, c.SpeechDevice);
        Assert.Equal("{0.0.1.00000000}.{abc}", c.MicrophoneId);
        Assert.False(c.RecordComputerAudio);
        Assert.Equal(@"D:\Notes", c.TranscriptFolder);
        Assert.True(c.SaveRecordings);
        Assert.True(c.BestAccuracy);
    }

    [Fact]
    public void TranscriptionDefaults_NeedNoDownloadToLoad()
    {
        var c = new AppConfig();
        Assert.Equal(Defaults.Transcription, c.TranscriptionHotkey);
        Assert.Equal("large-v3-turbo", c.SpeechModel);
        Assert.Equal("auto", c.SpeechLanguage);
        Assert.Equal(Transcription.SpeechDevice.Auto, c.SpeechDevice);
        Assert.True(c.RecordComputerAudio);
        Assert.Empty(HotkeyManager.FindDuplicates(c)); // the new default clashes with no other shortcut
    }

    [Fact]
    public void SavedFile_IsReadable()
    {
        var store = new ConfigStore(ConfigPath);
        store.Save(new AppConfig { ClipboardHotkey = new Hotkey(HotkeyModifiers.Control | HotkeyModifiers.Shift, Keys.V) });
        string json = File.ReadAllText(ConfigPath);
        Assert.Contains("\"clipboardHotkey\": \"Ctrl+Shift+V\"", json);
        Assert.Contains("\"popupPosition\": \"Caret\"", json);
    }

    [Fact]
    public void PartialFile_KeepsDefaultsForMissingFields_AndIgnoresUnknownOnes()
    {
        File.WriteAllText(ConfigPath, """
            {
              // comments and trailing commas are fine
              "historySize": 15,
              "somethingFromTheFuture": true,
            }
            """);

        var result = new ConfigStore(ConfigPath).Load();

        Assert.Null(result.Error);
        Assert.Equal(15, result.Config.HistorySize);
        Assert.Equal(Defaults.NextWindow, result.Config.NextWindowHotkey);
        Assert.True(result.Config.ClipboardHistoryEnabled);
    }

    [Theory]
    [InlineData(1, AppConfig.MinHistorySize)]
    [InlineData(1000, AppConfig.MaxHistorySize)]
    public void HistorySize_IsClamped(int stored, int expected)
    {
        File.WriteAllText(ConfigPath, $$"""{ "historySize": {{stored}} }""");
        Assert.Equal(expected, new ConfigStore(ConfigPath).Load().Config.HistorySize);
    }

    [Theory]
    [InlineData("{ this is not json")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("""{ "clipboardHotkey": "Ctrl+Banana" }""")]
    public void CorruptFile_GivesDefaults_ReportsError_AndKeepsBackup(string content)
    {
        File.WriteAllText(ConfigPath, content);

        var result = new ConfigStore(ConfigPath).Load();

        Assert.NotNull(result.Error);
        Assert.Equal(Defaults.ClipboardPopup, result.Config.ClipboardHotkey);
        Assert.Equal(content, File.ReadAllText(ConfigPath + ".bak"));
    }
}

public sealed class ConfigMigrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "HaakonyToolboxMigration-" + Guid.NewGuid().ToString("N"));
    private string Legacy => Path.Combine(_dir, "UnshitWindows", "config.json");
    private string Current => Path.Combine(_dir, "Haakony Toolbox", "config.json");

    public ConfigMigrationTests() => Directory.CreateDirectory(Path.Combine(_dir, "UnshitWindows"));

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void CopiesOldSettingsTheFirstTime_AndKeepsTheOldFile()
    {
        File.WriteAllText(Legacy, """{ "historySize": 22 }""");

        Assert.True(ConfigStore.MigrateLegacy(Legacy, Current));

        Assert.Equal(22, new ConfigStore(Current).Load().Config.HistorySize);
        Assert.True(File.Exists(Legacy));
    }

    [Fact]
    public void NeverOverwritesNewSettings()
    {
        File.WriteAllText(Legacy, """{ "historySize": 22 }""");
        Directory.CreateDirectory(Path.GetDirectoryName(Current)!);
        File.WriteAllText(Current, """{ "historySize": 7 }""");

        Assert.False(ConfigStore.MigrateLegacy(Legacy, Current));
        Assert.Equal(7, new ConfigStore(Current).Load().Config.HistorySize);
    }

    [Fact]
    public void NothingToMigrate() => Assert.False(ConfigStore.MigrateLegacy(Legacy, Current));
}
