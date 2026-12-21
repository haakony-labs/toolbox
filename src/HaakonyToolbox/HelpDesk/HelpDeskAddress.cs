using System.Text.RegularExpressions;

namespace HaakonyToolbox.HelpDesk;

/// <summary>A HelpDesk problem to show the user as it is (a bad address, a refused key, no answer…).</summary>
internal sealed class HelpDeskException(string message, bool network = false) : Exception(message)
{
    /// <summary>The server couldn't be reached at all (worth trying again), rather than answering no.</summary>
    public bool Network { get; } = network;
}

/// <summary>A checked link address, and a warning when it isn't encrypted.</summary>
internal sealed record LinkAddress(string Url, string Warning);

/// <summary>What the Connect field holds: the HelpDesk base address, and a key when one was pasted.</summary>
internal sealed record ConnectTarget(string Base, string Token);

/// <summary>
/// HelpDesk addresses, the same rules as the Fedora and macOS Toolbox (desktop/app/helpdesk-pair.cjs):
/// wss:// anywhere, ws:// only to this PC or the local network. The Connect field takes an address
/// ("helpdesk.example", "192.168.1.10:8700"), a key line from HelpDesk ("https://…/pair#hd_…") or, once
/// an address is saved, a bare key.
/// </summary>
internal static partial class HelpDeskAddress
{
    private const string Bad = "Enter the HelpDesk address, such as helpdesk.example or 192.168.1.10:8700.";

    [GeneratedRegex(@"^hd_[A-Za-z0-9_-]{8,500}$")]
    private static partial Regex KeyPattern();

    [GeneratedRegex(@"^[a-z][a-z0-9+.-]*://", RegexOptions.IgnoreCase)]
    private static partial Regex SchemePattern();

    [GeneratedRegex(@"^(fc|fd)[0-9a-f]{2}:|^fe80:")]
    private static partial Regex PrivateIpv6Pattern();

    public static bool IsKey(string text) => KeyPattern().IsMatch(text);

    /// <summary>This PC or an address on the local network (10/8, 172.16/12, 192.168/16, link-local, ULA).</summary>
    public static bool PrivateHost(string host)
    {
        host = host.Trim('[', ']').ToLowerInvariant();
        if (host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) || host == "::1") return true;
        if (PrivateIpv6Pattern().IsMatch(host)) return true;
        string[] parts = host.Split('.');
        if (parts.Length != 4) return false;
        var ip = new int[4];
        for (int i = 0; i < 4; i++)
            if (parts[i].Length == 0 || parts[i].Length > 3 || !parts[i].All(char.IsAsciiDigit) || (ip[i] = int.Parse(parts[i])) > 255) return false;
        return ip[0] == 127 || ip[0] == 10 || (ip[0] == 192 && ip[1] == 168)
               || (ip[0] == 172 && ip[1] >= 16 && ip[1] <= 31) || (ip[0] == 169 && ip[1] == 254);
    }

    /// <summary>Checks a link address: wss:// anywhere, ws:// only on this PC or the LAN, with a warning.</summary>
    public static LinkAddress CheckUrl(string value)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var url))
            throw new HelpDeskException("Enter a server address such as wss://helpdesk.example/ws/toolbox.");
        if (url.UserInfo.Length > 0) throw new HelpDeskException("Leave the user name and password out of the address.");
        if (url.Scheme == "wss") return new LinkAddress(url.AbsoluteUri, "");
        if (url.Scheme != "ws") throw new HelpDeskException("The address must start with wss:// (or ws:// on this computer or the LAN).");
        if (!PrivateHost(url.Host)) throw new HelpDeskException("Use wss:// for servers outside this computer and the local network.");
        return new LinkAddress(url.AbsoluteUri, "Unencrypted connection. Use it only on this computer or a trusted local network.");
    }

    /// <summary>The link address for a base such as http://192.168.1.235:8700.</summary>
    public static LinkAddress LinkUrl(string baseUrl) =>
        CheckUrl((baseUrl.StartsWith("https", StringComparison.OrdinalIgnoreCase) ? "wss" + baseUrl[5..] : "ws" + baseUrl[4..]) + "/ws/toolbox");

    /// <summary>The base a saved link address belongs to, for showing in the field (empty when there is none).</summary>
    public static string BaseOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "ws" or "wss"
            ? (u.Scheme == "wss" ? "https://" : "http://") + u.Authority
            : "";

    /// <summary>Reads the Connect field. <paramref name="saved"/> is the saved base, used with a bare key.</summary>
    public static ConnectTarget ParseTarget(string? value, string saved = "")
    {
        string text = (value ?? "").Trim();
        if (text.Length == 0) throw new HelpDeskException(Bad);
        if (IsKey(text))
        {
            if (saved.Length == 0) throw new HelpDeskException("Paste the whole key line from HelpDesk, or enter the address first.");
            return new ConnectTarget(saved, text);
        }
        bool scheme = SchemePattern().IsMatch(text);
        if (!Uri.TryCreate(scheme ? text : "http://" + text, UriKind.Absolute, out var url)) throw new HelpDeskException(Bad);
        string? http = url.Scheme switch { "ws" or "http" => "http", "wss" or "https" => "https", _ => null };
        if (http == null || url.Host.Length == 0) throw new HelpDeskException(Bad);
        if (url.UserInfo.Length > 0) throw new HelpDeskException("Leave the user name and password out of the address.");
        bool secure = scheme ? http == "https" : !PrivateHost(url.Host);
        if (!secure && !PrivateHost(url.Host)) throw new HelpDeskException("Use https:// for a HelpDesk outside this computer and the local network.");
        string baseUrl = (secure ? "https://" : "http://") + url.Authority;
        string token = "";
        if (url.Fragment.StartsWith("#hd_", StringComparison.Ordinal))
        {
            token = Uri.UnescapeDataString(url.Fragment[1..]);
            if (!IsKey(token)) throw new HelpDeskException("That key is not complete. Copy the whole line again.");
        }
        LinkUrl(baseUrl);
        return new ConnectTarget(baseUrl, token);
    }

    internal static string Clip(string? value, int max) => value == null ? "" : value.Length <= max ? value : value[..max];
}
