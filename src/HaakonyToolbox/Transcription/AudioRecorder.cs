using NAudio.MediaFoundation;
using NAudio.Wave;

namespace HaakonyToolbox.Transcription;

/// <summary>
/// Mixes several mono sources (same rate) onto one timeline. Sources deliver at different moments, and
/// computer audio delivers nothing at all while nothing plays, so each block is placed by its
/// timestamp; small timing jitter between consecutive blocks of one source is ignored so
/// continuous audio stays gap- and click-free.
/// </summary>
internal sealed class AudioMixer
{
    private readonly int _jitterSamples; // 50 ms

    public AudioMixer(int rate = Resampler.TargetRate) => _jitterSamples = rate / 20;

    private readonly List<float> _pending = [];
    private readonly Dictionary<int, long> _expected = [];
    private long _taken;    // samples already handed out
    private long _latestEnd;

    public long LatestEnd => _latestEnd;

    public void Add(int source, ReadOnlySpan<float> samples, long start)
    {
        if (_expected.TryGetValue(source, out long expected) && Math.Abs(start - expected) <= _jitterSamples)
            start = expected;
        _expected[source] = start + samples.Length;
        _latestEnd = Math.Max(_latestEnd, start + samples.Length);

        if (start < _taken) // arrived too late for its spot: keep only what's still open
        {
            int skip = (int)Math.Min(samples.Length, _taken - start);
            samples = samples[skip..];
            start = _taken;
        }
        int offset = (int)(start - _taken);
        int needed = offset + samples.Length;
        while (_pending.Count < needed) _pending.Add(0f);
        for (int i = 0; i < samples.Length; i++) _pending[offset + i] += samples[i];
    }

    /// <summary>Hands out the mixed timeline up to <paramref name="upTo"/> (silence where nothing played).</summary>
    public float[] Take(long upTo)
    {
        int count = (int)Math.Max(0, upTo - _taken);
        if (count == 0) return [];
        var result = new float[count];
        int fromPending = Math.Min(count, _pending.Count);
        _pending.CopyTo(0, result, 0, fromPending);
        _pending.RemoveRange(0, fromPending);
        _taken += count;
        return result;
    }

    public float[] TakeAll() => Take(Math.Max(_latestEnd, _taken + _pending.Count));
}

/// <summary>
/// Records a session's audio (microphone and computer sound mixed) to a temporary WAV file, so the
/// choice to keep it can be made at any time, and at the end either saves it as .m4a or deletes it.
/// </summary>
internal sealed class AudioRecorder : IDisposable
{
    private const int Rate = Resampler.TargetRate;
    private static readonly long FlushDelay = Rate * 2; // wait for late blocks before writing

    private readonly object _lock = new();
    private readonly AudioMixer _mixer = new();
    private WaveFileWriter? _writer;

    public AudioRecorder(string tempPath)
    {
        TempPath = tempPath;
        Directory.CreateDirectory(Path.GetDirectoryName(tempPath)!);
        _writer = new WaveFileWriter(tempPath, new WaveFormat(Rate, 16, 1));
    }

    public string TempPath { get; }

    public static string TempFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Haakony Toolbox", "Recordings");

    /// <summary>Called from capture threads.</summary>
    public void Add(int source, float[] samples, TimeSpan start)
    {
        lock (_lock)
        {
            if (_writer == null) return;
            _mixer.Add(source, samples, (long)Math.Round(start.TotalSeconds * Rate));
            Write(_mixer.Take(_mixer.LatestEnd - FlushDelay));
        }
    }

    /// <summary>Writes what's left and closes the temporary file.</summary>
    public void Finish()
    {
        lock (_lock)
        {
            if (_writer == null) return;
            Write(_mixer.TakeAll());
            _writer.Dispose();
            _writer = null;
        }
    }

    private void Write(float[] samples)
    {
        if (samples.Length == 0) return;
        var bytes = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            short s = (short)Math.Round(Math.Clamp(samples[i], -1f, 1f) * short.MaxValue);
            bytes[2 * i] = (byte)s;
            bytes[2 * i + 1] = (byte)(s >> 8);
        }
        _writer!.Write(bytes, 0, bytes.Length);
    }

    /// <summary>Saves the finished recording as AAC (.m4a) at <paramref name="basePath"/> + extension,
    /// or as .wav if Windows' AAC encoder isn't available. Returns the saved file.</summary>
    public string Save(string basePath)
    {
        Finish();
        string m4a = basePath + ".m4a";
        try
        {
            MediaFoundationApi.Startup();
            using (var reader = new WaveFileReader(TempPath))
                MediaFoundationEncoder.EncodeToAac(reader, m4a, 32_000);
            File.Delete(TempPath);
            return m4a;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException)
        {
            // e.g. Windows N without the Media Feature Pack: keep the uncompressed file instead
            if (File.Exists(m4a)) File.Delete(m4a);
            string wav = basePath + ".wav";
            File.Move(TempPath, wav, overwrite: true);
            return wav;
        }
    }

    public void Discard()
    {
        Finish();
        try
        {
            File.Delete(TempPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose() => Finish();
}
