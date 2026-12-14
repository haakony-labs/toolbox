using HaakonyToolbox.Transcription;

namespace HaakonyToolbox.Assistant;

/// <summary>
/// Keeps the call assistant's view of the call up to date: each time a finished sentence is added to
/// the transcript it asks the model again (one request at a time; sentences that arrive meanwhile are
/// taken along in the next one). Nothing is kept: the insight lives in the window until it closes.
/// Events are raised on the thread that created it (the UI).
/// </summary>
internal sealed class CallAssistant : IAsyncDisposable
{
    private static readonly TimeSpan MinimumGap = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan AfterFailure = TimeSpan.FromSeconds(15);

    private readonly IAssistantBackend _backend;
    private readonly Transcript _transcript;
    private readonly SynchronizationContext _ui;
    private readonly Task<KnowledgeBase> _knowledge;
    private readonly CancellationTokenSource _stop = new();
    private bool _dirty;
    private bool _running;
    private string _lastAsked = "";
    private DateTime _notBefore = DateTime.MinValue;
    private bool _paused;

    public CallAssistant(IAssistantBackend backend, Transcript transcript, string knowledgeFolder)
    {
        _backend = backend;
        _transcript = transcript;
        _ui = SynchronizationContext.Current ?? new SynchronizationContext();
        _knowledge = Task.Run(() => KnowledgeBase.Load(knowledgeFolder));
        _backend.Status += text => _ui.Post(_ => StatusChanged?.Invoke(text), null);
    }

    public IAssistantBackend Backend => _backend;
    public CallInsight Latest { get; private set; } = CallInsight.Empty;
    public bool IsWorking => _running;

    /// <summary>A new insight arrived.</summary>
    public event Action<CallInsight>? Updated;
    /// <summary>What the assistant is doing ("" when idle).</summary>
    public event Action<string>? StatusChanged;
    /// <summary>A request failed; the next sentence tries again.</summary>
    public event Action<string>? Failed;

    /// <summary>While paused nothing is sent; the next change after resuming catches up.</summary>
    public bool Paused
    {
        get => _paused;
        set
        {
            _paused = value;
            if (!value && _dirty) Kick();
            StatusChanged?.Invoke(value ? "Paused: nothing is sent" : "");
        }
    }

    /// <summary>Call on the UI thread when a finished sentence was added.</summary>
    public void TranscriptChanged()
    {
        _dirty = true;
        Kick();
    }

    private void Kick()
    {
        if (_running || _paused || _stop.IsCancellationRequested) return;
        _ = RunAsync();
    }

    private async Task RunAsync()
    {
        _running = true;
        try
        {
            while (_dirty && !_paused && !_stop.IsCancellationRequested)
            {
                var wait = _notBefore - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, _stop.Token);
                _dirty = false;
                if (_transcript.Segments.Count == 0) continue;

                // Read the transcript here, on the UI thread, where it's changed.
                string recent = AssistantPrompt.RecentText(_transcript);
                var knowledge = await _knowledge;
                string user = AssistantPrompt.BuildUser(_transcript, knowledge.Search(recent));
                if (user == _lastAsked) continue;
                _lastAsked = user;

                StatusChanged?.Invoke("Thinking…");
                try
                {
                    string answer = await Task.Run(() => _backend.CompleteAsync(AssistantPrompt.System, user, _stop.Token), _stop.Token);
                    Latest = CallInsight.Parse(answer);
                    _notBefore = DateTime.UtcNow + MinimumGap;
                    StatusChanged?.Invoke("");
                    Updated?.Invoke(Latest);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !_stop.IsCancellationRequested)
                {
                    // Whatever the provider throws (an unexpected answer shape, a network error the SDK
                    // didn't wrap): show it and try again with the next sentence.
                    _notBefore = DateTime.UtcNow + AfterFailure;
                    _lastAsked = ""; // the same text may be retried
                    StatusChanged?.Invoke("");
                    Failed?.Invoke(ex is AssistantException ? ex.Message : $"The assistant failed: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _running = false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await _backend.DisposeAsync();
        _stop.Dispose();
    }
}
