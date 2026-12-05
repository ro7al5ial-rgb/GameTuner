using GameTuner.Core.Cpu;
using GameTuner.Core.Platform;
using Xunit;

namespace GameTuner.Core.Tests;

public class CpuIntegrationTests
{
    [Fact]
    public void CpuTopologyService_DetectsValidCores()
    {
        var topo = CpuTopologyService.Detect();
        Assert.True(topo.TotalLogicalCores >= 1);
        Assert.True(topo.TotalPhysicalCores >= 1);
        Assert.False(string.IsNullOrWhiteSpace(topo.SummaryText));
    }

    [Fact]
    public void CpuMonitorService_ReturnsBoundedSystemUsage()
    {
        var mon = new CpuMonitorService();
        double first = mon.SampleSystemCpuPercent();
        Thread.Sleep(50);
        double second = mon.SampleSystemCpuPercent();
        Assert.InRange(first, 0.0, 100.0);
        Assert.InRange(second, 0.0, 100.0);
    }

    [Fact]
    public void CpuSettingsService_PersistsSettingsAndPerGameAffinity()
    {
        using var tmp = new TempDir();
        var svc = new CpuSettingsService(tmp.Path);
        var s = svc.Load();
        s.CpuShieldEnabled = true;
        s.CpuHogThresholdPercent = 25;
        s.PerGameAffinity["steam:1091500"] = GameCpuAffinityMode.PerformanceCores;
        svc.Save(s);

        var reloaded = svc.Load();
        Assert.True(reloaded.CpuShieldEnabled);
        Assert.Equal(25, reloaded.CpuHogThresholdPercent);
        Assert.Equal(GameCpuAffinityMode.PerformanceCores, reloaded.PerGameAffinity["steam:1091500"]);
    }

    [Fact]
    public void CpuShieldService_GetsActivePowerPlanLabel()
    {
        var label = CpuShieldService.GetActivePowerPlanLabel();
        Assert.False(string.IsNullOrWhiteSpace(label));
    }

    [Fact]
    public void WindowsChecker_IncludesHvciVbsCheck()
    {
        using var tmp = new TempDir();
        var checker = new WindowsChecker(tmp.Path);
        var checks = checker.Run();
        Assert.Contains(checks, c => c.Id == "hvci");
    }
}
