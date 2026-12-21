using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace HaakonyToolbox.HelpDesk;

internal enum HelpDeskState { Off, Connecting, Connected, Disconnected }

/// <summary>Where the link goes and as whom. Disabled, or without an address or key, nothing is sent.</summary>
internal sealed record LinkSettings(bool Enabled, string Url, string Agent, string Token)
{
    public static LinkSettings Off { get; } = new(false, "", "", "");
}

/// <summary>The link as the UI shows it. Pending counts messages HelpDesk hasn't confirmed yet.</summary>
internal sealed record LinkStatus(HelpDeskState State, string Agent, string? Call, string Screen, bool Paused, string Error, string Warning, int Pending);

/// <summary>
/// WebSocket client for the HelpDesk container: sends call text and details only, never audio. A port of
/// the Fedora and macOS Toolbox's desktop/app/helpdesk-link.cjs, with the frames of
/// desktop/app/helpdesk-protocol.schema.json. Every message of a call is kept until HelpDesk acks it and
/// sent again after a reconnect, so a dropped network loses nothing (up to <see cref="Cap"/> a call).
/// Thread-safe; <see cref="Changed"/> and <see cref="GlossaryChanged"/> are raised on the thread that created it.
/// </summary>
internal sealed class HelpDeskLink : IDisposable
{
    public const int Cap = 5000;
    private const int MaxIncoming = 1 << 20;
    private static readonly TimeSpan DraftGap = TimeSpan.FromSeconds(1);
    private static readonly HashSet<string> ValidChannels = ["agent", "caller"];

    private readonly object _gate = new();
    private readonly string _version;
    private readonly TimeProvider _time;
    private readonly SynchronizationContext? _events;
    private LinkSettings _config = LinkSettings.Off;
    private Connection? _socket;
    private HelpDeskState _state = HelpDeskState.Off;
    private int _attempt;
    private ITimer? _retry;
    private string _error = "", _warning = "";
    private bool _authFailed;
    private string? _current;
    private bool _paused;
    private string _screen = "";
    private readonly OrderedDictionary<string, CallQueue> _calls = [];
    private readonly Dictionary<string, DraftSlot> _drafts = [];
    private readonly HashSet<string> _finals = [];

    /// <summary>Waits between reconnects: quick at first, then every 30 seconds.</summary>
    internal TimeSpan[] Backoff { get; init; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5),
                                                   TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    public HelpDeskLink(string version, TimeProvider? time = null)
    {
        _version = version;
        _time = time ?? TimeProvider.System;
        _events = SynchronizationContext.Current;
    }

    public event Action<LinkStatus>? Changed;
    /// <summary>Words HelpDesk expects in calls (products, place names…), for the speech model to spell right.</summary>
    public event Action<IReadOnlyList<string>>? GlossaryChanged;

    public string Client => "toolbox/" + _version;

    public LinkStatus Status
    {
        get
        {
            lock (_gate) return StatusLocked();
        }
    }

    private LinkStatus StatusLocked() =>
        new(_state, _config.Agent, _current, _screen, _paused, _error, _warning, _calls.Values.Sum(c => c.Unacked.Count));

    // ---- configuration ----

    public LinkStatus Configure(LinkSettings next)
    {
        lock (_gate)
        {
            if (next == _config) return StatusLocked();
            _config = next;
            Disconnect();
            _authFailed = false;
            _attempt = 0;
            _error = "";
            _warning = "";
            bool usable = next.Enabled && next.Url.Length > 0 && next.Token.Length > 0;
            if (next.Url.Length > 0)
            {
                try
                {
                    _warning = HelpDeskAddress.CheckUrl(next.Url).Warning;
                }
                catch (HelpDeskException ex)
                {
                    _error = ex.Message;
                    usable = false;
                }
            }
            if (!usable)
            {
                // Switched off: forget calls and queued text, so nothing is sent later.
                _state = HelpDeskState.Off;
                _calls.Clear();
                _current = null;
                _screen = "";
                _paused = false;
                CancelDrafts();
                _finals.Clear();
                if (next.Enabled && _error.Length == 0) _error = "Press Connect to link this Toolbox to HelpDesk.";
            }
            else Connect();
            Notify();
            return StatusLocked();
        }
    }

    // ---- calls ----

    /// <summary>Starts a call (ending one still open). Null when the link is off.</summary>
    public string? StartCall(string language, IEnumerable<string> channels, string device = "")
    {
        lock (_gate)
        {
            if (_state == HelpDeskState.Off) return null;
            if (_current != null) EndCallLocked();
            _current = "c_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
            _calls[_current] = new CallQueue();
            _paused = false;
            _screen = "";
            _finals.Clear();
            CancelDrafts();
            var meta = new JsonObject
            {
                ["lang"] = HelpDeskAddress.Clip(language, 8),
                ["channels"] = new JsonArray([.. channels.Where(ValidChannels.Contains).Distinct().Select(c => (JsonNode)c!)]),
            };
            if (device.Length > 0) meta["device"] = HelpDeskAddress.Clip(device, 200);
            Emit("call.start", new JsonObject { ["at"] = Now(), ["meta"] = meta });
            Notify();
            return _current;
        }
    }

    /// <summary>Live text of a sentence still being spoken. At most one a second per channel: the newest
    /// waits for the gap, and the sentence's final line cancels it.</summary>
    public void Draft(string id, string channel, string text)
    {
        lock (_gate)
        {
            if (_current == null || !ValidChannels.Contains(channel) || text.Length == 0 || _finals.Contains(id)) return;
            var message = new PendingDraft(HelpDeskAddress.Clip(id, 64), channel, HelpDeskAddress.Clip(text, 20000));
            if (!_drafts.TryGetValue(channel, out var slot)) _drafts[channel] = slot = new DraftSlot();
            var wait = slot.Last + DraftGap - _time.GetUtcNow();
            if (wait <= TimeSpan.Zero && slot.Timer == null)
            {
                slot.Last = _time.GetUtcNow();
                EmitDraft(message);
                return;
            }
            slot.Pending = message;
            slot.Timer ??= _time.CreateTimer(_ => SendQueuedDraft(slot), null, wait > TimeSpan.Zero ? wait : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    private void SendQueuedDraft(DraftSlot slot)
    {
        lock (_gate)
        {
            slot.Timer?.Dispose();
            slot.Timer = null;
            var queued = slot.Pending;
            slot.Pending = null;
            if (queued == null || _finals.Contains(queued.Id) || _current == null) return;
            slot.Last = _time.GetUtcNow();
            EmitDraft(queued);
        }
    }

    private void EmitDraft(PendingDraft draft) =>
        Emit("utterance.draft", new JsonObject { ["id"] = draft.Id, ["channel"] = draft.Channel, ["text"] = draft.Text });

    /// <summary>A finished sentence. <paramref name="t0"/> and <paramref name="t1"/> are seconds from the call's start.</summary>
    public bool Final(string id, string channel, string? speaker, double t0, double t1, string text)
    {
        lock (_gate)
        {
            if (_current == null || !ValidChannels.Contains(channel) || !_finals.Add(id)) return false;
            if (_drafts.TryGetValue(channel, out var slot) && slot.Pending?.Id == id) slot.Pending = null;
            string name = HelpDeskAddress.Clip(speaker, 50);
            Emit("utterance.final", new JsonObject
            {
                ["id"] = HelpDeskAddress.Clip(id, 64),
                ["channel"] = channel,
                ["speaker"] = name.Length > 0 ? name : channel,
                ["t0"] = Seconds(t0),
                ["t1"] = Seconds(t1),
                ["text"] = HelpDeskAddress.Clip(text, 20000),
            });
            return true;
        }
    }

    public void Rename(string from, string to)
    {
        lock (_gate)
        {
            if (_current != null && from.Length > 0 && to.Length > 0 && from != to)
                Emit("speaker.rename", new JsonObject { ["from"] = HelpDeskAddress.Clip(from, 50), ["to"] = HelpDeskAddress.Clip(to, 50) });
        }
    }

    /// <summary>While paused, HelpDesk shows new lines but doesn't send them to its language model.</summary>
    public LinkStatus PauseAI(bool on)
    {
        lock (_gate)
        {
            if (_current == null || _paused == on) return StatusLocked();
            _paused = on;
            Emit("call.pause_ai", new JsonObject { ["on"] = on });
            Notify();
            return StatusLocked();
        }
    }

    public void EndCall()
    {
        lock (_gate) EndCallLocked();
    }

    private void EndCallLocked()
    {
        if (_current == null) return;
        CancelDrafts();
        Emit("call.end", new JsonObject { ["at"] = Now() });
        var call = _calls[_current];
        call.Ended = true;
        if (call.Unacked.Count == 0) _calls.Remove(_current);
        _current = null;
        _paused = false;
        Notify();
    }

    private void Emit(string type, JsonObject fields)
    {
        if (_current == null || !_calls.TryGetValue(_current, out var call)) return;
        var message = new JsonObject { ["type"] = type, ["call"] = _current, ["seq"] = ++call.Seq };
        foreach (var (key, value) in fields.ToList())
        {
            fields.Remove(key);
            message[key] = value;
        }
        string json = message.ToJsonString();
        call.Unacked.Add((call.Seq, json));
        if (call.Unacked.Count > Cap) call.Unacked.RemoveAt(0);
        Transmit(json);
    }

    private void Transmit(string json)
    {
        if (_state == HelpDeskState.Connected && _socket != null) _socket.Outbox.Writer.TryWrite(json);
    }

    private void CancelDrafts()
    {
        foreach (var slot in _drafts.Values) slot.Timer?.Dispose();
        _drafts.Clear();
    }

    private string Now() => _time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static double Seconds(double value) => double.IsFinite(value) && value > 0 ? Math.Round(value, 3) : 0;

    // ---- the socket ----

    private void Connect()
    {
        if (!_config.Enabled || _authFailed || _socket != null) return;
        _state = HelpDeskState.Connecting;
        var connection = new Connection();
        _socket = connection;
        var resume = ResumePoint();
        var hello = new JsonObject { ["type"] = "hello", ["agent"] = _config.Agent, ["client"] = Client, ["token"] = _config.Token };
        if (resume != null) hello["resume"] = resume;
        connection.Outbox.Writer.TryWrite(hello.ToJsonString()); // the first frame, before anything a welcome lets through
        _ = RunAsync(connection, new Uri(_config.Url));
        Notify();
    }

    private JsonObject? ResumePoint()
    {
        string? id = _current ?? (_calls.Count > 0 ? _calls.GetAt(_calls.Count - 1).Key : null);
        return id != null && _calls.TryGetValue(id, out var call) ? new JsonObject { ["call"] = id, ["after"] = call.Acked } : null;
    }

    private async Task RunAsync(Connection connection, Uri url)
    {
        Task? sending = null;
        try
        {
            await connection.Socket.ConnectAsync(url, connection.Cancel.Token).ConfigureAwait(false);
            sending = SendLoopAsync(connection);
            await ReceiveLoopAsync(connection).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or HttpRequestException
                                       or ObjectDisposedException or InvalidOperationException)
        {
            lock (_gate)
            {
                if (_socket == connection && _state == HelpDeskState.Connecting && !connection.Cancel.IsCancellationRequested)
                    _error = "Could not reach HelpDesk at " + url.Authority + ".";
            }
        }
        finally
        {
            lock (_gate)
            {
                if (_socket == connection)
                {
                    _socket = null;
                    if (_config.Enabled)
                    {
                        _state = HelpDeskState.Disconnected;
                        Notify();
                        Schedule();
                    }
                }
            }
            connection.Outbox.Writer.TryComplete();
            connection.Cancel.Cancel();
            if (sending != null) await sending.ConfigureAwait(false);
            connection.Dispose();
        }
    }

    private static async Task SendLoopAsync(Connection connection)
    {
        try
        {
            await foreach (string json in connection.Outbox.Reader.ReadAllAsync(connection.Cancel.Token).ConfigureAwait(false))
                await connection.Socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, connection.Cancel.Token).ConfigureAwait(false);
            // Closed on purpose (switched off, new settings): say goodbye properly.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (connection.Socket.State == WebSocketState.Open)
                await connection.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
        finally
        {
            try
            {
                connection.Cancel.Cancel(); // ends the receive loop if it's still waiting
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task ReceiveLoopAsync(Connection connection)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (connection.Socket.State == WebSocketState.Open)
        {
            var result = await connection.Socket.ReceiveAsync(buffer, connection.Cancel.Token).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return;
            message.Write(buffer, 0, result.Count);
            if (message.Length > MaxIncoming) return;
            if (!result.EndOfMessage) continue;
            if (result.MessageType == WebSocketMessageType.Text)
            {
                string text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                lock (_gate)
                {
                    if (_socket != connection) return;
                    Receive(text);
                }
            }
            message.SetLength(0);
        }
    }

    private void Receive(string raw)
    {
        JsonObject? message;
        try
        {
            message = JsonNode.Parse(raw) as JsonObject;
        }
        catch (JsonException)
        {
            return;
        }
        if (message == null) return;
        switch (Text(message, "type"))
        {
            case "welcome":
                // The server knows the agent from the key, so a freshly pasted key learns it here.
                string agent = Text(message, "agent");
                if (agent.Length > 0) _config = _config with { Agent = HelpDeskAddress.Clip(agent, 64) };
                _state = HelpDeskState.Connected;
                _attempt = 0;
                _error = "";
                foreach (var call in _calls.Values)
                    foreach (var (_, json) in call.Unacked) Transmit(json);
                break;
            case "ack":
            {
                if (!_calls.TryGetValue(Text(message, "call"), out var call) || Integer(message, "seq") is not { } seq) return;
                call.Acked = Math.Max(call.Acked, Math.Min(seq, call.Seq));
                call.Unacked.RemoveAll(m => m.Seq <= call.Acked);
                if (call.Ended && call.Unacked.Count == 0) _calls.Remove(Text(message, "call"));
                break;
            }
            case "screen":
                string url = Text(message, "url");
                if (Text(message, "call") != _current || !(url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                                                             || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))) return;
                _screen = HelpDeskAddress.Clip(url, 2000);
                break;
            case "glossary":
                if (message["terms"] is not JsonArray list) return;
                var terms = list.OfType<JsonValue>()
                    .Select(t => t.GetValueKind() == JsonValueKind.String ? t.GetValue<string>() : null).OfType<string>()
                    .Select(t => new string([.. t.Select(c => c < ' ' ? ' ' : c)]).Trim())
                    .Where(t => t.Length is > 0 and <= 60)
                    .Distinct().Take(200).ToList();
                Raise(() => GlossaryChanged?.Invoke(terms));
                return;
            case "error":
                string text = Text(message, "message");
                _error = HelpDeskAddress.Clip(text.Length > 0 ? text : Text(message, "code"), 300);
                if (Text(message, "code") == "auth")
                {
                    _error = "This Toolbox was disconnected in HelpDesk. Press Connect to pair it again.";
                    _authFailed = true;
                    _state = HelpDeskState.Disconnected;
                    Disconnect();
                }
                break;
            default:
                return;
        }
        Notify();
    }

    private static string Text(JsonObject message, string key) =>
        message[key] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : "";

    private static long? Integer(JsonObject message, string key) =>
        message[key] is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue(out long n) ? n
        : message[key] is JsonValue d && d.TryGetValue(out double x) && x == Math.Floor(x) && Math.Abs(x) < 1e15 ? (long)x : null;

    private void Schedule()
    {
        if (!_config.Enabled || _authFailed || _retry != null) return;
        var delay = Backoff[Math.Min(_attempt, Backoff.Length - 1)];
        _attempt++;
        _retry = _time.CreateTimer(_ =>
        {
            lock (_gate)
            {
                _retry?.Dispose();
                _retry = null;
                Connect();
            }
        }, null, delay, Timeout.InfiniteTimeSpan);
    }

    private void Disconnect()
    {
        _retry?.Dispose();
        _retry = null;
        var old = _socket;
        _socket = null;
        if (old == null) return;
        old.Outbox.Writer.TryComplete(); // the send loop closes it once what's queued is out
        if (old.Socket.State is WebSocketState.None or WebSocketState.Connecting) old.Cancel.Cancel();
    }

    // ---- events ----

    private void Notify()
    {
        var status = StatusLocked();
        Raise(() => Changed?.Invoke(status));
    }

    private void Raise(Action action)
    {
        if (_events != null) _events.Post(_ => action(), null);
        else ThreadPool.QueueUserWorkItem(_ => action());
    }

    /// <summary>Waits until HelpDesk has confirmed everything sent (or the time is up), e.g. before the app exits.</summary>
    public async Task FlushAsync(TimeSpan timeout)
    {
        var until = _time.GetUtcNow() + timeout;
        while (_time.GetUtcNow() < until)
        {
            var status = Status;
            if (status.Pending == 0 || status.State != HelpDeskState.Connected) return;
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _config = _config with { Enabled = false };
            Disconnect();
            CancelDrafts();
        }
    }

    /// <summary>One hello on a socket of its own and the first answer: the agent HelpDesk accepted, or why not.</summary>
    public static async Task<string> TestAsync(string url, string agent, string token, string version, TimeSpan? timeout = null,
                                               CancellationToken cancel = default)
    {
        var address = HelpDeskAddress.CheckUrl(url);
        if (token.Length == 0) throw new HelpDeskException("Press Connect first.");
        using var socket = new ClientWebSocket();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(timeout ?? TimeSpan.FromSeconds(6));
        try
        {
            await socket.ConnectAsync(new Uri(address.Url), limit.Token).ConfigureAwait(false);
            var hello = new JsonObject { ["type"] = "hello", ["agent"] = agent, ["client"] = "toolbox/" + version, ["token"] = token };
            await socket.SendAsync(Encoding.UTF8.GetBytes(hello.ToJsonString()), WebSocketMessageType.Text, true, limit.Token).ConfigureAwait(false);
            var buffer = new byte[64 * 1024];
            while (true)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, limit.Token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) throw new HelpDeskException("Could not connect to the server.");
                    message.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage && message.Length < MaxIncoming);
                JsonObject? reply;
                try
                {
                    reply = JsonNode.Parse(message.ToArray()) as JsonObject;
                }
                catch (JsonException)
                {
                    continue;
                }
                if (reply == null) continue;
                string type = Text(reply, "type");
                if (type == "welcome")
                {
                    string who = Text(reply, "agent");
                    await CloseQuietlyAsync(socket).ConfigureAwait(false);
                    return who.Length > 0 ? who : agent;
                }
                if (type == "error")
                {
                    string text = Text(reply, "message");
                    throw new HelpDeskException(HelpDeskAddress.Clip(text.Length > 0 ? text : Text(reply, "code"), 300));
                }
            }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new HelpDeskException("No answer from the server.");
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or HttpRequestException)
        {
            throw new HelpDeskException("Could not connect to the server.", network: true);
        }
    }

    private static async Task CloseQuietlyAsync(ClientWebSocket socket)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
        {
        }
    }

    private sealed class CallQueue
    {
        public long Seq;
        public long Acked;
        public bool Ended;
        public readonly List<(long Seq, string Json)> Unacked = [];
    }

    private sealed record PendingDraft(string Id, string Channel, string Text);

    private sealed class DraftSlot
    {
        public DateTimeOffset Last = DateTimeOffset.MinValue;
        public ITimer? Timer;
        public PendingDraft? Pending;
    }

    private sealed class Connection : IDisposable
    {
        // Pings every 15 seconds and gives up after 10 without an answer, so a network that drops without a
        // word (a laptop lid, a Wi-Fi switch) is noticed and the link reconnects instead of sending into nothing.
        public readonly ClientWebSocket Socket = new()
        {
            Options = { KeepAliveInterval = TimeSpan.FromSeconds(15), KeepAliveTimeout = TimeSpan.FromSeconds(10) },
        };
        public readonly CancellationTokenSource Cancel = new();
        public readonly Channel<string> Outbox = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });

        public void Dispose()
        {
            Cancel.Dispose();
            Socket.Dispose();
        }
    }
}
