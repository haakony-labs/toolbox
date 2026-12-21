using HaakonyToolbox.Transcription;

namespace HaakonyToolbox.HelpDesk;

/// <summary>
/// One transcription sent to HelpDesk as a call: live text while people talk, each finished sentence, renamed
/// speakers, and the end. The microphone is the agent and the computer's sound the caller. HelpDesk's glossary
/// goes into the speech model's prompt, so its product and place names are spelled right.
/// </summary>
internal sealed class HelpDeskCall : IDisposable
{
    private readonly HelpDeskService _service;
    private readonly TranscriptionSession _session;
    private bool _ended;

    public HelpDeskCall(HelpDeskService service, TranscriptionSession session, string language, bool withComputerAudio)
    {
        _service = service;
        _session = session;
        Id = service.Link.StartCall(language, withComputerAudio ? ["agent", "caller"] : ["agent"], string.Join(" + ", session.SourceNames));
        if (Id == null) return;
        session.DraftChanged += OnDraft;
        session.SentenceKept += OnSentence;
        session.SpeakerRenamed += OnRenamed;
        service.GlossaryChanged += OnGlossary;
        OnGlossary(service.Glossary);
    }

    /// <summary>The call's id in HelpDesk; null when the link was off and nothing is sent.</summary>
    public string? Id { get; }

    public static string Channel(AudioSide side) => side == AudioSide.Computer ? "caller" : "agent";

    /// <summary>One id per sentence and side, so HelpDesk replaces exactly that sentence's live text with its final line.</summary>
    public static string PhraseId(AudioSide side, int chunk) => "p" + chunk + (side == AudioSide.Computer ? "c" : "a");

    private void OnDraft(string key, string? speaker, TimeSpan start, string text, int chunk)
    {
        if (Enum.TryParse<AudioSide>(key, out var side)) _service.Link.Draft(PhraseId(side, chunk), Channel(side), text);
    }

    private void OnSentence(TranscriptSegment segment, int chunk, TimeSpan duration)
    {
        string channel = Channel(segment.Side);
        _service.Link.Final(PhraseId(segment.Side, chunk), channel, _session.Transcript.DisplayName(segment.Speaker) ?? channel,
                            segment.Start.TotalSeconds, (segment.Start + duration).TotalSeconds, segment.Text.Trim());
    }

    private void OnRenamed(string from, string to) => _service.Link.Rename(from, to);

    private void OnGlossary(IReadOnlyList<string> terms) => _session.Glossary = SpeechPrompt.GlossaryLine(terms);

    /// <summary>Tells HelpDesk the call is over (after the last sentence is in).</summary>
    public void End()
    {
        if (_ended || Id == null) return;
        _ended = true;
        Dispose();
        if (_service.Status.Call == Id) _service.Link.EndCall();
    }

    public void Dispose()
    {
        _session.DraftChanged -= OnDraft;
        _session.SentenceKept -= OnSentence;
        _session.SpeakerRenamed -= OnRenamed;
        _service.GlossaryChanged -= OnGlossary;
    }
}
