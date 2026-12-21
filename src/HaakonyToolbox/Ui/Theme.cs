using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace HaakonyToolbox.Ui;

/// <summary>
/// The app's look: follows Windows' light/dark app mode and accent colour. Standard controls get
/// dark mode from WinForms itself (<see cref="Initialize"/>); the app's own controls draw with
/// <see cref="Palette"/>.
/// </summary>
internal static partial class Theme
{
    public static bool IsDark { get; private set; }
    public static Palette Colors { get; private set; } = Palette.Light(Color.FromArgb(0, 103, 192));

    /// <summary>Call once before any window is created. <paramref name="dark"/> overrides Windows' setting (for tests).</summary>
    public static void Initialize(bool? dark = null)
    {
        IsDark = dark ?? ReadAppsUseDarkTheme();
        Colors = IsDark ? Palette.Dark(ReadAccent()) : Palette.Light(ReadAccent());
#pragma warning disable WFO5001 // dark mode for standard controls is marked experimental in WinForms
        Application.SetColorMode(IsDark ? SystemColorMode.Dark : SystemColorMode.Classic);
#pragma warning restore WFO5001
    }

    /// <summary>Sets the common look on a window: font, colours and a title bar that matches dark mode.</summary>
    public static void Apply(Form form)
    {
        form.Font = Fonts.Body;
        form.BackColor = Colors.Window;
        form.ForeColor = Colors.Text;
        form.HandleCreated += (_, _) => ApplyTitleBar(form.Handle);
        if (form.IsHandleCreated) ApplyTitleBar(form.Handle);
    }

    /// <summary>Windows 11 rounded corners (with its thin border) for borderless popups; ignored on Windows 10.</summary>
    public static void RoundCorners(nint hwnd)
    {
        int round = DWMWCP_ROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
    }

    public static void ApplyTitleBar(nint hwnd)
    {
        int dark = IsDark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
    }

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    private static bool ReadAppsUseDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>Windows' accent colour (stored as ABGR), or Windows' default blue.</summary>
    private static Color ReadAccent()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
            if (key?.GetValue("AccentColor") is int abgr)
                return Color.FromArgb(abgr & 0xFF, (abgr >> 8) & 0xFF, (abgr >> 16) & 0xFF);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
        }
        return Color.FromArgb(0, 103, 192);
    }

    public static Color Blend(Color a, Color b, double amount) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * amount), (int)(a.G + (b.G - a.G) * amount), (int)(a.B + (b.B - a.B) * amount));
}

/// <summary>Colours for the app's own drawing.</summary>
internal sealed record Palette(
    Color Window,      // window background
    Color Surface,     // cards, bars
    Color SurfaceHover,
    Color Border,
    Color Text,
    Color SubtleText,
    Color Accent,
    Color AccentText,  // text on accent
    Color Danger,
    Color[] Speakers)
{
    public static Palette Light(Color accent) => new(
        Window: Color.FromArgb(243, 243, 243),
        Surface: Color.White,
        SurfaceHover: Color.FromArgb(234, 234, 234),
        Border: Color.FromArgb(222, 222, 222),
        Text: Color.FromArgb(26, 26, 26),
        SubtleText: Color.FromArgb(96, 96, 96),
        Accent: Darken(accent, 0.15),
        AccentText: Color.White,
        Danger: Color.FromArgb(196, 43, 28),
        Speakers: [Color.FromArgb(0, 95, 184), Color.FromArgb(16, 124, 16), Color.FromArgb(136, 23, 152),
                   Color.FromArgb(202, 80, 16), Color.FromArgb(0, 120, 120), Color.FromArgb(164, 38, 44)]);

    public static Palette Dark(Color accent) => new(
        Window: Color.FromArgb(32, 32, 32),
        Surface: Color.FromArgb(43, 43, 43),
        SurfaceHover: Color.FromArgb(55, 55, 55),
        Border: Color.FromArgb(60, 60, 60),
        Text: Color.FromArgb(240, 240, 240),
        SubtleText: Color.FromArgb(170, 170, 170),
        Accent: Lighten(accent, 0.35),
        AccentText: Color.Black,
        Danger: Color.FromArgb(255, 99, 88),
        Speakers: [Color.FromArgb(96, 170, 255), Color.FromArgb(108, 203, 95), Color.FromArgb(214, 140, 230),
                   Color.FromArgb(255, 160, 90), Color.FromArgb(80, 200, 200), Color.FromArgb(255, 120, 130)]);

    private static Color Darken(Color c, double amount) => Theme.Blend(c, Color.Black, amount);
    private static Color Lighten(Color c, double amount) => Theme.Blend(c, Color.White, amount);
}

internal static class Fonts
{
    // First: the fields below use it while initialising.
    private static readonly HashSet<string> InstalledNames = new(
        new System.Drawing.Text.InstalledFontCollection().Families.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);

    private static readonly string Family = Installed("Segoe UI Variable Text") ? "Segoe UI Variable Text" : "Segoe UI";
    private static readonly string DisplayFamily = Installed("Segoe UI Variable Display") ? "Segoe UI Variable Display" : "Segoe UI";

    public static Font Body { get; } = new(Family, 9.75f);
    public static Font BodyStrong { get; } = new(Family, 9.75f, FontStyle.Bold);
    public static Font Small { get; } = new(Family, 8.25f);
    public static Font Reading { get; } = new(Family, 11f);           // transcript text
    public static Font ReadingItalic { get; } = new(Family, 11f, FontStyle.Italic);
    public static Font Title { get; } = new(DisplayFamily, 16f, FontStyle.Bold);
    public static Font Subtitle { get; } = new(DisplayFamily, 12f, FontStyle.Bold);
    public static Font Mono { get; } = new(Installed("Cascadia Mono") ? "Cascadia Mono" : "Consolas", 10f); // snippet editor

    private static readonly string IconFamily = Installed("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
    private static readonly Dictionary<float, Font> IconFonts = [];

    /// <summary>Windows 11's icon font, or Windows 10's, at <paramref name="size"/> points. Shared: don't dispose.</summary>
    public static Font Icons(float size)
    {
        lock (IconFonts)
        {
            if (!IconFonts.TryGetValue(size, out var font)) IconFonts[size] = font = new Font(IconFamily, size);
            return font;
        }
    }

    private static bool Installed(string name) => InstalledNames.Contains(name);
}

/// <summary>Segoe Fluent Icons / MDL2 code points used in the app.</summary>
internal static class Glyphs
{
    public const string Settings = "";
    public const string SwitchApps = "";
    public const string Paste = "";
    public const string Camera = "";
    public const string Microphone = "";
    public const string Copy = "";
    public const string OpenFile = "";
    public const string Folder = "";
    public const string Stop = "";
    public const string Down = "";
    public const string Info = "";
    public const string Download = "";
    public const string Delete = "";
    public const string ChevronDown = "";
    public const string ChevronRight = "";
    public const string FolderClosed = "";
    public const string Snippet = "";
    public const string Add = "";
    public const string NewFolder = "";
    public const string Rename = "";
    public const string Search = "";
    public const string Video = "";
    public const string Record = "";
    public const string Play = "";
    public const string Refresh = "";
    public const string Clock = "";
    public const string Pin = "";
    public const string Headset = "";
    public const string Globe = "";
}
