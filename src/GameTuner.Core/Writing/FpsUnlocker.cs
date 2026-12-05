using System.Globalization;
using System.Text.RegularExpressions;
using GameTuner.Core.Games;
using GameTuner.Core.Hardware;
using GameTuner.Core.Safety;
using GameTuner.Core.Scanning;
using GameTuner.Core.Settings;

namespace GameTuner.Core.Writing;

/// <summary>How dangerous it is to lift this game's frame cap.</summary>
public enum FpsRisk
{
    Safe,     // a normal setting, same as changing it in the game menu
    Caution,  // the game's logic/physics/cutscenes are tied to the frame rate
    Danger,   // online game with anti-cheat: editing files may get the account banned
}

public sealed record FpsCap(int Value, string File, string Section, string Key, string OldValue, bool EngineLevel);

public sealed class FpsAnalysis
{
    public required GameRecord Game { get; init; }
    public List<FpsCap> Caps { get; } = [];
    public int Target { get; init; }
    public bool VSyncOn { get; set; }
    /// <summary>V-Sync lines that hold the frame rate at the refresh rate (OldValue = current, Value unused).</summary>
    public List<(string File, string Section, string Key, string OldValue, string OffValue)> VSyncLines { get; } = [];
    public FpsRisk Risk { get; set; }
    public List<string> Warnings { get; } = [];
    public string? BlockReason { get; set; }
    public bool IsCapped => Caps.Count > 0;
    public int? LowestCap => Caps.Count == 0 ? null : Caps.Min(c => c.Value);
    /// <summary>Orange games only: the player may edit the cap / V-Sync themselves, on their own responsibility.</summary>
    public bool CanManual => Risk == FpsRisk.Caution && BlockReason is null && (IsCapped || VSyncLines.Count > 0);
}

/// <summary>
/// Finds frame-rate caps in a game's settings files and lifts them to the monitor's refresh rate (minus 3 for VRR).
/// Never patches executables or memory: only the same settings files everything else uses, with a backup first.
/// </summary>
public static class FpsUnlocker
{
    public const string SettingId = "fps_cap";

    /// <summary>Setting names that hold a frame cap (last key segment, any case).</summary>
    private static readonly Regex CapKey = new(
        @"^(FrameRateLimit|t\.MaxFPS|MaxFPS|MaxSmoothedFrameRate|fps_?max|FPSLimit|FpsCap|FrameRateCap|MaxFrameRate|FramerateLimit|FrameLimit|LimitFPS|iFPSClamp|TargetFrameRate|MaxFramerate)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Caps that only apply in menus/background — not gameplay.</summary>
    private static readonly Regex NotGameplay = new(@"minimi[sz]ed|background|menu|idle|loading|cinematic|unfocus|battery", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Games whose speed/physics are tied to the frame rate. Unlocking can break them.</summary>
    private static readonly (string Key, string Why)[] LogicLocked =
    [
        ("darksouls", L.T("سرعة اللعبة والفيزياء مرتبطة بـ 60 إطاراً (قد تعلق الشخصية في الجدران أو تختل الضربات)", "Game speed and physics are tied to 60 FPS (you may get stuck in walls or hits may break)")),
        ("eldenring", L.T("اللعبة مصمّمة على 60 إطاراً، ورفع الحد يُخلّ بالفيزياء", "The game is designed for 60 FPS; unlocking it breaks the physics")),
        ("sekiro", L.T("اللعبة مصمّمة على 60 إطاراً، ورفع الحد يُخلّ بالفيزياء", "The game is designed for 60 FPS; unlocking it breaks the physics")),
        ("bloodborne", L.T("اللعبة مصمّمة على 30/60 إطاراً، ورفع الحد يُسرّع اللعبة", "The game is designed for 30/60 FPS; unlocking it speeds the game up")),
        ("skyrim", L.T("يتعطّل محرك اللعبة فوق 60 إطاراً (تطاير الأجسام واضطراب حركة العربات)", "The game engine breaks above 60 FPS (objects fly around and carts go wild)")),
        ("tesv", L.T("يتعطّل محرك اللعبة فوق 60 إطاراً (تطاير الأجسام واضطراب حركة العربات)", "The game engine breaks above 60 FPS (objects fly around and carts go wild)")),
        ("fallout4", L.T("يتعطّل محرك اللعبة فوق 60 إطاراً (التوقف عند شاشات التحميل والأبواب)", "The game engine breaks above 60 FPS (stuck on loading screens and doors)")),
        ("fallout3", L.T("يتعطّل محرك اللعبة فوق 60 إطاراً", "The game engine breaks above 60 FPS")),
        ("falloutnewvegas", L.T("يتعطّل محرك اللعبة فوق 60 إطاراً", "The game engine breaks above 60 FPS")),
        ("elderscrollsivoblivion", L.T("يتعطّل محرك اللعبة القديم فوق 60 إطاراً", "The old game engine breaks above 60 FPS")),
        ("nier", L.T("سرعة اللعبة مرتبطة بـ 60 إطاراً", "Game speed is tied to 60 FPS")),
        ("needforspeed", L.T("فيزياء السيارات مرتبطة بعدد الإطارات", "Car physics are tied to the frame rate")),
        ("tekken", L.T("ألعاب القتال مصمّمة على 60 إطاراً بالضبط", "Fighting games are designed for exactly 60 FPS")),
        ("streetfighter", L.T("ألعاب القتال مصمّمة على 60 إطاراً بالضبط", "Fighting games are designed for exactly 60 FPS")),
        ("mortalkombat", L.T("ألعاب القتال مصمّمة على 60 إطاراً بالضبط", "Fighting games are designed for exactly 60 FPS")),
        ("guiltygear", L.T("ألعاب القتال مصمّمة على 60 إطاراً بالضبط", "Fighting games are designed for exactly 60 FPS")),
    ];

    public static bool IsCapKey(string key)
    {
        var last = key.Contains('.') && !key.StartsWith("t.", StringComparison.OrdinalIgnoreCase) ? key[(key.LastIndexOf('.') + 1)..] : key;
        return CapKey.IsMatch(last) && !NotGameplay.IsMatch(key);
    }

    public static int TargetFor(HardwareInfo hw) => hw.Display.RefreshHz >= 100 ? hw.Display.RefreshHz - 3 : hw.Display.RefreshHz;

    public static FpsAnalysis Analyze(GameRecord g, HardwareInfo hw)
    {
        var a = new FpsAnalysis { Game = g, Target = TargetFor(hw) };
        if (!g.Installed) { a.BlockReason = L.T("اللعبة غير مثبّتة", "The game is not installed"); return a; }
        if (g.Excluded) { a.BlockReason = L.T($"مستثناة: {g.ExcludeReason}", $"Excluded: {g.ExcludeReason}"); return a; }

        // ---- risk
        var norm = ConfigLocator.Norm(g.Name) + " " + ConfigLocator.Norm(g.InstallPath is null ? "" : Path.GetFileName(g.InstallPath.TrimEnd('\\')));
        if (g.Engine?.AntiCheat is { } ac)
        {
            a.Risk = FpsRisk.Danger;
            a.Warnings.Add(L.T($"تحتوي اللعبة على نظام مكافحة غش ({ac}). قد يؤدي تعديل ملفاتها إلى **حظر حسابك**، حتى لو كان التعديل بسيطاً.", $"The game uses anti-cheat ({ac}). Editing its files may get **your account banned**, even for a small change."));
        }
        else if (g.Platform == "Battle.net" || g.Store?.Genres.Contains("Massively Multiplayer") == true)
        {
            a.Risk = FpsRisk.Danger;
            a.Warnings.Add(L.T("لعبة عبر الإنترنت. بعض الألعاب عبر الإنترنت تحظر أي تعديل على ملفاتها.", "Online game. Some online games ban any change to their files."));
        }
        foreach (var (key, why) in LogicLocked)
        {
            if (!norm.Contains(key)) continue;
            if (a.Risk == FpsRisk.Safe) a.Risk = FpsRisk.Caution;
            a.Warnings.Add(why);
            break;
        }

        // ---- caps in settings files (anti-cheat games: only menu-level files, never Engine.ini)
        foreach (var file in g.ConfigFiles.Where(File.Exists))
        {
            var ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext is ".json" or ".xml") continue;
            bool engineIni = Path.GetFileName(file).Equals("Engine.ini", StringComparison.OrdinalIgnoreCase);
            if (engineIni && a.Risk == FpsRisk.Danger) continue;

            foreach (var e in ConfigReaders.ReadFile(file))
            {
                if (e.Kind != EntryKind.Plain) continue;
                var last = e.Key.Contains('.') && !e.Key.StartsWith("t.", StringComparison.OrdinalIgnoreCase)
                    ? e.Key[(e.Key.LastIndexOf('.') + 1)..] : e.Key;
                if (!CapKey.IsMatch(last) || NotGameplay.IsMatch(e.Key)) continue;
                if (!double.TryParse(e.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) continue;
                if (v < 20 || v > 1000) continue;        // 0 / -1 = already unlimited
                if (v >= a.Target) continue;              // not limiting on this monitor
                a.Caps.Add(new FpsCap((int)Math.Round(v), file, e.Section, e.Key, e.Value, engineIni));
            }

            // VSync locks to the monitor refresh rate — only offered as a manual edit for orange games
            if (engineIni) continue;
            foreach (var e in ConfigReaders.ReadFile(file))
            {
                if (SettingClassifier.MatchToggle(e.Key, e.Value) is not (Feature.VSync, Toggle.On)) continue;
                a.VSyncOn = true;
                if (e.Kind == EntryKind.Plain && OffValue(e.Value) is { } off)
                    a.VSyncLines.Add((file, e.Section, e.Key, e.Value, off));
            }
        }

        if (!a.IsCapped && a.BlockReason is null && g.ConfigFiles.Count == 0)
            a.BlockReason = L.T("لم يتم العثور على ملف إعداداتها", "Its settings file was not found");
        return a;
    }

    /// <summary>The exact lines that would change. Goes through the normal backup → write → verify path.</summary>
    /// <param name="target">Custom frame cap (manual edit). Null = the monitor-based target.</param>
    /// <param name="vsyncOff">Also switch off the V-Sync lines (manual edit).</param>
    public static GamePlan BuildPlan(FpsAnalysis a, int? target = null, bool vsyncOff = false)
    {
        var plan = new GamePlan { Game = a.Game };
        if (a.BlockReason is not null) { plan.BlockReason = a.BlockReason; return plan; }
        int t = target ?? a.Target;
        foreach (var c in a.Caps)
        {
            var nv = Format(c.OldValue, t);
            if (nv == c.OldValue) continue;
            plan.Changes.Add(new SettingChange(ChangeTarget.IniPlain, c.File, c.Section, c.Key, null, c.OldValue, nv,
                L.T($"رفع حد الإطارات: {c.Value} ← {t}", $"Unlock frame rate: {c.Value} → {t}"), SettingId, c.EngineLevel));
        }
        if (vsyncOff)
            foreach (var v in a.VSyncLines)
                plan.Changes.Add(new SettingChange(ChangeTarget.IniPlain, v.File, v.Section, v.Key, null, v.OldValue, v.OffValue,
                    L.T("إيقاف V-Sync (يدوي)", "Turn off V-Sync (manual)"), nameof(Feature.VSync)));
        return plan;
    }

    /// <summary>"1" → "0", "true" → "false", "On" → "Off" (keeps the game's casing). Null if unsure.</summary>
    private static string? OffValue(string v)
    {
        var t = v.Trim();
        if (int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return n == 0 ? null : "0";
        string? off = t.ToLowerInvariant() switch { "true" => "false", "on" => "off", "yes" => "no", _ => null };
        if (off is null) return null;
        return char.IsUpper(t[0]) ? char.ToUpperInvariant(off[0]) + off[1..] : off;
    }

    /// <summary>Keeps the game's number style: "60.000000" → "141.000000", "60" → "141".</summary>
    private static string Format(string old, int value)
    {
        var t = old.Trim();
        int dot = t.IndexOf('.');
        return dot < 0 ? value.ToString(CultureInfo.InvariantCulture)
                       : value.ToString(CultureInfo.InvariantCulture) + "." + new string('0', t.Length - dot - 1);
    }
}
