namespace HaakonyToolbox.Transcription;

/// <summary>
/// Work for the speech engine, which does one thing at a time. Finished chunks always go first, in
/// order. Drafts (speech so far, while someone is still talking) only fill idle time: each speaker
/// keeps just their newest draft, and a draft is dropped once its chunk has been finished.
/// </summary>
internal sealed class TranscriptionQueue
{
    public readonly record struct Job(string? Speaker, SpeechChunk Chunk, bool IsDraft);

    private readonly object _lock = new();
    private readonly Queue<Job> _finals = new();
    private readonly Dictionary<string, Job> _drafts = [];
    private readonly Dictionary<string, int> _lastFinalId = [];
    private readonly SemaphoreSlim _signal = new(0);
    private bool _completed;

    public int PendingFinals
    {
        get { lock (_lock) return _finals.Count; }
    }

    public void AddFinal(string? speaker, SpeechChunk chunk)
    {
        lock (_lock)
        {
            if (_completed) return;
            string key = speaker ?? "";
            _finals.Enqueue(new Job(speaker, chunk, false));
            _lastFinalId[key] = Math.Max(_lastFinalId.GetValueOrDefault(key), chunk.Id);
            _drafts.Remove(key);
        }
        _signal.Release();
    }

    public void AddDraft(string? speaker, SpeechChunk chunk)
    {
        lock (_lock)
        {
            if (_completed) return;
            string key = speaker ?? "";
            if (chunk.Id <= _lastFinalId.GetValueOrDefault(key)) return;
            _drafts[key] = new Job(speaker, chunk, true);
        }
        _signal.Release();
    }

    /// <summary>No more chunks are coming; queued finished chunks are still handed out, drafts are dropped.</summary>
    public void Complete()
    {
        lock (_lock)
        {
            _completed = true;
            _drafts.Clear();
        }
        _signal.Release();
    }

    /// <summary>The next job, or null once completed and everything is done.</summary>
    public async Task<Job?> NextAsync()
    {
        while (true)
        {
            lock (_lock)
            {
                if (_finals.TryDequeue(out var final)) return final;
                // Oldest draft first, so two people talking at once both get updates.
                var draft = _drafts.Values.OrderBy(d => d.Chunk.Start).Cast<Job?>().FirstOrDefault();
                if (draft is { } d)
                {
                    _drafts.Remove(d.Speaker ?? "");
                    return d;
                }
                if (_completed) return null;
            }
            await _signal.WaitAsync().ConfigureAwait(false);
        }
    }
}
