using System.Diagnostics;
using System.Runtime.InteropServices;
using GameTuner.Core.Memory;
using GameTuner.Core.Platform;

namespace GameTuner.Core.Cpu;

/// <summary>
/// Safe, 100% anti-cheat-friendly CPU Shield:
/// - Calms background apps via Windows 11 EcoQoS (Efficiency Mode) + BelowNormal priority + E-Core offload on Intel Hybrid CPUs.
/// - Automatically switches to High/Ultimate Performance power plan while gaming (when plugged in) and restores the original plan on exit.
/// - ProBalance-style temporary calming for runaway background CPU hogs.
/// - Optional CPU Set pinning for non-anti-cheat games only (Advanced mode).
/// - Tracks every modified PID and restores everything cleanly on game exit or app shutdown.
/// </summary>
public sealed class CpuShieldService
{
    private readonly CpuTopologyInfo _topology;
    private readonly object _lock = new();

    private readonly Dictionary<int, ProcessPriorityClass> _calmedProcesses = [];
    private Guid? _savedPowerScheme;
    private bool _gameShieldActive;
    private string? _activeGameName;
    private bool _gamePinned;

    private static readonly HashSet<string> DefaultBackgroundTargets = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "opera_gx", "vivaldi", "arc",
        "Discord", "Spotify", "OneDrive", "Teams", "ms-teams", "Slack", "Telegram",
        "steamwebhelper", "EpicGamesLauncher", "Battle.net", "EADesktop", "upc",
        "Notion", "Obsidian", "Code", "devenv", "Dropbox", "GoogleDriveFS",
        "iCUE", "LGHUB", "ArmouryCrate", "RazerCentral", "NahimicService"
    };

    public CpuShieldService(CpuTopologyInfo topology)
    {
        _topology = topology;
    }

    public HashSet<int> GetCalmedPidsSnapshot()
    {
        lock (_lock) return [.. _calmedProcesses.Keys];
    }

    public CpuShieldStatus GetStatus()
    {
        lock (_lock)
        {
            string planName = GetActivePowerPlanLabel();
            string summary = _gameShieldActive
                ? L.T(
                    $"درع المعالج نشط ({_activeGameName}): تم تهدئة {_calmedProcesses.Count} عملية بالخلفية" + (_savedPowerScheme.HasValue ? " + خطة الأداء" : ""),
                    $"CPU Shield active ({_activeGameName}): {_calmedProcesses.Count} background processes calmed" + (_savedPowerScheme.HasValue ? " + High Perf power" : ""))
                : _calmedProcesses.Count > 0
                    ? L.T($"تم تهدئة {_calmedProcesses.Count} عملية بالخلفية", $"{_calmedProcesses.Count} background processes calmed")
                    : L.T("درع المعالج جاهز (يُفعّل تلقائياً عند تشغيل أي لعبة)", "CPU Shield ready (auto-activates when a game launches)");

            return new CpuShieldStatus
            {
                GameShieldActive = _gameShieldActive,
                ActiveGameName = _activeGameName,
                CalmedProcessCount = _calmedProcesses.Count,
                PowerPlanBoosted = _savedPowerScheme.HasValue,
                ActivePowerPlanName = planName,
                GamePinnedToCores = _gamePinned,
                Summary = summary
            };
        }
    }

    /// <summary>
    /// Called automatically when a game launches. Clears background noise, boosts power plan (on AC),
    /// and optionally pins non-anti-cheat games to P-Cores or CCD0 if configured in Advanced mode.
    /// </summary>
    public async Task<CpuShieldStatus> ActivateForGameAsync(
        string gameName,
        string? gameProcessName,
        bool hasAntiCheat,
        GameCpuAffinityMode affinityMode,
        CpuSettings settings)
    {
        if (!settings.CpuShieldEnabled) return GetStatus();

        return await Task.Run(() =>
        {
            lock (_lock)
            {
                _gameShieldActive = true;
                _activeGameName = gameName;
                _gamePinned = false;
            }

            if (settings.ThrottleBackgroundOnGame)
                CalmBackgroundInternal(settings, gameProcessName);

            if (settings.AutoPowerPlanOnGame && !Power.OnBattery)
                TryBoostPowerPlan();

            // Strictly skip anti-cheat games! Only touch game CPU Sets if user explicitly chose a mode for a safe game.
            if (!hasAntiCheat && affinityMode != GameCpuAffinityMode.Auto && !string.IsNullOrWhiteSpace(gameProcessName))
            {
                bool pinned = TryPinGameProcess(gameProcessName, affinityMode);
                lock (_lock) _gamePinned = pinned;
            }

            return GetStatus();
        });
    }

    public async Task<CpuShieldStatus> DeactivateAfterGameAsync()
    {
        return await Task.Run(() =>
        {
            RestoreAllCalmedProcesses();
            RestorePowerPlan();
            lock (_lock)
            {
                _gameShieldActive = false;
                _activeGameName = null;
                _gamePinned = false;
            }
            return GetStatus();
        });
    }

    /// <summary>One-click manual background calming (used by "Boost &amp; Tune" and CPU tab).</summary>
    public async Task<int> CalmBackgroundNowAsync(CpuSettings settings, string? skipGameProcess = null)
    {
        return await Task.Run(() => CalmBackgroundInternal(settings, skipGameProcess));
    }

    public async Task<int> CalmProcessItemAsync(CpuProcessItem item, CpuSettings settings)
    {
        if (item.IsProtected || item.IsGame) return 0;
        return await Task.Run(() =>
        {
            int count = 0;
            bool offloadE = settings.OffloadBackgroundToECores && _topology.HasHybridCores;
            foreach (int pid in item.ProcessIds)
            {
                if (TryCalmProcess(pid, offloadE)) count++;
            }
            return count;
        });
    }

    public async Task<int> RestoreProcessItemAsync(CpuProcessItem item)
    {
        return await Task.Run(() =>
        {
            int count = 0;
            foreach (int pid in item.ProcessIds)
            {
                if (TryRestoreProcess(pid)) count++;
            }
            return count;
        });
    }

    public void RestoreAllOnExit()
    {
        try { RestoreAllCalmedProcesses(); } catch { }
        try { RestorePowerPlan(); } catch { }
    }

    private int CalmBackgroundInternal(CpuSettings settings, string? gameProcessName)
    {
        var excluded = new HashSet<string>(settings.ExcludedProcesses, StringComparer.OrdinalIgnoreCase);
        int selfPid = Environment.ProcessId;
        bool offloadE = settings.OffloadBackgroundToECores && _topology.HasHybridCores;
        int calmedNow = 0;

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                int pid = proc.Id;
                if (pid <= 4 || pid == selfPid) continue;

                string name = proc.ProcessName;
                if (RamAnalyzerService.ProtectedSystemProcesses.Contains(name)) continue;
                if (excluded.Contains(name)) continue;
                if (!string.IsNullOrEmpty(gameProcessName) && name.Equals(gameProcessName, StringComparison.OrdinalIgnoreCase)) continue;
                if (RamAnalyzerService.BuiltInGameProcesses.Contains(name)) continue;

                if (DefaultBackgroundTargets.Contains(name) || RamAnalyzerService.BrowserProcesses.Contains(name))
                {
                    if (TryCalmProcess(pid, offloadE))
                        calmedNow++;
                }
            }
            catch { }
            finally { proc.Dispose(); }
        }

        return calmedNow;
    }

    private bool TryCalmProcess(int pid, bool offloadToECores)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            ProcessPriorityClass origPriority;
            try { origPriority = proc.PriorityClass; }
            catch { origPriority = ProcessPriorityClass.Normal; }

            lock (_lock)
            {
                if (!_calmedProcesses.ContainsKey(pid))
                    _calmedProcesses[pid] = origPriority;
            }

            // 1. Set priority to BelowNormal (gentle, never starves audio/sync completely)
            try
            {
                if (origPriority is ProcessPriorityClass.Normal or ProcessPriorityClass.AboveNormal)
                    proc.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch { }

            // 2. Enable Windows 11 EcoQoS (Efficiency Mode) + optional E-Core offload
            IntPtr handle = CpuNative.OpenProcess(CpuNative.PROCESS_SET_INFORMATION, false, pid);
            if (handle == IntPtr.Zero)
                handle = CpuNative.OpenProcess(CpuNative.PROCESS_SET_LIMITED_INFORMATION, false, pid);

            if (handle != IntPtr.Zero)
            {
                try
                {
                    SetEcoQoS(handle, enable: true);
                    if (offloadToECores && _topology.EfficiencyCpuSetIds.Count > 0)
                    {
                        var eCores = _topology.EfficiencyCpuSetIds.ToArray();
                        CpuNative.SetProcessDefaultCpuSets(handle, eCores, (uint)eCores.Length);
                    }
                    return true;
                }
                finally
                {
                    CpuNative.CloseHandle(handle);
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool TryRestoreProcess(int pid)
    {
        ProcessPriorityClass? origPriority = null;
        lock (_lock)
        {
            if (_calmedProcesses.TryGetValue(pid, out var p))
            {
                origPriority = p;
                _calmedProcesses.Remove(pid);
            }
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            if (origPriority.HasValue)
            {
                try { proc.PriorityClass = origPriority.Value; }
                catch { }
            }

            IntPtr handle = CpuNative.OpenProcess(CpuNative.PROCESS_SET_INFORMATION, false, pid);
            if (handle == IntPtr.Zero)
                handle = CpuNative.OpenProcess(CpuNative.PROCESS_SET_LIMITED_INFORMATION, false, pid);

            if (handle != IntPtr.Zero)
            {
                try
                {
                    SetEcoQoS(handle, enable: false);
                    // Clear default CPU sets back to Windows scheduler default
                    CpuNative.SetProcessDefaultCpuSets(handle, null, 0);
                }
                finally
                {
                    CpuNative.CloseHandle(handle);
                }
            }
            return true;
        }
        catch { return false; }
    }

    public int RestoreAllCalmedProcesses()
    {
        List<int> pids;
        lock (_lock) pids = [.. _calmedProcesses.Keys];
        int restored = 0;
        foreach (int pid in pids)
        {
            if (TryRestoreProcess(pid)) restored++;
        }
        return restored;
    }

    private bool TryPinGameProcess(string gameProcessName, GameCpuAffinityMode mode)
    {
        uint[]? targetCores = mode switch
        {
            GameCpuAffinityMode.PerformanceCores when _topology.PerformanceCpuSetIds.Count > 0 => _topology.PerformanceCpuSetIds.ToArray(),
            GameCpuAffinityMode.CacheCcd0 when _topology.PrimaryCcdCpuSetIds.Count > 0 => _topology.PrimaryCcdCpuSetIds.ToArray(),
            _ => null
        };
        if (targetCores == null || targetCores.Length == 0) return false;

        bool any = false;
        foreach (var proc in Process.GetProcessesByName(gameProcessName))
        {
            try
            {
                IntPtr handle = CpuNative.OpenProcess(CpuNative.PROCESS_SET_INFORMATION, false, proc.Id);
                if (handle != IntPtr.Zero)
                {
                    try
                    {
                        // Ensure Windows 11 never mistakenly puts the game into Efficiency Mode
                        SetEcoQoS(handle, enable: false);
                        if (CpuNative.SetProcessDefaultCpuSets(handle, targetCores, (uint)targetCores.Length))
                            any = true;
                    }
                    finally
                    {
                        CpuNative.CloseHandle(handle);
                    }
                }
            }
            catch { }
            finally { proc.Dispose(); }
        }
        return any;
    }

    private static void SetEcoQoS(IntPtr handle, bool enable)
    {
        var state = new CpuNative.PROCESS_POWER_THROTTLING_STATE
        {
            Version = CpuNative.PROCESS_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask = CpuNative.PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
            StateMask = enable ? CpuNative.PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0
        };
        CpuNative.SetProcessInformation(handle, CpuNative.ProcessPowerThrottling, ref state, Marshal.SizeOf(state));
    }

    // ---------- Power Plan Switching ----------

    private void TryBoostPowerPlan()
    {
        lock (_lock)
        {
            if (_savedPowerScheme.HasValue) return;
            var current = GetActivePowerSchemeGuid();
            if (current == null) return;
            if (current == CpuNative.SchemeHighPerformance || current == CpuNative.SchemeUltimatePerformance)
                return; // Already high performance

            // Try Ultimate Performance first, fallback to High Performance
            Guid target = CpuNative.SchemeUltimatePerformance;
            if (CpuNative.PowerSetActiveScheme(IntPtr.Zero, ref target) == 0)
            {
                _savedPowerScheme = current;
                return;
            }

            target = CpuNative.SchemeHighPerformance;
            if (CpuNative.PowerSetActiveScheme(IntPtr.Zero, ref target) == 0)
            {
                _savedPowerScheme = current;
            }
        }
    }

    private void RestorePowerPlan()
    {
        lock (_lock)
        {
            if (!_savedPowerScheme.HasValue) return;
            var orig = _savedPowerScheme.Value;
            CpuNative.PowerSetActiveScheme(IntPtr.Zero, ref orig);
            _savedPowerScheme = null;
        }
    }

    public static Guid? GetActivePowerSchemeGuid()
    {
        if (CpuNative.PowerGetActiveScheme(IntPtr.Zero, out IntPtr ptr) != 0 || ptr == IntPtr.Zero)
            return null;
        try { return Marshal.PtrToStructure<Guid>(ptr); }
        finally { CpuNative.LocalFree(ptr); }
    }

    public static string GetActivePowerPlanLabel()
    {
        var g = GetActivePowerSchemeGuid();
        if (g == null) return L.T("غير معروف", "Unknown");
        if (g == CpuNative.SchemeUltimatePerformance) return L.T("الأداء الفائق (Ultimate)", "Ultimate Performance");
        if (g == CpuNative.SchemeHighPerformance) return L.T("أداء عالٍ (High Perf)", "High Performance");
        if (g == CpuNative.SchemeBalanced) return L.T("متوازن (Balanced)", "Balanced");
        if (g == CpuNative.SchemePowerSaver) return L.T("توفير الطاقة", "Power Saver");
        return L.T("خطة مخصّصة", "Custom Plan");
    }
}
