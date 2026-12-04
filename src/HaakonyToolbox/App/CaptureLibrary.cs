using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace HaakonyToolbox.App;

internal enum CaptureKind
{
    Screenshot,
    Recording,
    Gif,
}

internal sealed record CaptureItem(string Path, CaptureKind Kind, DateTime Created, long Bytes)
{
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
}

/// <summary>Lists the screenshots and recordings the app saved.</summary>
internal static class CaptureLibrary
{
    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg"];

    public static List<CaptureItem> Scan(string screenshotFolder, string recordingFolder)
    {
        var items = new List<CaptureItem>();
        foreach (var folder in new[] { screenshotFolder, recordingFolder }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(folder)) continue;
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                var kind = KindOf(file);
                if (kind == null) continue;
                try
                {
                    var info = new FileInfo(file);
                    items.Add(new CaptureItem(file, kind.Value, info.LastWriteTime, info.Length));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        return items.OrderByDescending(i => i.Created).ToList();
    }

    public static CaptureKind? KindOf(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ImageExtensions.Contains(ext)) return CaptureKind.Screenshot;
        if (ext == ".mp4") return CaptureKind.Recording;
        if (ext == ".gif") return CaptureKind.Gif;
        return null;
    }
}

/// <summary>
/// File thumbnails from Windows' own thumbnail providers (the ones Explorer uses), so videos get a frame
/// without the app decoding them. Runs on its own STA thread, as shell extensions expect.
/// </summary>
internal sealed class ShellThumbnails : IDisposable
{
    private readonly BlockingCollection<(string Path, Size Size, Action<Bitmap?> Done)> _queue = new();
    private readonly Thread _thread;

    public ShellThumbnails()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Thumbnails" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    /// <summary>Asks for a thumbnail; <paramref name="done"/> runs on the worker thread (null if there's none).</summary>
    public void Request(string path, Size size, Action<Bitmap?> done)
    {
        if (!_queue.IsAddingCompleted) _queue.Add((path, size, done));
    }

    private void Run()
    {
        foreach (var (path, size, done) in _queue.GetConsumingEnumerable())
            done(Get(path, size));
    }

    private static Bitmap? Get(string path, Size size)
    {
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            SHCreateItemFromParsingName(path, 0, ref iid, out var factory);
            try
            {
                if (factory.GetImage(new NativeSize { Width = size.Width, Height = size.Height }, SIIGBF_BIGGERSIZEOK, out nint hbitmap) != 0 || hbitmap == 0)
                    return null;
                try
                {
                    return Image.FromHbitmap(hbitmap);
                }
                finally
                {
                    DeleteObject(hbitmap);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(factory);
            }
        }
        catch (Exception ex) when (ex is COMException or FileNotFoundException or ArgumentException or ExternalException)
        {
            return null;
        }
    }

    public void Dispose() => _queue.CompleteAdding();

    private const int SIIGBF_BIGGERSIZEOK = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize
    {
        public int Width;
        public int Height;
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, int flags, out nint hbitmap);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, nint bindContext, ref Guid riid,
                                                           [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory factory);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint handle);
}
