using System.Text.Json;

namespace HaakonyToolbox.Assistant;

internal enum FixLikelihood
{
    Likely,
    Possible,
    Unlikely,
}

/// <summary>One suggested fix: what to do, why it fits what the caller said, and the steps.</summary>
internal sealed record SuggestedFix(string Title, FixLikelihood Likelihood, string Why, IReadOnlyList<string> Steps)
{
    public string StepsAsText() =>
        Title + Environment.NewLine + string.Join(Environment.NewLine, Steps.Select((s, i) => $"{i + 1}. {s}"));
}

/// <summary>What the assistant made of the call so far. Empty strings mean "not known yet".</summary>
internal sealed record CallInsight(
    string Problem,
    string Started,
    string Affects,
    string Tried,
    IReadOnlyList<SuggestedFix> Fixes,
    IReadOnlyList<string> AskNext,
    string TicketNotes,
    bool Solved)
{
    public static CallInsight Empty { get; } = new("", "", "", "", [], [], "", false);

    /// <summary>The JSON the models are asked for. Every field is required and nothing extra is
    /// allowed, which is what OpenAI's strict mode and Anthropic's structured outputs both accept.</summary>
    public const string JsonSchema = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["problem", "started", "affects", "tried", "fixes", "ask_next", "ticket_notes", "solved"],
          "properties": {
            "problem": { "type": "string" },
            "started": { "type": "string" },
            "affects": { "type": "string" },
            "tried": { "type": "string" },
            "fixes": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["title", "likelihood", "why", "steps"],
                "properties": {
                  "title": { "type": "string" },
                  "likelihood": { "type": "string", "enum": ["likely", "possible", "unlikely"] },
                  "why": { "type": "string" },
                  "steps": { "type": "array", "items": { "type": "string" } }
                }
              }
            },
            "ask_next": { "type": "array", "items": { "type": "string" } },
            "ticket_notes": { "type": "string" },
            "solved": { "type": "boolean" }
          }
        }
        """;

    private const int MaxFixes = 4;
    private const int MaxQuestions = 4;

    /// <summary>Reads a model's answer. Small local models sometimes wrap the JSON in a sentence, a code
    /// fence or a &lt;think&gt; block, so the outermost {…} is taken; missing fields stay empty.</summary>
    public static CallInsight Parse(string text)
    {
        string json = ExtractJson(text) ?? throw new AssistantException("The model's answer wasn't the JSON it was asked for.");
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new AssistantException("The model's answer wasn't a JSON object.");
            var fixes = new List<SuggestedFix>();
            if (root.TryGetProperty("fixes", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string title = Str(item, "title");
                    if (title.Length == 0) continue;
                    fixes.Add(new SuggestedFix(title, ParseLikelihood(Str(item, "likelihood")), Str(item, "why"), Strings(item, "steps", 12)));
                    if (fixes.Count == MaxFixes) break;
                }
            }
            return new CallInsight(
                Str(root, "problem"), Str(root, "started"), Str(root, "affects"), Str(root, "tried"),
                fixes, Strings(root, "ask_next", MaxQuestions), Str(root, "ticket_notes"),
                root.TryGetProperty("solved", out var solved) && solved.ValueKind == JsonValueKind.True);
        }
        catch (JsonException ex)
        {
            throw new AssistantException("The model's answer wasn't valid JSON: " + ex.Message);
        }
    }

    internal static string? ExtractJson(string text)
    {
        // Thinking models (Qwen3, DeepSeek…) may put their reasoning first.
        int thinkEnd = text.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        if (thinkEnd >= 0) text = text[(thinkEnd + "</think>".Length)..];
        int start = text.IndexOf('{');
        int end = text.LastIndexOf('}');
        return start >= 0 && end > start ? text[start..(end + 1)] : null;
    }

    private static FixLikelihood ParseLikelihood(string value) => value.Trim().ToLowerInvariant() switch
    {
        "likely" or "most likely" or "high" => FixLikelihood.Likely,
        "unlikely" or "less likely" or "low" => FixLikelihood.Unlikely,
        _ => FixLikelihood.Possible,
    };

    private static string Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";

    private static List<string> Strings(JsonElement obj, string name, int max)
    {
        var result = new List<string>();
        if (!obj.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array) return result;
        foreach (var v in arr.EnumerateArray())
        {
            if (v.ValueKind != JsonValueKind.String) continue;
            string s = (v.GetString() ?? "").Trim();
            if (s.Length > 0) result.Add(s);
            if (result.Count == max) break;
        }
        return result;
    }
}

/// <summary>The assistant couldn't get an answer; the message says why, for the person on the call.</summary>
internal sealed class AssistantException(string message) : Exception(message);
