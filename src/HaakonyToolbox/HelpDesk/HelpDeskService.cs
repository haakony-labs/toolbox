using System.Diagnostics;
using System.Reflection;
using HaakonyToolbox.Config;

namespace HaakonyToolbox.HelpDesk;

/// <summary>
/// The app's HelpDesk connection: the link, this PC's key (in Windows Credential Manager) and pairing.
/// Connect, Forget and Test act at once, like the Fedora and macOS Toolbox; whether calls are sent follows the
/// saved settings (<see cref="AppConfig.HelpDeskFeatures"/> and <see cref="AppConfig.HelpDeskEnabled"/>).
/// Used on the UI thread; its events are raised there.
/// </summary>
internal sealed class HelpDeskService : IDisposable
{
    /// <summary>The team's HelpDesk, filled in on the HelpDesk page until an address is saved.</summary>
    public const string SuggestedAddress = "helpdesk.minihost.no";
    public const string KeyTarget = "Haakony Toolbox/HelpDesk key";

    private readonly Func<AppConfig> _config;
    private readonly Action<Action<AppConfig>> _update;
    private readonly SynchronizationContext _ui;
    private readonly HelpDeskLink _link;
    private CancellationTokenSource? _pairing;
    private IReadOnlyList<string> _glossary = [];
    private bool? _hasKey; // Credential Manager is asked once, not on every status change

    /// <param name="config">The saved settings.</param>
    /// <param name="update">Changes the saved settings (and saves them): Connect stores the address and agent there.</param>
    public HelpDeskService(Func<AppConfig> config, Action<Action<AppConfig>> update)
    {
        _config = config;
        _update = update;
        _ui = SynchronizationContext.Current ?? new SynchronizationContext();
        _link = new HelpDeskLink(Version);
        _link.Changed += OnLinkChanged;
        _link.GlossaryChanged += terms =>
        {
            _glossary = terms;
            GlossaryChanged?.Invoke(terms);
        };
    }

    /// <summary>The app version HelpDesk sees ("toolbox/0.6.0").</summary>
    public static string Version { get; } =
        (typeof(HelpDeskService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0").Split('+')[0];

    /// <summary>The link's state changed, or Connect/Forget changed what's saved.</summary>
    public event Action? Changed;
    /// <summary>A code to approve in the browser while pairing, and null when pairing ends.</summary>
    public event Action<PairingCode?>? PairingChanged;
    public event Action<IReadOnlyList<string>>? GlossaryChanged;

    public HelpDeskLink Link => _link;
    public LinkStatus Status => _link.Status;
    /// <summary>HelpDesk's words for calls, from the last call start; empty while the link is off.</summary>
    public IReadOnlyList<string> Glossary => _glossary;
    public bool HasKey => _hasKey ??= CredentialStore.Exists(KeyTarget);
    public bool IsPairing => _pairing != null;
    /// <summary>The HelpDesk address Connect saved ("https://helpdesk.example"), or empty.</summary>
    public string Base => HelpDeskAddress.BaseOf(_config().HelpDeskUrl);

    /// <summary>A warning about the saved address (ws:// on the local network), or empty.</summary>
    public string Warning
    {
        get
        {
            try
            {
                string url = _config().HelpDeskUrl;
                return url.Length > 0 ? HelpDeskAddress.CheckUrl(url).Warning : "";
            }
            catch (HelpDeskException)
            {
                return "";
            }
        }
    }

    /// <summary>Whether a call started now goes to HelpDesk.</summary>
    public bool SendsCalls => _config() is { HelpDeskFeatures: true, HelpDeskEnabled: true } && Status.State != HelpDeskState.Off;

    /// <summary>Who this PC is linked as, for Settings.</summary>
    public string Who()
    {
        var c = _config();
        var status = Status;
        if (c.HelpDeskUrl.Length == 0) return "Not connected yet.";
        if (!HasKey) return "No key saved for " + Base + ".";
        string agent = status.Agent.Length > 0 ? status.Agent : c.HelpDeskAgent;
        string who = agent.Length == 0 ? "the agent of this key"
            : c.HelpDeskName.Length > 0 && agent == c.HelpDeskAgent ? $"{c.HelpDeskName} ({agent})" : agent;
        return (status.State == HelpDeskState.Connected ? "Connected as " : "Linked as ") + who + " · " + Base;
    }

    /// <summary>Connects or disconnects the link to match the saved settings.</summary>
    public void Apply()
    {
        _hasKey = null;
        var c = _config();
        if (!c.HelpDeskFeatures)
        {
            _link.Configure(LinkSettings.Off);
            if (_glossary.Count > 0)
            {
                _glossary = [];
                GlossaryChanged?.Invoke(_glossary);
            }
        }
        else _link.Configure(new LinkSettings(c.HelpDeskEnabled && c.HelpDeskUrl.Length > 0, c.HelpDeskUrl, c.HelpDeskAgent,
                                              c.HelpDeskEnabled ? CredentialStore.Read(KeyTarget) ?? "" : ""));
        Changed?.Invoke();
    }

    /// <summary>The Connect button. An address pairs through the browser; a key line (or a bare key for the
    /// saved address) is used as it is. False when pairing was cancelled. Turns HelpDesk on when it works.</summary>
    public async Task<bool> ConnectAsync(string value)
    {
        var target = HelpDeskAddress.ParseTarget(value, Base);
        _pairing?.Cancel();
        PairingResult found;
        if (target.Token.Length > 0) found = new PairingResult(target.Token, "", "");
        else
        {
            using var cancel = new CancellationTokenSource();
            _pairing = cancel;
            try
            {
                using var http = HelpDeskPairing.NewClient();
                found = await HelpDeskPairing.PairAsync(http, target.Base, Environment.MachineName, Version, code => _ui.Post(_ =>
                {
                    if (_pairing != cancel) return;
                    PairingChanged?.Invoke(code);
                    OpenInBrowser(code.Url);
                }, null), cancel.Token);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                return false;
            }
            finally
            {
                if (_pairing == cancel)
                {
                    _pairing = null;
                    PairingChanged?.Invoke(null);
                }
            }
        }
        CredentialStore.Write(KeyTarget, found.Token);
        _hasKey = true;
        string url = HelpDeskAddress.LinkUrl(target.Base).Url;
        _update(c =>
        {
            c.HelpDeskFeatures = true;
            c.HelpDeskEnabled = true;
            c.HelpDeskUrl = url;
            c.HelpDeskAgent = found.Agent;
            c.HelpDeskName = found.Name;
        });
        Apply();
        return true;
    }

    public void CancelPairing() => _pairing?.Cancel();

    /// <summary>Deletes this PC's key: nothing more is sent until Connect is used again.</summary>
    public void ForgetKey()
    {
        CredentialStore.Delete(KeyTarget);
        Apply();
    }

    /// <summary>Connects once with the saved address and key: the agent HelpDesk accepted, or a <see cref="HelpDeskException"/>.</summary>
    public Task<string> TestAsync()
    {
        var c = _config();
        if (c.HelpDeskUrl.Length == 0) throw new HelpDeskException("Press Connect first.");
        return HelpDeskLink.TestAsync(c.HelpDeskUrl, c.HelpDeskAgent, CredentialStore.Read(KeyTarget) ?? "", Version);
    }

    /// <summary>Opens the call's page in HelpDesk, once HelpDesk has sent it.</summary>
    public bool OpenScreen()
    {
        string url = Status.Screen;
        if (url.Length == 0) return false;
        OpenInBrowser(url);
        return true;
    }

    private static void OpenInBrowser(string url)
    {
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // no browser: the code is shown in Settings and the page can be opened by hand
        }
    }

    private void OnLinkChanged(LinkStatus status)
    {
        // A pasted key learns its agent from HelpDesk's welcome: keep it, so Settings says who is connected.
        if (status.Agent.Length > 0 && status.Agent != _config().HelpDeskAgent)
            _update(c =>
            {
                c.HelpDeskAgent = status.Agent;
                c.HelpDeskName = "";
            });
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _pairing?.Cancel();
        _link.Dispose();
    }
}
