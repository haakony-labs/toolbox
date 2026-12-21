using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HaakonyToolbox.HelpDesk;

/// <summary>The code to approve in the browser, and the page that shows it.</summary>
internal sealed record PairingCode(string Code, string Url);

/// <summary>What HelpDesk gave this PC once the agent approved it.</summary>
internal sealed record PairingResult(string Token, string Agent, string Name);

/// <summary>
/// "ToolBox Connect": pairs this PC with a HelpDesk agent through the browser, like a TV signs in to a
/// streaming service. HelpDesk's /api/pair/start gives a code, the agent approves it on HelpDesk's /pair
/// page (signing in first if needed), and /api/pair/poll then hands over this PC's own key. The same
/// protocol as desktop/app/helpdesk-pair.cjs.
/// </summary>
internal static partial class HelpDeskPairing
{
    [GeneratedRegex(@"^[A-Z0-9]{4}-[A-Z0-9]{4}$")]
    private static partial Regex CodePattern();

    private const string NotHelpDesk = "That address does not answer like HelpDesk.";
    private const string Expired = "The code ran out. Press Connect to try again.";

    /// <summary>An HttpClient for pairing: no redirects (a key must come from the address the user typed).</summary>
    public static HttpClient NewClient() => new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>Starts pairing and waits until the agent approves it in the browser.
    /// Throws <see cref="OperationCanceledException"/> when <paramref name="cancel"/> fires.</summary>
    public static async Task<PairingResult> PairAsync(HttpClient http, string baseUrl, string device, string version,
                                                      Action<PairingCode> onCode, CancellationToken cancel, TimeProvider? time = null)
    {
        time ??= TimeProvider.System;
        var start = await PostAsync(http, baseUrl, "/api/pair/start",
            new JsonObject { ["device"] = HelpDeskAddress.Clip(device, 60), ["client"] = "toolbox/" + version }, cancel).ConfigureAwait(false);
        string code = Text(start, "code"), deviceCode = Text(start, "device_code");
        if (!CodePattern().IsMatch(code) || deviceCode.Length == 0) throw new HelpDeskException(NotHelpDesk);
        onCode(new PairingCode(code, baseUrl + "/pair?code=" + code));

        var every = TimeSpan.FromSeconds(Math.Clamp(Number(start, "interval") is > 0 and var i ? i : 2, 1, 10));
        var until = time.GetUtcNow() + TimeSpan.FromSeconds(Math.Clamp(Number(start, "expires_in") is > 0 and var e ? e : 600, 30, 900));
        while (true)
        {
            await Task.Delay(every, time, cancel).ConfigureAwait(false);
            if (time.GetUtcNow() > until) throw new HelpDeskException(Expired);
            JsonObject answer;
            try
            {
                answer = await PostAsync(http, baseUrl, "/api/pair/poll", new JsonObject { ["device_code"] = deviceCode }, cancel).ConfigureAwait(false);
            }
            catch (HelpDeskException ex) when (ex.Network)
            {
                continue; // a dropped request: ask again next time
            }
            switch (Text(answer, "status"))
            {
                case "approved":
                    string token = Text(answer, "token");
                    if (!HelpDeskAddress.IsKey(token)) throw new HelpDeskException("HelpDesk sent a key Toolbox cannot use.");
                    return new PairingResult(token, HelpDeskAddress.Clip(Text(answer, "agent"), 64), HelpDeskAddress.Clip(Text(answer, "name"), 100));
                case "denied":
                    throw new HelpDeskException("Cancelled in the browser.");
                case "expired":
                    throw new HelpDeskException(Expired);
            }
        }
    }

    private static async Task<JsonObject> PostAsync(HttpClient http, string baseUrl, string path, JsonObject body, CancellationToken cancel)
    {
        HttpResponseMessage response;
        try
        {
            using var content = new StringContent(body.ToJsonString(), Encoding.UTF8);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            response = await http.PostAsync(baseUrl + path, content, cancel).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancel.IsCancellationRequested)
        {
            throw new HelpDeskException("Could not reach HelpDesk at " + baseUrl + ".", network: true);
        }
        using (response)
        {
            JsonObject? data = null;
            try
            {
                data = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false)) as JsonObject;
            }
            catch (JsonException)
            {
            }
            if (!response.IsSuccessStatusCode)
            {
                string error = data != null ? HelpDeskAddress.Clip(Text(data, "error"), 300) : "";
                throw new HelpDeskException(error.Length > 0 ? error : $"HelpDesk answered {(int)response.StatusCode}.");
            }
            return data ?? throw new HelpDeskException(NotHelpDesk);
        }
    }

    private static string Text(JsonObject data, string key) =>
        data[key] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : "";

    private static double Number(JsonObject data, string key) =>
        data[key] is JsonValue value && value.GetValueKind() == JsonValueKind.Number ? value.GetValue<double>() : 0;
}
