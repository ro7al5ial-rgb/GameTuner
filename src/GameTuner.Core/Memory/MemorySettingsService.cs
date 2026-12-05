using System.Text.Json;

namespace GameTuner.Core.Memory;

public sealed class MemorySettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _settingsPath;

    public MemorySettingsService(string dataDir)
    {
        _settingsPath = Path.Combine(dataDir, "ram-settings.json");
    }

    public MemorySettings Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var settings = JsonSerializer.Deserialize<MemorySettings>(File.ReadAllText(_settingsPath), JsonOptions);
                if (settings != null)
                {
                    NormalizeDailyStats(settings);
                    return settings;
                }
            }
        }
        catch { }
        return new MemorySettings();
    }

    public void Save(MemorySettings settings)
    {
        try
        {
            NormalizeDailyStats(settings);
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            AtomicFile.WriteAllText(_settingsPath, JsonSerializer.Serialize(settings, JsonOptions));
        }
        catch { }
    }

    public static void RecordOptimization(MemorySettings settings, OptimizationResult result, string trigger)
    {
        NormalizeDailyStats(settings);

        if (result.FreedBytes > 0)
            settings.TotalFreedTodayBytes += result.FreedBytes;
        settings.TotalOptimizationsToday++;

        settings.History.Insert(0, new OptimizationHistoryEntry
        {
            Timestamp = DateTime.Now,
            Trigger = trigger,
            FreedBytes = result.FreedBytes,
            OptimizedProcessesCount = result.OptimizedProcessesCount,
            StandbyCleared = result.StandbyCleared
        });

        if (settings.History.Count > 50)
            settings.History.RemoveRange(50, settings.History.Count - 50);
    }

    private static void NormalizeDailyStats(MemorySettings settings)
    {
        if (settings.DailyStatsDate.Date != DateTime.Today)
        {
            settings.DailyStatsDate = DateTime.Today;
            settings.TotalFreedTodayBytes = 0;
            settings.TotalOptimizationsToday = 0;
        }
    }
}
