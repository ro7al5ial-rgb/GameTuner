using Microsoft.Win32;

namespace GameTuner.Core.Platform;

/// <summary>
/// Starting the app with Windows, through the current user's Run key (no admin rights needed).
/// The registry value itself is the setting, so turning it off in Task Manager's Startup apps shows here too.
/// </summary>
public static class StartupEntry
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "GameTuner";

    public static bool IsEnabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey);
                return key?.GetValue(ValueName) is string s && !string.IsNullOrWhiteSpace(s);
            }
            catch { return false; }
        }
    }

    /// <summary>Adds or removes the entry. It starts <paramref name="exePath"/> hidden next to the clock (--tray).</summary>
    public static void Set(bool enabled, string exePath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (enabled) key.SetValue(ValueName, $"\"{exePath}\" --tray");
        else if (key.GetValue(ValueName) is not null) key.DeleteValue(ValueName);
    }
}
