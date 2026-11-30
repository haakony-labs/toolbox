using Microsoft.Win32;

namespace HaakonyToolbox;

/// <summary>"Start with Windows" via the per-user Run key.</summary>
internal static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Haakony Toolbox";
    private const string LegacyValueName = "UnshitWindows"; // the app's old name

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string;
    }

    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(ValueName, $"\"{Environment.ProcessPath}\"");
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    /// <summary>If "Start with Windows" was on under the old name, moves it to this exe. Returns whether it did.</summary>
    public static bool MigrateLegacy()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (key?.GetValue(LegacyValueName) is not string) return false;
        key.SetValue(ValueName, $"\"{Environment.ProcessPath}\"");
        key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
        return true;
    }
}
