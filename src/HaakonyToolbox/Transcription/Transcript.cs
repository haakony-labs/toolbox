using System.Globalization;
using System.Text;

namespace HaakonyToolbox.Transcription;

/// <summary>One transcribed chunk. Speaker is a speaker id ("Me", "Them", "Person 2"…; see <see cref="Transcript.DisplayName"/>),
/// or null when only a microphone is recorded without telling speakers apart.</summary>
internal sealed record TranscriptSegment(TimeSpan Start, string? Speaker, string Text, AudioSide Side = AudioSide.Microphone);

/// <summary>The transcribed text of a session, ordered by time.</summary>
internal sealed class Transcript
{
    public const string Me = "Me";
    public const string Them = "Them";

    private readonly List<TranscriptSegment> _segments = [];
    private readonly Dictionary<string, string> _names = [];

    public IReadOnlyList<TranscriptSegment> Segments => _segments;

    /// <summary>Adds a segment in time order. Returns false when it was dropped as an echo or as one of
    /// Whisper's typical made-up lines; <paramref name="removed"/> is set when an earlier segment
    /// turned out to be an echo of this one.</summary>
    public bool Add(TranscriptSegment segment, out TranscriptSegment? removed)
    {
        removed = null;
        string text = segment.Text.Trim();
        if (IsLikelyHallucination(text)) return false;
        segment = segment with { Text = text };

        // With speakers instead of headphones the mic also hears the other side of the call:
        // keep that text once, as theirs.
        if (segment.Side == AudioSide.Microphone && _segments.Any(s => s.Side == AudioSide.Computer && IsEcho(segment, s))) return false;
        if (segment.Side == AudioSide.Computer)
        {
            removed = _segments.LastOrDefault(s => s.Side == AudioSide.Microphone && IsEcho(s, segment));
            if (removed != null) _segments.Remove(removed);
        }

        int index = _segments.FindLastIndex(s => s.Start <= segment.Start) + 1;
        _segments.Insert(index, segment);
        return true;
    }

    /// <summary>The name shown for a speaker id: what it was renamed to, or the id itself.</summary>
    public string? DisplayName(string? speaker) => speaker == null ? null : _names.GetValueOrDefault(speaker, speaker);

    /// <summary>Shows <paramref name="speaker"/> as <paramref name="name"/> everywhere (empty name: back to the default).</summary>
    public void Rename(string speaker, string name)
    {
        name = name.Trim();
        if (name.Length == 0 || name == speaker) _names.Remove(speaker);
        else _names[speaker] = name;
    }

    public IEnumerable<string> Speakers => _segments.Select(s => s.Speaker).OfType<string>().Distinct();

    public bool IsAtEnd(TranscriptSegment segment) => _segments.Count > 0 && ReferenceEquals(_segments[^1], segment);

    /// <summary>Mic text that mostly repeats words the other side said at about the same time.</summary>
    internal static bool IsEcho(TranscriptSegment mic, TranscriptSegment other)
    {
        if ((mic.Start - other.Start).Duration() > TimeSpan.FromSeconds(8)) return false;
        var micWords = Words(mic.Text);
        if (micWords.Count < 2) return false;
        var otherWords = Words(other.Text).GroupBy(w => w).ToDictionary(g => g.Key, g => g.Count());
        int shared = 0;
        foreach (string word in micWords)
        {
            if (otherWords.TryGetValue(word, out int left) && left > 0)
            {
                shared++;
                otherWords[word] = left - 1;
            }
        }
        return shared >= micWords.Count * 0.6;
    }

    private static List<string> Words(string text) =>
        text.ToLowerInvariant()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new string(w.Where(char.IsLetterOrDigit).ToArray()))
            .Where(w => w.Length > 0)
            .ToList();

    // Lines Whisper is known to produce from silence or noise (it was trained on subtitled video).
    private static readonly HashSet<string> Hallucinations = new(StringComparer.OrdinalIgnoreCase)
    {
        "thank you", "thank you very much", "thanks for watching", "thank you for watching",
        "please subscribe", "subtitles by the amaraorg community", "you", "i",
        "takk for at du så på", "takk for at dere så på", "teksting av nicolai winther",
        "tekst av nicolai winther", "undertekster av amaraorg-fellesskapet",
    };

    internal static bool IsLikelyHallucination(string text)
    {
        string normalized = new string(text.Where(c => char.IsLetterOrDigit(c) || char.IsWhiteSpace(c) || c == '-').ToArray()).Trim();
        if (normalized.Length == 0) return true; // only punctuation, "..." etc.
        return Hallucinations.Contains(normalized);
    }

    public static string FormatTime(TimeSpan time) =>
        $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}";

    public string FormatLine(TranscriptSegment s) =>
        $"[{FormatTime(s.Start)}] " + (s.Speaker != null ? DisplayName(s.Speaker) + ": " : "") + s.Text;

    public string ToText(DateTime started, string details)
    {
        var sb = new StringBuilder();
        sb.Append("Transcript ").AppendLine(started.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        if (details.Length > 0) sb.AppendLine(details);
        sb.AppendLine();
        foreach (var segment in _segments) sb.AppendLine(FormatLine(segment));
        return sb.ToString();
    }
}

internal static class TranscriptFiles
{
    public static string DefaultFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Transcripts", "Haakony Toolbox");

    public static string ResolveFolder(string? configured) =>
        string.IsNullOrWhiteSpace(configured) ? DefaultFolder : Environment.ExpandEnvironmentVariables(configured.Trim());

    public static string FileName(DateTime time) =>
        $"Transcript {time.ToString("yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture)}.txt";
}
