using Microsoft.Win32;

namespace GameTuner.Core.Memory;

public static class StartupManagerService
{
    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string DisabledBackupPath = @"Software\GameTuner\DisabledStartup";

    private static readonly HashSet<string> ProtectedStartupNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "SecurityHealth", "WindowsDefender", "GameTuner", "GamePulse", "RamGuard"
    };

    public static List<StartupAppItem> GetStartupApps()
    {
        var list = new List<StartupAppItem>();

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunPath, false);
            if (key != null)
            {
                foreach (string name in key.GetValueNames())
                {
                    string cmd = key.GetValue(name)?.ToString() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(cmd)) continue;
                    bool isProtected = ProtectedStartupNames.Contains(name);
                    list.Add(new StartupAppItem
                    {
                        Name = name,
                        Command = cmd,
                        Source = L.T("المستخدم (HKCU)", "User (HKCU)"),
                        IsEnabled = true,
                        IsProtected = isProtected,
                        CanModify = !isProtected
                    });
                }
            }
        }
        catch { }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(DisabledBackupPath, false);
            if (key != null)
            {
                foreach (string name in key.GetValueNames())
                {
                    string cmd = key.GetValue(name)?.ToString() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(cmd)) continue;
                    list.Add(new StartupAppItem
                    {
                        Name = name,
                        Command = cmd,
                        Source = L.T("المستخدم (HKCU)", "User (HKCU)"),
                        IsEnabled = false,
                        IsProtected = false,
                        CanModify = true
                    });
                }
            }
        }
        catch { }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(RunPath, false);
            if (key != null)
            {
                foreach (string name in key.GetValueNames())
                {
                    string cmd = key.GetValue(name)?.ToString() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(cmd)) continue;
                    list.Add(new StartupAppItem
                    {
                        Name = name,
                        Command = cmd,
                        Source = L.T("النظام (HKLM - للعرض)", "System (HKLM - Read-only)"),
                        IsEnabled = true,
                        IsProtected = true,
                        CanModify = false
                    });
                }
            }
        }
        catch { }

        return list.OrderByDescending(x => x.CanModify).ThenBy(x => x.Name).ToList();
    }

    public static bool ToggleStartupApp(StartupAppItem item)
    {
        if (!item.CanModify || item.IsProtected) return false;

        try
        {
            if (item.IsEnabled)
            {
                using var backupKey = Registry.CurrentUser.CreateSubKey(DisabledBackupPath);
                using var runKey = Registry.CurrentUser.OpenSubKey(RunPath, writable: true);
                if (backupKey == null || runKey == null) return false;

                backupKey.SetValue(item.Name, item.Command);
                runKey.DeleteValue(item.Name, throwOnMissingValue: false);
                item.IsEnabled = false;
                return true;
            }
            else
            {
                using var backupKey = Registry.CurrentUser.OpenSubKey(DisabledBackupPath, writable: true);
                using var runKey = Registry.CurrentUser.OpenSubKey(RunPath, writable: true);
                if (backupKey == null || runKey == null) return false;

                runKey.SetValue(item.Name, item.Command);
                backupKey.DeleteValue(item.Name, throwOnMissingValue: false);
                item.IsEnabled = true;
                return true;
            }
        }
        catch { return false; }
    }
}
