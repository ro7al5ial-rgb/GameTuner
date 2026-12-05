using System.Diagnostics;
using GameTuner.Core.Memory;

namespace GameTuner.Core.Cpu;

/// <summary>
/// Lightweight real-time CPU usage monitor using GetSystemTimes + per-process delta tracking.
/// Detects background CPU hogs continuously consuming high CPU.
/// </summary>
public sealed class CpuMonitorService
{
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasSystemSample;

    private readonly Dictionary<int, (TimeSpan TotalProcTime, DateTime SampledAt)> _prevProcTimes = [];
    private readonly Dictionary<string, int> _hogStreak = new(StringComparer.OrdinalIgnoreCase);

    public double SampleSystemCpuPercent()
    {
        if (!CpuNative.GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
            return 0;

        ulong idle = idleFt.ToUInt64();
        ulong kernel = kernelFt.ToUInt64();
        ulong user = userFt.ToUInt64();

        if (!_hasSystemSample)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasSystemSample = true;
            return 0;
        }

        ulong idleDelta = idle >= _prevIdle ? idle - _prevIdle : 0;
        ulong kernelDelta = kernel >= _prevKernel ? kernel - _prevKernel : 0;
        ulong userDelta = user >= _prevUser ? user - _prevUser : 0;

        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;

        ulong totalDelta = kernelDelta + userDelta;
        if (totalDelta == 0) return 0;

        double busy = totalDelta > idleDelta ? totalDelta - idleDelta : 0;
        return Math.Clamp(busy / totalDelta * 100.0, 0.0, 100.0);
    }

    public CpuSnapshot CaptureSnapshot(
        int hogThresholdPercent,
        IReadOnlySet<int> calmedPids,
        IReadOnlyCollection<string> excludedProcesses,
        string? runningGameProcessName = null)
    {
        double totalCpu = SampleSystemCpuPercent();
        var now = DateTime.UtcNow;
        int cpuCount = Math.Max(1, Environment.ProcessorCount);
        int selfPid = Environment.ProcessId;

        var excludedSet = new HashSet<string>(excludedProcesses, StringComparer.OrdinalIgnoreCase);
        var seenPids = new HashSet<int>();
        var grouped = new Dictionary<string, (List<int> Pids, double CpuPct, bool AnyCalmed)>(StringComparer.OrdinalIgnoreCase);

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                int pid = proc.Id;
                if (pid <= 4) continue;
                seenPids.Add(pid);

                TimeSpan totalTime;
                try { totalTime = proc.TotalProcessorTime; }
                catch { continue; }

                double pct = 0;
                if (_prevProcTimes.TryGetValue(pid, out var prev))
                {
                    double wallMs = (now - prev.SampledAt).TotalMilliseconds;
                    if (wallMs > 100)
                    {
                        double cpuMs = (totalTime - prev.TotalProcTime).TotalMilliseconds;
                        pct = Math.Clamp(cpuMs / (wallMs * cpuCount) * 100.0, 0.0, 100.0);
                    }
                }
                _prevProcTimes[pid] = (totalTime, now);

                string name = proc.ProcessName;
                if (pid == selfPid) continue;

                if (!grouped.TryGetValue(name, out var agg))
                    agg = ([], 0, false);

                agg.Pids.Add(pid);
                agg.CpuPct += pct;
                if (calmedPids.Contains(pid)) agg.AnyCalmed = true;
                grouped[name] = agg;
            }
            catch { }
            finally { proc.Dispose(); }
        }

        // Cleanup exited PIDs
        foreach (var oldPid in _prevProcTimes.Keys.Where(id => !seenPids.Contains(id)).ToList())
            _prevProcTimes.Remove(oldPid);

        // Update hog streak tracker
        var activeNames = new HashSet<string>(grouped.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var old in _hogStreak.Keys.Where(k => !activeNames.Contains(k)).ToList())
            _hogStreak.Remove(old);

        var items = new List<CpuProcessItem>();
        foreach (var (name, agg) in grouped)
        {
            bool isProtected = RamAnalyzerService.ProtectedSystemProcesses.Contains(name);
            bool isGame = !string.IsNullOrEmpty(runningGameProcessName) &&
                          name.Equals(runningGameProcessName, StringComparison.OrdinalIgnoreCase);
            bool isExcluded = excludedSet.Contains(name);

            if (!isProtected && !isGame && !isExcluded && agg.CpuPct >= hogThresholdPercent)
                _hogStreak[name] = _hogStreak.GetValueOrDefault(name) + 1;
            else
                _hogStreak[name] = 0;

            bool isHog = _hogStreak.GetValueOrDefault(name) >= 2;

            if (agg.CpuPct >= 0.3 || agg.AnyCalmed || isHog || isGame)
            {
                items.Add(new CpuProcessItem
                {
                    ProcessName = name,
                    DisplayName = RamAnalyzerService.GetFriendlyName(name),
                    ProcessIds = agg.Pids,
                    ProcessCount = agg.Pids.Count,
                    CpuPercent = Math.Min(100.0, agg.CpuPct),
                    IsProtected = isProtected,
                    IsGame = isGame,
                    IsCalmedByShield = agg.AnyCalmed,
                    IsCpuHog = isHog,
                    IsExcluded = isExcluded
                });
            }
        }

        var ordered = items.OrderByDescending(i => i.CpuPercent).Take(40).ToList();
        var topHog = ordered.FirstOrDefault(i => i.IsCpuHog && !i.IsCalmedByShield);

        return new CpuSnapshot
        {
            TotalUsagePercent = totalCpu,
            TopProcesses = ordered,
            TopHog = topHog,
            CapturedAt = DateTime.Now
        };
    }
}
