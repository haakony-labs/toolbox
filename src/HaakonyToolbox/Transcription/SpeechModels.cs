namespace HaakonyToolbox.Transcription;

/// <summary>A Whisper model in OpenVINO format on Hugging Face, pinned to one revision.</summary>
internal sealed record SpeechModel(string Id, string Name, string Repo, string Revision, int SizeMB, string Description)
{
    public string FolderName => Repo[(Repo.IndexOf('/') + 1)..];
    public override string ToString() => $"{Name} ({SizeMB} MB)";
}

internal static class SpeechModels
{
    public static readonly SpeechModel LargeV3Turbo = new(
        "large-v3-turbo", "Large v3 Turbo", "OpenVINO/whisper-large-v3-turbo-int4-ov",
        "ae50b4d9a9dbaf16f2df59c23f3984e42f864dfc", 475, "Best accuracy, also for Norwegian.");

    public static readonly SpeechModel Small = new(
        "small", "Small", "OpenVINO/whisper-small-int8-ov",
        "5b831719e093f86e1970be663e524fe001489f9b", 245, "Faster; weaker on Norwegian.");

    public static readonly SpeechModel Base = new(
        "base", "Base", "OpenVINO/whisper-base-int8-ov",
        "0606293f0511136ada21755a265492f623a934b8", 81, "Fastest; mostly good for English.");

    public static IReadOnlyList<SpeechModel> All { get; } = [LargeV3Turbo, Small, Base];

    /// <summary>The full Large v3 (32 decoder layers to Turbo's 4): slower but more accurate, especially for
    /// languages like Norwegian. With "Best accuracy" it writes the finished sentences while the model
    /// above keeps doing the live drafts. Not offered on its own: as the live model it would lag.</summary>
    public static readonly SpeechModel Accurate = new(
        "large-v3", "Large v3", "OpenVINO/whisper-large-v3-int8-ov",
        "5603442ef51120fc1d5bb6c8749d01592b14acb5", 1496, "Most accurate; writes the finished sentences.");

    public static SpeechModel Find(string? id) => All.FirstOrDefault(m => m.Id == id) ?? LargeV3Turbo;
}

/// <summary>Spoken languages offered in Settings; the code is Whisper's language code.</summary>
internal sealed record SpeechLanguage(string Code, string Name)
{
    public const string Auto = "auto";
    public override string ToString() => Name;

    public static IReadOnlyList<SpeechLanguage> All { get; } =
    [
        new(Auto, "Detect automatically"),
        new("no", "Norwegian"),
        new("en", "English"),
        new("sv", "Swedish"),
        new("da", "Danish"),
        new("de", "German"),
        new("fr", "French"),
        new("es", "Spanish"),
        new("nl", "Dutch"),
        new("fi", "Finnish"),
        new("pl", "Polish"),
    ];

    public static SpeechLanguage Find(string? code) => All.FirstOrDefault(l => l.Code == code) ?? All[0];
}

/// <summary>Which OpenVINO device runs the model. Auto tries the NPU, then the GPU, then the CPU.</summary>
internal enum SpeechDevice
{
    Auto,
    Npu,
    Gpu,
    Cpu,
}
