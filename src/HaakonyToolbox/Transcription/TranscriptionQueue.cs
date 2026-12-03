namespace HaakonyToolbox.Transcription;

/// <summary>
/// Work for the speech engine(s), each doing one thing at a time. Finished chunks always go first, in
/// order. Drafts (speech so far, while someone is still talking) only fill idle time: each speaker
/// keeps just their newest draft, and a draft is dropped once its chunk has been finished.
/// </summary>
internal sealed class TranscriptionQueue
{
    public readonly record struct Job(string? Speaker, SpeechChunk Chunk, bool IsDraft);

    /// <summary>What a caller of <see cref="NextAsync"/> takes: with two engines, one takes finished chunks and the other drafts.</summary>
    [Flags]
    public enum Kinds { Finals = 1, Drafts = 2, All = Finals | Drafts }

    private readonly object _lock = new();
    private readonly Queue<Job> _finals = new();
    private readonly Dictionary<string, Job> _drafts = [];
    private readonly Dictionary<string, int> _lastFinalId = [];
    // Completed (and replaced) whenever work arrives, so every waiting taker wakes up and looks.
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
        Notify();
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
        Notify();
    }

    /// <summary>No more chunks are coming; queued finished chunks are still handed out, drafts are dropped.</summary>
    public void Complete()
    {
        lock (_lock)
        {
            _completed = true;
            _drafts.Clear();
        }
        Notify();
    }

    private void Notify()
    {
        TaskCompletionSource old;
        lock (_lock)
        {
            old = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        old.TrySetResult();
    }

    /// <summary>The next job of the given kinds, or null once completed and everything of those kinds is done.</summary>
    public async Task<Job?> NextAsync(Kinds kinds = Kinds.All)
    {
        while (true)
        {
            Task wait;
            lock (_lock)
            {
                if (kinds.HasFlag(Kinds.Finals) && _finals.TryDequeue(out var final)) return final;
                // Oldest draft first, so two people talking at once both get updates.
                var draft = kinds.HasFlag(Kinds.Drafts) ? _drafts.Values.OrderBy(d => d.Chunk.Start).Cast<Job?>().FirstOrDefault() : null;
                if (draft is { } d)
                {
                    _drafts.Remove(d.Speaker ?? "");
                    return d;
                }
                if (_completed && (!kinds.HasFlag(Kinds.Finals) || _finals.Count == 0)) return null;
                wait = _changed.Task; // taken under the lock: nothing added after this check can be missed
            }
            await wait.ConfigureAwait(false);
        }
    }
}
