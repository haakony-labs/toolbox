using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using HaakonyToolbox.HelpDesk;
using HaakonyToolbox.Transcription;

namespace HaakonyToolbox.Tests;

public class HelpDeskAddressTests
{
    [Theory]
    [InlineData("localhost", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("192.168.1.235", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("169.254.10.10", true)]
    [InlineData("[::1]", true)]
    [InlineData("fd12:3456::1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("192.168.1", false)]
    [InlineData("192.168.1.300", false)]
    [InlineData("helpdesk.example", false)]
    [InlineData("app.localhost", true)]
    public void PrivateHosts(string host, bool expected) => Assert.Equal(expected, HelpDeskAddress.PrivateHost(host));

    [Fact]
    public void UnencryptedLinksOnlyOnTheLocalNetwork()
    {
        Assert.Equal("", HelpDeskAddress.CheckUrl("wss://helpdesk.example/ws/toolbox").Warning);
        Assert.StartsWith("Unencrypted", HelpDeskAddress.CheckUrl("ws://192.168.1.235:8700/ws/toolbox").Warning);
        Assert.Throws<HelpDeskException>(() => HelpDeskAddress.CheckUrl("ws://helpdesk.example/ws/toolbox"));
        Assert.Throws<HelpDeskException>(() => HelpDeskAddress.CheckUrl("https://helpdesk.example/ws/toolbox"));
        Assert.Throws<HelpDeskException>(() => HelpDeskAddress.CheckUrl("wss://user:pass@helpdesk.example/ws/toolbox"));
        Assert.Throws<HelpDeskException>(() => HelpDeskAddress.CheckUrl("not an address"));
    }

    [Theory]
    [InlineData("192.168.1.235:8700", "http://192.168.1.235:8700", "")]
    [InlineData("helpdesk.example", "https://helpdesk.example", "")]
    [InlineData("  https://helpdesk.example/some/page  ", "https://helpdesk.example", "")]
    [InlineData("http://localhost:8710", "http://localhost:8710", "")]
    [InlineData("wss://helpdesk.example:8443/ws/toolbox", "https://helpdesk.example:8443", "")]
    [InlineData("https://helpdesk.example/pair#hd_abcdefgh1234", "https://helpdesk.example", "hd_abcdefgh1234")]
    public void ConnectFieldTakesAddressesAndKeyLines(string field, string expectedBase, string expectedToken)
    {
        var target = HelpDeskAddress.ParseTarget(field);
        Assert.Equal(expectedBase, target.Base);
        Assert.Equal(expectedToken, target.Token);
    }

    [Fact]
    public void BareKeyNeedsASavedAddress()
    {
        Assert.Equal(new ConnectTarget("https://helpdesk.example", "hd_abcdefgh1234"),
                     HelpDeskAddress.ParseTarget("hd_abcdefgh1234", "https://helpdesk.example"));
        Assert.Throws<HelpDeskException>(() => HelpDeskAddress.ParseTarget("hd_abcdefgh1234"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://helpdesk.example")] // plain http to the internet
    [InlineData("ftp://helpdesk.example")]
    [InlineData("https://helpdesk.example/pair#hd_short")]
    [InlineData("https://kari:secret@helpdesk.example")]
    public void BadConnectFieldsAreRefused(string field) =>
        Assert.Throws<HelpDeskException>(() => HelpDeskAddress.ParseTarget(field));

    [Fact]
    public void LinkAddressAndBaseRoundTrip()
    {
        Assert.Equal("wss://helpdesk.example/ws/toolbox", HelpDeskAddress.LinkUrl("https://helpdesk.example").Url);
        Assert.Equal("ws://192.168.1.235:8700/ws/toolbox", HelpDeskAddress.LinkUrl("http://192.168.1.235:8700").Url);
        Assert.Equal("http://192.168.1.235:8700", HelpDeskAddress.BaseOf("ws://192.168.1.235:8700/ws/toolbox"));
        Assert.Equal("https://helpdesk.example", HelpDeskAddress.BaseOf("wss://helpdesk.example/ws/toolbox"));
        Assert.Equal("", HelpDeskAddress.BaseOf(""));
    }
}

public class HelpDeskGlossaryTests
{
    [Fact]
    public void GlossaryGoesBetweenPrimerAndPreviousSentence()
    {
        string glossary = SpeechPrompt.GlossaryLine(["Norgespris", "spotpris", " ", "norgespris", "Elhub"]);
        Assert.Equal("Norgespris, spotpris, Elhub.", glossary);
        Assert.Equal("Dette er en transkripsjon av en samtale på norsk. Norgespris, spotpris, Elhub. Hva koster det?",
                     SpeechPrompt.Build("no", "Hva koster det?", glossary));
        Assert.Equal(SpeechPrompt.Build("no", "Hva koster det?"), SpeechPrompt.Build("no", "Hva koster det?", ""));
    }

    [Fact]
    public void GlossaryLineStaysShort()
    {
        string line = SpeechPrompt.GlossaryLine(Enumerable.Range(0, 200).Select(i => "begrep" + i));
        Assert.InRange(line.Length, 250, 300);
        Assert.EndsWith(".", line);
    }

    [Theory]
    [InlineData("Norgespris, spotpris, Elhub.", true)]
    [InlineData("norgespris, Spotpris, nettleie", true)]
    [InlineData("Norgespris, spotpris", false)] // too short to tell
    [InlineData("Jeg lurer på Norgespris, spotpris og Elhub.", false)]
    public void CopiedGlossaryIsNotSpeech(string text, bool echo) =>
        Assert.Equal(echo, SpeechPrompt.IsGlossaryEcho(text, "Norgespris, spotpris, nettleie, Elhub, KID-nummer."));
}

public class HelpDeskCallIdTests
{
    [Fact]
    public void MicrophoneIsTheAgentAndComputerSoundTheCaller()
    {
        Assert.Equal("agent", HelpDeskCall.Channel(AudioSide.Microphone));
        Assert.Equal("caller", HelpDeskCall.Channel(AudioSide.Computer));
        Assert.Equal("p7a", HelpDeskCall.PhraseId(AudioSide.Microphone, 7));
        Assert.Equal("p7c", HelpDeskCall.PhraseId(AudioSide.Computer, 7));
    }
}

public class HelpDeskLinkTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private static HelpDeskLink NewLink() => new("9.9.9") { Backoff = [TimeSpan.FromMilliseconds(100)] };

    private static async Task Until(HelpDeskLink link, Func<LinkStatus, bool> ok)
    {
        var until = DateTime.UtcNow + Wait;
        while (!ok(link.Status))
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("Link status: " + link.Status);
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task SendsACallAndGetsItConfirmed()
    {
        await using var server = new FakeHelpDesk();
        using var link = NewLink();
        var glossary = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        link.GlossaryChanged += terms => glossary.TrySetResult(terms);
        link.Configure(new LinkSettings(true, server.LinkUrl, "", "hd_test_key_0001"));
        await Until(link, s => s.State == HelpDeskState.Connected);
        Assert.Equal("kari", link.Status.Agent); // learned from welcome

        var hello = await server.NextAsync("hello");
        Assert.Equal("toolbox/9.9.9", (string?)hello["client"]);
        Assert.Equal("hd_test_key_0001", (string?)hello["token"]);
        Assert.Null(hello["resume"]);

        string call = link.StartCall("no", ["agent", "caller", "nonsense"], "Jabra Evolve2")!;
        var start = await server.NextAsync("call.start");
        Assert.Equal(call, (string?)start["call"]);
        Assert.Equal(1, (int)start["seq"]!);
        Assert.Equal("no", (string?)start["meta"]!["lang"]);
        Assert.Equal(["agent", "caller"], start["meta"]!["channels"]!.AsArray().Select(c => (string)c!));
        Assert.Equal("Jabra Evolve2", (string?)start["meta"]!["device"]);
        Assert.EndsWith("Z", (string?)start["at"]);

        // At most one draft a second per channel: the middle one is skipped, the newest follows the gap.
        link.Draft("p1a", "agent", "Hei");
        link.Draft("p1a", "agent", "Hei, du har");
        link.Draft("p1a", "agent", "Hei, du har kommet til");
        Assert.Equal("Hei", (string?)(await server.NextAsync("utterance.draft"))["text"]);
        Assert.Equal("Hei, du har kommet til", (string?)(await server.NextAsync("utterance.draft"))["text"]);

        Assert.True(link.Final("p1a", "agent", "Me", 0.25, 2.5, "Hei, du har kommet til kundeservice."));
        Assert.False(link.Final("p1a", "agent", "Me", 0.25, 2.5, "twice"));
        var final = await server.NextAsync("utterance.final");
        Assert.Equal("p1a", (string?)final["id"]);
        Assert.Equal("agent", (string?)final["channel"]);
        Assert.Equal("Me", (string?)final["speaker"]);
        Assert.Equal(2.5, (double)final["t1"]!);

        link.Rename("Them", "Kari");
        Assert.Equal("Kari", (string?)(await server.NextAsync("speaker.rename"))["to"]);
        link.PauseAI(true);
        Assert.True((bool)(await server.NextAsync("call.pause_ai"))["on"]!);
        Assert.Equal(["Norgespris", "spotpris"], await glossary.Task.WaitAsync(Wait));
        await Until(link, s => s.Paused && s.Screen == server.Base + "/call/" + call && s.Pending == 0);

        link.EndCall();
        Assert.Equal(call, (string?)(await server.NextAsync("call.end"))["call"]);
        await Until(link, s => s.Call == null && s.Pending == 0);
    }

    [Fact]
    public async Task ResendsWhatWasNotConfirmedAfterAReconnect()
    {
        await using var server = new FakeHelpDesk { Ack = false };
        using var link = NewLink();
        link.Configure(new LinkSettings(true, server.LinkUrl, "kari", "hd_test_key_0001"));
        await Until(link, s => s.State == HelpDeskState.Connected);
        string call = link.StartCall("auto", ["agent"])!;
        link.Final("p1a", "agent", "Me", 0, 1, "Første setning.");
        await server.NextAsync("utterance.final");
        Assert.Equal(2, link.Status.Pending);

        server.Ack = true;
        await server.DropAsync();
        var hello = await server.NextAsync("hello");
        Assert.Equal(call, (string?)hello["resume"]!["call"]);
        Assert.Equal(0, (int)hello["resume"]!["after"]!);
        Assert.Equal(1, (int)(await server.NextAsync("call.start"))["seq"]!);
        Assert.Equal("Første setning.", (string?)(await server.NextAsync("utterance.final"))["text"]);
        await Until(link, s => s.State == HelpDeskState.Connected && s.Pending == 0);
    }

    [Fact]
    public async Task ARefusedKeyStopsTheLink()
    {
        await using var server = new FakeHelpDesk { Refuse = true };
        using var link = NewLink();
        link.Configure(new LinkSettings(true, server.LinkUrl, "", "hd_test_key_0001"));
        await Until(link, s => s.State == HelpDeskState.Disconnected && s.Error.Length > 0);
        Assert.Contains("Connect", link.Status.Error);
        await Task.Delay(500); // several backoffs: no new attempt
        Assert.Equal(1, server.Connections);
    }

    [Fact]
    public async Task SwitchedOffSendsNothingAndForgetsTheCall()
    {
        await using var server = new FakeHelpDesk { Ack = false };
        using var link = NewLink();
        Assert.Null(link.StartCall("no", ["agent"]));
        link.Configure(new LinkSettings(true, server.LinkUrl, "kari", "hd_test_key_0001"));
        await Until(link, s => s.State == HelpDeskState.Connected);
        Assert.NotNull(link.StartCall("no", ["agent"]));
        link.Configure(new LinkSettings(false, server.LinkUrl, "kari", "hd_test_key_0001"));
        Assert.Equal(new LinkStatus(HelpDeskState.Off, "kari", null, "", false, "", "Unencrypted connection. Use it only on this computer or a trusted local network.", 0),
                     link.Status);
        link.Final("p1a", "agent", "Me", 0, 1, "Not sent.");
        Assert.Equal(0, link.Status.Pending);

        link.Configure(new LinkSettings(true, server.LinkUrl, "", ""));
        Assert.Equal(HelpDeskState.Off, link.Status.State);
        Assert.Contains("Connect", link.Status.Error);
    }

    [Fact]
    public async Task TestConnectionNamesTheAgentOrSaysWhyNot()
    {
        await using var server = new FakeHelpDesk();
        Assert.Equal("kari", await HelpDeskLink.TestAsync(server.LinkUrl, "", "hd_test_key_0001", "9.9.9"));
        server.Refuse = true;
        var refused = await Assert.ThrowsAsync<HelpDeskException>(() => HelpDeskLink.TestAsync(server.LinkUrl, "", "hd_test_key_0001", "9.9.9"));
        Assert.Equal("Unknown key.", refused.Message);
        await Assert.ThrowsAsync<HelpDeskException>(() => HelpDeskLink.TestAsync(server.LinkUrl, "", "", "9.9.9"));
    }
}

public class HelpDeskPairingTests
{
    [Fact]
    public async Task PairsOnceTheBrowserApproves()
    {
        await using var server = new FakeHelpDesk();
        using var http = HelpDeskPairing.NewClient();
        PairingCode? shown = null;
        var result = await HelpDeskPairing.PairAsync(http, server.Base, "LAPTOP-42", "9.9.9", code => shown = code, CancellationToken.None);
        Assert.Equal(new PairingCode("ABCD-1234", server.Base + "/pair?code=ABCD-1234"), shown);
        Assert.Equal(new PairingResult("hd_paired_key_0001", "kari", "Kari Nordmann"), result);
        Assert.Equal("LAPTOP-42", server.PairedDevice);
    }

    [Fact]
    public async Task ADeniedCodeSaysSo()
    {
        await using var server = new FakeHelpDesk { PairStatus = "denied" };
        using var http = HelpDeskPairing.NewClient();
        var ex = await Assert.ThrowsAsync<HelpDeskException>(() =>
            HelpDeskPairing.PairAsync(http, server.Base, "LAPTOP-42", "9.9.9", _ => { }, CancellationToken.None));
        Assert.Equal("Cancelled in the browser.", ex.Message);
    }

    [Fact]
    public async Task CancelStopsWaiting()
    {
        await using var server = new FakeHelpDesk { PairStatus = "pending" };
        using var http = HelpDeskPairing.NewClient();
        using var cancel = new CancellationTokenSource();
        var pairing = HelpDeskPairing.PairAsync(http, server.Base, "LAPTOP-42", "9.9.9", _ => cancel.CancelAfter(200), cancel.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pairing);
    }

    [Fact]
    public async Task SomethingElseAtTheAddressIsNotHelpDesk()
    {
        await using var server = new FakeHelpDesk { NotHelpDesk = true };
        using var http = HelpDeskPairing.NewClient();
        await Assert.ThrowsAsync<HelpDeskException>(() =>
            HelpDeskPairing.PairAsync(http, server.Base, "LAPTOP-42", "9.9.9", _ => { }, CancellationToken.None));
    }
}

/// <summary>A stand-in HelpDesk container on localhost: the link (/ws/toolbox) and pairing (/api/pair/…).</summary>
internal sealed class FakeHelpDesk : IAsyncDisposable
{
    private readonly HttpListener _http = new();
    private readonly System.Threading.Channels.Channel<JsonObject> _frames = System.Threading.Channels.Channel.CreateUnbounded<JsonObject>();
    private readonly ConcurrentBag<(HttpListenerContext Context, WebSocket Socket)> _sockets = [];
    private readonly Task _loop;
    private int _connections;

    public FakeHelpDesk()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        Base = $"http://localhost:{port}";
        _http.Prefixes.Add(Base + "/");
        _http.Start();
        _loop = Task.Run(AcceptLoopAsync);
    }

    public string Base { get; }
    public string LinkUrl => "ws" + Base[4..] + "/ws/toolbox";
    public volatile bool Ack = true;
    public volatile bool Refuse;
    public bool NotHelpDesk;
    public string PairStatus = "approved";
    public string? PairedDevice;
    public int Connections => Volatile.Read(ref _connections);

    /// <summary>The next frame of <paramref name="type"/> from Toolbox (frames of other types before it are skipped).</summary>
    public async Task<JsonObject> NextAsync(string type)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var frame = await _frames.Reader.ReadAsync(timeout.Token);
            if ((string?)frame["type"] == type) return frame;
        }
    }

    /// <summary>Cuts every link connection, as a lost network would.</summary>
    public Task DropAsync()
    {
        foreach (var (context, socket) in _sockets)
        {
            socket.Abort();
            context.Response.Abort();
        }
        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync()
    {
        while (_http.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _http.GetContextAsync();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        string path = context.Request.Url!.AbsolutePath;
        if (context.Request.IsWebSocketRequest && path == "/ws/toolbox")
        {
            var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
            Interlocked.Increment(ref _connections);
            _sockets.Add((context, socket));
            await LinkAsync(socket);
            return;
        }
        string body = await new StreamReader(context.Request.InputStream).ReadToEndAsync();
        JsonObject reply;
        if (NotHelpDesk) reply = new JsonObject { ["hello"] = "world" };
        else if (path == "/api/pair/start")
        {
            PairedDevice = (string?)JsonNode.Parse(body)!["device"];
            reply = new JsonObject { ["code"] = "ABCD-1234", ["device_code"] = "dc_1", ["interval"] = 1, ["expires_in"] = 600 };
        }
        else if (path == "/api/pair/poll")
            reply = PairStatus == "approved"
                ? new JsonObject { ["status"] = "approved", ["token"] = "hd_paired_key_0001", ["agent"] = "kari", ["name"] = "Kari Nordmann" }
                : new JsonObject { ["status"] = PairStatus };
        else
        {
            context.Response.StatusCode = 404;
            context.Response.Close();
            return;
        }
        byte[] bytes = Encoding.UTF8.GetBytes(reply.ToJsonString());
        context.Response.ContentType = "application/json";
        await context.Response.OutputStream.WriteAsync(bytes);
        context.Response.Close();
    }

    private async Task LinkAsync(WebSocket socket)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close) break;
                var frame = JsonNode.Parse(Encoding.UTF8.GetString(buffer, 0, result.Count))!.AsObject();
                await _frames.Writer.WriteAsync(frame);
                string type = (string?)frame["type"] ?? "";
                if (type == "hello")
                {
                    await SendAsync(socket, Refuse
                        ? new JsonObject { ["type"] = "error", ["code"] = "auth", ["message"] = "Unknown key." }
                        : new JsonObject { ["type"] = "welcome", ["agent"] = "kari" });
                    continue;
                }
                if (type == "call.start")
                {
                    await SendAsync(socket, new JsonObject { ["type"] = "screen", ["call"] = (string?)frame["call"], ["url"] = Base + "/call/" + (string?)frame["call"] });
                    await SendAsync(socket, new JsonObject { ["type"] = "glossary", ["terms"] = new JsonArray("Norgespris", "spotpris", "spotpris", "", 42) });
                }
                if (Ack) await SendAsync(socket, new JsonObject { ["type"] = "ack", ["call"] = (string?)frame["call"], ["seq"] = (long)frame["seq"]! });
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private static Task SendAsync(WebSocket socket, JsonObject message) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None);

    public async ValueTask DisposeAsync()
    {
        await DropAsync();
        _http.Stop();
        _http.Close();
        await _loop;
    }
}
