namespace HaakonyToolbox.Transcription;

/// <summary>A stretch of speech to transcribe: 16 kHz mono samples and when it started.</summary>
/// <remarks>Id numbers the chunks of one source; a draft carries the id of the chunk it will become.</remarks>
internal sealed record SpeechChunk(float[] Samples, TimeSpan Start, int Id = 0)
{
    public TimeSpan Duration => TimeSpan.FromSeconds(Samples.Length / (double)Resampler.TargetRate);
}

/// <summary>
/// Cuts a 16 kHz audio stream into chunks at the pauses between sentences, so text can appear a few
/// seconds after someone stops talking. Silence is never sent to the model (Whisper tends to invent
/// text for it). Speech is anything clearly louder than the background level of the last few seconds.
/// </summary>
internal sealed class SpeechChunker
{
    public const int FrameSamples = 480; // 30 ms
    private const double FrameSeconds = FrameSamples / (double)Resampler.TargetRate;

    private readonly Queue<float[]> _preRoll = new();
    private readonly List<float> _chunk = [];
    private readonly float[] _frame = new float[FrameSamples];
    private int _frameFill;
    private TimeSpan _frameStart;
    private TimeSpan _chunkStart;
    private bool _inSpeech;
    private int _speechFrames;
    private int _trailingSilence;
    private int _chunkId;
    private int _lastDraftSamples;
    private const int NoiseWindowFrames = 100; // 3 s
    private readonly Queue<double> _recentLevels = new();

    public event Action<SpeechChunk>? ChunkReady;
    /// <summary>The speech so far while someone is still talking, for live draft text.</summary>
    public event Action<SpeechChunk>? DraftReady;

    /// <summary>How often a draft is offered while someone talks.</summary>
    public TimeSpan DraftInterval { get; init; } = TimeSpan.FromSeconds(1.5);

    /// <summary>Pause that ends a chunk.</summary>
    public TimeSpan EndPause { get; init; } = TimeSpan.FromMilliseconds(700);
    /// <summary>Chunks are cut here even mid-sentence: Whisper looks at 30 seconds at most.</summary>
    public TimeSpan MaxChunk { get; init; } = TimeSpan.FromSeconds(25);
    /// <summary>Less speech than this is treated as a noise (a cough, a click) and dropped.</summary>
    public TimeSpan MinSpeech { get; init; } = TimeSpan.FromMilliseconds(300);
    /// <summary>Audio kept from before speech is detected, so the first syllable isn't cut off.</summary>
    public TimeSpan PreRoll { get; init; } = TimeSpan.FromMilliseconds(300);
    /// <summary>Quietest level (RMS, full scale = 1) that can count as speech.</summary>
    public double MinThreshold { get; init; } = 0.008;

    /// <summary>Adds samples; <paramref name="start"/> is the session time of the first one.</summary>
    public void Add(ReadOnlySpan<float> samples, TimeSpan start)
    {
        for (int i = 0; i < samples.Length; i++)
        {
            if (_frameFill == 0) _frameStart = start + TimeSpan.FromSeconds(i / (double)Resampler.TargetRate);
            _frame[_frameFill++] = samples[i];
            if (_frameFill == FrameSamples)
            {
                ProcessFrame(_frame, _frameStart);
                _frameFill = 0;
            }
        }
    }

    /// <summary>Emits whatever speech is left, e.g. when recording stops.</summary>
    public void Flush()
    {
        if (_inSpeech) Emit();
        _preRoll.Clear();
        _frameFill = 0;
    }

    private void ProcessFrame(float[] frame, TimeSpan frameStart)
    {
        double rms = Rms(frame);

        // Background level = the quietest frame of the last few seconds ("minimum statistics"). Speech
        // always has short dips between syllables, so this follows the room and the mic's own hiss,
        // from the very first frame, without being pulled up by talking.
        _recentLevels.Enqueue(rms);
        while (_recentLevels.Count > NoiseWindowFrames) _recentLevels.Dequeue();
        double noiseFloor = _recentLevels.Min();
        bool speech = rms > Math.Max(MinThreshold, noiseFloor * 3);

        if (!_inSpeech)
        {
            if (speech)
            {
                _inSpeech = true;
                _chunkId++;
                _lastDraftSamples = 0;
                _speechFrames = 1;
                _trailingSilence = 0;
                _chunkStart = frameStart - TimeSpan.FromSeconds(_preRoll.Count * FrameSeconds);
                foreach (var old in _preRoll) _chunk.AddRange(old);
                _preRoll.Clear();
                _chunk.AddRange(frame);
            }
            else
            {
                _preRoll.Enqueue((float[])frame.Clone());
                while (_preRoll.Count * FrameSeconds > PreRoll.TotalSeconds) _preRoll.Dequeue();
            }
            return;
        }

        _chunk.AddRange(frame);
        if (speech)
        {
            _speechFrames++;
            _trailingSilence = 0;
        }
        else
        {
            _trailingSilence++;
        }

        double length = _chunk.Count / (double)Resampler.TargetRate;
        if (_trailingSilence * FrameSeconds >= EndPause.TotalSeconds || length >= MaxChunk.TotalSeconds)
        {
            Emit();
        }
        else if (speech && _speechFrames * FrameSeconds >= 1.0
                 && (_chunk.Count - _lastDraftSamples) / (double)Resampler.TargetRate >= DraftInterval.TotalSeconds)
        {
            _lastDraftSamples = _chunk.Count;
            DraftReady?.Invoke(new SpeechChunk([.. _chunk], _chunkStart, _chunkId));
        }
    }

    private void Emit()
    {
        // Keep ~200 ms of the closing pause; drop the rest of the silence.
        int keepSilence = (int)(0.2 / FrameSeconds);
        int trim = Math.Max(0, _trailingSilence - keepSilence) * FrameSamples;
        if (trim > 0 && trim < _chunk.Count) _chunk.RemoveRange(_chunk.Count - trim, trim);

        if (_speechFrames * FrameSeconds >= MinSpeech.TotalSeconds)
            ChunkReady?.Invoke(new SpeechChunk([.. _chunk], _chunkStart, _chunkId));

        _chunk.Clear();
        _inSpeech = false;
        _speechFrames = 0;
        _trailingSilence = 0;
    }

    internal static double Rms(ReadOnlySpan<float> frame)
    {
        double sum = 0;
        foreach (float s in frame) sum += s * s;
        return Math.Sqrt(sum / Math.Max(1, frame.Length));
    }
}
