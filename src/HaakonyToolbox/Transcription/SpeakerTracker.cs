namespace HaakonyToolbox.Transcription;

/// <summary>Where a piece of speech came from.</summary>
internal enum AudioSide
{
    Microphone,
    Computer,
}

/// <summary>
/// Groups sentences by voice. Each known voice keeps an average fingerprint; a sentence joins the
/// closest voice on its side (microphone or computer sound) when it's similar enough, otherwise it
/// starts a new person. Short sentences give unreliable fingerprints, so they never start a new
/// person: they join the closest voice, or the side's last speaker when even that is unclear.
/// </summary>
internal sealed class SpeakerTracker(bool microphoneIsMe)
{
    /// <summary>Similarity (cosine) above which a long sentence counts as a known voice.</summary>
    public const double MatchThreshold = 0.5;
    /// <summary>Below this a short sentence isn't trusted to pick a voice at all.</summary>
    public const double ShortMatchThreshold = 0.3;
    /// <summary>Speech needed before a sentence may start a new person.</summary>
    public const double NewVoiceSeconds = 2.0;
    private const int MaxVoicesPerSide = 8;

    private sealed class Voice(string id, int dimensions)
    {
        public string Id { get; } = id;
        public double[] Sum { get; set; } = new double[dimensions];
        public double Weight { get; set; }
    }

    private readonly Dictionary<AudioSide, List<Voice>> _voices = new() { [AudioSide.Microphone] = [], [AudioSide.Computer] = [] };
    private readonly Dictionary<AudioSide, string> _last = [];
    private int _nextPerson = 1;

    /// <summary>The speaker the side's last sentence went to, for labelling a draft.</summary>
    public string? LastSpeaker(AudioSide side) => _last.GetValueOrDefault(side);

    /// <summary>Who would get this sentence, without remembering anything; null when it would be a new person.</summary>
    public string? Predict(AudioSide side, float[] fingerprint, double seconds) => Decide(side, fingerprint, seconds) switch
    {
        (Voice voice, _) => voice.Id,
        (null, string id) => id,
        _ => null,
    };

    /// <summary>Who said a sentence. <paramref name="fingerprint"/> may be empty (too short to fingerprint).</summary>
    public string Assign(AudioSide side, float[] fingerprint, double seconds)
    {
        if (fingerprint.Length == 0)
            return _last.GetValueOrDefault(side) ?? Remember(side, NewVoice(side, 0));
        var (match, fallback) = Decide(side, fingerprint, seconds);
        if (match == null && fallback != null) return fallback; // short and unclear: assume the conversation continues
        var chosen = match ?? NewVoice(side, fingerprint.Length);

        // Longer sentences say more about a voice, up to a point.
        if (chosen.Sum.Length != fingerprint.Length) chosen.Sum = new double[fingerprint.Length];
        double weight = Math.Min(seconds, 10);
        for (int i = 0; i < fingerprint.Length; i++) chosen.Sum[i] += fingerprint[i] * weight;
        chosen.Weight += weight;
        return Remember(side, chosen);
    }

    /// <summary>The known voice a sentence belongs to; or (null, id) to fall back to the side's last
    /// speaker; or (null, null) for a new person.</summary>
    private (Voice? Match, string? Fallback) Decide(AudioSide side, float[] fingerprint, double seconds)
    {
        var voices = _voices[side];
        if (fingerprint.Length == 0) return (null, _last.GetValueOrDefault(side));

        Voice? best = null;
        double bestScore = double.MinValue;
        foreach (var voice in voices)
        {
            double score = Similarity(voice, fingerprint);
            if (score > bestScore) (best, bestScore) = (voice, score);
        }

        bool longEnough = seconds >= NewVoiceSeconds;
        if (best != null && (bestScore >= MatchThreshold || (!longEnough && bestScore >= ShortMatchThreshold) || voices.Count >= MaxVoicesPerSide))
            return (best, null);
        if (voices.FirstOrDefault(v => v.Weight == 0) is { } placeholder)
            return (placeholder, null); // a voice only known from speech too short to fingerprint: this is its first fingerprint
        if (longEnough || voices.Count == 0)
            return (null, null);
        return (null, _last.GetValueOrDefault(side) ?? best!.Id);
    }

    private Voice NewVoice(AudioSide side, int dimensions)
    {
        var voices = _voices[side];
        string id = side == AudioSide.Microphone && microphoneIsMe && voices.Count == 0
            ? Transcript.Me
            : $"Person {_nextPerson++}";
        var voice = new Voice(id, dimensions);
        voices.Add(voice);
        return voice;
    }

    private string Remember(AudioSide side, Voice voice)
    {
        _last[side] = voice.Id;
        return voice.Id;
    }

    private static double Similarity(Voice voice, float[] fingerprint)
    {
        if (voice.Weight == 0 || voice.Sum.Length != fingerprint.Length) return double.MinValue;
        double dot = 0, norm = 0;
        for (int i = 0; i < fingerprint.Length; i++)
        {
            dot += voice.Sum[i] * fingerprint[i];
            norm += voice.Sum[i] * voice.Sum[i];
        }
        return norm > 0 ? dot / Math.Sqrt(norm) : double.MinValue; // fingerprint already has length 1
    }
}
