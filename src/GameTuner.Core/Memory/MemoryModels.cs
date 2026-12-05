namespace GameTuner.Core.Memory;

public enum ProcessCategory
{
    UserApp,
    Browser,
    Background,
    ProtectedSystem
}

public sealed class SystemMemorySnapshot
{
    public ulong TotalBytes { get; init; }
    public ulong AvailableBytes { get; init; }
    public ulong UsedBytes => TotalBytes > AvailableBytes ? TotalBytes - AvailableBytes : 0;
    public double UsagePercent => TotalBytes > 0 ? (double)UsedBytes / TotalBytes * 100.0 : 0.0;
    public ulong CachedBytes { get; init; }
    public ulong KernelPagedBytes { get; init; }
    public ulong KernelNonPagedBytes { get; init; }
    public ulong CommitUsedBytes { get; init; }
    public ulong CommitLimitBytes { get; init; }
    public uint ProcessCount { get; init; }
    public uint ThreadCount { get; init; }
    public DateTime CapturedAt { get; init; } = DateTime.Now;
}

public sealed class RamHardwareInfo
{
    public string MemoryType { get; init; } = L.T("غير معروف", "Unknown");
    public int SpeedMHz { get; init; }
    public int UsedSlots { get; init; }
    public int TotalSlots { get; init; }
    public List<RamStickInfo> Sticks { get; init; } = [];
}

public sealed class RamStickInfo
{
    public string SlotLabel { get; init; } = string.Empty;
    public ulong SizeBytes { get; init; }
    public int SpeedMHz { get; init; }
    public string MemoryType { get; init; } = string.Empty;
    public string FormattedSize => ProcessMemoryItem.FormatBytes(SizeBytes);
}

public sealed class ProcessDetailInfo
{
    public string DisplayName { get; init; } = string.Empty;
    public string ProcessName { get; init; } = string.Empty;
    public int PrimaryPid { get; init; }
    public string ExecutablePath { get; init; } = string.Empty;
    public string StartTimeText { get; init; } = string.Empty;
    public int ThreadCount { get; init; }
    public bool HasExecutablePath => !string.IsNullOrWhiteSpace(ExecutablePath);
}

public sealed class StartupAppItem
{
    public required string Name { get; init; }
    public required string Command { get; init; }
    public required string Source { get; init; }
    public bool IsEnabled { get; set; }
    public bool CanModify { get; init; }
    public bool IsProtected { get; init; }
    public string StatusLabel => IsEnabled ? L.T("مفعّل", "Enabled") : L.T("معطّل", "Disabled");
    public string StatusColor => IsEnabled ? "#2A9670" : "#7A7FA3";
    public string ToggleLabel => IsEnabled ? L.T("تعطيل", "Disable") : L.T("تفعيل", "Enable");
}

public sealed class ProcessMemoryItem
{
    public required string Key { get; init; }
    public required string DisplayName { get; init; }
    public required string ProcessName { get; init; }
    public int ProcessCount { get; init; }
    public List<int> ProcessIds { get; init; } = [];
    public long WorkingSetBytes { get; init; }
    public double ShareOfTotalRamPercent { get; init; }
    public ProcessCategory Category { get; init; }
    public bool IsProtected => Category == ProcessCategory.ProtectedSystem;
    public bool IsWhitelisted { get; set; }
    public bool CanWhitelist => !IsProtected;
    public bool CanCloseSafely => !IsProtected && HasVisibleWindow;
    public bool HasVisibleWindow { get; init; }
    public bool IsPotentialLeak { get; set; }
    public long LeakGrowthBytes { get; set; }

    public string FormattedMemory => FormatBytes((ulong)Math.Max(0, WorkingSetBytes));
    public string FormattedShare => $"{ShareOfTotalRamPercent:F1}%";
    public string LeakWarningText => IsPotentialLeak
        ? L.T($"⚠ نمو مستمر (+{FormatBytes((ulong)Math.Max(0, LeakGrowthBytes))})",
              $"⚠ Growing (+{FormatBytes((ulong)Math.Max(0, LeakGrowthBytes))})")
        : string.Empty;

    public string ProcessCountLabel => ProcessCount > 1
        ? L.T($"{ProcessCount} عمليات", $"{ProcessCount} processes")
        : L.T("عملية واحدة", "1 process");

    public string WhitelistLabel => IsWhitelisted
        ? L.T("مستثنى", "Exempt")
        : L.T("استثناء", "Exempt");

    public string CategoryLabel => Category switch
    {
        ProcessCategory.Browser => L.T("متصفح", "Browser"),
        ProcessCategory.UserApp => L.T("تطبيق", "App"),
        ProcessCategory.Background => L.T("خلفية", "Background"),
        ProcessCategory.ProtectedSystem => L.T("نظام (محمي)", "System (Protected)"),
        _ => L.T("تطبيق", "App")
    };

    public string CategoryBadgeColor => Category switch
    {
        ProcessCategory.Browser => "#5B8FE8",
        ProcessCategory.UserApp => "#2A9670",
        ProcessCategory.Background => "#D06A22",
        ProcessCategory.ProtectedSystem => "#7A7FA3",
        _ => "#7A7FA3"
    };

    public static string FormatBytes(ulong bytes)
    {
        const double KB = 1024.0;
        const double MB = KB * 1024.0;
        const double GB = MB * 1024.0;

        if (bytes >= GB) return $"{bytes / GB:F2} GB";
        if (bytes >= MB) return $"{bytes / MB:F0} MB";
        if (bytes >= KB) return $"{bytes / KB:F0} KB";
        return $"{bytes} B";
    }
}

public sealed class OptimizationResult
{
    public ulong UsedBeforeBytes { get; init; }
    public ulong UsedAfterBytes { get; init; }
    public long FreedBytes => UsedBeforeBytes > UsedAfterBytes
        ? (long)(UsedBeforeBytes - UsedAfterBytes)
        : 0;
    public int OptimizedProcessesCount { get; init; }
    public int SkippedProtectedCount { get; init; }
    public int SkippedWhitelistedCount { get; init; }
    public bool StandbyCleared { get; init; }
    public TimeSpan Duration { get; init; }
    public string SummaryMessage { get; init; } = string.Empty;
}

public sealed class OptimizationHistoryEntry
{
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string Trigger { get; set; } = "يدوي";
    public long FreedBytes { get; set; }
    public int OptimizedProcessesCount { get; set; }
    public bool StandbyCleared { get; set; }

    public string FormattedTime => Timestamp.ToString("HH:mm:ss");
    public string FormattedDate => Timestamp.ToString("yyyy/MM/dd");
    public string FormattedFreed => FreedBytes > 0
        ? ProcessMemoryItem.FormatBytes((ulong)FreedBytes)
        : L.T("محسّنة مسبقاً", "Already optimal");
    public string DetailsText => StandbyCleared
        ? L.T($"{OptimizedProcessesCount} عملية + ذاكرة الانتظار", $"{OptimizedProcessesCount} processes + Standby")
        : L.T($"{OptimizedProcessesCount} عملية", $"{OptimizedProcessesCount} processes");
}

public sealed class MemorySettings
{
    public bool GroupByName { get; set; } = true;
    public bool AutoOptimizeEnabled { get; set; } = false;
    public int AutoOptimizeThresholdPercent { get; set; } = 85;
    public int AutoOptimizeCooldownMinutes { get; set; } = 3;
    public bool GlobalHotkeyEnabled { get; set; } = true;
    public bool GameModeEnabled { get; set; } = false;
    public bool GameModeAutoActivated { get; set; } = false;
    public bool AutoGameDetectionEnabled { get; set; } = true;
    public bool ShowMiniWidget { get; set; } = false;
    public List<string> WhitelistedProcesses { get; set; } = [];
    public List<string> TrackedGames { get; set; } = [];
    public DateTime DailyStatsDate { get; set; } = DateTime.Today;
    public long TotalFreedTodayBytes { get; set; }
    public int TotalOptimizationsToday { get; set; }
    public List<OptimizationHistoryEntry> History { get; set; } = [];
}
