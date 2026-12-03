using System.Text.Json;
using HaakonyToolbox.Transcription;

namespace HaakonyToolbox.Tests;

public class ResamplerTests
{
    private static float[] Sine(int rate, double hz, double seconds, float amplitude = 0.5f) =>
        Enumerable.Range(0, (int)(rate * seconds)).Select(i => (float)(amplitude * Math.Sin(2 * Math.PI * hz * i / rate))).ToArray();

    [Theory]
    [InlineData(48_000)]
    [InlineData(44_100)]
    [InlineData(8_000)]
    public void OutputLengthMatchesTheTargetRate(int rate)
    {
        var resampler = new Resampler(rate);
        int total = 0;
        var input = Sine(rate, 440, 2);
        // Feed in odd-sized blocks, as a capture device would.
        for (int i = 0; i < input.Length; i += 1013)
            total += resampler.Process(input.AsSpan(i, Math.Min(1013, input.Length - i))).Length;
        Assert.InRange(total, 32_000 - 64, 32_000 + 2);
    }

    [Fact]
    public void SixteenKilohertzPassesThroughUnchanged()
    {
        var input = Sine(16_000, 300, 0.1);
        Assert.Equal(input, new Resampler(16_000).Process(input));
    }

    [Fact]
    public void KeepsSpeechFrequencies_AndRemovesWhatWouldAlias()
    {
        var keep = new Resampler(48_000).Process(Sine(48_000, 1_000, 1));
        var drop = new Resampler(48_000).Process(Sine(48_000, 15_000, 1)); // above 8 kHz: would fold to 1 kHz
        double keptRms = SpeechChunker.Rms(keep.AsSpan(1000));
        double droppedRms = SpeechChunker.Rms(drop.AsSpan(1000));
        Assert.InRange(keptRms, 0.33, 0.37); // 0.5 amplitude sine = 0.354 RMS
        Assert.True(droppedRms < 0.01, $"15 kHz leaked through at RMS {droppedRms}");
    }
}

public class SpeechChunkerTests
{
    private const int Rate = 16_000;

    /// <summary>Speech-like: 250 ms "syllables" with 60 ms dips between them, as real speech has.</summary>
    private static float[] Tone(double seconds, float amplitude = 0.2f) =>
        Enumerable.Range(0, (int)(Rate * seconds))
            .Select(i => i % (Rate * 31 / 100) < Rate / 4 ? (float)(amplitude * Math.Sin(2 * Math.PI * 220 * i / Rate)) : 0f)
            .ToArray();

    private static float[] Silence(double seconds) => new float[(int)(Rate * seconds)];

    private static (SpeechChunker Chunker, List<SpeechChunk> Chunks) Create(TimeSpan? maxChunk = null)
    {
        var chunker = new SpeechChunker { MaxChunk = maxChunk ?? TimeSpan.FromSeconds(25) };
        var chunks = new List<SpeechChunk>();
        chunker.ChunkReady += chunks.Add;
        return (chunker, chunks);
    }

    private static void Feed(SpeechChunker chunker, double startSeconds, params float[][] parts)
    {
        double t = startSeconds;
        foreach (var part in parts)
        {
            chunker.Add(part, TimeSpan.FromSeconds(t));
            t += part.Length / (double)Rate;
        }
    }

    [Fact]
    public void SilenceProducesNothing()
    {
        var (chunker, chunks) = Create();
        Feed(chunker, 0, Silence(10));
        chunker.Flush();
        Assert.Empty(chunks);
    }

    [Fact]
    public void ASentenceFollowedByAPauseBecomesOneChunk_WithItsStartTime()
    {
        var (chunker, chunks) = Create();
        Feed(chunker, 100, Silence(2), Tone(3), Silence(1.5));
        var chunk = Assert.Single(chunks);
        Assert.InRange(chunk.Start.TotalSeconds, 101.65, 102.0); // speech at 102 s, minus up to 300 ms lead-in
        Assert.InRange(chunk.Duration.TotalSeconds, 3.0, 3.7);    // speech + lead-in + a little of the pause
    }

    [Fact]
    public void TwoSentencesWithAPauseBecomeTwoChunks()
    {
        var (chunker, chunks) = Create();
        Feed(chunker, 0, Tone(2), Silence(1), Tone(2), Silence(1));
        Assert.Equal(2, chunks.Count);
        Assert.True(chunks[1].Start > chunks[0].Start + TimeSpan.FromSeconds(2.5));
    }

    [Fact]
    public void LongSpeechIsCutAtTheMaximumLength()
    {
        var (chunker, chunks) = Create(TimeSpan.FromSeconds(10));
        Feed(chunker, 0, Tone(25));
        chunker.Flush();
        Assert.Equal(3, chunks.Count);
        Assert.All(chunks, c => Assert.True(c.Duration <= TimeSpan.FromSeconds(10.05)));
    }

    [Fact]
    public void AClickIsDroppedAsNoise()
    {
        var (chunker, chunks) = Create();
        Feed(chunker, 0, Silence(1), Tone(0.1, 0.5f), Silence(2));
        chunker.Flush();
        Assert.Empty(chunks);
    }

    [Fact]
    public void FlushEmitsSpeechThatHasNotPausedYet()
    {
        var (chunker, chunks) = Create();
        Feed(chunker, 0, Tone(2));
        Assert.Empty(chunks);
        chunker.Flush();
        Assert.Single(chunks);
    }

    [Fact]
    public void ANoisyMicIsNotSpeechFromTheFirstMoment()
    {
        // A webcam mic's hiss is louder than the minimum threshold; it must not count as speech
        // before the background level has been learned (Whisper turns such noise into words).
        var (chunker, chunks) = Create();
        var rng = new Random(1);
        var hiss = Enumerable.Range(0, Rate * 3).Select(_ => (float)((rng.NextDouble() * 2 - 1) * 0.02)).ToArray(); // RMS ≈ 0.012
        Feed(chunker, 0, hiss);
        chunker.Flush();
        Assert.Empty(chunks);
    }

    [Fact]
    public void SpeechRightAtTheStartIsStillCaught()
    {
        var (chunker, chunks) = Create();
        Feed(chunker, 0, Tone(2), Silence(1));
        Assert.Single(chunks);
    }

    [Fact]
    public void QuietBackgroundHumIsNotSpeech()
    {
        var (chunker, chunks) = Create();
        Feed(chunker, 0, Tone(5, 0.004f));
        chunker.Flush();
        Assert.Empty(chunks);
    }
}

public class TranscriptTests
{
    private static TranscriptSegment Seg(double seconds, string? speaker, string text) =>
        new(TimeSpan.FromSeconds(seconds), speaker, text, speaker == Transcript.Them ? AudioSide.Computer : AudioSide.Microphone);

    [Fact]
    public void SegmentsAreKeptInTimeOrder_EvenWhenTheyArriveOutOfOrder()
    {
        var t = new Transcript();
        t.Add(Seg(10, Transcript.Me, "second"), out _);
        t.Add(Seg(5, Transcript.Them, "first"), out _);
        t.Add(Seg(20, Transcript.Me, "third"), out _);
        Assert.Equal(["first", "second", "third"], t.Segments.Select(s => s.Text));
    }

    [Theory]
    [InlineData("Thank you.")]
    [InlineData("Takk for at du så på!")]
    [InlineData("Teksting av Nicolai Winther")]
    [InlineData("...")]
    [InlineData("  ")]
    public void TypicalWhisperInventionsAreDropped(string text)
    {
        var t = new Transcript();
        Assert.False(t.Add(Seg(1, null, text), out _));
        Assert.Empty(t.Segments);
    }

    [Fact]
    public void RealSentencesContainingThoseWordsAreKept()
    {
        var t = new Transcript();
        Assert.True(t.Add(Seg(1, null, "Thank you for the update on the budget."), out _));
    }

    [Fact]
    public void MicPickingUpTheCallIsDropped_WhenTheirTextArrivedFirst()
    {
        var t = new Transcript();
        t.Add(Seg(10, Transcript.Them, "Can everyone see my screen now?"), out _);
        Assert.False(t.Add(Seg(10.4, Transcript.Me, "Can everyone see my screen?"), out _));
        Assert.Single(t.Segments);
    }

    [Fact]
    public void MicPickingUpTheCallIsRemoved_WhenTheirTextArrivesLater()
    {
        var t = new Transcript();
        t.Add(Seg(10.4, Transcript.Me, "can everyone see my screen"), out _);
        Assert.True(t.Add(Seg(10, Transcript.Them, "Can everyone see my screen now?"), out var removed));
        Assert.NotNull(removed);
        Assert.Equal(Transcript.Them, Assert.Single(t.Segments).Speaker);
    }

    [Fact]
    public void ARealReplyIsNotTakenForAnEcho()
    {
        var t = new Transcript();
        t.Add(Seg(10, Transcript.Them, "Can everyone see my screen now?"), out _);
        Assert.True(t.Add(Seg(12, Transcript.Me, "Yes, I can see it fine."), out _));
        Assert.Equal(2, t.Segments.Count);
    }

    [Fact]
    public void TextFormatHasTimestampsAndSpeakers()
    {
        var t = new Transcript();
        t.Add(Seg(3725, Transcript.Me, "Hello there."), out _);
        t.Add(Seg(3730, null, "Unlabelled."), out _);
        string text = t.ToText(new DateTime(2026, 12, 1, 14, 3, 0), "Model: Whisper Large v3 Turbo on the NPU");
        Assert.Contains("Transcript 2026-12-01 14:03", text);
        Assert.Contains("[01:02:05] Me: Hello there.", text);
        Assert.Contains("[01:02:10] Unlabelled.", text);
    }

    [Fact]
    public void FileNameSortsByTime() =>
        Assert.Equal("Transcript 2026-12-01 09.05.07.txt", TranscriptFiles.FileName(new DateTime(2026, 12, 1, 9, 5, 7)));
}

public class SpeechWorkerTests
{
    [Fact]
    public void ProtocolRoundTripsEveryMessage()
    {
        var messages = new[]
        {
            WorkerMessage.Transcribe(7, "no", "Hei, og velkommen.", [0.25f, -1f, 0.5f]),
            WorkerMessage.Ready("NPU"),
            WorkerMessage.Result(7, "Hei på deg – æøå"),
            WorkerMessage.Failed(8, "boom"),
            WorkerMessage.Fatal("no model"),
            WorkerMessage.Status("Preparing…"),
        };
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
            foreach (var m in messages) WorkerProtocol.Write(writer, m);
        stream.Position = 0;
        using var reader = new BinaryReader(stream);
        foreach (var expected in messages)
        {
            var actual = WorkerProtocol.Read(reader)!;
            Assert.Equal(expected.Type, actual.Type);
            Assert.Equal(expected.Id, actual.Id);
            Assert.Equal(expected.Text, actual.Text);
            Assert.Equal(expected.Prompt, actual.Prompt);
            Assert.Equal(expected.Samples ?? [], actual.Samples ?? []);
        }
        Assert.Null(WorkerProtocol.Read(reader)); // clean end of stream
    }

    [Theory]
    [InlineData("auto", null)]
    [InlineData("", null)]
    [InlineData("no", "<|no|>")]
    [InlineData("en", "<|en|>")]
    public void LanguageTokens(string language, string? expected) =>
        Assert.Equal(expected, SpeechWorker.ToLanguageToken(language));

    [Fact]
    public void AutoUsesTheNpuOnlyWhenPrepared_AndForAFixedLanguage()
    {
        Assert.Equal(["GPU", "CPU"], SpeechWorker.DevicesToTry(SpeechDevice.Auto, npuPrepared: false, detectsLanguage: false));
        Assert.Equal(["NPU", "GPU", "CPU"], SpeechWorker.DevicesToTry(SpeechDevice.Auto, npuPrepared: true, detectsLanguage: false));
        // Detection needs a prompt, which the NPU can't take.
        Assert.Equal(["GPU", "CPU"], SpeechWorker.DevicesToTry(SpeechDevice.Auto, npuPrepared: true, detectsLanguage: true));
        // An explicit choice is always honoured.
        Assert.Equal(["NPU"], SpeechWorker.DevicesToTry(SpeechDevice.Npu, npuPrepared: false, detectsLanguage: true));
        Assert.Equal(["GPU"], SpeechWorker.DevicesToTry(SpeechDevice.Gpu, npuPrepared: true, detectsLanguage: false));
    }

    [Theory]
    [InlineData("auto", "no", "no")]   // detection is steered towards the Windows language
    [InlineData("auto", null, null)]   // Windows language Whisper/Settings doesn't offer: no steering
    [InlineData("en", "no", "en")]     // a chosen language wins
    public void HintLanguage(string setting, string? windows, string? expected) =>
        Assert.Equal(expected, SpeechPrompt.HintLanguage(setting, windows));

    [Theory]
    [InlineData("nb-NO", "no")]
    [InlineData("nn-NO", "no")]
    [InlineData("en-GB", "en")]
    [InlineData("ja-JP", null)]
    public void WindowsLanguageMapsToWhisperCodes(string culture, string? expected) =>
        Assert.Equal(expected, SpeechPrompt.WindowsLanguage(new System.Globalization.CultureInfo(culture)));

    [Fact]
    public void PromptIsAPrimerInTheLanguagePlusTheLastLine()
    {
        string prompt = SpeechPrompt.Build("no", "I dag skal vi gå gjennom budsjettet.");
        Assert.StartsWith("Dette er en transkripsjon av en samtale på norsk.", prompt);
        Assert.EndsWith("I dag skal vi gå gjennom budsjettet.", prompt);
        Assert.Equal("", SpeechPrompt.Build(null, ""));
    }

    [Fact]
    public void ContextIsCappedAtAWordBoundary()
    {
        string tail = SpeechPrompt.Tail(string.Join(' ', Enumerable.Repeat("ord", 200)), 50);
        Assert.True(tail.Length <= 50);
        Assert.StartsWith("ord", tail);
    }

    [Fact]
    public void NpuMarkerIsPerModel() =>
        Assert.Equal(Path.Combine(@"C:\cache", "npu-ready-whisper-small-int8-ov.txt"),
                     SpeechWorker.NpuMarker(@"C:\cache", @"C:\models\whisper-small-int8-ov\"));
}

public class SpeechAssetsTests
{
    private const string Root = "openvino_genai_windows_2026.4.1.0_x86_64/runtime/";

    [Theory]
    [InlineData(Root + "bin/intel64/Release/openvino_genai_c.dll", "openvino_genai_c.dll")]
    [InlineData(Root + "bin/intel64/Release/openvino_intel_npu_plugin.dll", "openvino_intel_npu_plugin.dll")]
    [InlineData(Root + "bin/intel64/Release/openvino_ir_frontend.dll", "openvino_ir_frontend.dll")]
    [InlineData(Root + "bin/intel64/Release/cache.json", "cache.json")]
    [InlineData(Root + "3rdparty/tbb/bin/tbb12.dll", "tbb12.dll")]
    [InlineData(Root + "bin/intel64/Release/openvino_onnx_frontend.dll", "openvino_onnx_frontend.dll")] // the speaker model is ONNX
    [InlineData(Root + "bin/intel64/Release/openvino_tensorflow_frontend.dll", null)] // other model importers aren't needed
    [InlineData(Root + "bin/intel64/Debug/openvino_genai_cd.dll", null)]          // debug build
    [InlineData(Root + "3rdparty/tbb/bin/tbb12_debug.dll", null)]
    [InlineData(Root + "3rdparty/tbb/bin/tbbmalloc_proxy.dll", null)]
    [InlineData(Root + "lib/intel64/Release/openvino.lib", null)]
    [InlineData(Root + "bin/intel64/Release/", null)]
    public void KeepsOnlyTheRuntimeFilesItNeeds(string entry, string? expected) =>
        Assert.Equal(expected, SpeechAssets.RuntimeEntryTarget(entry));

    [Fact]
    public void ModelFileListSkipsHousekeepingAndUnsafePaths()
    {
        const string json = """
            [
              {"type":"file","path":".gitattributes","size":1519},
              {"type":"file","path":"README.md","size":5147},
              {"type":"file","path":"config.json","size":1192},
              {"type":"file","path":"openvino_encoder_model.bin","size":345094560,"lfs":{"oid":"86edfce9","size":345094560}},
              {"type":"directory","path":"onnx","size":0},
              {"type":"file","path":"../evil.dll","size":1},
              {"type":"file","path":"sub/x.bin","size":1}
            ]
            """;
        using var doc = JsonDocument.Parse(json);
        var files = SpeechAssets.ParseModelFiles(doc.RootElement);
        Assert.Equal(["config.json", "openvino_encoder_model.bin"], files.Select(f => f.Path));
        Assert.Null(files[0].Sha256);
        Assert.Equal("86edfce9", files[1].Sha256);
    }

    [Fact]
    public void NothingIsInstalledInAnEmptyFolder()
    {
        var assets = new SpeechAssets(Path.Combine(Path.GetTempPath(), "ht-speech-" + Guid.NewGuid().ToString("N")));
        Assert.False(assets.IsRuntimeInstalled);
        Assert.False(assets.IsReady(SpeechModels.LargeV3Turbo));
        Assert.Equal(0, assets.SizeOnDisk());
    }

    [Fact]
    public void ModelCatalogIsPinned()
    {
        Assert.All(SpeechModels.All, m =>
        {
            Assert.Matches("^[0-9a-f]{40}$", m.Revision);
            Assert.StartsWith("OpenVINO/", m.Repo);
        });
        Assert.Same(SpeechModels.LargeV3Turbo, SpeechModels.Find("nonsense"));
    }
}

public class AudioRecordingTests
{
    private static float[] Fill(int count, float value) => Enumerable.Repeat(value, count).ToArray();

    [Fact]
    public void SourcesAreMixedOnOneTimeline()
    {
        var mixer = new AudioMixer();
        mixer.Add(0, Fill(100, 0.25f), start: 0);
        mixer.Add(1, Fill(50, 0.5f), start: 25);
        var all = mixer.TakeAll();
        Assert.Equal(100, all.Length);
        Assert.Equal(0.25f, all[10]);
        Assert.Equal(0.75f, all[30]);  // both
        Assert.Equal(0.25f, all[80]);
    }

    [Fact]
    public void QuietGapsInComputerSoundBecomeSilence()
    {
        var mixer = new AudioMixer();
        mixer.Add(1, Fill(10, 0.5f), start: 0);
        mixer.Add(1, Fill(10, 0.5f), start: 16_000); // a second later: nothing played in between
        var all = mixer.TakeAll();
        Assert.Equal(16_010, all.Length);
        Assert.Equal(0f, all[8_000]);
        Assert.Equal(0.5f, all[16_005]);
    }

    [Fact]
    public void SmallTimingJitterDoesNotLeaveGapsOrOverlaps()
    {
        var mixer = new AudioMixer();
        mixer.Add(0, Fill(160, 0.1f), start: 0);
        mixer.Add(0, Fill(160, 0.1f), start: 170);  // 10 samples late: treated as continuous
        mixer.Add(0, Fill(160, 0.1f), start: 310);  // 10 samples early: also continuous
        var all = mixer.TakeAll();
        Assert.Equal(480, all.Length);
        Assert.All(all, s => Assert.Equal(0.1f, s));
    }

    [Fact]
    public void TakeOnlyHandsOutWhatIsReady()
    {
        var mixer = new AudioMixer();
        mixer.Add(0, Fill(100, 0.1f), start: 0);
        Assert.Equal(60, mixer.Take(60).Length);
        mixer.Add(1, Fill(100, 0.2f), start: 0); // too late for the first 60 samples
        var rest = mixer.TakeAll();
        Assert.Equal(40, rest.Length);
        Assert.Equal(0.3f, rest[0], 5);
    }

    [Fact]
    public void SavesAPlayableM4a_AndDiscardDeletesTheTempFile()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ht-rec-" + Guid.NewGuid().ToString("N"));
        try
        {
            var tone = Enumerable.Range(0, 32_000).Select(i => (float)(0.3 * Math.Sin(2 * Math.PI * 440 * i / 16_000))).ToArray();

            var kept = new AudioRecorder(Path.Combine(dir, "temp", "a.wav"));
            kept.Add(0, tone, TimeSpan.Zero);
            string saved = kept.Save(Path.Combine(dir, "Transcript"));
            Assert.Equal(".m4a", Path.GetExtension(saved));
            Assert.True(new FileInfo(saved).Length > 1000);
            Assert.False(File.Exists(kept.TempPath));

            var dropped = new AudioRecorder(Path.Combine(dir, "temp", "b.wav"));
            dropped.Add(0, tone, TimeSpan.Zero);
            dropped.Discard();
            Assert.False(File.Exists(dropped.TempPath));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

public class LiveDraftTests
{
    private static SpeechChunk Chunk(int id, double start = 0) => new([0.1f], TimeSpan.FromSeconds(start), id);

    [Fact]
    public async Task FinishedSentencesGoBeforeDrafts()
    {
        var q = new TranscriptionQueue();
        q.AddDraft("Them", Chunk(1));
        q.AddFinal("Me", Chunk(4));
        var first = await q.NextAsync();
        Assert.False(first!.Value.IsDraft);
        Assert.True((await q.NextAsync())!.Value.IsDraft);
    }

    [Fact]
    public async Task OnlyTheNewestDraftPerSpeakerIsKept()
    {
        var q = new TranscriptionQueue();
        q.AddDraft("Me", Chunk(2, 1));
        q.AddDraft("Me", Chunk(2, 1) with { Samples = [0.1f, 0.2f] });
        var job = await q.NextAsync();
        Assert.Equal(2, job!.Value.Chunk.Samples.Length); // the newer one
        q.Complete();                                      // and the older one is gone
        Assert.Null(await NextOrNull(q));
    }

    [Fact]
    public async Task ADraftIsDroppedOnceItsSentenceIsFinished()
    {
        var q = new TranscriptionQueue();
        q.AddDraft("Me", Chunk(3));
        q.AddFinal("Me", Chunk(3));
        q.AddDraft("Me", Chunk(3)); // late draft for a finished chunk
        q.Complete();
        var only = await q.NextAsync();
        Assert.False(only!.Value.IsDraft);
        Assert.Null(await q.NextAsync());
    }

    [Fact]
    public async Task CompletingStillHandsOutQueuedSentences()
    {
        var q = new TranscriptionQueue();
        q.AddFinal(null, Chunk(1));
        q.AddFinal(null, Chunk(2));
        q.Complete();
        Assert.Equal(2, q.PendingFinals);
        Assert.Equal(1, (await q.NextAsync())!.Value.Chunk.Id);
        Assert.Equal(2, (await q.NextAsync())!.Value.Chunk.Id);
        Assert.Null(await q.NextAsync());
    }

    [Fact]
    public async Task WithTwoEnginesEachTakesOnlyItsOwnKind()
    {
        var q = new TranscriptionQueue();
        q.AddDraft("Me", Chunk(2));
        q.AddFinal("Them", Chunk(1));
        Assert.False((await q.NextAsync(TranscriptionQueue.Kinds.Finals))!.Value.IsDraft);
        Assert.True((await q.NextAsync(TranscriptionQueue.Kinds.Drafts))!.Value.IsDraft);
        var waiting = q.NextAsync(TranscriptionQueue.Kinds.Drafts);
        q.AddFinal("Me", Chunk(5));                       // not for the draft taker
        await Task.Delay(50);
        Assert.False(waiting.IsCompleted);
        q.Complete();
        Assert.Null(await waiting.WaitAsync(TimeSpan.FromSeconds(5)));                                  // drafts: done
        Assert.Equal(5, (await q.NextAsync(TranscriptionQueue.Kinds.Finals))!.Value.Chunk.Id);         // finals still handed out
        Assert.Null(await q.NextAsync(TranscriptionQueue.Kinds.Finals));
    }

    [Fact]
    public async Task NextWaitsForWork()
    {
        var q = new TranscriptionQueue();
        var next = q.NextAsync();
        await Task.Delay(50);
        Assert.False(next.IsCompleted);
        q.AddFinal("Me", Chunk(1));
        Assert.Equal(1, (await next.WaitAsync(TimeSpan.FromSeconds(5)))!.Value.Chunk.Id);
    }

    private static async Task<TranscriptionQueue.Job?> NextOrNull(TranscriptionQueue q) =>
        await q.NextAsync().WaitAsync(TimeSpan.FromSeconds(5));

    [Fact]
    public void ChunkerOffersDraftsWhileSomeoneTalks_WithTheIdOfTheComingChunk()
    {
        var chunker = new SpeechChunker();
        var drafts = new List<SpeechChunk>();
        var finals = new List<SpeechChunk>();
        chunker.DraftReady += drafts.Add;
        chunker.ChunkReady += finals.Add;
        var speech = Enumerable.Range(0, 16_000 * 5)
            .Select(i => i % 4960 < 4000 ? (float)(0.2 * Math.Sin(2 * Math.PI * 220 * i / 16_000)) : 0f).ToArray();
        chunker.Add(speech, TimeSpan.Zero);
        chunker.Add(new float[16_000], TimeSpan.FromSeconds(5));
        Assert.InRange(drafts.Count, 2, 4);                           // about every 1.5 s after the first second
        Assert.True(drafts[^1].Samples.Length > drafts[0].Samples.Length); // each draft has more speech
        var final = Assert.Single(finals);
        Assert.All(drafts, d => Assert.Equal(final.Id, d.Id));
    }

    [Theory]
    [InlineData("Dette er en transkripsjon av en samtale på norsk. Hei alle sammen.", "Hei alle sammen.")]
    [InlineData("Hei alle sammen, en samtale på norsk.", "Hei alle sammen")]   // just the tail copied
    [InlineData("dette er en TRANSKRIPSJON av en samtale på norsk", "")]
    [InlineData("Vi hadde en samtale i går.", "Vi hadde en samtale i går.")]  // real speech is untouched
    public void CopiedLeadInIsRemoved(string text, string expected) =>
        Assert.Equal(expected, SpeechPrompt.StripPrimer(text, "no"));
}

public class SpeakerRecognitionTests
{
    /// <summary>A unit vector near one of a few "voices" (fixed random directions), with some noise.</summary>
    private static float[] Voice(int voice, int sample, double noise = 0.35)
    {
        var dir = new Random(1000 + voice);
        var rng = new Random(voice * 7919 + sample);
        var v = Enumerable.Range(0, 64).Select(_ => (float)(dir.NextDouble() * 2 - 1 + (rng.NextDouble() * 2 - 1) * noise)).ToArray();
        return SpeakerEmbedder.Normalize(v);
    }

    [Fact]
    public void SameVoiceKeepsItsLabel_DifferentVoicesGetNewOnes()
    {
        var t = new SpeakerTracker(microphoneIsMe: false);
        Assert.Equal("Person 1", t.Assign(AudioSide.Computer, Voice(1, 0), 4));
        Assert.Equal("Person 2", t.Assign(AudioSide.Computer, Voice(2, 0), 4));
        Assert.Equal("Person 1", t.Assign(AudioSide.Computer, Voice(1, 1), 4));
        Assert.Equal("Person 2", t.Assign(AudioSide.Computer, Voice(2, 1), 4));
        Assert.Equal("Person 3", t.Assign(AudioSide.Computer, Voice(3, 0), 4));
    }

    [Fact]
    public void PredictingDoesNotChangeAnything()
    {
        var t = new SpeakerTracker(microphoneIsMe: false);
        Assert.Null(t.Predict(AudioSide.Computer, Voice(1, 0), 4));            // would be a new person
        Assert.Equal("Person 1", t.Assign(AudioSide.Computer, Voice(1, 0), 4)); // the numbering wasn't used up
        Assert.Equal("Person 1", t.Predict(AudioSide.Computer, Voice(1, 1), 4));
        Assert.Null(t.Predict(AudioSide.Computer, Voice(2, 0), 4));
        Assert.Equal("Person 2", t.Assign(AudioSide.Computer, Voice(2, 0), 4));
    }

    [Fact]
    public void TheFirstMicVoiceIsMe_WhenTheComputerIsTheOtherSide()
    {
        var t = new SpeakerTracker(microphoneIsMe: true);
        Assert.Equal("Me", t.Assign(AudioSide.Microphone, Voice(1, 0), 4));
        Assert.Equal("Person 1", t.Assign(AudioSide.Computer, Voice(2, 0), 4));
        Assert.Equal("Person 2", t.Assign(AudioSide.Microphone, Voice(3, 0), 4)); // someone else in the room
        Assert.Equal("Me", t.Assign(AudioSide.Microphone, Voice(1, 1), 4));
    }

    [Fact]
    public void ShortSentencesNeverStartANewPerson()
    {
        var t = new SpeakerTracker(microphoneIsMe: false);
        t.Assign(AudioSide.Computer, Voice(1, 0), 4);
        Assert.Equal("Person 1", t.Assign(AudioSide.Computer, Voice(2, 0), 1.0)); // too short to trust
        Assert.Equal("Person 1", t.Assign(AudioSide.Computer, [], 0.5));          // no fingerprint at all
        Assert.Equal("Person 2", t.Assign(AudioSide.Computer, Voice(2, 1), 4));   // long enough now
        Assert.Equal("Person 2", t.LastSpeaker(AudioSide.Computer));
    }

    [Fact]
    public void AVoiceFirstHeardTooBrieflyIsKeptWhenItSpeaksUp()
    {
        var t = new SpeakerTracker(microphoneIsMe: true);
        Assert.Equal("Me", t.Assign(AudioSide.Microphone, [], 0.6)); // "Ja." – no fingerprint
        Assert.Equal("Me", t.Assign(AudioSide.Microphone, Voice(1, 0), 4));
        Assert.Equal("Me", t.Assign(AudioSide.Microphone, Voice(1, 1), 4));
    }

    [Fact]
    public void RenamingChangesEveryLineAndTheFile()
    {
        var tr = new Transcript();
        tr.Add(new TranscriptSegment(TimeSpan.FromSeconds(1), "Person 1", "Hei.", AudioSide.Computer), out _);
        tr.Add(new TranscriptSegment(TimeSpan.FromSeconds(5), "Person 1", "Takk.", AudioSide.Computer), out _);
        tr.Rename("Person 1", "Kari");
        Assert.Equal("Kari", tr.DisplayName("Person 1"));
        string text = tr.ToText(DateTime.Now, "");
        Assert.Contains("[00:00:01] Kari: Hei.", text);
        Assert.Contains("[00:00:05] Kari: Takk.", text);
        tr.Rename("Person 1", "  ");
        Assert.Equal("Person 1", tr.DisplayName("Person 1"));
    }

    [Fact]
    public void FbankHasOneFrameEvery10Ms_AndPutsAToneInTheRightBand()
    {
        var tone = Enumerable.Range(0, 16_000).Select(i => (float)(0.3 * Math.Sin(2 * Math.PI * 1000 * i / 16_000))).ToArray();
        var features = Fbank.Compute(tone, out int frames, normalize: false); // normalising would flatten a steady tone
        Assert.Equal(1 + (16_000 - 400) / 160, frames);
        Assert.Equal(frames * Fbank.Bins, features.Length);
        // 1 kHz is ~1000 mel; band centres sit at mel(20)=31.75 plus (m+1) x 34.67 (80 bands up to mel(8000)=2840), so band 27.
        var row = features.AsSpan(frames / 2 * Fbank.Bins, Fbank.Bins).ToArray();
        int loudest = Array.IndexOf(row, row.Max());
        Assert.InRange(loudest, 26, 28);
        Assert.Equal(0, Fbank.Compute(new float[100], out int none).Length);
        Assert.Equal(0, none);
    }

    [Fact]
    public void FftMatchesTheDefinition()
    {
        var rng = new Random(3);
        var re = Enumerable.Range(0, 16).Select(_ => rng.NextDouble()).ToArray();
        var im = new double[16];
        var (r0, i0) = ((double[])re.Clone(), (double[])im.Clone());
        Fbank.Fft(re, im);
        for (int k = 0; k < 16; k++)
        {
            double sr = 0, si = 0;
            for (int n = 0; n < 16; n++)
            {
                sr += r0[n] * Math.Cos(-2 * Math.PI * k * n / 16);
                si += r0[n] * Math.Sin(-2 * Math.PI * k * n / 16);
            }
            Assert.Equal(sr, re[k], 9);
            Assert.Equal(si, im[k], 9);
        }
    }

    [Fact]
    public void ShortSpeechIsRepeatedToTheModelsMinimumLength()
    {
        var padded = SpeakerEmbedder.RepeatToLength([1f, 2f, 3f], 8);
        Assert.Equal([1f, 2f, 3f, 1f, 2f, 3f, 1f, 2f], padded);
        var longer = new float[10];
        Assert.Same(longer, SpeakerEmbedder.RepeatToLength(longer, 8));
    }

    [Fact]
    public void ZipDirectoryIsReadAndChecked()
    {
        using var buffer = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var w = new StreamWriter(zip.CreateEntry("a/readme.txt").Open())) w.Write("hello hello hello");
            using (var w = new StreamWriter(zip.CreateEntry("a/b/data.bin", System.IO.Compression.CompressionLevel.NoCompression).Open())) w.Write("123456789");
        }
        byte[] bytes = buffer.ToArray();
        // Find the central directory the way RemoteZip does: through the end record.
        int eocd = bytes.Length - 22;
        int cdSize = BitConverter.ToInt32(bytes, eocd + 12), cdOffset = BitConverter.ToInt32(bytes, eocd + 16);
        var entries = RemoteZip.ParseCentralDirectory(bytes.AsSpan(cdOffset, cdSize));
        Assert.Equal(["a/readme.txt", "a/b/data.bin"], entries.Keys);
        Assert.Equal(9, entries["a/b/data.bin"].Size);
        Assert.Equal(0u, entries["a/b/data.bin"].Method);
        Assert.Equal(0xCBF43926u, entries["a/b/data.bin"].Crc32);            // standard CRC-32 of "123456789"
        Assert.Equal(0xCBF43926u, RemoteZip.Crc32("123456789"u8));
    }
}
