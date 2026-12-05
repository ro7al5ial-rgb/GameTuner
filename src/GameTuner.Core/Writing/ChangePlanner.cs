using System.Globalization;
using GameTuner.Core.Analysis;
using GameTuner.Core.Games;
using GameTuner.Core.Profile;
using GameTuner.Core.Reporting;
using GameTuner.Core.Safety;
using GameTuner.Core.Scanning;
using GameTuner.Core.Settings;

namespace GameTuner.Core.Writing;

public enum ChangeTarget { IniPlain, IniStruct, IniTuple, Registry, IniRemove }

public sealed record SettingChange(
    ChangeTarget Target,
    string File,          // file path, or registry key under HKCU for Registry
    string Section,
    string Key,           // INI key / parent key / registry value name
    string? Inner,        // struct field or tuple name
    string? OldValue,     // null = key will be added
    string NewValue,
    string Reason,
    string? SettingId = null,   // "MotionBlur" / "quality:sg.ShadowQuality": used to respect the player's own changes
    bool EngineLevel = false)
{
    public bool AddIfMissing => OldValue is null;
}

public sealed class GamePlan
{
    public required GameRecord Game { get; init; }
    public List<SettingChange> Changes { get; } = [];
    public List<string> Warnings { get; } = [];
    public List<string> Notes { get; } = [];
    public string? BlockReason { get; set; }
    public bool CanApply => BlockReason is null;

    public IEnumerable<string> Files => Changes.Where(c => c.Target != ChangeTarget.Registry).Select(c => c.File).Distinct(StringComparer.OrdinalIgnoreCase);
    public IEnumerable<string> RegistryKeys => Changes.Where(c => c.Target == ChangeTarget.Registry).Select(c => c.File).Distinct(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Works out exactly which lines/values would change for a game. Pure: writes nothing.</summary>
public static class ChangePlanner
{
    /// <summary>Unreal engine console variables that switch an effect off regardless of the game's menu.</summary>
    private static readonly Dictionary<Feature, (string CVar, string Off)[]> UnrealCVars = new()
    {
        [Feature.MotionBlur] = [("r.MotionBlurQuality", "0")],
        [Feature.FilmGrain] = [("r.FilmGrain", "0")],
        [Feature.ChromaticAberration] = [("r.SceneColorFringeQuality", "0")],
        [Feature.DepthOfField] = [("r.DepthOfFieldQuality", "0")],
        [Feature.LensFlare] = [("r.LensFlareQuality", "0")],
        [Feature.Bloom] = [("r.BloomQuality", "0")],
        [Feature.Sharpening] = [("r.Tonemapper.Sharpen", "0")],
    };

    private const string EngineSection = "SystemSettings";

    public static GamePlan Plan(GameRecord g, UserProfile profile, PreferenceProfile? learned, GameState? state = null,
                                PlayMode mode = PlayMode.Balanced, Ai.AiMapping? ai = null)
    {
        var plan = new GamePlan { Game = g };
        var rules = profile.EffectiveRules(learned).ToDictionary(r => r.Feature);
        state ??= new GameState();
        state.ActiveMode = mode.ToString(); // the player's in-game changes count per mode

        // competitive: effects that cost frames or hide enemies go off, unless the player set a rule for them
        if (mode == PlayMode.Competitive)
            foreach (var f in CompetitiveOff)
                if (!profile.Rules.TryGetValue(f, out var t) || t == Toggle.Unknown)
                    rules[f] = new EffectiveRule(f, Toggle.Off, "mode");

        if (!g.Installed) { plan.BlockReason = L.T("اللعبة غير مثبّتة، ويقتصر البرنامج على التعلّم من إعداداتها", "The game is not installed; the app only learns from its settings"); return plan; }
        if (g.Excluded) { plan.BlockReason = L.T($"مستثناة: {g.ExcludeReason}", $"Excluded: {g.ExcludeReason}"); return plan; }
        if (g.Engine?.AntiCheat is { } ac && profile.SkipAntiCheatGames)
        {
            plan.BlockReason = L.T($"تحتوي على نظام مكافحة غش ({ac})، لذا استُثنيت حفاظاً على الأمان", $"Uses anti-cheat ({ac}); excluded for safety");
            return plan;
        }
        var files = g.ConfigFiles.Where(File.Exists).ToList();
        bool hasRegistry = g.ConfigFiles.Any(f => f.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase));
        if (files.Count == 0 && !hasRegistry) { plan.BlockReason = L.T("لم يتم العثور على ملف إعداداتها", "Its settings file was not found"); return plan; }
        if (g.SteamCloud) plan.Warnings.Add(L.T("تستخدم اللعبة Steam Cloud، وقد يُعيد الإعدادات السابقة", "The game uses Steam Cloud, which may restore the previous settings"));

        // the player's own changes always win: drop those settings for this game
        foreach (var o in state.Overrides.Where(state.OverrideApplies))
        {
            if (Enum.TryParse<Feature>(o.SettingId, out var of) && rules.Remove(of))
                plan.Notes.Add(L.T($"لن يتم تعديل {HtmlReport.FeatureAr[of]}: قمت بتغييره بنفسك ({o.Detail})", $"Leaving {HtmlReport.FeatureAr[of]} alone: you changed it yourself ({o.Detail})"));
        }

        bool light = g.Tier?.Tier == Tier.Light;
        var seen = new HashSet<Feature>();
        var inMenu = new HashSet<Feature>(); // features the game exposes in its own settings (menu-level files)
        string? unrealDir = null;

        foreach (var file in files)
        {
            var ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext is ".json" or ".xml")
            {
                plan.Notes.Add(L.T($"{Path.GetFileName(file)}: صيغة {ext.TrimStart('.')} مدعومة للقراءة فقط حالياً", $"{Path.GetFileName(file)}: the {ext.TrimStart('.')} format is read-only for now"));
                continue;
            }
            bool isEngineIni = Path.GetFileName(file).Equals("Engine.ini", StringComparison.OrdinalIgnoreCase);
            if (g.Engine?.Engine == GameEngine.Unreal && (isEngineIni || Path.GetFileName(file).Equals("GameUserSettings.ini", StringComparison.OrdinalIgnoreCase)))
                unrealDir = Path.GetDirectoryName(file);
            if (isEngineIni) continue; // handled below via cvars

            foreach (var e in ConfigReaders.ReadFile(file))
            {
                var match = SettingClassifier.MatchToggle(e.Key, e.Value);
                // a line the player approved from the AI mapping: its on/off values are known exactly
                var aiItem = match is null && e.Kind == EntryKind.Plain ? ai?.Find(file, e.Section, e.Key) : null;
                if (aiItem is not null && aiItem.ToggleOf(e.Value) is var at && at != Toggle.Unknown) match = (aiItem.Feature, at);
                else aiItem = null;
                if (match is var (mf, _)) { seen.Add(mf); inMenu.Add(mf); }
                if (match is var (f, current) &&
                    rules.TryGetValue(f, out var rule) && current != rule.Desired)
                {
                    bool wantOn = rule.Desired == Toggle.On;
                    if (aiItem is null && SettingClassifier.IsNegatedKey(e.Key)) wantOn = !wantOn;
                    var nv = aiItem is not null ? (wantOn ? aiItem.OnValue : aiItem.OffValue) : Encode(e.Value, wantOn);
                    if (nv is null) { plan.Notes.Add(L.T($"تعذّر تحديد القيمة المعاكسة: {e.Key}={e.Value}", $"Cannot determine the opposite value: {e.Key}={e.Value}")); continue; }
                    plan.Changes.Add(ToChange(e, nv, RuleReason(rule) + (aiItem is null ? "" : L.T(" (ربط بالذكاء الاصطناعي وافقت عليه)", " (AI link you approved)")), f.ToString()));
                }
                else if (e.Kind == EntryKind.Plain && SettingClassifier.IsScalabilityQualityKey(e.Key) &&
                         !state.IsOverridden("quality:" + e.Key) &&
                         double.TryParse(e.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var q) &&
                         QualityTarget(mode, light && profile.MaxQualityOnLightGames, e.Key, q) is var (target, why))
                {
                    plan.Changes.Add(ToChange(e, target, why, "quality:" + e.Key));
                }
                else if (mode == PlayMode.Battery && e.Kind == EntryKind.Plain && FpsUnlocker.IsCapKey(e.Key) &&
                         !state.IsOverridden(FpsUnlocker.SettingId) &&
                         double.TryParse(e.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var cap) && (cap <= 0 || cap > BatteryFps))
                {
                    var nv = e.Value.Contains('.') ? $"{BatteryFps}.000000" : BatteryFps.ToString(CultureInfo.InvariantCulture);
                    plan.Changes.Add(ToChange(e, nv, L.T($"وضع البطارية: تحديد الإطارات بـ {BatteryFps} لتوفير الطاقة", $"Battery mode: frame rate capped at {BatteryFps} to save power"), FpsUnlocker.SettingId));
                }
            }
        }

        // Unity PlayerPrefs in the registry (only simple 0/1 DWORD toggles)
        if (hasRegistry && g.Engine?.UnityCompany is { } co && g.Engine.UnityProduct is { } pr)
        {
            foreach (var e in ConfigReaders.ReadUnityRegistry(co, pr))
            {
                if (e.RawName is null || e.Value is not ("0" or "1")) continue;
                var match = SettingClassifier.MatchToggle(e.Key, e.Value);
                if (match is var (mf, _)) { seen.Add(mf); inMenu.Add(mf); }
                if (match is var (f, current) &&
                    rules.TryGetValue(f, out var rule) && current != rule.Desired)
                {
                    bool wantOn = rule.Desired == Toggle.On;
                    if (SettingClassifier.IsNegatedKey(e.Key)) wantOn = !wantOn;
                    plan.Changes.Add(new SettingChange(ChangeTarget.Registry, $@"Software\{co}\{pr}", "", e.RawName, null,
                                                       e.Value, wantOn ? "1" : "0", RuleReason(rule), f.ToString()));
                }
            }
        }

        // Unreal engine-level overrides in Engine.ini [SystemSettings].
        // Only for effects the game has NO menu option for: an engine override would silently beat the menu,
        // and the player's in-game choice must always win.
        if (unrealDir is not null)
        {
            var engineIni = Path.Combine(unrealDir, "Engine.ini");
            var doc = IniDocument.Load(engineIni);
            foreach (var (feature, cvars) in UnrealCVars)
            {
                bool want = profile.UseEngineIniOverrides && rules.TryGetValue(feature, out var rule) &&
                            rule.Desired == Toggle.Off && !inMenu.Contains(feature);
                foreach (var (cvar, off) in cvars)
                {
                    var cur = doc.Get(EngineSection, cvar);
                    if (want)
                    {
                        seen.Add(feature);
                        if (cur != off)
                            plan.Changes.Add(new SettingChange(ChangeTarget.IniPlain, engineIni, EngineSection, cvar, null, cur, off,
                                                               RuleReason(rules[feature]) + L.T(" (على مستوى المحرك، لعدم توفر خيار له في قائمة اللعبة)", " (engine level; the game menu has no option for it)"),
                                                               feature.ToString(), EngineLevel: true));
                    }
                    else if (cur == off && (state.Applied.Any(a => a.EngineLevel && a.Key.Equals(cvar, StringComparison.OrdinalIgnoreCase)) ||
                                            WrittenByUsBefore(g, engineIni, cvar)))
                    {
                        // we added this earlier but it's no longer wanted (e.g. the game has a menu option for it): take it out
                        var why = inMenu.Contains(feature)
                            ? L.T($"يتوفر خيار {HtmlReport.FeatureAr[feature]} في قائمة اللعبة، لذا يُترك التحكم فيه لك", $"{HtmlReport.FeatureAr[feature]} has an option in the game menu, so it is left for you to control")
                            : L.T($"{HtmlReport.FeatureAr[feature]}: لم تعد القاعدة مفعّلة", $"{HtmlReport.FeatureAr[feature]}: the rule is no longer active");
                        plan.Changes.Add(new SettingChange(ChangeTarget.IniRemove, engineIni, EngineSection, cvar, null, cur, "(حذف)",
                                                           why, feature.ToString(), EngineLevel: true));
                    }
                }
            }
        }

        // a quick mode changed lines the current mode does not control: put back the player's own value
        // (e.g. battery capped the frames at 60, and competitive does not touch the cap)
        foreach (var pm in state.PreMode.Values)
            {
                if (plan.Changes.Any(c => GameStateStore.PreModeKey(c.File, c.Section, c.Key, c.Inner) ==
                                          GameStateStore.PreModeKey(pm.File, pm.Section, pm.Key, pm.Inner))) continue;
                bool cares = pm.SettingId.StartsWith("quality:")
                    ? QualityCares(mode, light && profile.MaxQualityOnLightGames, pm.SettingId["quality:".Length..])
                    : pm.SettingId == FpsUnlocker.SettingId
                        ? mode == PlayMode.Battery
                        : Enum.TryParse<Feature>(pm.SettingId, out var pf) && rules.ContainsKey(pf);
                if (cares) continue;
                if (state.IsOverridden(pm.SettingId)) continue;
                var cur = GameStateStore.ReadValue(pm.Target, pm.File, pm.Section, pm.Key, pm.Inner);
                if (cur == pm.Value) continue;
                string back = L.T("استعادة قيمتك السابقة قبل تطبيق الوضع", "Back to your value from before the previous mode");
                if (pm.Value is null)
                {
                    if (cur is not null && pm.Target == ChangeTarget.IniPlain)
                        plan.Changes.Add(new SettingChange(ChangeTarget.IniRemove, pm.File, pm.Section, pm.Key, null, cur, "(حذف)", back, pm.SettingId));
                    continue;
                }
                plan.Changes.Add(new SettingChange(pm.Target, pm.File, pm.Section, pm.Key, pm.Inner, cur, pm.Value, back, pm.SettingId));
            }

        // de-duplicate (same line touched twice)
        var dedup = plan.Changes.GroupBy(c => (c.Target, c.File.ToLowerInvariant(), c.Section.ToLowerInvariant(), c.Key.ToLowerInvariant(), c.Inner?.ToLowerInvariant()))
                                .Select(x => x.First()).ToList();
        plan.Changes.Clear();
        plan.Changes.AddRange(dedup);

        foreach (var c in plan.Changes.Where(c => state.IsBlocked(CrashGuard.KeyOf(c))).ToList())
        {
            plan.Changes.Remove(c);
            plan.Notes.Add(L.T($"لن يتم تطبيق {Applier.Describe(c)}: تسبّب في تعطّل اللعبة مرتين سابقاً", $"Not applying {Applier.Describe(c)}: it broke the game twice before"));
        }

        var unseen = rules.Keys.Where(f => !seen.Contains(f)).ToList();
        if (unseen.Count > 0)
            plan.Notes.Add(L.T("لم يتم العثور على هذه الإعدادات في ملفاتها: ", "These settings were not found in its files: ") + string.Join(L.Sep, unseen.Select(f => HtmlReport.FeatureAr[f])));
        return plan;
    }

    /// <summary>True if the game's original backup did not have this cvar, i.e. GameTuner added it.</summary>
    private static bool WrittenByUsBefore(GameRecord g, string engineIni, string cvar)
    {
        var dir = Path.Combine(ConfigLocator.LocalAppData, "GameTuner", "Backups",
                               System.Text.RegularExpressions.Regex.Replace(g.Id, @"[^\w\-]+", "_"), "original");
        var manifest = Path.Combine(dir, "manifest.json");
        if (!File.Exists(manifest)) return false;
        try
        {
            var info = System.Text.Json.JsonSerializer.Deserialize<BackupInfo>(File.ReadAllText(manifest));
            var f = info?.Files.FirstOrDefault(x => x.Path.Equals(engineIni, StringComparison.OrdinalIgnoreCase));
            if (f is null) return false;
            if (!f.Existed) return true;
            return IniDocument.Load(Path.Combine(dir, f.Stored!)).Get(EngineSection, cvar) is null;
        }
        catch { return false; }
    }

    private static string RuleReason(EffectiveRule r) =>
        $"{HtmlReport.FeatureAr[r.Feature]} {(r.Desired == Toggle.Off ? L.T("معطّل", "off") : L.T("مفعّل", "on"))} ({r.Source switch { "explicit" => L.T("قاعدتك", "your rule"), "mode" => L.T("الوضع التنافسي", "Competitive mode"), _ => L.T("مُستنتج من تفضيلاتك", "learned") }})";

    public const int BatteryFps = 60;

    private static readonly Feature[] CompetitiveOff =
        [Feature.MotionBlur, Feature.DepthOfField, Feature.FilmGrain, Feature.ChromaticAberration, Feature.LensFlare, Feature.Bloom, Feature.VSync];

    /// <summary>Does this mode decide this Unreal quality group (sg.*)?</summary>
    public static bool QualityCares(PlayMode mode, bool lightMax, string key)
    {
        bool textures = key.Contains("Texture", StringComparison.OrdinalIgnoreCase);
        bool keepSharp = textures || key.Contains("ViewDistance", StringComparison.OrdinalIgnoreCase) ||
                         key.Contains("AntiAliasing", StringComparison.OrdinalIgnoreCase);
        return mode switch
        {
            PlayMode.Cinematic => true,
            PlayMode.Competitive => !keepSharp,
            PlayMode.Battery => !textures,
            _ => lightMax,
        };
    }

    /// <summary>Unreal quality group (sg.*: 0 low .. 3 epic) target for a mode, or null to leave it.</summary>
    public static (string Value, string Why)? QualityTarget(PlayMode mode, bool lightMax, string key, double current)
    {
        if (!QualityCares(mode, lightMax, key)) return null;
        return mode switch
        {
            PlayMode.Cinematic when current < 3 => ("3", L.T("الوضع السينمائي: أعلى جودة", "Cinematic mode: maximum quality")),
            PlayMode.Competitive when current > 1 => ("1", L.T("الوضع التنافسي: أداء أخف ورؤية أوضح", "Competitive mode: lighter load and clearer view")),
            PlayMode.Battery when current > 1 => ("1", L.T("وضع البطارية: أقل استهلاك للطاقة", "Battery mode: lowest power use")),
            PlayMode.Balanced when current < 3 => ("3", L.T("لعبة خفيفة على جهازك: أعلى جودة", "Light game for your PC: maximum quality")),
            _ => null,
        };
    }

    private static SettingChange ToChange(SettingEntry e, string nv, string reason, string settingId) => e.Kind switch
    {
        EntryKind.Struct => new(ChangeTarget.IniStruct, e.Source, e.Section, e.Parent!, e.Key[(e.Parent!.Length + 1)..], e.Value, nv, reason, settingId),
        EntryKind.Tuple => new(ChangeTarget.IniTuple, e.Source, e.Section, e.Parent!, e.Key[(e.Parent!.Length + 1)..], e.Value, nv, reason, settingId),
        _ => new(ChangeTarget.IniPlain, e.Source, e.Section, e.Key, null, e.Value, nv, reason, settingId),
    };

    /// <summary>Writes on/off in the same style the game already uses (True/False, on/off, 1/0, 0.000000...).</summary>
    public static string? Encode(string old, bool on)
    {
        var t = old.Trim().Trim('"');
        string? word = t.ToLowerInvariant() switch
        {
            "true" or "false" => on ? "true" : "false",
            "on" or "off" => on ? "on" : "off",
            "enabled" or "disabled" => on ? "enabled" : "disabled",
            "enable" or "disable" => on ? "enable" : "disable",
            "yes" or "no" => on ? "yes" : "no",
            _ => null,
        };
        if (word is not null) return MatchCase(t, word);

        if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            int dot = t.IndexOf('.');
            var n = on ? "1" : "0";
            return dot >= 0 ? n + "." + new string('0', t.Length - dot - 1) : n;
        }
        return null;
    }

    private static string MatchCase(string template, string word)
    {
        if (template.All(c => !char.IsLetter(c) || char.IsUpper(c))) return word.ToUpperInvariant();
        if (char.IsUpper(template[0])) return char.ToUpperInvariant(word[0]) + word[1..];
        return word;
    }
}
