using System.Text;
using HaakonyToolbox.Transcription;

namespace HaakonyToolbox.Assistant;

/// <summary>What the model is told: the same instructions for every provider, then the help articles
/// that match the call and the transcript so far.</summary>
internal static class AssistantPrompt
{
    /// <summary>Keeps long calls within what small local models can read; the latest part matters most.</summary>
    public const int MaxTranscriptChars = 14_000;

    public const string System = """
        You assist an IT helpdesk worker during a live phone call. You get the transcript so far, written by
        speech recognition, which makes mistakes: read through misheard words. "Me" is the helpdesk worker;
        every other speaker is on the caller's side.

        Answer with one JSON object and nothing else, with these fields:
        - problem: the caller's problem in one short sentence, or "" if it isn't clear yet.
        - started: when it started or what changed just before, or "".
        - affects: which device, program or account is affected, and what still works, or "".
        - tried: what has already been tried during or before the call, and the result, or "".
        - fixes: up to 3 likely fixes, most likely first. Each has a short title; likelihood "likely",
          "possible" or "unlikely"; why, one sentence tied to what the caller said; and steps, short concrete
          steps the helpdesk worker can read out (Windows, Microsoft 365 and common business software).
          Leave the list empty while there's no IT problem to solve yet. Don't repeat fixes that were tried
          and failed.
        - ask_next: up to 3 short questions that would narrow the problem down, not ones already answered.
        - ticket_notes: 2 to 4 factual sentences for the support ticket: problem, cause if known, what was
          done, outcome. "" if nothing has happened yet.
        - solved: true only when the caller has confirmed that it works now.

        If help articles are included, prefer their steps and name the article in "why". Never invent
        facts about the caller or their company. Write in the language the call is held in.
        """;

    public static string BuildUser(Transcript transcript, IReadOnlyList<KnowledgeBase.Match> articles)
    {
        var sb = new StringBuilder();
        if (articles.Count > 0)
        {
            sb.AppendLine("Help articles that may be relevant:");
            foreach (var a in articles)
            {
                sb.Append("### ").AppendLine(a.Title);
                sb.AppendLine(a.Text.Trim());
                sb.AppendLine();
            }
        }
        sb.AppendLine("Transcript so far:");
        sb.Append(TranscriptText(transcript));
        return sb.ToString();
    }

    /// <summary>The transcript as "[time] speaker: text" lines, cut at the start if it's too long.</summary>
    public static string TranscriptText(Transcript transcript)
    {
        var lines = transcript.Segments.Select(s => $"[{Transcript.FormatTime(s.Start)}] {transcript.DisplayName(s.Speaker) ?? "Speaker"}: {s.Text}").ToList();
        var sb = new StringBuilder();
        int total = 0;
        int first = lines.Count;
        while (first > 0 && total + lines[first - 1].Length + Environment.NewLine.Length <= MaxTranscriptChars)
        {
            first--;
            total += lines[first].Length + Environment.NewLine.Length;
        }
        if (first > 0) sb.AppendLine("[earlier part of the call left out]");
        for (int i = first; i < lines.Count; i++) sb.AppendLine(lines[i]);
        return sb.ToString();
    }

    /// <summary>The words of the recent transcript, used to find matching help articles.</summary>
    public static string RecentText(Transcript transcript, int segments = 12) =>
        string.Join(" ", transcript.Segments.TakeLast(segments).Select(s => s.Text));

    /// <summary>A short made-up call for the Settings page's "Try it" button.</summary>
    public static Transcript SampleCall()
    {
        var t = new Transcript();
        void Add(int seconds, string speaker, string text) =>
            t.Add(new TranscriptSegment(TimeSpan.FromSeconds(seconds), speaker, text,
                                        speaker == Transcript.Me ? AudioSide.Microphone : AudioSide.Computer), out _);
        Add(2, Transcript.Me, "IT helpdesk, how can I help?");
        Add(5, Transcript.Them, "Hi. Outlook keeps asking for my password and it won't take it.");
        Add(14, Transcript.Me, "When did that start?");
        Add(17, Transcript.Them, "This morning. I changed my password yesterday because it expired. Outlook on the web works fine.");
        return t;
    }
}
