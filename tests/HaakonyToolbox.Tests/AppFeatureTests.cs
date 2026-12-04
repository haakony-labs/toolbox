using System.Globalization;
using HaakonyToolbox.App;
using HaakonyToolbox.Clips;
using HaakonyToolbox.Recording;
using HaakonyToolbox.Transcription;

namespace HaakonyToolbox.Tests;

public class SnippetTests
{
    private static readonly CultureInfo Norwegian = new("nb-NO");
    private static readonly DateTime Now = new(2026, 12, 3, 14, 5, 0);

    [Fact]
    public void DateAndTimeUseTheRegionalFormat_OrTheGivenOne()
    {
        Assert.Equal("03.12.2026", SnippetText.Expand("{date}", Now, null, Norwegian).Text);
        Assert.Equal("14:05", SnippetText.Expand("{time}", Now, null, Norwegian).Text);
        Assert.Equal("2026-12-03 14.05", SnippetText.Expand("{date:yyyy-MM-dd} {time:HH.mm}", Now, null, Norwegian).Text);
        Assert.Equal("03.12.2026 14:05", SnippetText.Expand("{datetime}", Now, null, Norwegian).Text);
    }

    [Fact]
    public void ClipboardAndCursor()
    {
        var (text, back) = SnippetText.Expand("Hei {clipboard},\r\n\r\n{cursor}\r\nHilsen", Now, "Kari", Norwegian);
        Assert.Equal("Hei Kari,\r\n\r\n\r\nHilsen", text);
        Assert.Equal(1 + 6, back); // one line break (counts once) and "Hilsen"
    }

    [Fact]
    public void BracesAndUnknownNamesAreLeftReadable()
    {
        Assert.Equal("{name} and {x}", SnippetText.Expand("{{name}} and {x}", Now, null, Norwegian).Text);
        Assert.Equal("{}", SnippetText.Expand("{{}}", Now, null, Norwegian).Text);
        Assert.Equal(0, SnippetText.Expand("no cursor", Now, null, Norwegian).CursorBack);
        Assert.Equal("", SnippetText.Expand("{clipboard}", Now, null, Norwegian).Text); // nothing on the clipboard
    }

    [Fact]
    public void OnlyTheFirstCursorCounts() =>
        Assert.Equal(3, SnippetText.Expand("a{cursor}bc{cursor}d", Now, null, Norwegian).CursorBack);

    [Fact]
    public void StoreRoundTripsFoldersAndSnippets_AndStartsWithExamples()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ht-snip-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SnippetStore(Path.Combine(dir, "snippets.json"));
            Assert.Contains(store.Load().Folders, f => f.Name == "Examples"); // no file yet
            var root = new SnippetFolder
            {
                Snippets = [new Snippet { Name = "Hi", Text = "Hei {clipboard}" }],
                Folders = [new SnippetFolder { Name = "Work", Folders = [new SnippetFolder { Name = "Mail", Snippets = [new Snippet { Name = "Sign", Text = "Hilsen\nHåkon" }] }] }],
            };
            store.Save(root);
            var loaded = store.Load();
            Assert.Equal("Hei {clipboard}", loaded.Snippets[0].Text);
            var all = loaded.All().ToList();
            Assert.Equal(2, all.Count);
            Assert.Equal("Work / Mail", all[1].Path);
            Assert.Equal("Hilsen\nHåkon", all[1].Snippet.Text);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void FolderHelpersFindParents()
    {
        var mail = new SnippetFolder { Name = "Mail" };
        var sign = new Snippet { Name = "Sign" };
        mail.Snippets.Add(sign);
        var work = new SnippetFolder { Name = "Work", Folders = [mail] };
        var root = new SnippetFolder { Folders = [work] };
        Assert.Same(mail, root.FolderOf(sign));
        Assert.Same(work, root.ParentOf(mail));
        Assert.True(work.Contains(mail));
        Assert.False(mail.Contains(work)); // so a folder can't be dropped into its own child
    }
}

public class PopupRowTests
{
    private static List<ClipEntry> Entries(params string[] texts) => texts.Select(t => (ClipEntry)new TextEntry(t)).ToList();

    private static SnippetFolder Snippets()
    {
        var work = new SnippetFolder { Name = "Work", Snippets = [new Snippet { Name = "Sign-off", Text = "Hilsen Håkon" }] };
        return new SnippetFolder { Folders = [work], Snippets = [new Snippet { Name = "Date", Text = "{date}" }] };
    }

    [Fact]
    public void HistoryThenAClosedSnippetsBar()
    {
        var rows = PopupRows.Build(Entries("one", "two"), Snippets(), false, new HashSet<SnippetFolder>(), "");
        Assert.Collection(rows,
            r => Assert.Equal(1, ((EntryRow)r).Number),
            r => Assert.Equal(2, ((EntryRow)r).Number),
            r => Assert.Equal(new SnippetsHeaderRow(false, 2), r));
    }

    [Fact]
    public void OpeningShowsFoldersAndTheirContentWhenOpen()
    {
        var snippets = Snippets();
        var closed = PopupRows.Build(Entries("one"), snippets, true, new HashSet<SnippetFolder>(), "");
        Assert.Contains(closed, r => r is FolderRow { Expanded: false });
        Assert.DoesNotContain(closed, r => r is SnippetRow { Snippet.Name: "Sign-off" });
        Assert.Contains(closed, r => r is SnippetRow { Snippet.Name: "Date" });

        var open = PopupRows.Build(Entries("one"), snippets, true, new HashSet<SnippetFolder> { snippets.Folders[0] }, "");
        Assert.Contains(open, r => r is SnippetRow { Snippet.Name: "Sign-off", Depth: 1 });
    }

    [Fact]
    public void SearchingFiltersBothAndShowsSnippetsFlatWithTheirFolder()
    {
        var rows = PopupRows.Build(Entries("hilsen fra kari", "nothing"), Snippets(), false, new HashSet<SnippetFolder>(), "hilsen");
        Assert.Equal(3, rows.Count);
        Assert.Null(((EntryRow)rows[0]).Number); // no digit shortcuts while searching
        Assert.Equal(new SnippetsHeaderRow(true, 1), rows[1]);
        Assert.Equal("Work", ((SnippetRow)rows[2]).Path);
    }

    [Fact]
    public void EmptyAndNoMatchMessages()
    {
        Assert.IsType<MessageRow>(PopupRows.Build([], new SnippetFolder(), false, new HashSet<SnippetFolder>(), "")[0]);
        var rows = PopupRows.Build(Entries("abc"), new SnippetFolder(), false, new HashSet<SnippetFolder>(), "zzz");
        Assert.Equal(new MessageRow(PopupRows.NoMatches), Assert.Single(rows));
    }

    [Fact]
    public void TheTenthEntryIsZeroAndLaterOnesHaveNoDigit()
    {
        var rows = PopupRows.Build(Entries(Enumerable.Range(1, 12).Select(i => "e" + i).ToArray()), new SnippetFolder(), false, new HashSet<SnippetFolder>(), "");
        Assert.Equal(0, ((EntryRow)rows[9]).Number);
        Assert.Null(((EntryRow)rows[10]).Number);
    }
}

public class LibraryTests
{
    [Fact]
    public void TranscriptFilesAreRead()
    {
        const string text = "Transcript 2026-12-02 11:28\nModel: Whisper Large v3 Turbo on the GPU\n\n" +
                            "[00:00:02] Person 1: I dag skal vi gå gjennom budsjettet.\n[00:00:08] Me: Ja.\n[00:01:15] Person 1: Takk.\n";
        var info = TranscriptLibrary.Parse(@"C:\nowhere\Transcript 2026-12-02 11.28.17.txt", text);
        Assert.Equal(new DateTime(2026, 12, 2, 11, 28, 0), info.Started);
        Assert.Equal(TimeSpan.FromSeconds(75), info.Length);
        Assert.Equal(["Person 1", "Me"], info.Speakers);
        Assert.Equal(3, info.Lines);
        Assert.Equal("I dag skal vi gå gjennom budsjettet.", info.FirstLine);
        Assert.Null(info.AudioPath);
        Assert.True(TranscriptLibrary.Matches(info, "BUDSJETTET takk"));
        Assert.False(TranscriptLibrary.Matches(info, "budsjettet kontoret"));
    }

    [Fact]
    public void ScanFindsTranscriptsAndTheirAudio_NewestFirst()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ht-lib-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "Transcript a.txt"), "Transcript 2026-12-01 09:00\n\n[00:00:01] Hei.\n");
            File.WriteAllText(Path.Combine(dir, "Transcript b.txt"), "Transcript 2026-12-02 09:00\n\n[00:00:01] Hallo.\n");
            File.WriteAllBytes(Path.Combine(dir, "Transcript b.m4a"), [1, 2, 3]);
            File.WriteAllText(Path.Combine(dir, "notes.txt"), "not a transcript");
            var all = TranscriptLibrary.Scan(dir);
            Assert.Equal(2, all.Count);
            Assert.EndsWith("Transcript b.txt", all[0].Path);
            Assert.EndsWith("Transcript b.m4a", all[0].AudioPath);
            Assert.Empty(all[0].Speakers); // unlabelled lines
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("a.png", "Screenshot")]
    [InlineData("a.JPG", "Screenshot")]
    [InlineData("a.mp4", "Recording")]
    [InlineData("a.gif", "Gif")]
    [InlineData("a.txt", null)]
    public void CaptureKinds(string file, string? expected) => Assert.Equal(expected, CaptureLibrary.KindOf(file)?.ToString());
}

public class GifTests
{
    private static uint[] Frame(int w, int h, Func<int, int, uint> color)
    {
        var pixels = new uint[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++) pixels[y * w + x] = color(x, y);
        return pixels;
    }

    /// <summary>Decodes with Windows' own GIF decoder: frame count and pixel colours per frame.</summary>
    private static List<Color[,]> Decode(byte[] gif)
    {
        using var image = Image.FromStream(new MemoryStream(gif));
        var dimension = new System.Drawing.Imaging.FrameDimension(image.FrameDimensionsList[0]);
        int count = image.GetFrameCount(dimension);
        var frames = new List<Color[,]>();
        for (int i = 0; i < count; i++)
        {
            image.SelectActiveFrame(dimension, i);
            using var bmp = new Bitmap(image);
            var pixels = new Color[bmp.Width, bmp.Height];
            for (int y = 0; y < bmp.Height; y++)
                for (int x = 0; x < bmp.Width; x++) pixels[x, y] = bmp.GetPixel(x, y);
            frames.Add(pixels);
        }
        return frames;
    }

    [Fact]
    public void FramesComeBackWithExactColours_AndUnchangedFramesAreMerged()
    {
        using var stream = new MemoryStream();
        using (var gif = new GifEncoder(stream, 40, 30))
        {
            gif.AddFrame(Frame(40, 30, (x, y) => x < 20 ? 0xFF0000u : 0x0000FFu), 10);
            gif.AddFrame(Frame(40, 30, (x, y) => x < 20 ? 0xFF0000u : 0x0000FFu), 10); // same: merged
            gif.AddFrame(Frame(40, 30, (x, y) => x < 20 ? 0xFF0000u : y < 15 ? 0x00FF00u : 0x0000FFu), 10);
        }
        var frames = Decode(stream.ToArray());
        Assert.Equal(2, frames.Count);
        Assert.Equal(Color.FromArgb(255, 0, 0).ToArgb(), frames[0][5, 5].ToArgb());
        Assert.Equal(Color.FromArgb(0, 0, 255).ToArgb(), frames[0][30, 20].ToArgb());
        Assert.Equal(Color.FromArgb(0, 255, 0).ToArgb(), frames[1][30, 5].ToArgb());   // the changed part
        Assert.Equal(Color.FromArgb(255, 0, 0).ToArgb(), frames[1][5, 5].ToArgb());    // kept from the frame below
        Assert.Equal(Color.FromArgb(0, 0, 255).ToArgb(), frames[1][30, 25].ToArgb());
    }

    [Fact]
    public void ManyColoursAreReducedButStayClose()
    {
        using var stream = new MemoryStream();
        using (var gif = new GifEncoder(stream, 64, 64))
            gif.AddFrame(Frame(64, 64, (x, y) => (uint)((x * 4) << 16 | (y * 4) << 8 | ((x + y) * 2))), 10); // 4096 colours
        var frame = Decode(stream.ToArray())[0];
        var c = frame[32, 16];
        Assert.InRange(c.R, 128 - 20, 128 + 20);
        Assert.InRange(c.G, 64 - 20, 64 + 20);
    }

    [Fact]
    public void LongRunsAndManyCodesDecode()
    {
        // Big enough to fill the LZW table several times over (exercises the reset).
        var rng = new Random(5);
        var palette = Enumerable.Range(0, 200).Select(_ => (uint)rng.Next(0x1000000)).ToArray();
        var pixels = Frame(300, 200, (x, y) => palette[(x * 7 + y * 13 + rng.Next(3)) % palette.Length]);
        using var stream = new MemoryStream();
        using (var gif = new GifEncoder(stream, 300, 200)) gif.AddFrame(pixels, 10);
        var frame = Decode(stream.ToArray())[0];
        for (int i = 0; i < 2000; i++)
        {
            int x = rng.Next(300), y = rng.Next(200);
            Assert.Equal(pixels[y * 300 + x] | 0xFF000000, (uint)frame[x, y].ToArgb());
        }
    }

    [Fact]
    public void ChangedBoundsFindsTheSmallestRectangle()
    {
        var a = new uint[10 * 10];
        var b = (uint[])a.Clone();
        Assert.True(GifEncoder.ChangedBounds(a, b, 10, 10).IsEmpty);
        b[3 * 10 + 2] = 1;
        b[6 * 10 + 7] = 1;
        Assert.Equal(Rectangle.FromLTRB(2, 3, 8, 7), GifEncoder.ChangedBounds(a, b, 10, 10));
    }

    [Fact]
    public void GifSizeKeepsTheShape()
    {
        Assert.Equal(new Size(800, 450), GifMaker.Scaled(new Size(1920, 1080), 800));
        Assert.Equal(new Size(640, 480), GifMaker.Scaled(new Size(640, 480), 800));
    }
}

public class RecordingTests
{
    [Fact]
    public void VideoSizeIsMadeEven() =>
        Assert.Equal(new Rectangle(10, 20, 640, 480), ScreenRecorder.EvenSize(new Rectangle(10, 20, 641, 481)));

    [Theory]
    [InlineData(1920, 1080, 30, 4_976_640)]
    [InlineData(200, 100, 15, 1_000_000)]     // small: the minimum
    [InlineData(3840, 2160, 60, 16_000_000)]  // 4K60: the maximum
    public void BitrateScalesWithSizeAndFrameRate(int w, int h, int fps, uint expected) =>
        Assert.Equal(expected, ScreenRecorder.Bitrate(new Size(w, h), fps));

    [Fact]
    public void ResamplerCanMake48kHzForRecordings()
    {
        var resampler = new Resampler(44_100, ScreenRecorder.AudioRate);
        int total = 0;
        var input = new float[44_100];
        for (int i = 0; i < input.Length; i += 441) total += resampler.Process(input.AsSpan(i, 441)).Length;
        Assert.InRange(total, 48_000 - 64, 48_000 + 2);
    }
}
