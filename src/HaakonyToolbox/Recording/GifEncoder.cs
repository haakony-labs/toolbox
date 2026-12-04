namespace HaakonyToolbox.Recording;

/// <summary>
/// Writes an animated GIF from full frames (0xRRGGBB pixels, top-down). Made for screen recordings:
/// each frame stores only the rectangle that changed since the previous one, unchanged frames just
/// lengthen the previous frame, and frames with up to 256 colours (common on screen) keep exact colours.
/// </summary>
internal sealed class GifEncoder : IDisposable
{
    private readonly Stream _out;
    private readonly int _width;
    private readonly int _height;
    private uint[]? _previous;        // the picture as shown after the last written frame
    private uint[]? _pending;         // the next frame to write, held back to learn its full delay
    private Rectangle _pendingBounds;
    private int _pendingDelay;
    private int _carryDelay;          // delay of unchanged frames after the last written one
    private bool _finished;

    public GifEncoder(Stream output, int width, int height)
    {
        if (width is < 1 or > 65535 || height is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(width));
        _out = output;
        _width = width;
        _height = height;
        WriteHeader();
    }

    public int FramesWritten { get; private set; }

    /// <summary>Adds a frame shown for <paramref name="delayCs"/> hundredths of a second.</summary>
    public void AddFrame(uint[] pixels, int delayCs)
    {
        if (pixels.Length != _width * _height) throw new ArgumentException("Wrong frame size.", nameof(pixels));
        var reference = _pending ?? _previous;
        var bounds = reference == null ? new Rectangle(0, 0, _width, _height) : ChangedBounds(reference, pixels, _width, _height);
        if (bounds.IsEmpty)
        {
            // Nothing changed: the frame on screen just stays longer.
            if (_pending != null) _pendingDelay += delayCs;
            else if (_previous != null) _carryDelay += delayCs;
            return;
        }
        FlushPending();
        _pending = (uint[])pixels.Clone();
        _pendingBounds = bounds;
        _pendingDelay = delayCs + _carryDelay;
        _carryDelay = 0;
    }

    public void Finish()
    {
        if (_finished) return;
        _finished = true;
        if (_pending != null) _pendingDelay += _carryDelay;
        FlushPending();
        _out.WriteByte(0x3B); // trailer
        _out.Flush();
    }

    public void Dispose() => Finish();

    /// <summary>The smallest rectangle containing every pixel that differs; empty when none do.</summary>
    internal static Rectangle ChangedBounds(uint[] a, uint[] b, int width, int height)
    {
        int top = -1, bottom = -1, left = width, right = -1;
        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            int first = -1, last = -1;
            for (int x = 0; x < width; x++)
            {
                if (a[row + x] == b[row + x]) continue;
                if (first < 0) first = x;
                last = x;
            }
            if (first < 0) continue;
            if (top < 0) top = y;
            bottom = y;
            left = Math.Min(left, first);
            right = Math.Max(right, last);
        }
        return top < 0 ? Rectangle.Empty : Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
    }

    private void FlushPending()
    {
        if (_pending == null) return;
        WriteFrame(_pending, _pendingBounds, Math.Clamp(_pendingDelay, 2, 65535));
        _previous = _pending;
        _pending = null;
    }

    private void WriteHeader()
    {
        Write("GIF89a"u8);
        WriteShort(_width);
        WriteShort(_height);
        _out.WriteByte(0x00); // no global colour table: every frame has its own
        _out.WriteByte(0);    // background
        _out.WriteByte(0);    // aspect
        // NETSCAPE2.0: loop forever
        Write([0x21, 0xFF, 0x0B]);
        Write("NETSCAPE2.0"u8);
        Write([0x03, 0x01, 0x00, 0x00, 0x00]);
    }

    private void WriteFrame(uint[] pixels, Rectangle bounds, int delayCs)
    {
        var region = new uint[bounds.Width * bounds.Height];
        for (int y = 0; y < bounds.Height; y++)
            Array.Copy(pixels, (bounds.Y + y) * _width + bounds.X, region, y * bounds.Width, bounds.Width);

        var (palette, indices) = Quantizer.Quantize(region);
        int bits = 1;
        while ((1 << bits) < palette.Length) bits++;

        // Graphic control extension: keep the previous frame under this one (disposal 1), the delay.
        Write([0x21, 0xF9, 0x04, 0x04]);
        WriteShort(delayCs);
        Write([0x00, 0x00]);
        // Image descriptor with a local colour table.
        _out.WriteByte(0x2C);
        WriteShort(bounds.X);
        WriteShort(bounds.Y);
        WriteShort(bounds.Width);
        WriteShort(bounds.Height);
        _out.WriteByte((byte)(0x80 | (bits - 1)));
        for (int i = 0; i < 1 << bits; i++)
        {
            uint c = i < palette.Length ? palette[i] : 0;
            Write([(byte)(c >> 16), (byte)(c >> 8), (byte)c]);
        }
        Lzw.Encode(_out, indices, Math.Max(2, bits));
        FramesWritten++;
    }

    private void Write(ReadOnlySpan<byte> bytes) => _out.Write(bytes);
    private void WriteShort(int value) => Write([(byte)value, (byte)(value >> 8)]);
}

/// <summary>Reduces a frame to at most 256 colours: exactly when it has that few, otherwise by median cut.</summary>
internal static class Quantizer
{
    public static (uint[] Palette, byte[] Indices) Quantize(uint[] pixels)
    {
        // Exact palette when there are few colours (typical for screen content).
        var exact = new Dictionary<uint, byte>();
        bool fits = true;
        foreach (uint p in pixels)
        {
            uint c = p & 0xFFFFFF;
            if (exact.ContainsKey(c)) continue;
            if (exact.Count == 256) { fits = false; break; }
            exact[c] = (byte)exact.Count;
        }
        if (fits)
        {
            var indices = new byte[pixels.Length];
            for (int i = 0; i < pixels.Length; i++) indices[i] = exact[pixels[i] & 0xFFFFFF];
            return (exact.Keys.ToArray(), indices);
        }
        return MedianCut(pixels);
    }

    /// <summary>Median cut over a 5-bits-per-channel histogram, then nearest-colour mapping (cached per bucket).</summary>
    private static (uint[], byte[]) MedianCut(uint[] pixels)
    {
        var counts = new int[32768];
        foreach (uint p in pixels) counts[Key(p)]++;
        var colors = new List<int>();
        for (int k = 0; k < counts.Length; k++) if (counts[k] > 0) colors.Add(k);

        var boxes = new List<List<int>> { colors };
        while (boxes.Count < 256)
        {
            // Split the box with the widest channel range (ties: the most pixels).
            int bestBox = -1, bestRange = 0;
            for (int i = 0; i < boxes.Count; i++)
            {
                if (boxes[i].Count < 2) continue;
                int range = Range(boxes[i], out _);
                if (range > bestRange) (bestBox, bestRange) = (i, range);
            }
            if (bestBox < 0) break;
            var box = boxes[bestBox];
            Range(box, out int channel);
            box.Sort((a, b) => Channel(a, channel).CompareTo(Channel(b, channel)));
            long total = box.Sum(k => (long)counts[k]), half = 0;
            int split = 1;
            for (int i = 0; i < box.Count - 1; i++)
            {
                half += counts[box[i]];
                if (half * 2 >= total) { split = i + 1; break; }
            }
            boxes[bestBox] = box.GetRange(0, split);
            boxes.Add(box.GetRange(split, box.Count - split));
        }

        var palette = boxes.Select(box =>
        {
            long r = 0, g = 0, b = 0, n = 0;
            foreach (int k in box)
            {
                int c = counts[k];
                r += ((k >> 10) & 31) * c;
                g += ((k >> 5) & 31) * c;
                b += (k & 31) * c;
                n += c;
            }
            n = Math.Max(1, n);
            return (uint)((Expand(r / n) << 16) | (Expand(g / n) << 8) | Expand(b / n));
        }).ToArray();

        var map = new short[32768];
        Array.Fill(map, (short)-1);
        var result = new byte[pixels.Length];
        for (int i = 0; i < pixels.Length; i++)
        {
            int k = Key(pixels[i]);
            if (map[k] < 0) map[k] = (short)Nearest(palette, pixels[i]);
            result[i] = (byte)map[k];
        }
        return (palette, result);
    }

    private static int Key(uint p) => (int)(((p >> 19) & 31) << 10 | ((p >> 11) & 31) << 5 | ((p >> 3) & 31));
    private static int Channel(int key, int channel) => (key >> (10 - channel * 5)) & 31;
    private static uint Expand(long v) => (uint)(v << 3 | v >> 2);

    private static int Range(List<int> box, out int channel)
    {
        channel = 0;
        int best = -1;
        for (int c = 0; c < 3; c++)
        {
            int min = 31, max = 0;
            foreach (int k in box)
            {
                int v = Channel(k, c);
                if (v < min) min = v;
                if (v > max) max = v;
            }
            if (max - min > best) (best, channel) = (max - min, c);
        }
        return best;
    }

    private static int Nearest(uint[] palette, uint p)
    {
        int r = (int)(p >> 16) & 255, g = (int)(p >> 8) & 255, b = (int)p & 255;
        int best = 0, bestDistance = int.MaxValue;
        for (int i = 0; i < palette.Length; i++)
        {
            int dr = r - (int)(palette[i] >> 16 & 255), dg = g - (int)(palette[i] >> 8 & 255), db = b - (int)(palette[i] & 255);
            int d = dr * dr * 2 + dg * dg * 4 + db * db * 3; // rough perceptual weights
            if (d < bestDistance) (best, bestDistance) = (i, d);
        }
        return best;
    }
}

/// <summary>GIF's variable-length LZW compression, written in 255-byte sub-blocks.</summary>
internal static class Lzw
{
    public static void Encode(Stream output, byte[] indices, int minCodeSize)
    {
        output.WriteByte((byte)minCodeSize);
        var writer = new BlockWriter(output);
        int clear = 1 << minCodeSize, end = clear + 1;
        int codeSize = minCodeSize + 1, next = end + 1;
        var table = new Dictionary<int, int>(4096);

        writer.Write(clear, codeSize);
        if (indices.Length == 0)
        {
            writer.Write(end, codeSize);
            writer.Finish();
            return;
        }
        int prefix = indices[0];
        for (int i = 1; i < indices.Length; i++)
        {
            int k = indices[i];
            int key = (prefix << 8) | k;
            if (table.TryGetValue(key, out int code))
            {
                prefix = code;
                continue;
            }
            writer.Write(prefix, codeSize);
            if (next < 4096)
            {
                table[key] = next++;
                if (next > (1 << codeSize) && codeSize < 12) codeSize++;
            }
            else
            {
                // Table full: start over.
                writer.Write(clear, codeSize);
                table.Clear();
                codeSize = minCodeSize + 1;
                next = end + 1;
            }
            prefix = k;
        }
        writer.Write(prefix, codeSize);
        writer.Write(end, codeSize);
        writer.Finish();
    }

    private sealed class BlockWriter(Stream output)
    {
        private readonly byte[] _block = new byte[255];
        private int _count;
        private int _bits;
        private int _bitCount;

        public void Write(int code, int size)
        {
            _bits |= code << _bitCount;
            _bitCount += size;
            while (_bitCount >= 8)
            {
                Add((byte)_bits);
                _bits >>= 8;
                _bitCount -= 8;
            }
        }

        private void Add(byte b)
        {
            _block[_count++] = b;
            if (_count == 255) Flush();
        }

        private void Flush()
        {
            if (_count == 0) return;
            output.WriteByte((byte)_count);
            output.Write(_block, 0, _count);
            _count = 0;
        }

        public void Finish()
        {
            if (_bitCount > 0) Add((byte)_bits);
            Flush();
            output.WriteByte(0); // block terminator
        }
    }
}
