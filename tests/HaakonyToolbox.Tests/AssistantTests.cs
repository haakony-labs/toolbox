using System.Text.Json;
using HaakonyToolbox.Assistant;
using HaakonyToolbox.Transcription;

namespace HaakonyToolbox.Tests;

public class CallInsightTests
{
    private const string Answer = """
        {"problem":"Outlook keeps asking for the password","started":"After a password change yesterday",
         "affects":"Outlook app on the laptop","tried":"",
         "fixes":[{"title":"Clear saved Office passwords","likelihood":"likely","why":"Only the desktop app fails.",
                   "steps":["Open Credential Manager","Remove MicrosoftOffice entries","Restart Outlook"]},
                  {"title":"Sign out of Office","likelihood":"possible","why":"","steps":[]}],
         "ask_next":["Is the laptop on VPN?"],"ticket_notes":"","solved":false}
        """;

    [Fact]
    public void ReadsAllFields()
    {
        var insight = CallInsight.Parse(Answer);
        Assert.Equal("Outlook keeps asking for the password", insight.Problem);
        Assert.Equal(2, insight.Fixes.Count);
        Assert.Equal(FixLikelihood.Likely, insight.Fixes[0].Likelihood);
        Assert.Equal(3, insight.Fixes[0].Steps.Count);
        Assert.Equal(["Is the laptop on VPN?"], insight.AskNext);
        Assert.False(insight.Solved);
    }

    [Fact]
    public void FindsTheJsonInsideThinkingAndCodeFences()
    {
        string wrapped = "<think>\nThe caller changed a password {maybe}.\n</think>\n\nHere you go:\n```json\n" + Answer + "\n```";
        Assert.Equal(2, CallInsight.Parse(wrapped).Fixes.Count);
    }

    [Fact]
    public void MissingFieldsStayEmpty_AndOddValuesAreTolerated()
    {
        var insight = CallInsight.Parse("""{"problem":"No sound","fixes":[{"title":"Check output device","likelihood":"High","steps":["Click the speaker icon", 3]}],"solved":true}""");
        Assert.Equal("", insight.Started);
        Assert.Equal(FixLikelihood.Likely, insight.Fixes[0].Likelihood);
        Assert.Equal(["Click the speaker icon"], insight.Fixes[0].Steps);
        Assert.True(insight.Solved);
    }

    [Theory]
    [InlineData("I can't help with that.")]
    [InlineData("{ not json }")]
    public void NonJsonAnswersFailWithAMessage(string answer) =>
        Assert.Throws<AssistantException>(() => CallInsight.Parse(answer));

    [Fact]
    public void SchemaIsValidJson_AndRequiresEveryProperty()
    {
        using var doc = JsonDocument.Parse(CallInsight.JsonSchema);
        var root = doc.RootElement;
        var properties = root.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order();
        var required = root.GetProperty("required").EnumerateArray().Select(r => r.GetString()).Order();
        Assert.Equal(properties, required); // OpenAI's strict mode needs this
    }

    [Fact]
    public void CopiedStepsAreNumbered()
    {
        var fix = CallInsight.Parse(Answer).Fixes[0];
        Assert.Equal($"Clear saved Office passwords{Environment.NewLine}1. Open Credential Manager{Environment.NewLine}2. Remove MicrosoftOffice entries{Environment.NewLine}3. Restart Outlook",
                     fix.StepsAsText());
    }
}

public class KnowledgeBaseTests
{
    private static KnowledgeBase Sample()
    {
        var kb = new KnowledgeBase();
        kb.AddDocument("Outlook", "# Password prompt loop\nIf Outlook keeps asking for the password after a password change, remove the MicrosoftOffice entries in Credential Manager.\n# Slow search\nRebuild the search index.");
        kb.AddDocument("Printers", "# Printer offline\nRestart the print spooler service and check the printer's network cable.");
        kb.AddDocument("VPN", "The VPN client needs the new password after a password change too.");
        kb.Finish();
        return kb;
    }

    [Fact]
    public void FindsTheMatchingSectionFirst()
    {
        var matches = Sample().Search("Outlook keeps asking for my password since I changed it");
        Assert.NotEmpty(matches);
        Assert.Equal("Outlook: Password prompt loop", matches[0].Title);
        Assert.DoesNotContain(matches, m => m.Title.StartsWith("Printers", StringComparison.Ordinal));
    }

    [Fact]
    public void NothingMatchesNothing()
    {
        Assert.Empty(Sample().Search("hello, how are you"));
        Assert.Empty(new KnowledgeBase().Search("outlook password"));
    }

    [Fact]
    public void SplitsLongSectionsAtParagraphs()
    {
        string text = string.Join("\n\n", Enumerable.Range(0, 20).Select(i => $"Paragraph {i}: " + new string('x', 300)));
        var parts = KnowledgeBase.SplitSections("Long", text).ToList();
        Assert.True(parts.Count > 1);
        Assert.All(parts, p => Assert.True(p.Body.Length <= 2200));
    }

    [Fact]
    public void MissingFolderGivesAnEmptyKnowledgeBase() =>
        Assert.Equal(0, KnowledgeBase.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).SectionCount);
}

public class AssistantPromptTests
{
    [Fact]
    public void TranscriptKeepsTheLatestLinesWhenTooLong()
    {
        var transcript = new Transcript();
        for (int i = 0; i < 400; i++)
            transcript.Add(new TranscriptSegment(TimeSpan.FromSeconds(i * 5), i % 2 == 0 ? Transcript.Me : Transcript.Them,
                                                 $"Sentence number {i} with some words to make it longer than a few characters."), out _);
        string text = AssistantPrompt.TranscriptText(transcript);
        Assert.True(text.Length <= AssistantPrompt.MaxTranscriptChars + 100);
        Assert.StartsWith("[earlier part of the call left out]", text);
        Assert.Contains("Sentence number 399", text);
    }

    [Fact]
    public void UserMessageHasArticlesThenTranscript()
    {
        var sample = AssistantPrompt.SampleCall();
        string user = AssistantPrompt.BuildUser(sample, [new KnowledgeBase.Match("Outlook: Password prompt loop", "Remove the saved passwords.", 1)]);
        Assert.True(user.IndexOf("### Outlook: Password prompt loop", StringComparison.Ordinal) < user.IndexOf("Transcript so far:", StringComparison.Ordinal));
        Assert.Contains("Them: Hi. Outlook keeps asking", user);
    }
}

public class OllamaUrlTests
{
    [Theory]
    [InlineData("localhost", "http://localhost:11434/")]
    [InlineData("192.168.1.20", "http://192.168.1.20:11434/")]
    [InlineData("gpu-box:8080", "http://gpu-box:8080/")]
    [InlineData("http://gpu-box:11434/api", "http://gpu-box:11434/")]
    [InlineData("https://ollama.example.org", "https://ollama.example.org/")]
    [InlineData("http://[::1]", "http://[::1]:11434/")]
    public void UnderstandsShortAndFullAddresses(string input, string expected) =>
        Assert.Equal(expected, OllamaBackend.ParseUrl(input).ToString());

    [Fact]
    public void RejectsOtherSchemes() => Assert.Throws<AssistantException>(() => OllamaBackend.ParseUrl("ftp://server"));

    [Fact]
    public void OnlyARemoteServerCountsAsSendingTheCallAway()
    {
        Assert.Null(new OllamaBackend(OllamaBackend.ParseUrl("localhost"), "m").SendsTo);
        Assert.NotNull(new OllamaBackend(OllamaBackend.ParseUrl("192.168.1.20"), "m").SendsTo);
    }
}
