using System.Diagnostics;

namespace HaakonyToolbox.Transcription;

internal sealed record TranscriptionOptions(
    SpeechAssets Assets,
    SpeechModel Model,
    SpeechDevice Device,
    string Language,
    string? MicrophoneId,
    bool RecordComputerAudio,
    string Folder,
    bool SaveAudio,
    bool LiveDrafts = true,
    bool TellSpeakersApart = false);

/// <summary>
/// One recording: captures the microphone (and optionally the computer's audio), cuts it into
/// chunks at pauses, has the speech worker transcribe them in order, and keeps the transcript file
/// up to date as text arrives. Events are raised on the thread that created the session (the UI).
/// </summary>
internal sealed class TranscriptionSession : IAsyncDisposable
{
    private readonly TranscriptionOptions _options;
    private readonly SynchronizationContext _ui;
    private readonly Stopwatch _clock = new();
    private readonly TranscriptionQueue _queue = new();
    private readonly List<(AudioSource Source, SpeechChunker Chunker)> _sources = [];
    private SpeechEngineClient? _engine;
    private SpeakerTracker? _speakers;
    private AudioRecorder? _recorder;
    private Task? _worker;
    private bool _stopping;

    public TranscriptionSession(TranscriptionOptions options)
    {
        _options = options;
        _ui = SynchronizationContext.Current ?? new SynchronizationContext();
        Started = DateTime.Now;
        FilePath = Path.Combine(options.Folder, TranscriptFiles.FileName(Started));
        SaveAudio = options.SaveAudio;
    }

    public DateTime Started { get; }
    public string FilePath { get; }
    public Transcript Transcript { get; } = new();
    public TimeSpan Elapsed => _clock.Elapsed;
    public string? DeviceInUse { get; private set; }
    public IReadOnlyList<string> SourceNames => _sources.Select(s => s.Source.DeviceName).ToList();
    /// <summary>Chunks recorded but not transcribed yet.</summary>
    public int Waiting => _queue.PendingFinals;
    public bool IsRecording => _clock.IsRunning;
    /// <summary>Keep the audio when the session ends. Can be changed at any time: the whole session is
    /// recorded to a temporary file either way, and deleted at the end unless this is set.</summary>
    public bool SaveAudio { get; set; }
    /// <summary>The saved recording, once the session has ended with <see cref="SaveAudio"/> on.</summary>
    public string? AudioPath { get; private set; }

    /// <summary>A segment was added (and maybe an earlier one removed as an echo).</summary>
    public event Action<TranscriptSegment, TranscriptSegment?>? SegmentAdded;
    /// <summary>Draft text for what's being said right now on one side (key, speaker id, start, text).
    /// Replaced by the side's next draft and cleared by <see cref="SentenceFinished"/>. Not saved.</summary>
    public event Action<string, string?, TimeSpan, string>? DraftChanged;
    /// <summary>A side's sentence is done (whether or not it produced a segment): drop its draft.</summary>
    public event Action<string>? SentenceFinished;
    /// <summary>A speaker was renamed.</summary>
    public event Action? SpeakersChanged;
    public event Action<string>? StatusChanged;
    /// <summary>Something went wrong that ends or damages the session; the text explains it.</summary>
    public event Action<string>? Problem;

    public void Start()
    {
        Directory.CreateDirectory(_options.Folder);
        _recorder = new AudioRecorder(Path.Combine(AudioRecorder.TempFolder, Path.GetFileNameWithoutExtension(FilePath) + ".wav"));
        try
        {
            AddSource(AudioSource.Microphone(_options.MicrophoneId, _clock), AudioSide.Microphone);
            if (_options.RecordComputerAudio) AddSource(AudioSource.ComputerAudio(_clock), AudioSide.Computer);
        }
        catch
        {
            foreach (var (source, _) in _sources) source.Dispose();
            _sources.Clear();
            _recorder.Discard();
            throw;
        }

        var assets = _options.Assets;
        bool speakers = _options.TellSpeakersApart && assets.IsSpeakerRecognitionInstalled;
        if (speakers) _speakers = new SpeakerTracker(microphoneIsMe: _options.RecordComputerAudio);
        _engine = SpeechEngineClient.Start(assets.RuntimeDir, assets.ModelDir(_options.Model), _options.Device, assets.CacheDir,
                                           detectsLanguage: _options.Language == SpeechLanguage.Auto,
                                           speakerModel: speakers ? assets.SpeakerModelPath : "");
        _engine.Status += text => Post(() => StatusChanged?.Invoke(text));

        _clock.Start();
        foreach (var (source, _) in _sources) source.Start();
        _worker = Task.Run(TranscribeLoop);
        SaveFile();
    }

    private void AddSource(AudioSource source, AudioSide side)
    {
        var chunker = new SpeechChunker();
        int index = _sources.Count;
        string key = side.ToString();
        chunker.ChunkReady += chunk => _queue.AddFinal(key, chunk);
        if (_options.LiveDrafts) chunker.DraftReady += chunk => _queue.AddDraft(key, chunk);
        source.SamplesAvailable += (samples, start) =>
        {
            lock (chunker) chunker.Add(samples, start);
            _recorder?.Add(index, samples, start);
        };
        source.Stopped += error =>
        {
            if (error != null && !_stopping)
                Post(() => Problem?.Invoke($"Recording from {source.DeviceName} stopped: {error.Message}"));
        };
        _sources.Add((source, chunker));
    }

    private async Task TranscribeLoop()
    {
        var engine = _engine!;
        try
        {
            DeviceInUse = await engine.Ready.ConfigureAwait(false);
            Post(() => StatusChanged?.Invoke(""));
        }
        catch (SpeechEngineException ex)
        {
            Post(() => Problem?.Invoke(ex.Message));
            await DrainAsync().ConfigureAwait(false); // nothing can be transcribed; keep the queue moving
            return;
        }

        string? hint = SpeechPrompt.HintLanguage(_options.Language, SpeechPrompt.WindowsLanguage());
        var previous = new Dictionary<string, string>(); // last line per side
        while (await _queue.NextAsync().ConfigureAwait(false) is { } job)
        {
            var (sideKey, chunk, isDraft) = job;
            string key = sideKey ?? "";
            var side = Enum.Parse<AudioSide>(key);
            try
            {
                if (isDraft)
                {
                    // Shown under (and read in the context of) whoever it sounds like so far.
                    string? draftSpeaker = DefaultSpeaker(side);
                    if (_speakers != null)
                    {
                        var draftPrint = await FingerprintAsync(engine, chunk).ConfigureAwait(false);
                        draftSpeaker = _speakers.Predict(side, draftPrint, chunk.Duration.TotalSeconds) ?? NewSpeaker;
                    }
                    string draft = await TranscribeAsync(engine, chunk, hint, previous.GetValueOrDefault(draftSpeaker ?? key, "")).ConfigureAwait(false);
                    if (draft.Length > 0 && !Transcript.IsLikelyHallucination(draft))
                        Post(() => DraftChanged?.Invoke(key, draftSpeaker, chunk.Start, draft));
                    continue;
                }

                // With speaker recognition, find out who it probably is first, so Whisper reads the sentence in
                // the context of that person's last line (not someone else's, possibly in another language).
                float[] fingerprint = _speakers != null ? await FingerprintAsync(engine, chunk).ConfigureAwait(false) : [];
                string contextKey = _speakers == null ? key : _speakers.Predict(side, fingerprint, chunk.Duration.TotalSeconds) ?? "\0new";
                string text = await TranscribeAsync(engine, chunk, hint, previous.GetValueOrDefault(contextKey, "")).ConfigureAwait(false);
                bool useful = text.Length > 0 && !Transcript.IsLikelyHallucination(text);

                // Only real speech is allowed to shape the voices (noise mustn't create a person).
                string? speaker = !useful ? DefaultSpeaker(side)
                    : _speakers != null ? _speakers.Assign(side, fingerprint, chunk.Duration.TotalSeconds)
                    : DefaultSpeaker(side);
                if (useful) previous[_speakers != null ? speaker! : key] = text;
                var segment = new TranscriptSegment(chunk.Start, speaker, text, side);
                Post(() =>
                {
                    TranscriptSegment? removed = null;
                    if (text.Length > 0 && Transcript.Add(segment, out removed))
                    {
                        SaveFile();
                        SegmentAdded?.Invoke(segment, removed);
                    }
                    // Even when nothing was kept (noise, an echo), this side's draft is now out of date.
                    SentenceFinished?.Invoke(key);
                });
            }
            catch (SpeechEngineException ex)
            {
                if (!isDraft) Post(() => Problem?.Invoke(ex.Message));
            }
        }
    }

    /// <summary>Without speaker recognition: the mic is "Me" and the computer "Them" (or no label for
    /// the mic alone, which hears everyone in the room).</summary>
    private string? DefaultSpeaker(AudioSide side) => side == AudioSide.Computer
        ? Transcript.Them
        : _options.RecordComputerAudio ? Transcript.Me : null;

    /// <summary>Draft label for a voice not heard before (it gets a number when its sentence is finished).</summary>
    public const string NewSpeaker = "New speaker";

    private async Task<string> TranscribeAsync(SpeechEngineClient engine, SpeechChunk chunk, string? hint, string context) =>
        SpeechPrompt.StripPrimer(
            await engine.TranscribeAsync(chunk.Samples, _options.Language, SpeechPrompt.Build(hint, context)).ConfigureAwait(false), hint);

    private static async Task<float[]> FingerprintAsync(SpeechEngineClient engine, SpeechChunk chunk)
    {
        try
        {
            return await engine.EmbedAsync(chunk.Samples).ConfigureAwait(false);
        }
        catch (SpeechEngineException)
        {
            return []; // keep going: the sentence goes to the side's last speaker
        }
    }

    /// <summary>Shows a speaker under a new name, in the window and the file.</summary>
    public void RenameSpeaker(string speaker, string name)
    {
        Transcript.Rename(speaker, name);
        SaveFile();
        SpeakersChanged?.Invoke();
    }

    private async Task DrainAsync()
    {
        while (await _queue.NextAsync().ConfigureAwait(false) is not null) { }
    }

    /// <summary>Stops recording, transcribes what's left, saves the file and shuts the worker down.</summary>
    public async Task StopAsync()
    {
        if (_stopping) return;
        _stopping = true;
        foreach (var (source, chunker) in _sources)
        {
            source.Stop();
            lock (chunker) chunker.Flush();
        }
        _clock.Stop();
        _queue.Complete();
        if (_worker != null) await _worker;
        if (_engine != null) await _engine.DisposeAsync();
        _engine = null;
        await FinishRecordingAsync();
        SaveFile();
    }

    private async Task FinishRecordingAsync()
    {
        if (_recorder is not { } recorder) return;
        _recorder = null;
        if (!SaveAudio)
        {
            recorder.Discard();
            return;
        }
        string basePath = Path.Combine(_options.Folder, Path.GetFileNameWithoutExtension(FilePath));
        try
        {
            AudioPath = await Task.Run(() => recorder.Save(basePath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Problem?.Invoke($"Couldn't save the recording: {ex.Message} It's still in {recorder.TempPath}.");
        }
    }

    public string Details()
    {
        var parts = new List<string> { $"Model: Whisper {_options.Model.Name}" + (DeviceInUse != null ? $" on the {DeviceInUse}" : "") };
        if (_options.Language != SpeechLanguage.Auto) parts.Add("Language: " + SpeechLanguage.Find(_options.Language).Name);
        if (_sources.Count > 0) parts.Add("Audio: " + string.Join(" + ", SourceNames));
        if (AudioPath != null) parts.Add("Recording: " + Path.GetFileName(AudioPath));
        return string.Join(" · ", parts);
    }

    private void SaveFile()
    {
        try
        {
            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, Transcript.ToText(Started, Details()));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Problem?.Invoke("Couldn't save the transcript: " + ex.Message);
        }
    }

    private void Post(Action action) => _ui.Post(_ => action(), null);

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        foreach (var (source, _) in _sources) source.Dispose();
        _recorder?.Discard(); // only left when Start failed part-way
    }
}
