using System.Globalization;
using System.Text.RegularExpressions;

namespace HaakonyToolbox.Transcription;

/// <summary>A saved transcript as the browser lists it.</summary>
internal sealed record TranscriptInfo(
    string Path,
    DateTime Started,
    TimeSpan Length,
    IReadOnlyList<string> Speakers,
    int Lines,
    string FirstLine,
    string? AudioPath,
    string Text);

/// <summary>Finds and reads the transcripts the app saved (see <see cref="Transcript.ToText"/> for the format).</summary>
internal static partial class TranscriptLibrary
{
    [GeneratedRegex(@"^\[(\d+):(\d{2}):(\d{2})\] (?:(?<speaker>[^:\r\n]{1,60}): )?(?<text>.*)$")]
    private static partial Regex LineRegex();

    /// <summary>The transcripts in <paramref name="folder"/>, newest first. Unreadable files are skipped.</summary>
    public static List<TranscriptInfo> Scan(string folder)
    {
        var result = new List<TranscriptInfo>();
        if (!Directory.Exists(folder)) return result;
        foreach (var file in Directory.EnumerateFiles(folder, "Transcript *.txt"))
        {
            try
            {
                result.Add(Parse(file, File.ReadAllText(file)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // being written or locked: it shows up on the next refresh
            }
        }
        return result.OrderByDescending(t => t.Started).ToList();
    }

    public static TranscriptInfo Parse(string path, string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        DateTime started = File.Exists(path) ? File.GetCreationTime(path) : DateTime.MinValue;
        if (lines.Length > 0 && lines[0].StartsWith("Transcript ", StringComparison.Ordinal)
            && DateTime.TryParseExact(lines[0]["Transcript ".Length..].Trim(), "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var header))
            started = header;

        var speakers = new List<string>();
        int count = 0;
        TimeSpan last = TimeSpan.Zero;
        string first = "";
        foreach (string line in lines)
        {
            var m = LineRegex().Match(line);
            if (!m.Success) continue;
            count++;
            last = new TimeSpan(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                                int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture));
            if (m.Groups["speaker"].Success && !speakers.Contains(m.Groups["speaker"].Value)) speakers.Add(m.Groups["speaker"].Value);
            if (first.Length == 0) first = m.Groups["text"].Value;
        }

        string? audio = null;
        foreach (string ext in new[] { ".m4a", ".wav" })
        {
            string candidate = System.IO.Path.ChangeExtension(path, ext);
            if (File.Exists(candidate)) { audio = candidate; break; }
        }
        return new TranscriptInfo(path, started, last, speakers, count, first, audio, text);
    }

    /// <summary>Search: every word must appear somewhere in the transcript (any case).</summary>
    public static bool Matches(TranscriptInfo info, string query)
    {
        foreach (string word in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (!info.Text.Contains(word, StringComparison.CurrentCultureIgnoreCase)) return false;
        return true;
    }
}
