using System.Text;

namespace HaakonyToolbox.Assistant;

/// <summary>
/// The user's own help articles: a folder of .md and .txt files, read once per call and split into
/// sections. The sections that share the most (rare) words with the recent transcript are given to the
/// model (BM25 ranking, no index or download needed).
/// </summary>
internal sealed class KnowledgeBase
{
    internal sealed record Match(string Title, string Text, double Score);
    private sealed record Section(string Title, string Text, Dictionary<string, int> Terms, int Length);

    private const int MaxFiles = 2000;
    private const long MaxFileBytes = 512 * 1024;
    private const int SectionChars = 1800;

    private readonly List<Section> _sections = [];
    private readonly Dictionary<string, int> _documentFrequency = [];
    private double _averageLength;

    public int FileCount { get; private set; }
    public int SectionCount => _sections.Count;

    public static KnowledgeBase Load(string folder)
    {
        var kb = new KnowledgeBase();
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return kb;
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(folder, "*.*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Where(f => f.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                .Take(MaxFiles)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return kb;
        }
        foreach (string file in files)
        {
            try
            {
                if (new FileInfo(file).Length > MaxFileBytes) continue;
                kb.AddDocument(Path.GetFileNameWithoutExtension(file), File.ReadAllText(file));
                kb.FileCount++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        kb.Finish();
        return kb;
    }

    internal void AddDocument(string name, string text)
    {
        foreach (var (title, body) in SplitSections(name, text))
        {
            var terms = new Dictionary<string, int>();
            int length = 0;
            foreach (string term in Terms(title + " " + body))
            {
                terms[term] = terms.GetValueOrDefault(term) + 1;
                length++;
            }
            if (length == 0) continue;
            _sections.Add(new Section(title, body, terms, length));
        }
    }

    internal void Finish()
    {
        _documentFrequency.Clear();
        foreach (var s in _sections)
            foreach (string term in s.Terms.Keys)
                _documentFrequency[term] = _documentFrequency.GetValueOrDefault(term) + 1;
        _averageLength = _sections.Count == 0 ? 1 : _sections.Average(s => s.Length);
    }

    /// <summary>The best sections for <paramref name="query"/>, up to about <paramref name="maxChars"/> of text.</summary>
    public IReadOnlyList<Match> Search(string query, int top = 3, int maxChars = 5000)
    {
        if (_sections.Count == 0) return [];
        var queryTerms = Terms(query).Distinct().ToList();
        if (queryTerms.Count == 0) return [];
        const double k1 = 1.2, b = 0.75;
        int n = _sections.Count;
        var scored = new List<Match>();
        foreach (var s in _sections)
        {
            double score = 0;
            foreach (string term in queryTerms)
            {
                if (!s.Terms.TryGetValue(term, out int tf)) continue;
                int df = _documentFrequency[term];
                double idf = Math.Log(1 + (n - df + 0.5) / (df + 0.5));
                score += idf * tf * (k1 + 1) / (tf + k1 * (1 - b + b * s.Length / _averageLength));
            }
            if (score > 0) scored.Add(new Match(s.Title, s.Text, score));
        }
        var result = new List<Match>();
        int chars = 0;
        // A weak match only adds noise: keep those that score at least a third of the best.
        double best = scored.Count > 0 ? scored.Max(m => m.Score) : 0;
        foreach (var m in scored.OrderByDescending(m => m.Score).Where(m => m.Score >= best / 3).Take(top))
        {
            if (chars + m.Text.Length > maxChars && result.Count > 0) break;
            result.Add(m);
            chars += m.Text.Length;
        }
        return result;
    }

    /// <summary>Splits an article at its Markdown headings, and long parts again at paragraphs.</summary>
    internal static IEnumerable<(string Title, string Body)> SplitSections(string name, string text)
    {
        string heading = name;
        var body = new StringBuilder();
        foreach (string raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.TrimEnd();
            if (line.StartsWith('#'))
            {
                foreach (var part in Flush()) yield return part;
                string h = line.TrimStart('#').Trim();
                heading = h.Length > 0 && !h.Equals(name, StringComparison.OrdinalIgnoreCase) ? $"{name}: {h}" : name;
                continue;
            }
            body.Append(line).Append('\n');
        }
        foreach (var part in Flush()) yield return part;

        IEnumerable<(string, string)> Flush()
        {
            string all = body.ToString().Trim();
            body.Clear();
            if (all.Length == 0) yield break;
            if (all.Length <= SectionChars)
            {
                yield return (heading, all);
                yield break;
            }
            var chunk = new StringBuilder();
            foreach (string paragraph in all.Split("\n\n"))
            {
                if (chunk.Length > 0 && chunk.Length + paragraph.Length > SectionChars)
                {
                    yield return (heading, chunk.ToString().Trim());
                    chunk.Clear();
                }
                chunk.Append(paragraph).Append("\n\n");
            }
            if (chunk.Length > 0) yield return (heading, chunk.ToString().Trim());
        }
    }

    // Common English and Norwegian words that say nothing about the problem.
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "that", "this", "with", "you", "your", "are", "was", "have", "has", "not", "but", "can", "its",
        "it's", "from", "they", "what", "when", "then", "there", "just", "yes", "okay", "about", "will", "would", "could",
        "og", "det", "som", "jeg", "du", "har", "ikke", "til", "med", "på", "er", "en", "et", "den", "for", "av", "kan",
        "vi", "så", "da", "men", "ja", "nei", "hva", "når", "skal", "var", "meg", "deg", "seg", "har", "også", "bare",
    };

    internal static IEnumerable<string> Terms(string text)
    {
        var word = new StringBuilder();
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c))
            {
                word.Append(char.ToLowerInvariant(c));
                continue;
            }
            if (Take(word) is { } w) yield return w;
        }
        if (Take(word) is { } last) yield return last;

        static string? Take(StringBuilder word)
        {
            if (word.Length == 0) return null;
            string w = word.ToString();
            word.Clear();
            return w.Length >= 3 && !StopWords.Contains(w) ? w : null;
        }
    }
}
