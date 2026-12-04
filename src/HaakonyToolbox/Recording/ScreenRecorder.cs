using System.Diagnostics;
using System.Runtime.InteropServices;
using HaakonyToolbox.Transcription;

namespace HaakonyToolbox.Recording;

internal sealed record RecordingOptions(int Fps, bool Cursor, bool Microphone, string? MicrophoneId, bool ComputerSound)
{
    public static readonly int[] FrameRates = [15, 30, 60];
}

/// <summary>
/// Records part of the screen to an MP4: H.264 video (hardware-encoded when the PC can) and, when asked, AAC
/// sound from the microphone and/or the computer, mixed. Frames are grabbed on their own thread at a steady
/// rate; video and sound share one clock, so they stay in sync.
/// </summary>
internal sealed unsafe partial class ScreenRecorder : IDisposable
{
    public const int AudioRate = 48_000;
    private const long Ticks = 10_000_000; // Media Foundation time unit: 100 ns

    private readonly Rectangle _area;
    private readonly RecordingOptions _options;
    private readonly Stopwatch _clock = new();
    private readonly object _writerLock = new();
    private readonly AudioMixer _mixer = new(AudioRate);
    private readonly List<AudioSource> _sources = [];
    private readonly ManualResetEventSlim _stop = new();
    private nint _writer;
    private uint _videoStream;
    private uint _audioStream = uint.MaxValue;
    private long _audioWritten; // samples
    private Thread? _thread;
    private Exception? _failure;

    public ScreenRecorder(Rectangle area, string path, RecordingOptions options)
    {
        _area = EvenSize(area);
        _options = options;
        FilePath = path;
    }

    public string FilePath { get; }
    public Rectangle Area => _area;
    public TimeSpan Elapsed => _clock.Elapsed;

    /// <summary>H.264 needs even dimensions; a pixel is trimmed off an odd edge.</summary>
    public static Rectangle EvenSize(Rectangle r) => new(r.X, r.Y, Math.Max(2, r.Width & ~1), Math.Max(2, r.Height & ~1));

    /// <summary>Screen content compresses well: about 0.08 bits per pixel per frame, within 1–16 Mbit/s.</summary>
    public static uint Bitrate(Size size, int fps) => (uint)Math.Clamp(size.Width * (long)size.Height * fps * 8 / 100, 1_000_000, 16_000_000);

    public void Start()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        Mf.Startup();
        OpenWriter();
        try
        {
            // Sound is optional: a missing device mustn't stop the video.
            if (_options.Microphone) TryAddSource(() => AudioSource.Microphone(_options.MicrophoneId, _clock, AudioRate));
            if (_options.ComputerSound) TryAddSource(() => AudioSource.ComputerAudio(_clock, AudioRate));
            if (_sources.Count > 0) AddAudioStream();
            Mf.BeginWriting(_writer);
        }
        catch
        {
            Mf.Release(_writer);
            _writer = 0;
            throw;
        }

        _clock.Start();
        foreach (var source in _sources) source.Start();
        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "Screen recording", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>Problems that don't stop the recording (a sound device that couldn't be opened…).</summary>
    public List<string> Warnings { get; } = [];

    private void TryAddSource(Func<AudioSource> open)
    {
        try
        {
            var source = open();
            int index = _sources.Count;
            source.SamplesAvailable += (samples, start) => OnAudio(index, samples, start);
            _sources.Add(source);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or COMException)
        {
            Warnings.Add("Recording without that sound: " + ex.Message);
        }
    }

    private void OpenWriter()
    {
        nint attributes = Mf.CreateAttributes();
        try
        {
            Mf.SetUInt32(attributes, Mf.READWRITE_ENABLE_HARDWARE_TRANSFORMS, 1);
            Mf.SetUInt32(attributes, Mf.SINK_WRITER_DISABLE_THROTTLING, 1);
            _writer = Mf.CreateSinkWriter(FilePath, attributes);
        }
        finally
        {
            Mf.Release(attributes);
        }

        nint output = Mf.CreateMediaType(), input = Mf.CreateMediaType();
        try
        {
            foreach (var type in new[] { output, input })
            {
                Mf.SetGuid(type, Mf.MT_MAJOR_TYPE, Mf.MediaType_Video);
                Mf.SetUInt32(type, Mf.MT_INTERLACE_MODE, Mf.VideoInterlace_Progressive);
                Mf.SetSize(type, Mf.MT_FRAME_SIZE, (uint)_area.Width, (uint)_area.Height);
                Mf.SetSize(type, Mf.MT_FRAME_RATE, (uint)_options.Fps, 1);
                Mf.SetSize(type, Mf.MT_PIXEL_ASPECT_RATIO, 1, 1);
            }
            Mf.SetGuid(output, Mf.MT_SUBTYPE, Mf.VideoFormat_H264);
            Mf.SetUInt32(output, Mf.MT_AVG_BITRATE, Bitrate(_area.Size, _options.Fps));
            Mf.SetGuid(input, Mf.MT_SUBTYPE, Mf.VideoFormat_RGB32);
            Mf.SetUInt32(input, Mf.MT_DEFAULT_STRIDE, (uint)(_area.Width * 4)); // frames are top-down
            _videoStream = Mf.AddStream(_writer, output);
            Mf.SetInputMediaType(_writer, _videoStream, input);
        }
        finally
        {
            Mf.Release(output);
            Mf.Release(input);
        }
    }

    private void AddAudioStream()
    {
        nint output = Mf.CreateMediaType(), input = Mf.CreateMediaType();
        try
        {
            foreach (var type in new[] { output, input })
            {
                Mf.SetGuid(type, Mf.MT_MAJOR_TYPE, Mf.MediaType_Audio);
                Mf.SetUInt32(type, Mf.MT_AUDIO_BITS_PER_SAMPLE, 16);
                Mf.SetUInt32(type, Mf.MT_AUDIO_SAMPLES_PER_SECOND, AudioRate);
                Mf.SetUInt32(type, Mf.MT_AUDIO_NUM_CHANNELS, 1);
            }
            Mf.SetGuid(output, Mf.MT_SUBTYPE, Mf.AudioFormat_AAC);
            Mf.SetUInt32(output, Mf.MT_AUDIO_AVG_BYTES_PER_SECOND, 16_000); // 128 kbit/s
            Mf.SetUInt32(output, Mf.MT_AAC_PAYLOAD_TYPE, 0);
            Mf.SetUInt32(output, Mf.MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, 0x29);
            Mf.SetGuid(input, Mf.MT_SUBTYPE, Mf.AudioFormat_PCM);
            Mf.SetUInt32(input, Mf.MT_AUDIO_BLOCK_ALIGNMENT, 2);
            Mf.SetUInt32(input, Mf.MT_AUDIO_AVG_BYTES_PER_SECOND, AudioRate * 2);
            _audioStream = Mf.AddStream(_writer, output);
            Mf.SetInputMediaType(_writer, _audioStream, input);
        }
        finally
        {
            Mf.Release(output);
            Mf.Release(input);
        }
    }

    // ---- video ----

    private void CaptureLoop()
    {
        timeBeginPeriod(1); // 1 ms sleeps, for an even frame rate
        try
        {
            using var grabber = new ScreenGrabber(_area, _options.Cursor);
            long frameTicks = Ticks / _options.Fps;
            long frame = 0;
            while (!_stop.IsSet)
            {
                long due = frame * frameTicks;
                long now = _clock.Elapsed.Ticks;
                if (now < due)
                {
                    _stop.Wait(TimeSpan.FromTicks(Math.Max(10_000, due - now)));
                    continue;
                }
                byte* pixels = grabber.Grab();
                WriteVideoFrame(pixels, now, frameTicks);
                // If grabbing fell behind, skip the missed slots instead of rushing to catch up.
                frame = Math.Max(frame + 1, _clock.Elapsed.Ticks / frameTicks);
            }
        }
        catch (Exception ex) when (ex is COMException or ExternalException or OutOfMemoryException)
        {
            _failure = ex;
        }
        finally
        {
            timeEndPeriod(1);
        }
    }

    private void WriteVideoFrame(byte* pixels, long time, long duration)
    {
        int length = _area.Width * _area.Height * 4;
        nint buffer = Mf.CreateBuffer(length), sample = 0;
        try
        {
            byte* data = Mf.Lock(buffer, out _);
            Buffer.MemoryCopy(pixels, data, length, length);
            Mf.Unlock(buffer);
            Mf.SetCurrentLength(buffer, length);
            sample = Mf.CreateSample();
            Mf.AddBuffer(sample, buffer);
            Mf.SetSampleTime(sample, time);
            Mf.SetSampleDuration(sample, duration);
            lock (_writerLock)
                if (_writer != 0) Mf.WriteSample(_writer, _videoStream, sample);
        }
        finally
        {
            Mf.Release(sample);
            Mf.Release(buffer);
        }
    }

    // ---- sound ----

    private void OnAudio(int source, float[] samples, TimeSpan start)
    {
        float[] ready;
        lock (_mixer)
        {
            _mixer.Add(source, samples, (long)Math.Round(start.TotalSeconds * AudioRate));
            ready = _mixer.Take(_mixer.LatestEnd - AudioRate / 4); // wait 250 ms for late blocks from the other source
        }
        WriteAudio(ready);
    }

    private void WriteAudio(float[] samples)
    {
        if (samples.Length == 0 || _audioStream == uint.MaxValue) return;
        int length = samples.Length * 2;
        nint buffer = Mf.CreateBuffer(length), sample = 0;
        try
        {
            short* data = (short*)Mf.Lock(buffer, out _);
            for (int i = 0; i < samples.Length; i++) data[i] = (short)Math.Round(Math.Clamp(samples[i], -1f, 1f) * short.MaxValue);
            Mf.Unlock(buffer);
            Mf.SetCurrentLength(buffer, length);
            sample = Mf.CreateSample();
            Mf.AddBuffer(sample, buffer);
            lock (_writerLock)
            {
                if (_writer == 0) return;
                Mf.SetSampleTime(sample, _audioWritten * Ticks / AudioRate);
                Mf.SetSampleDuration(sample, samples.Length * Ticks / AudioRate);
                _audioWritten += samples.Length;
                Mf.WriteSample(_writer, _audioStream, sample);
            }
        }
        catch (COMException)
        {
            // a sound hiccup mustn't end the recording
        }
        finally
        {
            Mf.Release(sample);
            Mf.Release(buffer);
        }
    }

    /// <summary>Stops, writes what's left and closes the file. Returns its path.</summary>
    public string Stop()
    {
        _stop.Set();
        _thread?.Join();
        foreach (var source in _sources) source.Stop();
        float[] rest;
        lock (_mixer) rest = _mixer.TakeAll();
        WriteAudio(rest);
        _clock.Stop();
        lock (_writerLock)
        {
            if (_writer != 0)
            {
                try
                {
                    Mf.FinalizeWriter(_writer);
                }
                finally
                {
                    Mf.Release(_writer);
                    _writer = 0;
                }
            }
        }
        if (_failure != null) throw new IOException("The recording stopped early: " + _failure.Message, _failure);
        return FilePath;
    }

    public void Dispose()
    {
        if (_writer != 0)
        {
            try
            {
                Stop();
            }
            catch (Exception ex) when (ex is IOException or COMException)
            {
            }
        }
        foreach (var source in _sources) source.Dispose();
        _stop.Dispose();
    }

    [LibraryImport("winmm.dll")] private static partial uint timeBeginPeriod(uint period);
    [LibraryImport("winmm.dll")] private static partial uint timeEndPeriod(uint period);
}

/// <summary>Copies a screen area (and the mouse pointer) into a reusable top-down 32-bit bitmap.</summary>
internal sealed unsafe partial class ScreenGrabber : IDisposable
{
    private readonly Rectangle _area;
    private readonly bool _cursor;
    private readonly nint _screenDc;
    private readonly nint _memDc;
    private readonly nint _bitmap;
    private readonly nint _oldBitmap;
    private readonly byte* _bits;

    public ScreenGrabber(Rectangle area, bool cursor)
    {
        _area = area;
        _cursor = cursor;
        _screenDc = GetDC(0);
        _memDc = CreateCompatibleDC(_screenDc);
        var info = new BITMAPINFOHEADER
        {
            biSize = sizeof(BITMAPINFOHEADER),
            biWidth = area.Width,
            biHeight = -area.Height, // negative: top-down rows
            biPlanes = 1,
            biBitCount = 32,
        };
        void* bits;
        _bitmap = CreateDIBSection(_screenDc, &info, 0, &bits, 0, 0);
        if (_bitmap == 0) throw new ExternalException("Couldn't make a bitmap for recording.");
        _bits = (byte*)bits;
        _oldBitmap = SelectObject(_memDc, _bitmap);
    }

    public byte* Grab()
    {
        const uint SRCCOPY = 0x00CC0020, CAPTUREBLT = 0x40000000; // CAPTUREBLT includes layered windows (menus, tooltips)
        BitBlt(_memDc, 0, 0, _area.Width, _area.Height, _screenDc, _area.X, _area.Y, SRCCOPY | CAPTUREBLT);
        if (_cursor) DrawCursor();
        return _bits;
    }

    private void DrawCursor()
    {
        var info = new CURSORINFO { cbSize = sizeof(CURSORINFO) };
        if (!GetCursorInfo(&info) || (info.flags & 1) == 0 || info.hCursor == 0) return; // CURSOR_SHOWING
        ICONINFO icon;
        if (!GetIconInfo(info.hCursor, &icon)) return;
        int x = info.ptScreenPos.X - icon.xHotspot - _area.X;
        int y = info.ptScreenPos.Y - icon.yHotspot - _area.Y;
        if (icon.hbmMask != 0) DeleteObject(icon.hbmMask);
        if (icon.hbmColor != 0) DeleteObject(icon.hbmColor);
        DrawIconEx(_memDc, x, y, info.hCursor, 0, 0, 0, 0, 0x0003); // DI_NORMAL
    }

    public void Dispose()
    {
        SelectObject(_memDc, _oldBitmap);
        DeleteObject(_bitmap);
        DeleteDC(_memDc);
        ReleaseDC(0, _screenDc);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize, flags;
        public nint hCursor;
        public Point ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public int fIcon, xHotspot, yHotspot;
        public nint hbmMask, hbmColor;
    }

    [LibraryImport("user32.dll")] private static partial nint GetDC(nint hwnd);
    [LibraryImport("user32.dll")] private static partial int ReleaseDC(nint hwnd, nint dc);
    [LibraryImport("gdi32.dll")] private static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport("gdi32.dll")] private static partial nint CreateDIBSection(nint dc, BITMAPINFOHEADER* info, uint usage, void** bits, nint section, uint offset);
    [LibraryImport("gdi32.dll")] private static partial nint SelectObject(nint dc, nint obj);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteObject(nint obj);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteDC(nint dc);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool BitBlt(nint dest, int x, int y, int w, int h, nint src, int sx, int sy, uint rop);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetCursorInfo(CURSORINFO* info);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetIconInfo(nint icon, ICONINFO* info);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DrawIconEx(nint dc, int x, int y, nint icon, int w, int h, uint step, nint brush, uint flags);
}
