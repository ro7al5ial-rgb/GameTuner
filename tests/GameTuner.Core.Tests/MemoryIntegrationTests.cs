using GameTuner.Core.Memory;
using GameTuner.Core.Profile;
using Xunit;

namespace GameTuner.Core.Tests;

public class MemoryIntegrationTests
{
    [Fact]
    public void SystemMemorySnapshot_ReturnsValidPhysicalMemory()
    {
        var analyzer = new RamAnalyzerService();
        var snap = analyzer.GetSystemMemorySnapshot();
        Assert.True(snap.TotalBytes > 0);
        Assert.True(snap.AvailableBytes <= snap.TotalBytes);
        Assert.InRange(snap.UsagePercent, 0.0, 100.0);
    }

    [Fact]
    public void DetectRunningGame_MatchesDiscoveredGameTunerExes()
    {
        var procs = new List<ProcessMemoryItem>
        {
            new()
            {
                Key = "myindiegame",
                DisplayName = "MyIndieGame",
                ProcessName = "MyIndieGame",
                ProcessCount = 1,
                WorkingSetBytes = 512L * 1024 * 1024,
                Category = ProcessCategory.UserApp
            }
        };
        var discovered = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["MyIndieGame"] = "My Awesome Indie Game"
        };

        var detected = RamAnalyzerService.DetectRunningGame(procs, null, discovered);
        Assert.Equal("My Awesome Indie Game", detected);
    }

    [Fact]
    public void ProtectedSystemProcesses_AreNeverClosedOrUnprotected()
    {
        Assert.Equal(ProcessCategory.ProtectedSystem, RamAnalyzerService.ClassifyProcess("svchost", false));
        Assert.Equal(ProcessCategory.ProtectedSystem, RamAnalyzerService.ClassifyProcess("dwm", true));
        Assert.Equal(ProcessCategory.Browser, RamAnalyzerService.ClassifyProcess("chrome", true));
    }

    [Fact]
    public void UserProfile_PersistsAdvancedModeFlag()
    {
        using var tmp = new TempDir();
        var path = Path.Combine(tmp.Path, "profile.json");
        var p = new UserProfile { AdvancedMode = true };
        p.Save(path);

        var loaded = UserProfile.Load(path);
        Assert.True(loaded.AdvancedMode);
    }

    [Fact]
    public void MemorySettings_RecordsOptimizationAndPersists()
    {
        using var tmp = new TempDir();
        var svc = new MemorySettingsService(tmp.Path);
        var settings = svc.Load();

        var res = new OptimizationResult
        {
            UsedBeforeBytes = 10UL * 1024 * 1024 * 1024,
            UsedAfterBytes = 9UL * 1024 * 1024 * 1024,
            OptimizedProcessesCount = 12
        };

        MemorySettingsService.RecordOptimization(settings, res, "Boost & Tune");
        svc.Save(settings);

        var reloaded = svc.Load();
        Assert.Equal(1, reloaded.TotalOptimizationsToday);
        Assert.Equal(1024L * 1024 * 1024, reloaded.TotalFreedTodayBytes);
        Assert.Single(reloaded.History);
        Assert.Equal("Boost & Tune", reloaded.History[0].Trigger);
    }
}
