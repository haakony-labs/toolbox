using System.Drawing.Imaging;
using HaakonyToolbox.Native;
using HaakonyToolbox.Switching;
using static HaakonyToolbox.Native.NativeMethods;

namespace HaakonyToolbox.Capture;

internal static unsafe class ScreenCapturer
{
    /// <summary>Everything on all monitors, in physical pixels. <paramref name="bounds"/> is the virtual-screen rectangle.</summary>
    public static Bitmap CaptureVirtualScreen(out Rectangle bounds)
    {
        bounds = SystemInformation.VirtualScreen;
        var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        // With desktop composition (always on since Windows 8) this already includes layered windows
        // such as menus and tooltips; .NET rejects combining SourceCopy with CaptureBlt anyway.
        g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
        return bitmap;
    }

    /// <summary>Visible windows, topmost first, as screen rectangles without the invisible resize borders.</summary>
    public static List<Rectangle> GetWindowRectangles()
    {
        var result = new List<Rectangle>();
        foreach (nint hwnd in WindowEnumerator.EnumerateTopLevel())
        {
            if (!IsCapturable(hwnd)) continue;
            var rect = GetFrameBounds(hwnd);
            if (rect.Width >= 8 && rect.Height >= 8) result.Add(rect);
        }
        return result;
    }

    /// <summary>Display scaling (1.0 = 100%) of the monitor containing <paramref name="point"/>.</summary>
    public static float ScaleAt(Point point)
    {
        nint monitor = MonitorFromPoint(new POINT { X = point.X, Y = point.Y }, MONITOR_DEFAULTTONEAREST);
        return GetDpiForMonitor(monitor, 0 /* effective DPI */, out uint dpi, out _) == 0 && dpi > 0 ? dpi / 96f : 1f;
    }

    private static bool IsCapturable(nint hwnd)
    {
        if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || IsCloaked(hwnd)) return false;
        string cls = GetClassName(hwnd);
        if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return true; // the taskbar is worth grabbing
        if (cls is "Progman" or "WorkerW") return false;                      // desktop: covered by full-screen
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        return (exStyle & WS_EX_TOOLWINDOW) == 0 || (exStyle & WS_EX_APPWINDOW) != 0;
    }

    private static Rectangle GetFrameBounds(nint hwnd)
    {
        RECT r;
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, &r, sizeof(RECT)) != 0 && !GetWindowRect(hwnd, out r))
            return Rectangle.Empty;
        return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
    }
}
