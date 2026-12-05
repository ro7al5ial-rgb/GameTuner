using System.Text.Json;
using System.Text.Json.Serialization;
using GameTuner.Core.Analysis;
using GameTuner.Core.Settings;

namespace GameTuner.Core.Profile;

public enum SelectionMode { Selected, All }

/// <summary>Quick modes: same rules, different priorities (see DESIGN.md 3.15).</summary>
public enum PlayMode { Balanced, Competitive, Cinematic, Battery }

public enum GamesGrouping { Tier, Platform, Genre, Name }

public sealed record EffectiveRule(Feature Feature, Toggle Desired, string Source); // Source: "explicit" | "learned"

/// <summary>The player's choices: which games to manage and which rules to enforce. Saved as JSON.</summary>
public sealed class UserProfile
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Post-processing effects we are willing to switch off automatically.</summary>
    public static readonly Feature[] EnforceableFeatures =
    [
        Feature.MotionBlur, Feature.FilmGrain, Feature.ChromaticAberration, Feature.DepthOfField,
        Feature.Vignette, Feature.LensFlare, Feature.Bloom, Feature.Sharpening, Feature.VSync,
    ];

    public SelectionMode Mode { get; set; } = SelectionMode.Selected;
    public List<string> Selected { get; set; } = [];
    public List<string> Excluded { get; set; } = [];

    /// <summary>Games whose Engine.ini is made read-only after applying, because the game rewrites it on launch.</summary>
    public List<string> LockEngineIni { get; set; } = [];

    /// <summary>Rules the player stated directly. They always win over learned ones.</summary>
    public Dictionary<Feature, Toggle> Rules { get; set; } = new()
    {
        [Feature.MotionBlur] = Toggle.Off,
        [Feature.FilmGrain] = Toggle.Off,
    };

    public bool UseLearned { get; set; } = true;
    public double LearnedMinConfidence { get; set; } = 0.6;
    public bool MaxQualityOnLightGames { get; set; } = true;
    public bool UseEngineIniOverrides { get; set; } = true;
    public bool SkipAntiCheatGames { get; set; } = true;
    public int KeepBackups { get; set; } = 10;

    /// <summary>After a game update wipes our settings, put them back on its own (still backed up and guarded).</summary>
    public bool ReapplyAfterUpdate { get; set; } = true;

    /// <summary>Managed games run on the strongest graphics card (unless the player picked a card for the game).</summary>
    public bool AutoGpu { get; set; } = true;
    /// <summary>Copy a game's saves before GameTuner changes its settings, and after a game update.</summary>
    public bool AutoSaveBackup { get; set; } = true;

    public PlayMode DefaultMode { get; set; } = PlayMode.Balanced;
    /// <summary>Per-game mode. Missing = <see cref="DefaultMode"/>.</summary>
    public Dictionary<string, PlayMode> GameModes { get; set; } = [];
    /// <summary>On a laptop: switch every managed game to battery mode while unplugged.</summary>
    public bool AutoBatteryMode { get; set; } = true;

    /// <summary>Order of the sections on a game's page (keys); empty = the default order.</summary>
    public List<string> SectionOrder { get; set; } = [];
    /// <summary>Sections on a game's page the player folded away.</summary>
    public List<string> CollapsedSections { get; set; } = [];

    /// <summary>How the games list is grouped: by load on this PC, by platform, or by genre.</summary>
    public GamesGrouping GroupBy { get; set; } = GamesGrouping.Tier;

    /// <summary>The window's X hides the app next to the clock (true) or quits it (false).</summary>
    public bool CloseToTray { get; set; } = true;
    /// <summary>Scan every time the app opens. Off = show the last scan's results and only scan on request.</summary>
    public bool ScanOnOpen { get; set; } = true;
    /// <summary>Pop-up messages next to the clock (game updates, wiped settings...).</summary>
    public bool Notifications { get; set; } = true;
    /// <summary>Suggestions the player chose to ignore (by id; an id changes when the reading behind it changes).</summary>
    public List<string> DismissedSuggestions { get; set; } = [];
    /// <summary>False = clean Basic mode (4 focused tabs, essential controls); True = full Advanced mode (all power tools).</summary>
    public bool AdvancedMode { get; set; } = false;

    public PlayMode ModeOf(string gameId) => GameModes.TryGetValue(gameId, out var m) ? m : DefaultMode;

    public bool IsSelected(string gameId) =>
        !Excluded.Contains(gameId, StringComparer.OrdinalIgnoreCase) &&
        (Mode == SelectionMode.All || Selected.Contains(gameId, StringComparer.OrdinalIgnoreCase));

    public List<EffectiveRule> EffectiveRules(PreferenceProfile? learned)
    {
        var result = new Dictionary<Feature, EffectiveRule>();
        if (UseLearned && learned is not null)
            foreach (var p in learned.Features)
                if (EnforceableFeatures.Contains(p.Feature) && p.Feature != Feature.VSync &&
                    p.Verdict == Verdict.Dislike && p.Confidence >= LearnedMinConfidence)
                    result[p.Feature] = new EffectiveRule(p.Feature, Toggle.Off, "learned");
        foreach (var (f, t) in Rules)
            if (EnforceableFeatures.Contains(f) && t != Toggle.Unknown)
                result[f] = new EffectiveRule(f, t, "explicit");
        return result.Values.OrderBy(r => r.Feature).ToList();
    }

    public static string DefaultPath(string dataDir) => Path.Combine(dataDir, "profile.json");

    public static UserProfile Load(string path)
    {
        try { if (File.Exists(path)) return JsonSerializer.Deserialize<UserProfile>(File.ReadAllText(path), Json) ?? new(); }
        catch (Exception ex) { ErrorLog.Write(ex, "Unreadable profile " + path); }
        return new UserProfile();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }
}
