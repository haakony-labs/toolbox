namespace HaakonyToolbox.Capture;

internal static class CaptureFiles
{
    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots", "Haakony Toolbox");

    /// <summary>The configured folder, or the default when empty. Environment variables are expanded.</summary>
    public static string ResolveFolder(string? configured) =>
        string.IsNullOrWhiteSpace(configured) ? DefaultFolder : Environment.ExpandEnvironmentVariables(configured.Trim());

    public static string FileName(DateTime time, string extension = ".png") =>
        $"Screenshot {time:yyyy-MM-dd HH.mm.ss}{extension}";

    /// <summary>A path in <paramref name="folder"/> that doesn't exist yet ("Screenshot … (2).png" on a clash).</summary>
    public static string UniquePath(string folder, DateTime time)
    {
        string path = Path.Combine(folder, FileName(time));
        for (int n = 2; File.Exists(path); n++)
            path = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(FileName(time))} ({n}).png");
        return path;
    }
}
