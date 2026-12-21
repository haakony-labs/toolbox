using System.Globalization;

namespace HaakonyToolbox.Transcription;

/// <summary>
/// Builds Whisper's "initial prompt": text the model reads as if it came just before the audio.
/// A short sentence in the expected language steers both which language Whisper picks and how it
/// spells (Bokmål rather than Danish or Icelandic for Norwegian), and the previous sentence keeps
/// names and terms consistent from one chunk to the next.
/// </summary>
internal static class SpeechPrompt
{
    private const int MaxContextChars = 200;

    // One sentence per language, written the way the language should be spelled. Deliberately something
    // nobody says, because Whisper sometimes copies its prompt into the result on very short audio:
    // this way <see cref="StripPrimer"/> can remove it without ever touching real speech.
    private static readonly Dictionary<string, string> Primers = new()
    {
        ["no"] = "Dette er en transkripsjon av en samtale på norsk.",
        ["en"] = "This is a transcript of a conversation in English.",
        ["sv"] = "Detta är en transkription av ett samtal på svenska.",
        ["da"] = "Dette er en transskription af en samtale på dansk.",
        ["de"] = "Dies ist ein Transkript eines Gesprächs auf Deutsch.",
        ["fr"] = "Ceci est la transcription d'une conversation en français.",
        ["es"] = "Esta es la transcripción de una conversación en español.",
        ["nl"] = "Dit is een transcriptie van een gesprek in het Nederlands.",
        ["fi"] = "Tämä on litterointi suomenkielisestä keskustelusta.",
        ["pl"] = "To jest transkrypcja rozmowy po polsku.",
    };

    /// <summary>The Windows display language as a Whisper code, if Settings offers it ("nb"/"nn" → "no").</summary>
    public static string? WindowsLanguage(CultureInfo? culture = null)
    {
        string code = (culture ?? CultureInfo.CurrentUICulture).TwoLetterISOLanguageName;
        if (code is "nb" or "nn") code = "no";
        return Primers.ContainsKey(code) ? code : null;
    }

    /// <summary>The language to steer towards: the chosen one, or with automatic detection the Windows language.</summary>
    public static string? HintLanguage(string languageSetting, string? windowsLanguage) =>
        languageSetting == SpeechLanguage.Auto || string.IsNullOrEmpty(languageSetting) ? windowsLanguage : languageSetting;

    /// <summary>The prompt: the language primer, then the words to expect (HelpDesk's glossary line), then the
    /// previous sentence, which sits closest to the audio.</summary>
    public static string Build(string? hintLanguage, string previousText, string glossary = "")
    {
        string primer = hintLanguage != null && Primers.TryGetValue(hintLanguage, out var p) ? p : "";
        string context = Tail(previousText.Trim(), MaxContextChars);
        return string.Join(" ", new[] { primer, glossary.Trim(), context }.Where(part => part.Length > 0));
    }

    private const int MaxGlossaryChars = 300;

    /// <summary>Words HelpDesk expects in calls ("Norgespris", "nettleie"…) as one prompt line, as many as fit in
    /// 300 characters (the prompt has room for about 220 tokens in all).</summary>
    public static string GlossaryLine(IEnumerable<string> terms)
    {
        var line = new System.Text.StringBuilder();
        foreach (string term in terms.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (line.Length + term.Length + 3 > MaxGlossaryChars) break;
            if (line.Length > 0) line.Append(", ");
            line.Append(term);
        }
        return line.Length > 0 ? line.Append('.').ToString() : "";
    }

    /// <summary>Whisper sometimes copies its prompt on very short audio: a result that is nothing but three or
    /// more of the glossary's words in a list is that, not speech.</summary>
    public static bool IsGlossaryEcho(string text, string glossary)
    {
        if (glossary.Length == 0) return false;
        var terms = new HashSet<string>(glossary.TrimEnd('.').Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
                                         StringComparer.OrdinalIgnoreCase);
        var parts = text.Trim().TrimEnd('.', '!', '?').Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 && parts.All(terms.Contains);
    }

    /// <summary>Removes the primer for <paramref name="hintLanguage"/> from a result, whole or from its
    /// fourth word on (Whisper may copy just the tail), matching words regardless of case and punctuation.</summary>
    public static string StripPrimer(string text, string? hintLanguage)
    {
        if (hintLanguage == null || !Primers.TryGetValue(hintLanguage, out var primer)) return text;
        var words = primer.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                          .Select(w => System.Text.RegularExpressions.Regex.Escape(w.Trim('.', ',', '!', '?')))
                          .ToArray();
        // The whole sentence, or any run of its last words of at least four (e.g. "en samtale på norsk").
        for (int start = 0; start <= words.Length - 4; start++)
        {
            string pattern = @"\b" + string.Join(@"\W+", words[start..]) + @"\b[.,!?]*";
            var stripped = System.Text.RegularExpressions.Regex.Replace(text, pattern, "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            if (stripped != text) return System.Text.RegularExpressions.Regex.Replace(stripped, @"\s{2,}", " ").Trim(' ', ',');
        }
        return text;
    }

    /// <summary>The end of <paramref name="text"/>, at most <paramref name="max"/> characters, starting at a word.</summary>
    internal static string Tail(string text, int max)
    {
        if (text.Length <= max) return text;
        string tail = text[^max..];
        int space = tail.IndexOf(' ');
        return space >= 0 && space < tail.Length - 1 ? tail[(space + 1)..] : tail;
    }
}
