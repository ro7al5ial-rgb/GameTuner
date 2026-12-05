namespace GameTuner.Core.Cpu;

public enum CpuArchitectureKind
{
    Standard,
    IntelHybrid,
    AmdMultiCcd
}

public enum GameCpuAffinityMode
{
    Auto = 0,
    PerformanceCores = 1,
    CacheCcd0 = 2
}

public sealed class CpuCoreUnit
{
    public uint CpuSetId { get; init; }
    public byte LogicalIndex { get; init; }
    public byte CoreIndex { get; init; }
    public byte LastLevelCacheIndex { get; init; }
    public byte EfficiencyClass { get; init; }
    public bool IsPerformanceCore { get; init; }
    public bool IsPrimaryCcd { get; init; }

    public string ShortLabel => IsPerformanceCore
        ? $"P{LogicalIndex}"
        : $"E{LogicalIndex}";

    public string BadgeColor => IsPerformanceCore ? "#6F8BF2" : "#2A9670";
}

public sealed class CpuTopologyInfo
{
    public CpuArchitectureKind Architecture { get; init; } = CpuArchitectureKind.Standard;
    public int TotalLogicalCores { get; init; }
    public int TotalPhysicalCores { get; init; }
    public int PerformanceLogicalCount { get; init; }
    public int EfficiencyLogicalCount { get; init; }
    public int CcdCount { get; init; }
    public List<uint> PerformanceCpuSetIds { get; init; } = [];
    public List<uint> EfficiencyCpuSetIds { get; init; } = [];
    public List<uint> PrimaryCcdCpuSetIds { get; init; } = [];
    public List<CpuCoreUnit> Cores { get; init; } = [];

    public bool HasHybridCores => Architecture == CpuArchitectureKind.IntelHybrid && EfficiencyCpuSetIds.Count > 0 && PerformanceCpuSetIds.Count > 0;
    public bool HasMultipleCcds => CcdCount > 1 && PrimaryCcdCpuSetIds.Count > 0;

    public string SummaryText => Architecture switch
    {
        CpuArchitectureKind.IntelHybrid => L.T(
            $"معالج هجين: {PerformanceLogicalCount} خيط أداء (P-Cores) + {EfficiencyLogicalCount} نواة كفاءة (E-Cores)",
            $"Hybrid CPU: {PerformanceLogicalCount} P-Core threads + {EfficiencyLogicalCount} E-Cores"),
        CpuArchitectureKind.AmdMultiCcd => L.T(
            $"معالج متعدد الشرائح: {TotalPhysicalCores} نواة / {TotalLogicalCores} خيط عبر {CcdCount} CCDs",
            $"Multi-CCD CPU: {TotalPhysicalCores} cores / {TotalLogicalCores} threads across {CcdCount} CCDs"),
        _ => L.T(
            $"معالج قياسي: {TotalPhysicalCores} نواة / {TotalLogicalCores} خيط",
            $"Standard CPU: {TotalPhysicalCores} cores / {TotalLogicalCores} threads")
    };
}

public sealed class CpuProcessItem
{
    public required string ProcessName { get; init; }
    public required string DisplayName { get; init; }
    public List<int> ProcessIds { get; init; } = [];
    public int ProcessCount { get; init; }
    public double CpuPercent { get; init; }
    public bool IsProtected { get; init; }
    public bool IsGame { get; set; }
    public bool IsCalmedByShield { get; set; }
    public bool IsCpuHog { get; set; }
    public bool IsExcluded { get; set; }

    public string FormattedCpu => $"{CpuPercent:F1}%";
    public string StatusBadge => IsGame
        ? L.T("🎮 لعبة نشطة", "🎮 Active game")
        : IsCalmedByShield
            ? L.T("🍃 مهدّأ (EcoQoS)", "🍃 Calmed (EcoQoS)")
            : IsCpuHog
                ? L.T("⚠ استهلاك عالٍ", "⚠ High CPU")
                : IsProtected
                    ? L.T("🛡 نظام محمي", "🛡 System")
                    : L.T("عادي", "Normal");

    public string StatusColor => IsGame ? "#6F8BF2"
        : IsCalmedByShield ? "#2A9670"
        : IsCpuHog ? "#D06A22"
        : "#7A7FA3";

    public bool CanCalm => !IsProtected && !IsGame && !IsCalmedByShield;
    public bool CanRestore => IsCalmedByShield;
}

public sealed class CpuSnapshot
{
    public double TotalUsagePercent { get; init; }
    public List<CpuProcessItem> TopProcesses { get; init; } = [];
    public CpuProcessItem? TopHog { get; init; }
    public DateTime CapturedAt { get; init; } = DateTime.Now;
}

public sealed class CpuShieldStatus
{
    public bool GameShieldActive { get; init; }
    public string? ActiveGameName { get; init; }
    public int CalmedProcessCount { get; init; }
    public bool PowerPlanBoosted { get; init; }
    public string ActivePowerPlanName { get; init; } = string.Empty;
    public bool GamePinnedToCores { get; init; }
    public string Summary { get; init; } = string.Empty;
}

public sealed class CpuSettings
{
    /// <summary>Master switch (shown in Basic &amp; Advanced): automatically calms background apps &amp; boosts power plan during gaming.</summary>
    public bool CpuShieldEnabled { get; set; } = true;
    public bool ThrottleBackgroundOnGame { get; set; } = true;
    public bool OffloadBackgroundToECores { get; set; } = true;
    public bool AutoPowerPlanOnGame { get; set; } = true;
    public bool AutoProBalanceEnabled { get; set; } = true;
    public int CpuHogThresholdPercent { get; set; } = 20;

    /// <summary>Quiet shader build: pause CPU turbo while a game compiles shaders (heavy CPU, idle GPU).</summary>
    public bool ShaderQuietEnabled { get; set; } = true;
    /// <summary>Also treat any heavy non-game app with an idle GPU as a quiet phase (off = games only).</summary>
    public bool ShaderQuietAnyApp { get; set; }
    /// <summary>
    /// "Maximum processor state" used during the quiet phase: 99 = turbo off (light),
    /// 85 = turbo off + ~15% lower clock (medium), 70 = ~30% lower clock (strong, coolest).
    /// </summary>
    public int ShaderQuietMaxProcessorPercent { get; set; } = 85;

    /// <summary>Processes that CPU Shield will never throttle (e.g., OBS Studio, voice/audio tools).</summary>
    public List<string> ExcludedProcesses { get; set; } = ["obs64", "obs32", "Streamlabs OBS"];

    /// <summary>Per-game CPU Set pinning (Advanced mode, strictly skipped for anti-cheat games).</summary>
    public Dictionary<string, GameCpuAffinityMode> PerGameAffinity { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
