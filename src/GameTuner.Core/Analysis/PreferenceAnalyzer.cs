using GameTuner.Core.Settings;

namespace GameTuner.Core.Analysis;

public enum Verdict { Unknown, Dislike, Like, Mixed }

public sealed record FeaturePreference(
    Feature Feature,
    int OffCount,
    int OnCount,
    double OffShare,
    Verdict Verdict,
    double Confidence,
    List<string> OffGames,
    List<string> OnGames);

public sealed class PreferenceProfile
{
    public List<FeaturePreference> Features { get; init; } = [];
    public double? AverageQuality { get; init; }
    public int QualityGames { get; init; }
    public Dictionary<string, int> Upscalers { get; init; } = [];
    public Dictionary<string, int> UpscalerModes { get; init; } = [];
    public Dictionary<int, int> FrameGenMultipliers { get; init; } = [];
    public Dictionary<string, int> DisplayModes { get; init; } = [];
    public Dictionary<string, int> Resolutions { get; init; } = [];
    public List<(string Game, string Tweak)> EngineTweaks { get; init; } = [];
    public int GamesAnalyzed { get; init; }

    public FeaturePreference? Get(Feature f) => Features.FirstOrDefault(x => x.Feature == f);
    public string? Top(Dictionary<string, int> d) => d.Count == 0 ? null : d.MaxBy(kv => kv.Value).Key;
}

public static class PreferenceAnalyzer
{
    /// <summary>Turns per-game snapshots into "what this player likes", with a confidence per setting.</summary>
    public static PreferenceProfile Analyze(IEnumerable<(string Game, GameSettingsSnapshot Snap)> games)
    {
        var list = games.Where(g => g.Snap.HasSignals).ToList();

        var features = new List<FeaturePreference>();
        foreach (var f in Enum.GetValues<Feature>())
        {
            var off = list.Where(g => g.Snap.Toggles[f] == Toggle.Off).Select(g => g.Game).ToList();
            var on = list.Where(g => g.Snap.Toggles[f] == Toggle.On).Select(g => g.Game).ToList();
            int n = off.Count + on.Count;
            if (n == 0) { features.Add(new(f, 0, 0, 0, Verdict.Unknown, 0, off, on)); continue; }
            double offShare = (double)off.Count / n;
            double majority = Math.Max(offShare, 1 - offShare);
            // confidence grows with agreement and with how many games back it up (saturates at 6)
            double confidence = majority * Math.Min(1.0, n / 6.0);
            var verdict = n < 2 ? Verdict.Mixed
                        : offShare >= 0.7 ? Verdict.Dislike
                        : offShare <= 0.3 ? Verdict.Like
                        : Verdict.Mixed;
            features.Add(new(f, off.Count, on.Count, offShare, verdict, Math.Round(confidence, 2), off, on));
        }

        var q = list.Where(g => g.Snap.QualityAverage is not null).Select(g => g.Snap.QualityAverage!.Value).ToList();

        return new PreferenceProfile
        {
            Features = features,
            AverageQuality = q.Count == 0 ? null : q.Average(),
            QualityGames = q.Count,
            Upscalers = Count(list.Select(g => g.Snap.Upscaler)),
            UpscalerModes = Count(list.Select(g => g.Snap.UpscalerMode)),
            FrameGenMultipliers = list.Where(g => g.Snap.FrameGenMultiplier is not null)
                                      .GroupBy(g => g.Snap.FrameGenMultiplier!.Value)
                                      .ToDictionary(x => x.Key, x => x.Count()),
            DisplayModes = Count(list.Select(g => g.Snap.DisplayMode)),
            Resolutions = Count(list.Select(g => g.Snap.ResolutionX is { } x && g.Snap.ResolutionY is { } y ? $"{x}x{y}" : null)),
            EngineTweaks = list.SelectMany(g => g.Snap.EngineTweaks.Select(t => (g.Game, t))).ToList(),
            GamesAnalyzed = list.Count,
        };
    }

    private static Dictionary<string, int> Count(IEnumerable<string?> xs) =>
        xs.Where(x => x is not null).GroupBy(x => x!).ToDictionary(g => g.Key, g => g.Count());
}
