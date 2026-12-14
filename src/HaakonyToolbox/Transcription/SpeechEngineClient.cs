using System.Collections.Concurrent;
using System.Diagnostics;

namespace HaakonyToolbox.Transcription;

/// <summary>The app's side of the speech worker process (see <see cref="SpeechWorker"/>).</summary>
internal sealed class SpeechEngineClient : IAsyncDisposable
{
    private readonly Process _process;
    private readonly BinaryWriter _writer;
    private readonly TaskCompletionSource<string> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<WorkerMessage>> _pending = new();
    private readonly Queue<string> _stderrTail = new();
    private readonly Task _readLoop;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private int _nextId;

    /// <summary>Progress text while the model loads (raised on a background thread).</summary>
    public event Action<string>? Status;

    /// <summary>Completes with the device in use ("NPU", "GPU" or "CPU") once the model is loaded.</summary>
    public Task<string> Ready => _ready.Task;

    private SpeechEngineClient(Process process)
    {
        _process = process;
        _writer = new BinaryWriter(process.StandardInput.BaseStream);
        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            lock (_stderrTail)
            {
                _stderrTail.Enqueue(e.Data);
                while (_stderrTail.Count > 20) _stderrTail.Dequeue();
            }
        };
        process.BeginErrorReadLine();
        _readLoop = Task.Run(ReadLoop);
    }

    /// <summary>The exe started as the worker: this app itself (tests point it at a built copy).</summary>
    internal static string? WorkerExe { get; set; } = Environment.ProcessPath;

    public static SpeechEngineClient Start(string runtimeDir, string modelDir, SpeechDevice device, string cacheDir, bool detectsLanguage,
                                           string speakerModel = "") =>
        Launch(runtimeDir, [SpeechWorker.Argument, runtimeDir, modelDir, device.ToString(), cacheDir, detectsLanguage ? "detect" : "fixed", speakerModel]);

    /// <summary>Starts the call assistant's local language model (see <see cref="Assistant.AssistantWorker"/>).</summary>
    public static SpeechEngineClient StartAssistant(string runtimeDir, string modelDir, string cacheDir) =>
        Launch(runtimeDir, [Assistant.AssistantWorker.Argument, runtimeDir, modelDir, cacheDir]);

    private static SpeechEngineClient Launch(string runtimeDir, string[] args)
    {
        string exe = WorkerExe ?? throw new InvalidOperationException("Can't find the app's own exe.");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        start.Environment["PATH"] = runtimeDir + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");

        var process = Process.Start(start) ?? throw new InvalidOperationException("Couldn't start the speech worker.");
        return new SpeechEngineClient(process);
    }

    public async Task<string> TranscribeAsync(float[] samples, string language, string prompt = "") =>
        (await SendAsync(id => WorkerMessage.Transcribe(id, language, prompt, samples)).ConfigureAwait(false)).Text;

    /// <summary>The assistant worker's answer to <paramref name="prompt"/>.</summary>
    public async Task<string> GenerateAsync(string prompt) =>
        (await SendAsync(id => WorkerMessage.Generate(id, prompt)).ConfigureAwait(false)).Text;

    /// <summary>The voice fingerprint of the speech (empty when it's too short to tell).</summary>
    public async Task<float[]> EmbedAsync(float[] samples) =>
        (await SendAsync(id => WorkerMessage.Embed(id, samples)).ConfigureAwait(false)).Samples ?? [];

    private async Task<WorkerMessage> SendAsync(Func<int, WorkerMessage> request)
    {
        await Ready.ConfigureAwait(false);
        int id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<WorkerMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            WorkerProtocol.Write(_writer, request(id));
        }
        catch (IOException)
        {
            _pending.TryRemove(id, out _);
            throw new SpeechEngineException(StoppedMessage());
        }
        finally
        {
            _writeLock.Release();
        }
        return await tcs.Task.ConfigureAwait(false);
    }

    private void ReadLoop()
    {
        try
        {
            using var reader = new BinaryReader(_process.StandardOutput.BaseStream);
            while (WorkerProtocol.Read(reader) is { } message)
            {
                switch (message.Type)
                {
                    case WorkerMessageType.Status:
                        Status?.Invoke(message.Text);
                        break;
                    case WorkerMessageType.Ready:
                        _ready.TrySetResult(message.Text);
                        break;
                    case WorkerMessageType.Fatal:
                        _ready.TrySetException(new SpeechEngineException(message.Text));
                        break;
                    case WorkerMessageType.Result or WorkerMessageType.Embedding when _pending.TryRemove(message.Id, out var done):
                        done.TrySetResult(message);
                        break;
                    case WorkerMessageType.Failed when _pending.TryRemove(message.Id, out var failed):
                        failed.TrySetException(new SpeechEngineException(message.Text));
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException or ObjectDisposedException)
        {
            // falls through: the worker is gone
        }

        var error = new SpeechEngineException(StoppedMessage());
        _ready.TrySetException(error);
        foreach (var id in _pending.Keys)
            if (_pending.TryRemove(id, out var tcs)) tcs.TrySetException(error);
    }

    private string StoppedMessage()
    {
        string code = "";
        try
        {
            if (_process.WaitForExit(2000)) code = $" (exit code {_process.ExitCode})";
        }
        catch (InvalidOperationException)
        {
        }
        string tail;
        lock (_stderrTail) tail = string.Join("\n", _stderrTail.TakeLast(3));
        return $"The speech engine stopped unexpectedly{code}." + (tail.Length > 0 ? "\n" + tail : "");
    }

    /// <summary>Lets the worker finish and exit; kills it if it doesn't within a few seconds.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            _process.StandardInput.Close(); // end of input: the worker frees the model and exits
        }
        catch (IOException)
        {
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await _process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                _process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        }
        await _readLoop.ConfigureAwait(false);
        _process.Dispose();
        _writeLock.Dispose();
    }
}
