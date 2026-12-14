using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;
using HaakonyToolbox.Config;
using HaakonyToolbox.Transcription;

namespace HaakonyToolbox.Assistant;

/// <summary>Where the call assistant's language model runs.</summary>
internal enum AssistantProvider
{
    /// <summary>Qwen3 4B through Intel OpenVINO, in a worker process like Whisper.</summary>
    Local,
    /// <summary>An Ollama server on this PC or the local network.</summary>
    Ollama,
    Claude,
    OpenAi,
}

/// <summary>One way of asking a language model for the JSON in <see cref="CallInsight"/>.</summary>
internal interface IAssistantBackend : IAsyncDisposable
{
    /// <summary>Shown in the window, e.g. "Claude (claude-opus-5-5)".</summary>
    string Name { get; }

    /// <summary>Who gets the transcript text, or null when it stays on this PC.</summary>
    string? SendsTo { get; }

    /// <summary>Progress while a local model loads (may be raised on a background thread).</summary>
    event Action<string>? Status;

    Task<string> CompleteAsync(string system, string user, CancellationToken ct);
}

internal static class AssistantBackends
{
    public const string DefaultClaudeModel = "claude-opus-5-5";
    public const string DefaultOpenAiModel = "gpt-5-mini";
    public const string DefaultOllamaModel = "qwen3:8b";
    public const string DefaultOllamaUrl = "http://localhost:11434";

    /// <summary>The model for "On this PC": Qwen3 4B, 4-bit, in OpenVINO format. Multilingual (Norwegian
    /// included) and good at following a JSON format for its size.</summary>
    public static readonly SpeechModel LocalModel = new(
        "qwen3-4b", "Qwen3 4B", "OpenVINO/Qwen3-4B-int4-ov",
        "b467368d16b75df14055562fe927ae8e1f15f7ef", 2280, "Language model for the call assistant.");

    /// <summary>Builds the backend the settings choose. Throws <see cref="AssistantException"/> with what's
    /// missing (a key, the model download) so the window can say so.</summary>
    public static IAssistantBackend Create(AppConfig config, SpeechAssets speech, string? claudeKey = null, string? openAiKey = null)
    {
        switch (config.AssistantProvider)
        {
            case AssistantProvider.Claude:
                string key = claudeKey ?? CredentialStore.Read(CredentialStore.ClaudeKey) ?? "";
                if (key.Length == 0) throw new AssistantException("Add your Anthropic API key in Settings › Call assistant.");
                return new ClaudeBackend(key, Or(config.ClaudeModel, DefaultClaudeModel));
            case AssistantProvider.OpenAi:
                string openAi = openAiKey ?? CredentialStore.Read(CredentialStore.OpenAiKey) ?? "";
                if (openAi.Length == 0) throw new AssistantException("Add your OpenAI API key in Settings › Call assistant.");
                return new OpenAiBackend(openAi, Or(config.OpenAiModel, DefaultOpenAiModel));
            case AssistantProvider.Ollama:
                return new OllamaBackend(OllamaBackend.ParseUrl(Or(config.OllamaUrl, DefaultOllamaUrl)), Or(config.OllamaModel, DefaultOllamaModel));
            default:
                if (!speech.IsReady(LocalModel)) throw new AssistantException("Download the assistant model in Settings › Call assistant first.");
                return new LocalBackend(speech);
        }
    }

    public static string Describe(AssistantProvider provider) => provider switch
    {
        AssistantProvider.Claude => "Claude (Anthropic)",
        AssistantProvider.OpenAi => "OpenAI",
        AssistantProvider.Ollama => "Ollama",
        _ => "on this PC",
    };

    /// <summary>The models the provider offers, for the Settings page's model list.</summary>
    public static async Task<IReadOnlyList<string>> ListModelsAsync(AssistantProvider provider, string urlOrKey, CancellationToken ct)
    {
        switch (provider)
        {
            case AssistantProvider.Claude:
            {
                var client = new AnthropicClient { ApiKey = urlOrKey };
                var page = await client.Models.List(cancellationToken: ct);
                return page.Items.Select(m => m.ID).ToList();
            }
            case AssistantProvider.OpenAi:
            {
                using var http = Http();
                using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.openai.com/v1/models");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", urlOrKey);
                using var json = await SendForJsonAsync(http, request, "OpenAI", ct);
                return json.RootElement.GetProperty("data").EnumerateArray()
                    .Select(m => m.GetProperty("id").GetString() ?? "")
                    .Where(id => id.StartsWith("gpt", StringComparison.Ordinal) || id.StartsWith('o'))
                    .Order(StringComparer.Ordinal).ToList();
            }
            case AssistantProvider.Ollama:
            {
                using var http = Http();
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(OllamaBackend.ParseUrl(urlOrKey), "api/tags"));
                using var json = await SendForJsonAsync(http, request, "Ollama", ct);
                return json.RootElement.GetProperty("models").EnumerateArray()
                    .Select(m => m.GetProperty("name").GetString() ?? "").Where(n => n.Length > 0).Order(StringComparer.Ordinal).ToList();
            }
            default:
                return [LocalModel.Name];
        }
    }

    private static string Or(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    internal static HttpClient Http()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(180) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("HaakonyToolbox",
            typeof(AssistantBackends).Assembly.GetName().Version?.ToString(3) ?? "1.0"));
        return http;
    }

    internal static async Task<JsonDocument> SendForJsonAsync(HttpClient http, HttpRequestMessage request, string service, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new AssistantException($"Couldn't reach {service}: {ex.Message}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AssistantException($"{service} didn't answer in time.");
        }
        using (response)
        {
            string body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw new AssistantException($"{service} answered {(int)response.StatusCode}: {ErrorMessage(body)}");
            try
            {
                return JsonDocument.Parse(body);
            }
            catch (JsonException)
            {
                throw new AssistantException($"{service} sent something that isn't JSON.");
            }
        }
    }

    /// <summary>The "message" of an OpenAI- or Ollama-style error body, or the start of the body.</summary>
    private static string ErrorMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String) return error.GetString() ?? "";
                if (error.TryGetProperty("message", out var message)) return message.GetString() ?? "";
            }
        }
        catch (JsonException)
        {
        }
        return body.Length > 200 ? body[..200] + "…" : body;
    }
}

/// <summary>Claude through Anthropic's official SDK, with structured outputs so the answer is always the
/// JSON asked for.</summary>
internal sealed class ClaudeBackend(string apiKey, string model) : IAssistantBackend
{
    private readonly AnthropicClient _client = new() { ApiKey = apiKey, MaxRetries = 1, Timeout = TimeSpan.FromSeconds(120) };

    public string Name => $"Claude ({model})";
    public string? SendsTo => "Anthropic";
    public event Action<string>? Status { add { } remove { } }

    // Server-side fallback on a refusal: only offered for these models (Haiku has none).
    private bool SupportsFallbacks =>
        model.StartsWith("claude-opus-5", StringComparison.Ordinal) || model.StartsWith("claude-fable-5", StringComparison.Ordinal)
        || model == "claude-sonnet-5-5";

    public async Task<string> CompleteAsync(string system, string user, CancellationToken ct)
    {
        var schema = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(CallInsight.JsonSchema)!;
        var parameters = new MessageCreateParams
        {
            Model = model,
            MaxTokens = 8000,
            System = system,
            Messages = [new BetaUserMessageParam { Content = user }],
            // Low effort: a live call needs a quick answer more than a deep one.
            OutputConfig = new BetaOutputConfig { Effort = Effort.Low, Format = new BetaJsonOutputFormat { Schema = schema } },
        };
        if (SupportsFallbacks)
        {
            parameters = parameters with { Betas = ["server-side-fallback-2026-07-01"], Fallbacks = new Default() };
        }
        BetaMessage response;
        try
        {
            response = await _client.Beta.Messages.Create(parameters, ct);
        }
        catch (AnthropicException ex)
        {
            throw new AssistantException("Claude: " + ex.Message);
        }
        catch (HttpRequestException ex)
        {
            throw new AssistantException("Couldn't reach Anthropic: " + ex.Message);
        }
        if (response.StopReason == "refusal")
            throw new AssistantException("Claude declined to answer for this call.");
        string text = string.Concat(response.Content.Select(b => b.TryPickText(out BetaTextBlock? t) ? t.Text : ""));
        if (text.Length == 0) throw new AssistantException("Claude sent an empty answer.");
        return text;
    }

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>OpenAI's Chat Completions API with a strict JSON schema.</summary>
internal sealed class OpenAiBackend(string apiKey, string model) : IAssistantBackend
{
    private readonly HttpClient _http = AssistantBackends.Http();

    public string Name => $"OpenAI ({model})";
    public string? SendsTo => "OpenAI";
    public event Action<string>? Status { add { } remove { } }

    public async Task<string> CompleteAsync(string system, string user, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = system },
                new JsonObject { ["role"] = "user", ["content"] = user },
            },
            ["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject { ["name"] = "call_insight", ["strict"] = true, ["schema"] = JsonNode.Parse(CallInsight.JsonSchema) },
            },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/chat/completions")
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var json = await AssistantBackends.SendForJsonAsync(_http, request, "OpenAI", ct);
        var message = json.RootElement.GetProperty("choices")[0].GetProperty("message");
        if (message.TryGetProperty("refusal", out var refusal) && refusal.ValueKind == JsonValueKind.String)
            throw new AssistantException("OpenAI declined to answer: " + refusal.GetString());
        return message.GetProperty("content").GetString() ?? "";
    }

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>An Ollama server's native chat API, with the JSON schema as its "format".</summary>
internal sealed class OllamaBackend(Uri baseUrl, string model) : IAssistantBackend
{
    private readonly HttpClient _http = AssistantBackends.Http();

    public string Name => $"Ollama ({model})";
    /// <summary>Only "on this PC" when the server is.</summary>
    public string? SendsTo => baseUrl.IsLoopback ? null : $"the Ollama server at {baseUrl.Host}";
    public event Action<string>? Status { add { } remove { } }

    /// <summary>Accepts "192.168.1.20", "myserver:11434" or a full URL.</summary>
    public static Uri ParseUrl(string text)
    {
        text = text.Trim();
        if (!text.Contains("://", StringComparison.Ordinal)) text = "http://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            throw new AssistantException($"\"{text}\" isn't a web address for an Ollama server.");
        if (uri.Scheme == "http" && !HasExplicitPort(text)) uri = new UriBuilder(uri) { Port = 11434 }.Uri;
        return new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
    }

    private static bool HasExplicitPort(string url)
    {
        string authority = url[(url.IndexOf("://", StringComparison.Ordinal) + 3)..];
        int slash = authority.IndexOf('/');
        if (slash >= 0) authority = authority[..slash];
        int bracket = authority.LastIndexOf(']'); // IPv6 literal
        return authority.IndexOf(':', bracket + 1) >= 0;
    }

    public async Task<string> CompleteAsync(string system, string user, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["stream"] = false,
            ["format"] = JsonNode.Parse(CallInsight.JsonSchema),
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = system },
                new JsonObject { ["role"] = "user", ["content"] = user },
            },
            ["options"] = new JsonObject { ["temperature"] = 0.2, ["num_ctx"] = 16384 },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUrl, "api/chat")) { Content = JsonContent.Create(body) };
        using var json = await AssistantBackends.SendForJsonAsync(_http, request, "Ollama", ct);
        return json.RootElement.GetProperty("message").GetProperty("content").GetString() ?? "";
    }

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Qwen3 4B on this PC, run by the assistant worker process (see <see cref="AssistantWorker"/>).</summary>
internal sealed class LocalBackend : IAssistantBackend
{
    private readonly SpeechEngineClient _engine;

    public LocalBackend(SpeechAssets speech)
    {
        _engine = SpeechEngineClient.StartAssistant(speech.RuntimeDir, speech.ModelDir(AssistantBackends.LocalModel), speech.CacheDir);
        _engine.Status += text => Status?.Invoke(text);
    }

    public string Name => $"{AssistantBackends.LocalModel.Name} on this PC";
    public string? SendsTo => null;
    public event Action<string>? Status;

    public async Task<string> CompleteAsync(string system, string user, CancellationToken ct)
    {
        // One prompt (the pipeline applies the model's chat template to it); "/no_think" turns off
        // Qwen3's thinking, which would take longer than the call.
        string prompt = system + "\n\n" + user + "\n/no_think";
        try
        {
            return await _engine.GenerateAsync(prompt).WaitAsync(ct);
        }
        catch (SpeechEngineException ex)
        {
            throw new AssistantException(ex.Message);
        }
    }

    public ValueTask DisposeAsync() => _engine.DisposeAsync();
}
