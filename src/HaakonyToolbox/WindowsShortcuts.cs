using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;

namespace HaakonyToolbox;

/// <summary>Windows' own use of keys this app may want.</summary>
internal static class WindowsShortcuts
{
    /// <summary>
    /// Whether Windows opens its Snipping Tool on Print Screen ("Use the Print screen key to open screen capture").
    /// Windows 11 turns this on by default and only writes the registry value once the user changes it.
    /// </summary>
    public static bool PrintScreenOpensSnippingTool()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Keyboard");
        return key?.GetValue("PrintScreenKeyForSnippingEnabled") switch
        {
            int value => value != 0,
            _ => Environment.OSVersion.Version.Build >= 22000, // not set: the default (on in Windows 11)
        };
    }

    public static void OpenKeyboardSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:easeofaccess-keyboard") { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            // Settings app unavailable; nothing useful to do.
        }
    }
}
