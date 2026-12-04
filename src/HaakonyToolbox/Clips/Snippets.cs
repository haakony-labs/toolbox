using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace HaakonyToolbox.Clips;

/// <summary>A saved text to paste again and again. See <see cref="SnippetText"/> for its placeholders.</summary>
internal sealed class Snippet
{
    public string Name { get; set; } = "";
    public string Text { get; set; } = "";
}

/// <summary>A folder of snippets, which can hold more folders.</summary>
internal sealed class SnippetFolder
{
    public string Name { get; set; } = "";
    public List<SnippetFolder> Folders { get; set; } = [];
    public List<Snippet> Snippets { get; set; } = [];

    /// <summary>Every snippet in this folder and below, with its folder path ("Work / Mail").</summary>
    public IEnumerable<(string Path, Snippet Snippet)> All(string path = "")
    {
        foreach (var snippet in Snippets) yield return (path, snippet);
        foreach (var folder in Folders)
            foreach (var item in folder.All(path.Length == 0 ? folder.Name : path + " / " + folder.Name))
                yield return item;
    }

    /// <summary>The folder directly holding <paramref name="snippet"/>, searching from here.</summary>
    public SnippetFolder? FolderOf(Snippet snippet) =>
        Snippets.Contains(snippet) ? this : Folders.Select(f => f.FolderOf(snippet)).FirstOrDefault(f => f != null);

    /// <summary>The folder directly holding <paramref name="folder"/>, searching from here.</summary>
    public SnippetFolder? ParentOf(SnippetFolder folder) =>
        Folders.Contains(folder) ? this : Folders.Select(f => f.ParentOf(folder)).FirstOrDefault(f => f != null);

    public bool Contains(SnippetFolder folder) => folder == this || Folders.Any(f => f.Contains(folder));
}

/// <summary>Fills in a snippet's placeholders when it's pasted.</summary>
internal static partial class SnippetText
{
    public const string Help =
        "{date}, {time}, {datetime}: now, in your regional format; add a format like {date:yyyy-MM-dd} or {time:HH.mm}.\n" +
        "{clipboard}: the text on the clipboard.\n" +
        "{cursor}: where the text cursor ends up after pasting.\n" +
        "{{ and }}: a literal { or }.";

    [GeneratedRegex(@"\{\{|\}\}|\{(date|time|datetime|clipboard|cursor)(?::([^{}]*))?\}", RegexOptions.IgnoreCase)]
    private static partial Regex Placeholder();

    /// <summary>The text to paste, and how many characters the cursor must move back from the end
    /// to land on {cursor} (0 without one). A line break counts as one move.</summary>
    public static (string Text, int CursorBack) Expand(string template, DateTime now, string? clipboard, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        int cursorAt = -1;
        var sb = new StringBuilder();
        int last = 0;
        foreach (Match m in Placeholder().Matches(template))
        {
            sb.Append(template, last, m.Index - last);
            last = m.Index + m.Length;
            if (m.Value == "{{") { sb.Append('{'); continue; }
            if (m.Value == "}}") { sb.Append('}'); continue; }

            string name = m.Groups[1].Value.ToLowerInvariant();
            string? format = m.Groups[2].Success && m.Groups[2].Value.Length > 0 ? m.Groups[2].Value : null;
            switch (name)
            {
                case "date": sb.Append(Format(now, format ?? culture.DateTimeFormat.ShortDatePattern, culture)); break;
                case "time": sb.Append(Format(now, format ?? culture.DateTimeFormat.ShortTimePattern, culture)); break;
                case "datetime":
                    sb.Append(Format(now, format ?? culture.DateTimeFormat.ShortDatePattern + " " + culture.DateTimeFormat.ShortTimePattern, culture));
                    break;
                case "clipboard": sb.Append(clipboard ?? ""); break;
                case "cursor": if (cursorAt < 0) cursorAt = sb.Length; break; // only the first one counts
            }
        }
        sb.Append(template, last, template.Length - last);

        string text = sb.ToString();
        int back = cursorAt < 0 ? 0 : CaretMoves(text.AsSpan(cursorAt));
        return (text, back);
    }

    /// <summary>A bad format is pasted as written rather than failing the paste.</summary>
    private static string Format(DateTime value, string format, CultureInfo culture)
    {
        try
        {
            return value.ToString(format, culture);
        }
        catch (FormatException)
        {
            return format;
        }
    }

    /// <summary>Left-arrow presses to cross <paramref name="text"/>: \r\n is one, like a text box treats it.</summary>
    internal static int CaretMoves(ReadOnlySpan<char> text)
    {
        int moves = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            else if (char.IsLowSurrogate(text[i])) continue; // a surrogate pair is one character on screen
            moves++;
        }
        return moves;
    }
}

/// <summary>Reads and writes snippets.json next to config.json.</summary>
internal sealed class SnippetStore(string filePath)
{
    private static readonly JsonWriterOptions WriterOptions = new() { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string DefaultPath => Path.Combine(Config.ConfigStore.DefaultDirectory, "snippets.json");

    public string FilePath { get; } = filePath;

    /// <summary>The saved snippets; examples when there's no file yet. A broken file is kept as .bak.</summary>
    public SnippetFolder Load()
    {
        if (!File.Exists(FilePath)) return Examples();
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(FilePath), SnippetJsonContext.Default.SnippetFolder) ?? new SnippetFolder();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            try
            {
                File.Copy(FilePath, FilePath + ".bak", overwrite: true);
            }
            catch (Exception copyEx) when (copyEx is IOException or UnauthorizedAccessException)
            {
            }
            return new SnippetFolder();
        }
    }

    public void Save(SnippetFolder root)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        string temp = FilePath + ".tmp";
        using (var stream = File.Create(temp))
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
            JsonSerializer.Serialize(writer, root, SnippetJsonContext.Default.SnippetFolder);
        File.Move(temp, FilePath, overwrite: true);
    }

    public static SnippetFolder Examples() => new()
    {
        Folders =
        [
            new SnippetFolder
            {
                Name = "Examples",
                Snippets =
                [
                    new Snippet { Name = "Today's date", Text = "{date}" },
                    new Snippet { Name = "Timestamp", Text = "{date:yyyy-MM-dd} {time:HH:mm}" },
                    new Snippet { Name = "Quote the clipboard", Text = "> {clipboard}\n\n{cursor}" },
                ],
            },
        ],
    };
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true,
                             ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(SnippetFolder))]
internal sealed partial class SnippetJsonContext : JsonSerializerContext;
