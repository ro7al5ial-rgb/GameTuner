using System.Globalization;
using System.Text.RegularExpressions;

namespace GameTuner.Core.Settings;

/// <summary>Canonical settings that mean the same thing across games.</summary>
public enum Feature
{
    MotionBlur, FilmGrain, ChromaticAberration, DepthOfField, Vignette, LensFlare, Bloom, Sharpening,
    VSync, RayTracing, FrameGeneration, Reflex,
}

public enum Toggle { Unknown, Off, On }

public sealed class GameSettingsSnapshot
{
    public Dictionary<Feature, Toggle> Toggles { get; } = Enum.GetValues<Feature>().ToDictionary(f => f, _ => Toggle.Unknown);
    public Dictionary<Feature, List<string>> Evidence { get; } = new();
    public List<double> QualityLevels { get; } = [];
    public double? QualityAverage => QualityLevels.Count == 0 ? null : QualityLevels.Average();
    public string? Upscaler { get; set; }
    public string? UpscalerMode { get; set; }
    public int? FrameGenMultiplier { get; set; }
    public double? RenderScale { get; set; }
    public int? ResolutionX { get; set; }
    public int? ResolutionY { get; set; }
    public string? DisplayMode { get; set; }
    public double? FpsLimit { get; set; }
    public List<string> EngineTweaks { get; } = [];
    public int EntryCount { get; set; }
    public List<string> Files { get; } = [];

    public bool HasSignals =>
        Toggles.Values.Any(t => t != Toggle.Unknown) || QualityLevels.Count > 0 || Upscaler is not null;
}

public static class SettingClassifier
{
    private const RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.Compiled;

    private static readonly (Feature F, Regex Rx)[] FeatureRules =
    [
        (Feature.MotionBlur, new(@"motion[\s_]?blur", O)),
        (Feature.FilmGrain, new(@"grain(?!quantiz)", O)),
        (Feature.ChromaticAberration, new(@"chromatic|scenecolorfringe|(?<![a-z])fringe", O)),
        (Feature.DepthOfField, new(@"depth[\s_]?of[\s_]?field|(?<![a-z])b?dof(?![a-z])|dofquality|bokeh", O)),
        (Feature.Vignette, new(@"vignett", O)),
        (Feature.LensFlare, new(@"lens[\s_]?flare", O)),
        (Feature.Bloom, new(@"bloom", O)),
        (Feature.Sharpening, new(@"sharpen", O)),
        (Feature.VSync, new(@"v[\s_]?sync|verticalsync", O)),
        (Feature.RayTracing, new(@"ray[\s_]?trac|path[\s_]?trac", O)),
        (Feature.FrameGeneration, new(@"frame[\s_]?gen|dlssg|frameinterpolat|framesinterpolated", O)),
        (Feature.Reflex, new(@"reflex|latency[\s_]?mode|low[\s_]?latency|anti[\s_]?lag", O)),
    ];

    /// <summary>For these, a single "on" wins (any RT/FG/Reflex enabled means it is used).</summary>
    private static readonly HashSet<Feature> OnWins = [Feature.RayTracing, Feature.FrameGeneration, Feature.Reflex];

    // "RecShadowQuality" = the game's recommendation, not the player's choice (case-sensitive on purpose)
    private static readonly Regex IgnoredKey = new(@"(^|[._])Rec[A-Z]", RegexOptions.Compiled);
    private static readonly Regex IgnoredKeyCi = new(
        @"(^|[._])(last|default|benchmark|recommended|preferred)|minimized|supported|available|capab|hotkey|keybind|tooltip|description|label|locstr|provider|warning|popup|shown|seen|tutorial|selected|byuser|modified|changed|upgraded|initiali[sz]ed|migrated",
        O);
    // "r_skipMotionBlur=1" / "DisableFilmGrain=1" mean the opposite of the value
    private static readonly Regex NegatedKey = new(@"skip|disable|(?<![a-z])no[A-Z_]|hide|remove|suppress", RegexOptions.Compiled);
    private static readonly Regex AmountKey = new(@"amount|strength|intensity|scale|radius|th?reshold|distance|fade|speed|min|max", O);
    private static readonly Regex SgQuality = new(@"^sg\.(\w+)Quality$", O);
    private static readonly Regex UpscalerKey = new(@"upscal|super[\s_]?resolution|antialias|aa[\s_]?mode|aa[\s_]?method|(?<![a-z])dlss(?!g)|(?<![a-z])fsr|xess|(?<![a-z])tsr", O);
    private static readonly Regex Multiplier = new(@"(?<![a-z0-9])x([2-4])(?![0-9])", O);

    public static GameSettingsSnapshot Classify(IEnumerable<SettingEntry> entries)
    {
        var s = new GameSettingsSnapshot();
        var votes = new Dictionary<Feature, (int On, int Off)>();

        foreach (var e in entries)
        {
            s.EntryCount++;
            var key = e.Key;
            var value = e.Value.Trim();
            if (value.StartsWith('(')) continue; // struct parent; children were expanded

            bool isEngineIni = e.Source.EndsWith("Engine.ini", StringComparison.OrdinalIgnoreCase);
            if (isEngineIni)
            {
                if (!e.Section.Contains("SystemSettings", StringComparison.OrdinalIgnoreCase) &&
                    !e.Section.Contains("RendererSettings", StringComparison.OrdinalIgnoreCase)) continue;
                s.EngineTweaks.Add($"{key}={value}");
            }

            if (IgnoredKey.IsMatch(key) || IgnoredKeyCi.IsMatch(key)) continue;
            var last = key.Contains('.') ? key[(key.LastIndexOf('.') + 1)..] : key;

            // ---- quality (Unreal scalability groups only: known 0..3 / 4 = cinematic scale)
            var sg = SgQuality.Match(key);
            if (sg.Success && TryNum(value, out var q))
            {
                if (sg.Groups[1].Value.Equals("Resolution", StringComparison.OrdinalIgnoreCase)) s.RenderScale = q;
                else if (q is >= 0 and <= 4 && !FeatureRules.Any(r => r.Rx.IsMatch(key))) s.QualityLevels.Add(q / 3.0);
            }

            // ---- display basics
            if (last.Equals("ResolutionSizeX", StringComparison.OrdinalIgnoreCase) && TryNum(value, out var rx) && rx > 0) s.ResolutionX = (int)rx;
            else if (last.Equals("ResolutionSizeY", StringComparison.OrdinalIgnoreCase) && TryNum(value, out var ry) && ry > 0) s.ResolutionY = (int)ry;
            else if (last.Equals("FullscreenMode", StringComparison.OrdinalIgnoreCase) && TryNum(value, out var fm))
                s.DisplayMode = fm switch { 0 => "Fullscreen", 1 => "Borderless", _ => "Windowed" };
            else if (last.Equals("ScreenMode", StringComparison.OrdinalIgnoreCase) && !TryNum(value, out _))
                s.DisplayMode = value.Contains("border", StringComparison.OrdinalIgnoreCase) ? "Borderless"
                              : value.Contains("window", StringComparison.OrdinalIgnoreCase) ? "Windowed" : "Fullscreen";
            else if (last.Equals("FrameRateLimit", StringComparison.OrdinalIgnoreCase) && TryNum(value, out var fl))
                s.FpsLimit = fl <= 0 ? 0 : fl;
            else if (last.Equals("bFrameRateUncapped", StringComparison.OrdinalIgnoreCase) && Interpret(value) == Toggle.On)
                s.FpsLimit = 0;

            // ---- upscaler (string values only)
            if (UpscalerKey.IsMatch(key) && !TryNum(value, out _)) DetectUpscaler(s, value);

            // ---- frame generation multiplier
            if (key.Contains("FramesInterpolated", StringComparison.OrdinalIgnoreCase) && TryNum(value, out var fi) && fi >= 1)
                s.FrameGenMultiplier = Math.Max(s.FrameGenMultiplier ?? 0, (int)fi + 1);

            // ---- toggles
            if (MatchToggle(key, value) is var (f, t))
            {
                if (f == Feature.FrameGeneration && Multiplier.Match(value) is { Success: true } mm)
                    s.FrameGenMultiplier = Math.Max(s.FrameGenMultiplier ?? 0, int.Parse(mm.Groups[1].Value));

                var (on, off) = votes.GetValueOrDefault(f);
                votes[f] = t == Toggle.On ? (on + 1, off) : (on, off + 1);
                if (!s.Evidence.TryGetValue(f, out var ev)) s.Evidence[f] = ev = [];
                if (ev.Count < 4) ev.Add($"{key}={value}");
            }
        }

        foreach (var (f, (on, off)) in votes)
        {
            if (OnWins.Contains(f)) s.Toggles[f] = on > 0 ? Toggle.On : Toggle.Off;
            else s.Toggles[f] = off > 0 ? Toggle.Off : Toggle.On; // any explicit "off" means the player turned it off
        }

        if (s.Toggles[Feature.FrameGeneration] == Toggle.On && s.FrameGenMultiplier is null) s.FrameGenMultiplier = 2;
        if (s.Toggles[Feature.FrameGeneration] != Toggle.On) s.FrameGenMultiplier = null;
        return s;
    }

    /// <summary>Which canonical on/off setting a single key controls, and its current state (null if none).</summary>
    public static (Feature F, Toggle T)? MatchToggle(string key, string value)
    {
        if (value.TrimStart().StartsWith('(') || IgnoredKey.IsMatch(key) || IgnoredKeyCi.IsMatch(key)) return null;
        var last = LastSegment(key);
        foreach (var (f, rule) in FeatureRules)
        {
            if (!rule.IsMatch(key)) continue;
            var t = Interpret(value, f);
            if (t == Toggle.On && AmountKey.IsMatch(last)) t = Toggle.Unknown; // "Amount=1" doesn't prove it's on
            if (t == Toggle.Unknown) continue;
            if (IsNegatedKey(key)) t = t == Toggle.On ? Toggle.Off : Toggle.On;
            return (f, t);
        }
        return null;
    }

    public static bool IsNegatedKey(string key) => NegatedKey.IsMatch(LastSegment(key));

    /// <summary>Unreal scalability group like sg.ShadowQuality (not resolution, not a feature toggle).</summary>
    public static bool IsScalabilityQualityKey(string key) =>
        SgQuality.Match(key) is { Success: true } m &&
        !m.Groups[1].Value.Equals("Resolution", StringComparison.OrdinalIgnoreCase) &&
        !FeatureRules.Any(r => r.Rx.IsMatch(key));

    private static string LastSegment(string key) => key.Contains('.') ? key[(key.LastIndexOf('.') + 1)..] : key;

    private static void DetectUpscaler(GameSettingsSnapshot s, string value)
    {
        var v = value.ToLowerInvariant();
        string? up = v.Contains("dlaa") ? "DLAA"
                   : Regex.IsMatch(v, @"dlss(?!g)") ? "DLSS"
                   : v.Contains("fsr") || v.Contains("fidelityfx") ? "FSR"
                   : v.Contains("xess") ? "XeSS"
                   : Regex.IsMatch(v, @"(?<![a-z])tsr") ? "TSR"
                   : null;
        if (up is null) return;
        s.Upscaler ??= up;
        string? mode = Regex.IsMatch(v, @"ultra[\s_]?perf") ? "Ultra Performance"
                     : v.Contains("perf") ? "Performance"
                     : v.Contains("balanc") ? "Balanced"
                     : Regex.IsMatch(v, @"ultra[\s_]?qual") ? "Ultra Quality"
                     : v.Contains("qual") ? "Quality"
                     : v.Contains("dlaa") || v.Contains("native") ? "Native" : null;
        s.UpscalerMode ??= mode;
    }

    public static Toggle Interpret(string value, Feature? feature = null)
    {
        var v = value.Trim().Trim('"').ToLowerInvariant();
        if (v.Length == 0) return Toggle.Unknown;
        switch (v)
        {
            case "true" or "on" or "enabled" or "enable" or "yes":
                return Toggle.On;
            case "false" or "off" or "disabled" or "disable" or "no" or "none":
                return Toggle.Off;
        }
        if (TryNum(v, out var n)) return n == 0 ? Toggle.Off : Toggle.On;
        if (Regex.IsMatch(v, @"(^|[^a-z])(off|none|disabled?)([^a-z]|$)")) return Toggle.Off;
        if (feature is Feature.FrameGeneration && Regex.IsMatch(v, @"dlssg|fsr|xess|framegen|_x[2-4]|on")) return Toggle.On;
        if (feature is Feature.Reflex && Regex.IsMatch(v, @"reflex|boost|antilag|on")) return Toggle.On;
        if (Regex.IsMatch(v, @"(^|[^a-z])(on|enabled?|low|medium|high|ultra|epic)([^a-z]|$)")) return Toggle.On;
        return Toggle.Unknown;
    }

    private static bool TryNum(string v, out double n) =>
        double.TryParse(v.Trim().Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out n);
}
