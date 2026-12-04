using System.Runtime.InteropServices;

namespace HaakonyToolbox.Recording;

internal sealed record GifOptions(int Fps, int MaxWidth, TimeSpan MaxLength)
{
    public static readonly GifOptions Default = new(10, 800, TimeSpan.FromSeconds(60));
}

/// <summary>Turns a recording into an animated GIF: reads its frames back with Media Foundation, keeps
/// <see cref="GifOptions.Fps"/> of them per second, scales them down and encodes them with <see cref="GifEncoder"/>.</summary>
internal static unsafe class GifMaker
{
    private static readonly Guid PD_DURATION = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");

    public static void FromVideo(string videoPath, string gifPath, GifOptions options, IProgress<double>? progress = null)
    {
        Mf.Startup();
        nint attributes = Mf.CreateAttributes(), reader = 0, type = 0;
        string temp = gifPath + ".partial";
        try
        {
            Mf.SetUInt32(attributes, Mf.SOURCE_READER_ENABLE_VIDEO_PROCESSING, 1); // lets the reader hand out RGB32
            reader = Mf.CreateSourceReader(videoPath, attributes);
            Mf.SetStreamSelection(reader, Mf.SOURCE_READER_ALL_STREAMS, false);
            Mf.SetStreamSelection(reader, Mf.SOURCE_READER_FIRST_VIDEO_STREAM, true);

            nint wanted = Mf.CreateMediaType();
            try
            {
                Mf.SetGuid(wanted, Mf.MT_MAJOR_TYPE, Mf.MediaType_Video);
                Mf.SetGuid(wanted, Mf.MT_SUBTYPE, Mf.VideoFormat_RGB32);
                Mf.SetCurrentMediaType(reader, Mf.SOURCE_READER_FIRST_VIDEO_STREAM, wanted);
            }
            finally
            {
                Mf.Release(wanted);
            }
            type = Mf.GetCurrentMediaType(reader, Mf.SOURCE_READER_FIRST_VIDEO_STREAM);
            ulong size = Mf.GetUInt64(type, Mf.MT_FRAME_SIZE);
            int width = (int)(size >> 32), height = (int)(size & 0xFFFFFFFF);
            // RGB is bottom-up unless the type says its stride is positive.
            bool topDown = Mf.TryGetUInt32(type, Mf.MT_DEFAULT_STRIDE, out uint stride) && (int)stride > 0;

            var outSize = Scaled(new Size(width, height), options.MaxWidth);
            long duration = Math.Min(Duration(reader), options.MaxLength.Ticks);
            long step = TimeSpan.TicksPerSecond / options.Fps;
            int delayCs = 100 / options.Fps;

            using (var file = File.Create(temp))
            using (var gif = new GifEncoder(file, outSize.Width, outSize.Height))
            {
                long next = 0;
                while (true)
                {
                    nint sample = Mf.ReadSample(reader, Mf.SOURCE_READER_FIRST_VIDEO_STREAM, out long time, out bool ended);
                    if (sample != 0)
                    {
                        try
                        {
                            if (time >= next && time <= options.MaxLength.Ticks)
                            {
                                gif.AddFrame(ToPixels(sample, width, height, topDown, outSize), delayCs);
                                next += step;
                                while (next <= time) next += step; // a long gap in the video: one frame covers it
                            }
                        }
                        finally
                        {
                            Mf.Release(sample);
                        }
                        if (duration > 0) progress?.Report(Math.Min(1, time / (double)duration));
                    }
                    if (ended || time > options.MaxLength.Ticks) break;
                }
                if (gif.FramesWritten == 0 && next == 0) throw new InvalidDataException("The recording has no video frames.");
            }
            File.Move(temp, gifPath, overwrite: true);
            progress?.Report(1);
        }
        finally
        {
            Mf.Release(type);
            Mf.Release(reader);
            Mf.Release(attributes);
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    /// <summary>Fits within <paramref name="maxWidth"/>, keeping the shape.</summary>
    internal static Size Scaled(Size size, int maxWidth)
    {
        if (size.Width <= maxWidth) return size;
        return new Size(maxWidth, Math.Max(1, (int)Math.Round(size.Height * (double)maxWidth / size.Width)));
    }

    private static uint[] ToPixels(nint sample, int width, int height, bool topDown, Size outSize)
    {
        nint buffer = Mf.ConvertToContiguousBuffer(sample);
        try
        {
            byte* data = Mf.Lock(buffer, out int length);
            try
            {
                if (length < width * height * 4) throw new InvalidDataException("A video frame was shorter than expected.");
                var pixels = new uint[outSize.Width * outSize.Height];
                // Area-average scaling: every output pixel is the mean of the source pixels it covers.
                double sx = width / (double)outSize.Width, sy = height / (double)outSize.Height;
                for (int y = 0; y < outSize.Height; y++)
                {
                    int y0 = (int)(y * sy), y1 = Math.Max(y0 + 1, (int)((y + 1) * sy));
                    for (int x = 0; x < outSize.Width; x++)
                    {
                        int x0 = (int)(x * sx), x1 = Math.Max(x0 + 1, (int)((x + 1) * sx));
                        long r = 0, g = 0, b = 0, n = 0;
                        for (int yy = y0; yy < y1; yy++)
                        {
                            int row = topDown ? yy : height - 1 - yy;
                            uint* line = (uint*)(data + row * width * 4);
                            for (int xx = x0; xx < x1; xx++)
                            {
                                uint p = line[xx];
                                r += (p >> 16) & 255;
                                g += (p >> 8) & 255;
                                b += p & 255;
                                n++;
                            }
                        }
                        pixels[y * outSize.Width + x] = (uint)((r / n) << 16 | (g / n) << 8 | (b / n));
                    }
                }
                return pixels;
            }
            finally
            {
                Mf.Unlock(buffer);
            }
        }
        finally
        {
            Mf.Release(buffer);
        }
    }

    /// <summary>The video's length in 100 ns units, or 0 if it can't be read.</summary>
    private static long Duration(nint reader)
    {
        // IMFSourceReader::GetPresentationAttribute (slot 12) fills a PROPVARIANT; VT_UI8 = 21.
        var variant = stackalloc byte[24];
        var key = PD_DURATION;
        var fn = (delegate* unmanaged[Stdcall]<nint, uint, Guid*, byte*, int>)(*(nint**)reader)[12];
        if (fn(reader, 0xFFFFFFFF, &key, variant) < 0) return 0;
        long value = *(short*)variant == 21 ? *(long*)(variant + 8) : 0;
        PropVariantClear(variant);
        return value;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(byte* variant);
}
