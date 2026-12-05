using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace GameTuner.Core.Memory;

public sealed class RamOptimizerService
{
    private readonly RamAnalyzerService _analyzer;

    public RamOptimizerService(RamAnalyzerService analyzer)
    {
        _analyzer = analyzer;
    }

    public static bool IsRunningAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public static bool RestartAsAdministrator()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath)) return false;

            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
                Verb = "runas"
            });
            return true;
        }
        catch { return false; }
    }

    public async Task<OptimizationResult> OptimizeAllSafeAsync(
        bool clearStandbyIfAdmin = true,
        IReadOnlyCollection<string>? whitelistedProcesses = null)
    {
        var whitelist = whitelistedProcesses != null
            ? new HashSet<string>(whitelistedProcesses, StringComparer.OrdinalIgnoreCase)
            : null;

        return await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            var before = _analyzer.GetSystemMemorySnapshot();
            int currentPid = Environment.ProcessId;

            int optimizedCount = 0;
            int skippedProtectedCount = 0;
            int skippedWhitelistedCount = 0;

            var processes = Process.GetProcesses();
            foreach (var proc in processes)
            {
                try
                {
                    if (proc.Id <= 4 || proc.Id == currentPid)
                    {
                        skippedProtectedCount++;
                        continue;
                    }

                    if (RamAnalyzerService.ProtectedSystemProcesses.Contains(proc.ProcessName))
                    {
                        skippedProtectedCount++;
                        continue;
                    }

                    if (whitelist != null && whitelist.Contains(proc.ProcessName))
                    {
                        skippedWhitelistedCount++;
                        continue;
                    }

                    if (TryTrimProcessWorkingSet(proc.Id))
                        optimizedCount++;
                }
                catch { }
                finally { proc.Dispose(); }
            }

            bool standbyCleared = false;
            if (clearStandbyIfAdmin && IsRunningAsAdministrator())
                standbyCleared = TryClearStandbyListSafe();

            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
            Thread.Sleep(250);

            var after = _analyzer.GetSystemMemorySnapshot();
            sw.Stop();

            long freed = before.UsedBytes > after.UsedBytes
                ? (long)(before.UsedBytes - after.UsedBytes)
                : 0;

            string whitelistNote = skippedWhitelistedCount > 0
                ? L.T($" (تم استثناء {skippedWhitelistedCount})", $" ({skippedWhitelistedCount} exempted)")
                : string.Empty;

            string standbyNote = standbyCleared
                ? L.T(" + ذاكرة الانتظار", " + Standby List")
                : string.Empty;

            string message = freed > 1024 * 1024
                ? L.T(
                    $"تم تحرير {ProcessMemoryItem.FormatBytes((ulong)freed)} بأمان من {optimizedCount} عملية{standbyNote}{whitelistNote}.",
                    $"Safely freed {ProcessMemoryItem.FormatBytes((ulong)freed)} across {optimizedCount} processes{standbyNote}{whitelistNote}.")
                : L.T(
                    $"الذاكرة محسّنة بالفعل! تم فحص {optimizedCount} عملية بأمان (حماية {skippedProtectedCount} عملية نظام{whitelistNote}).",
                    $"Memory is already well-optimized! Checked {optimizedCount} processes safely ({skippedProtectedCount} system processes protected{whitelistNote}).");

            return new OptimizationResult
            {
                UsedBeforeBytes = before.UsedBytes,
                UsedAfterBytes = after.UsedBytes,
                OptimizedProcessesCount = optimizedCount,
                SkippedProtectedCount = skippedProtectedCount,
                SkippedWhitelistedCount = skippedWhitelistedCount,
                StandbyCleared = standbyCleared,
                Duration = sw.Elapsed,
                SummaryMessage = message
            };
        });
    }

    public async Task<OptimizationResult> OptimizeSingleAppAsync(ProcessMemoryItem item)
    {
        return await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            var before = _analyzer.GetSystemMemorySnapshot();

            if (item.IsProtected)
            {
                sw.Stop();
                return new OptimizationResult
                {
                    UsedBeforeBytes = before.UsedBytes,
                    UsedAfterBytes = before.UsedBytes,
                    OptimizedProcessesCount = 0,
                    SkippedProtectedCount = item.ProcessCount,
                    Duration = sw.Elapsed,
                    SummaryMessage = L.T(
                        $"تمت حماية «{item.DisplayName}» لأنه جزء أساسي من نظام ويندوز.",
                        $"\"{item.DisplayName}\" is protected as a core Windows component.")
                };
            }

            int trimmed = 0;
            foreach (int pid in item.ProcessIds)
            {
                if (TryTrimProcessWorkingSet(pid)) trimmed++;
            }

            Thread.Sleep(200);
            var after = _analyzer.GetSystemMemorySnapshot();
            sw.Stop();

            long freed = before.UsedBytes > after.UsedBytes ? (long)(before.UsedBytes - after.UsedBytes) : 0;

            string msg = freed > 1024 * 1024
                ? L.T(
                    $"تم تقليل استهلاك «{item.DisplayName}» وتحرير {ProcessMemoryItem.FormatBytes((ulong)freed)} بأمان دون إغلاقه.",
                    $"Trimmed \"{item.DisplayName}\" and safely freed {ProcessMemoryItem.FormatBytes((ulong)freed)} without closing it.")
                : L.T(
                    $"تم إرسال أمر التحسين الآمن إلى «{item.DisplayName}» ({trimmed} عملية).",
                    $"Sent safe trim request to \"{item.DisplayName}\" ({trimmed} process(es)).");

            return new OptimizationResult
            {
                UsedBeforeBytes = before.UsedBytes,
                UsedAfterBytes = after.UsedBytes,
                OptimizedProcessesCount = trimmed,
                Duration = sw.Elapsed,
                SummaryMessage = msg
            };
        });
    }

    public async Task<OptimizationResult> OptimizeBrowsersOnlyAsync()
    {
        return await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            var before = _analyzer.GetSystemMemorySnapshot();
            int optimizedCount = 0;

            var processes = Process.GetProcesses();
            foreach (var proc in processes)
            {
                try
                {
                    if (RamAnalyzerService.BrowserProcesses.Contains(proc.ProcessName) && TryTrimProcessWorkingSet(proc.Id))
                        optimizedCount++;
                }
                catch { }
                finally { proc.Dispose(); }
            }

            Thread.Sleep(250);
            var after = _analyzer.GetSystemMemorySnapshot();
            sw.Stop();

            long freed = before.UsedBytes > after.UsedBytes ? (long)(before.UsedBytes - after.UsedBytes) : 0;

            string msg = optimizedCount == 0
                ? L.T("لا توجد متصفحات مفتوحة حالياً لتحسينها.", "No open browsers found to optimize.")
                : freed > 1024 * 1024
                    ? L.T(
                        $"تم تقليل استهلاك المتصفحات وتحرير {ProcessMemoryItem.FormatBytes((ulong)freed)} من {optimizedCount} عملية دون إغلاق التبويبات.",
                        $"Trimmed browsers and freed {ProcessMemoryItem.FormatBytes((ulong)freed)} from {optimizedCount} processes without closing tabs.")
                    : L.T(
                        $"تم إرسال أمر التحسين الآمن إلى {optimizedCount} عملية متصفح دون إغلاق التبويبات.",
                        $"Sent safe trim request to {optimizedCount} browser process(es) without closing tabs.");

            return new OptimizationResult
            {
                UsedBeforeBytes = before.UsedBytes,
                UsedAfterBytes = after.UsedBytes,
                OptimizedProcessesCount = optimizedCount,
                Duration = sw.Elapsed,
                SummaryMessage = msg
            };
        });
    }

    public static bool TryCloseAppGracefully(ProcessMemoryItem item)
    {
        if (item.IsProtected) return false;

        bool requestedAny = false;
        foreach (int pid in item.ProcessIds)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.MainWindowHandle != IntPtr.Zero && proc.CloseMainWindow())
                    requestedAny = true;
            }
            catch { }
        }
        return requestedAny;
    }

    private static bool TryTrimProcessWorkingSet(int processId)
    {
        IntPtr handle = MemoryNative.OpenProcess(
            MemoryNative.PROCESS_QUERY_LIMITED_INFORMATION | MemoryNative.PROCESS_SET_QUOTA,
            false, processId);

        if (handle == IntPtr.Zero) return false;
        try { return MemoryNative.EmptyWorkingSet(handle); }
        finally { MemoryNative.CloseHandle(handle); }
    }

    private static bool TryClearStandbyListSafe()
    {
        try
        {
            if (!EnablePrivilege(MemoryNative.SE_PROF_SINGLE_PROCESS_NAME)) return false;
            bool clearedLow = CallMemoryListCommand(MemoryNative.MemoryPurgeLowPriorityStandbyList);
            bool clearedMain = CallMemoryListCommand(MemoryNative.MemoryPurgeStandbyList);
            return clearedLow || clearedMain;
        }
        catch { return false; }
    }

    private static bool CallMemoryListCommand(int command)
    {
        IntPtr ptr = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            Marshal.WriteInt32(ptr, command);
            return MemoryNative.NtSetSystemInformation(MemoryNative.SystemMemoryListInformation, ptr, sizeof(int)) == 0;
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    private static bool EnablePrivilege(string privilegeName)
    {
        if (!MemoryNative.OpenProcessToken(
            Process.GetCurrentProcess().Handle,
            MemoryNative.TOKEN_ADJUST_PRIVILEGES | MemoryNative.TOKEN_QUERY,
            out IntPtr tokenHandle))
            return false;

        try
        {
            if (!MemoryNative.LookupPrivilegeValue(null, privilegeName, out var luid))
                return false;

            var tp = new MemoryNative.TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Privileges = new MemoryNative.LUID_AND_ATTRIBUTES
                {
                    Luid = luid,
                    Attributes = MemoryNative.SE_PRIVILEGE_ENABLED
                }
            };

            return MemoryNative.AdjustTokenPrivileges(tokenHandle, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero)
                   && Marshal.GetLastWin32Error() == 0;
        }
        finally { MemoryNative.CloseHandle(tokenHandle); }
    }
}
