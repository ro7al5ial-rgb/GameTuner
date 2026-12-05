using System.Diagnostics;

namespace GameTuner.Core.Memory;

public sealed class RamAnalyzerService
{
    private readonly Dictionary<string, (long BaselineBytes, long LastBytes, int ConsecutiveGrowthCount)> _leakTracker =
        new(StringComparer.OrdinalIgnoreCase);

    public static readonly HashSet<string> ProtectedSystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "Memory Compression", "smss", "csrss",
        "wininit", "winlogon", "services", "lsass", "lsaiso", "svchost", "dwm",
        "fontdrvhost", "audiodg", "sihost", "taskhostw", "RuntimeBroker",
        "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost",
        "explorer", "ctfmon", "conhost", "dllhost", "WmiPrvSE", "spoolsv",
        "MsMpEng", "NisSrv", "SecurityHealthService", "SecurityHealthSystray",
        "SgrmBroker", "LsaIso", "dasHost", "SystemSettings", "TextInputHost",
        "LockApp", "ApplicationFrameHost", "AggregatorHost", "WUDFHost",
        "MoUsoCoreWorker", "TiWorker", "TrustedInstaller", "msiexec",
        "ntoskrnl", "vmmem", "vmmemWSL"
    };

    public static readonly HashSet<string> BrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "opera_gx",
        "vivaldi", "arc", "waterfox", "librewolf", "tor"
    };

    public static readonly HashSet<string> BuiltInGameProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "VALORANT-Win64-Shipping", "FortniteClient-Win64-Shipping", "GTA5",
        "GTA5_Enhanced", "cs2", "dota2", "League of Legends", "Cyberpunk2077",
        "eldenring", "RDR2", "Minecraft.Windows", "Overwatch", "r5apex", "cod",
        "TslGame", "bg3", "bg3_dx11", "HogwartsLegacy", "Starfield", "FC24",
        "FC25", "RocketLeague", "GenshinImpact", "RobloxPlayerBeta",
        "EscapeFromTarkov", "ForzaHorizon5", "witcher3"
    };

    private static readonly Dictionary<string, string> FriendlyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = "Google Chrome",
        ["msedge"] = "Microsoft Edge",
        ["firefox"] = "Mozilla Firefox",
        ["brave"] = "Brave Browser",
        ["opera"] = "Opera Browser",
        ["opera_gx"] = "Opera GX",
        ["vivaldi"] = "Vivaldi Browser",
        ["Code"] = "Visual Studio Code",
        ["devenv"] = "Visual Studio",
        ["Discord"] = "Discord",
        ["Spotify"] = "Spotify",
        ["ms-teams"] = "Microsoft Teams",
        ["Teams"] = "Microsoft Teams",
        ["Slack"] = "Slack",
        ["Telegram"] = "Telegram",
        ["WhatsApp"] = "WhatsApp",
        ["explorer"] = "Windows Explorer",
        ["dwm"] = "Desktop Window Manager",
        ["MsMpEng"] = "Windows Defender",
        ["Memory Compression"] = "Memory Compression",
        ["System"] = "Windows Kernel (System)",
        ["svchost"] = "Windows Services (svchost)",
        ["WINWORD"] = "Microsoft Word",
        ["EXCEL"] = "Microsoft Excel",
        ["POWERPNT"] = "Microsoft PowerPoint",
        ["OUTLOOK"] = "Microsoft Outlook",
        ["olk"] = "Microsoft Outlook",
        ["Photoshop"] = "Adobe Photoshop",
        ["AfterFX"] = "Adobe After Effects",
        ["Adobe Premiere Pro"] = "Adobe Premiere Pro",
        ["steam"] = "Steam",
        ["steamwebhelper"] = "Steam WebHelper",
        ["EpicGamesLauncher"] = "Epic Games Launcher",
        ["OneDrive"] = "Microsoft OneDrive",
        ["Notion"] = "Notion",
        ["Obsidian"] = "Obsidian",
        ["node"] = "Node.js",
        ["dotnet"] = ".NET Runtime",
        ["python"] = "Python",
        ["javaw"] = "Java Application",
        ["java"] = "Java Application",
        ["GameTunerApp"] = "GamePulse",
        ["GamePulse"] = "GamePulse"
    };

    public SystemMemorySnapshot GetSystemMemorySnapshot()
    {
        var memStatus = MemoryNative.MEMORYSTATUSEX.Create();
        MemoryNative.GlobalMemoryStatusEx(ref memStatus);

        var perfInfo = MemoryNative.PERFORMANCE_INFORMATION.Create();
        bool hasPerf = MemoryNative.GetPerformanceInfo(ref perfInfo, perfInfo.cb);

        ulong pageSize = hasPerf ? perfInfo.PageSize : 4096UL;
        ulong cachedBytes = hasPerf ? perfInfo.SystemCache * pageSize : 0UL;
        ulong kernelPaged = hasPerf ? perfInfo.KernelPaged * pageSize : 0UL;
        ulong kernelNonPaged = hasPerf ? perfInfo.KernelNonpaged * pageSize : 0UL;
        ulong commitUsed = hasPerf ? perfInfo.CommitTotal * pageSize : 0UL;
        ulong commitLimit = hasPerf ? perfInfo.CommitLimit * pageSize : 0UL;

        return new SystemMemorySnapshot
        {
            TotalBytes = memStatus.ullTotalPhys,
            AvailableBytes = memStatus.ullAvailPhys,
            CachedBytes = cachedBytes,
            KernelPagedBytes = kernelPaged,
            KernelNonPagedBytes = kernelNonPaged,
            CommitUsedBytes = commitUsed,
            CommitLimitBytes = commitLimit,
            ProcessCount = hasPerf ? perfInfo.ProcessCount : 0,
            ThreadCount = hasPerf ? perfInfo.ThreadCount : 0,
            CapturedAt = DateTime.Now
        };
    }

    /// <summary>
    /// Detects any running game by checking built-in popular games, user-added custom games,
    /// AND all games discovered by GameTuner's scanner (Steam/Epic/Xbox/GOG/Manual)!
    /// </summary>
    public static string? DetectRunningGame(
        IReadOnlyList<ProcessMemoryItem> processes,
        IReadOnlyCollection<string>? customGames,
        IReadOnlyDictionary<string, string>? discoveredGamesByExe = null)
    {
        var customSet = customGames is { Count: > 0 }
            ? new HashSet<string>(customGames, StringComparer.OrdinalIgnoreCase)
            : null;

        foreach (var proc in processes)
        {
            if (discoveredGamesByExe != null && discoveredGamesByExe.TryGetValue(proc.ProcessName, out var gameTitle))
                return gameTitle;

            if (BuiltInGameProcesses.Contains(proc.ProcessName) ||
                (customSet != null && customSet.Contains(proc.ProcessName)))
            {
                return proc.DisplayName;
            }
        }
        return null;
    }

    public static ProcessDetailInfo InspectProcess(ProcessMemoryItem item)
    {
        string path = string.Empty;
        string startTimeText = L.T("غير متاح (محمي)", "Unavailable (protected)");
        int totalThreads = 0;
        int primaryPid = item.ProcessIds.FirstOrDefault();

        foreach (int pid in item.ProcessIds)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                totalThreads += proc.Threads.Count;

                if (string.IsNullOrEmpty(path))
                {
                    try { path = proc.MainModule?.FileName ?? string.Empty; }
                    catch { }
                }

                if (startTimeText.StartsWith("غير") || startTimeText.StartsWith("Unavailable"))
                {
                    try
                    {
                        var elapsed = DateTime.Now - proc.StartTime;
                        startTimeText = elapsed.TotalHours >= 1
                            ? L.T($"{proc.StartTime:HH:mm} (يعمل منذ {(int)elapsed.TotalHours}س {elapsed.Minutes}د)",
                                  $"{proc.StartTime:HH:mm} (running {(int)elapsed.TotalHours}h {elapsed.Minutes}m)")
                            : L.T($"{proc.StartTime:HH:mm} (يعمل منذ {Math.Max(1, elapsed.Minutes)} دقيقة)",
                                  $"{proc.StartTime:HH:mm} (running {Math.Max(1, elapsed.Minutes)}m)");
                    }
                    catch { }
                }
            }
            catch { }
        }

        return new ProcessDetailInfo
        {
            DisplayName = item.DisplayName,
            ProcessName = item.ProcessName,
            PrimaryPid = primaryPid,
            ExecutablePath = path,
            StartTimeText = startTimeText,
            ThreadCount = totalThreads
        };
    }

    public List<ProcessMemoryItem> GetTopProcesses(
        SystemMemorySnapshot snapshot,
        bool groupByName,
        IReadOnlyCollection<string>? whitelistedProcesses = null)
    {
        var whitelistSet = whitelistedProcesses != null
            ? new HashSet<string>(whitelistedProcesses, StringComparer.OrdinalIgnoreCase)
            : null;

        var rawEntries = new List<(int Pid, string Name, long WorkingSet, bool HasWindow)>();
        var processes = Process.GetProcesses();

        foreach (var proc in processes)
        {
            try
            {
                long ws = proc.WorkingSet64;
                if (ws <= 0) continue;

                string name = proc.ProcessName;
                bool hasWindow = false;
                try { hasWindow = proc.MainWindowHandle != IntPtr.Zero; }
                catch { }

                rawEntries.Add((proc.Id, name, ws, hasWindow));
            }
            catch { }
            finally { proc.Dispose(); }
        }

        double totalPhys = snapshot.TotalBytes > 0 ? snapshot.TotalBytes : 1.0;

        var groupedTotals = rawEntries
            .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.WorkingSet), StringComparer.OrdinalIgnoreCase);

        UpdateLeakTracker(groupedTotals);

        if (groupByName)
        {
            return rawEntries
                .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    long totalWs = g.Sum(x => x.WorkingSet);
                    bool anyWindow = g.Any(x => x.HasWindow);
                    string procName = g.First().Name;
                    var category = ClassifyProcess(procName, anyWindow);
                    bool isLeak = IsProcessLeaking(procName, category, totalWs, out long growthBytes);

                    return new ProcessMemoryItem
                    {
                        Key = procName.ToLowerInvariant(),
                        DisplayName = GetFriendlyName(procName),
                        ProcessName = procName,
                        ProcessCount = g.Count(),
                        ProcessIds = g.Select(x => x.Pid).ToList(),
                        WorkingSetBytes = totalWs,
                        ShareOfTotalRamPercent = (totalWs / totalPhys) * 100.0,
                        Category = category,
                        HasVisibleWindow = anyWindow,
                        IsWhitelisted = whitelistSet?.Contains(procName) == true,
                        IsPotentialLeak = isLeak,
                        LeakGrowthBytes = growthBytes
                    };
                })
                .OrderByDescending(p => p.WorkingSetBytes)
                .ToList();
        }
        else
        {
            return rawEntries
                .Select(e =>
                {
                    var category = ClassifyProcess(e.Name, e.HasWindow);
                    bool isLeak = IsProcessLeaking(e.Name, category, e.WorkingSet, out long growthBytes);
                    return new ProcessMemoryItem
                    {
                        Key = $"{e.Name.ToLowerInvariant()}_{e.Pid}",
                        DisplayName = $"{GetFriendlyName(e.Name)} (PID: {e.Pid})",
                        ProcessName = e.Name,
                        ProcessCount = 1,
                        ProcessIds = [e.Pid],
                        WorkingSetBytes = e.WorkingSet,
                        ShareOfTotalRamPercent = (e.WorkingSet / totalPhys) * 100.0,
                        Category = category,
                        HasVisibleWindow = e.HasWindow,
                        IsWhitelisted = whitelistSet?.Contains(e.Name) == true,
                        IsPotentialLeak = isLeak,
                        LeakGrowthBytes = growthBytes
                    };
                })
                .OrderByDescending(p => p.WorkingSetBytes)
                .ToList();
        }
    }

    private void UpdateLeakTracker(Dictionary<string, long> currentTotals)
    {
        const long SignificantDropBytes = 25L * 1024 * 1024;
        const long GrowthStepBytes = 2L * 1024 * 1024;

        var activeNames = new HashSet<string>(currentTotals.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var existing in _leakTracker.Keys.Where(k => !activeNames.Contains(k)).ToList())
            _leakTracker.Remove(existing);

        foreach (var (name, totalBytes) in currentTotals)
        {
            if (!_leakTracker.TryGetValue(name, out var state))
            {
                _leakTracker[name] = (totalBytes, totalBytes, 0);
                continue;
            }

            if (totalBytes + SignificantDropBytes < state.LastBytes)
                _leakTracker[name] = (totalBytes, totalBytes, 0);
            else if (totalBytes > state.LastBytes + GrowthStepBytes)
                _leakTracker[name] = (state.BaselineBytes, totalBytes, state.ConsecutiveGrowthCount + 1);
            else
                _leakTracker[name] = (state.BaselineBytes, totalBytes, state.ConsecutiveGrowthCount);
        }
    }

    private bool IsProcessLeaking(string processName, ProcessCategory category, long currentBytes, out long growthBytes)
    {
        growthBytes = 0;
        if (category == ProcessCategory.ProtectedSystem ||
            string.Equals(processName, "GameTunerApp", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(processName, "GamePulse", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!_leakTracker.TryGetValue(processName, out var state))
            return false;

        growthBytes = currentBytes - state.BaselineBytes;
        const long LeakThresholdGrowth = 250L * 1024 * 1024;
        return state.ConsecutiveGrowthCount >= 6 && growthBytes >= LeakThresholdGrowth;
    }

    public string BuildDiagnosticInsight(SystemMemorySnapshot snapshot, IReadOnlyList<ProcessMemoryItem> groupedProcesses)
    {
        if (groupedProcesses.Count == 0)
            return L.T("جارٍ تحليل استهلاك الذاكرة...", "Analyzing memory usage...");

        var leakingApp = groupedProcesses.FirstOrDefault(p => p.IsPotentialLeak);
        if (leakingApp != null)
        {
            return L.T(
                $"تنبيه ذكي: ارتفاع مستمر في استهلاك «{leakingApp.DisplayName}» ({leakingApp.LeakWarningText}). اضغط «تقليل» بجانبه لتحرير الذاكرة بأمان.",
                $"Smart alert: continuous memory growth in \"{leakingApp.DisplayName}\" ({leakingApp.LeakWarningText}). Click Trim next to it to safely reclaim memory.");
        }

        long browserBytes = groupedProcesses
            .Where(p => p.Category == ProcessCategory.Browser)
            .Sum(p => p.WorkingSetBytes);

        var topNonProtected = groupedProcesses.FirstOrDefault(p => !p.IsProtected);

        if (snapshot.UsagePercent >= 85)
        {
            if (topNonProtected != null)
            {
                return L.T(
                    $"استهلاك الرام مرتفع ({snapshot.UsagePercent:F0}%). الأعلى استهلاكاً: {topNonProtected.DisplayName} ({topNonProtected.FormattedMemory}). اضغط «تحسين الرام الآن» لتحرير الذاكرة بأمان.",
                    $"High RAM usage ({snapshot.UsagePercent:F0}%). Top consumer: {topNonProtected.DisplayName} ({topNonProtected.FormattedMemory}). Click \"Optimize RAM now\" to safely free memory.");
            }
            return L.T(
                $"استهلاك الرام مرتفع ({snapshot.UsagePercent:F0}%). يُنصح بتحسين الرام الآن.",
                $"High RAM usage ({snapshot.UsagePercent:F0}%). Optimizing RAM now is recommended.");
        }

        if (browserBytes > 0 && snapshot.UsedBytes > 0 && (double)browserBytes / snapshot.UsedBytes >= 0.25)
        {
            string bStr = ProcessMemoryItem.FormatBytes((ulong)browserBytes);
            return L.T(
                $"المتصفحات تستهلك حالياً {bStr} من الرام. يمكنك تقليلها بضغطة زر دون إغلاق التبويبات.",
                $"Browsers currently use {bStr} of RAM. You can trim them in one click without closing tabs.");
        }

        if (snapshot.UsagePercent >= 65)
        {
            string topInfo = topNonProtected != null
                ? L.T($" الأعلى استهلاكاً: {topNonProtected.DisplayName} ({topNonProtected.FormattedMemory}).",
                      $" Top consumer: {topNonProtected.DisplayName} ({topNonProtected.FormattedMemory}).")
                : string.Empty;
            return L.T(
                $"استهلاك الرام متوسط ({snapshot.UsagePercent:F0}%).{topInfo}",
                $"Moderate RAM usage ({snapshot.UsagePercent:F0}%).{topInfo}");
        }

        return L.T(
            $"الذاكرة في حالة ممتازة ({snapshot.UsagePercent:F0}% مستخدم، و{ProcessMemoryItem.FormatBytes(snapshot.AvailableBytes)} متاحة للعب).",
            $"Memory is in great shape ({snapshot.UsagePercent:F0}% used, {ProcessMemoryItem.FormatBytes(snapshot.AvailableBytes)} available for gaming).");
    }

    public static ProcessCategory ClassifyProcess(string processName, bool hasVisibleWindow)
    {
        if (ProtectedSystemProcesses.Contains(processName)) return ProcessCategory.ProtectedSystem;
        if (BrowserProcesses.Contains(processName)) return ProcessCategory.Browser;
        if (hasVisibleWindow || FriendlyNames.ContainsKey(processName)) return ProcessCategory.UserApp;
        return ProcessCategory.Background;
    }

    public static string GetFriendlyName(string processName)
    {
        return FriendlyNames.TryGetValue(processName, out var friendly) ? friendly : processName;
    }
}
