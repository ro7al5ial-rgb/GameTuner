using GameTuner.Core.Platform;
using GameTuner.Core.Profile;
using GameTuner.Core.Reporting;
using GameTuner.Core.Scanning;
using GameTuner.Core.Settings;
using GameTuner.Core.Writing;

namespace GameTuner.Core.Analysis;

/// <summary>What pressing a suggestion's button does. The UI runs it, always through its usual confirmation.</summary>
public enum SuggestionAction
{
    None,           // tip only
    OpenGame,       // show the game's page (the change is made in the game's own menu, or by the player there)
    ApplyGame,      // the game's pending changes (same Apply as the game page)
    UnlockFps,      // lift a safe frame cap
    SetMode,        // Arg = PlayMode name
    FixWindows,     // Arg = WinCheck id
    SetRule,        // Arg = "Feature=Off|On"
    EnableAutoBattery,
    OpenGames,      // the games list
}

/// <param name="Id">Stable key used to remember "ignore". It includes the values it is based on, so a suggestion
/// comes back by itself when the reading behind it changes.</param>
/// <param name="Priority">Higher shows first.</param>
public sealed record Suggestion(
    string Id, string Icon, string Title, string Why, int Priority,
    SuggestionAction Action = SuggestionAction.None, string? ActionLabel = null,
    string? GameId = null, string? Arg = null);

/// <summary>
/// Reads what the scan found (hardware, each game's settings and frame caps, Windows checks, what the app learned
/// about the player) and turns it into short "how about…" suggestions. Read-only: it never changes anything.
/// </summary>
public static class SuggestionEngine
{
    public static List<Suggestion> Build(AppService svc, IReadOnlyList<WinCheck>? windows = null)
    {
        var scan = svc.Last;
        if (scan is null) return [];
        var hw = scan.Hardware;
        var p = svc.Profile;
        var f = hw.Gpu.Features;
        int hz = hw.Display.RefreshHz;
        int capHz = hz >= 100 ? hz - 3 : hz;
        bool nvidia = hw.Gpu.Vendor.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || hw.Gpu.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
        var list = new List<Suggestion>();

        var games = scan.Games.Where(g => g.Installed && !g.Excluded).ToList();
        var tuned = games.Where(g => g.Settings?.HasSignals == true).ToList();

        // ---------- nothing managed yet
        var managed = games.Where(g => p.IsSelected(g.Id)).ToList();
        if (managed.Count == 0 && tuned.Count > 0)
            list.Add(new("nomanaged", "☑", L.T("اختر الألعاب اللي تبي البرنامج يضبطها", "Pick the games you want the app to tune"),
                L.T($"لقيت إعدادات {tuned.Count} لعبة، بس ما فيه ولا لعبة محددة. حدّدها من قائمة الألعاب أو اختر «جميع الألعاب».",
                    $"Settings were found for {tuned.Count} games, but none is selected. Check them in the games list or choose \"All games\"."),
                100, SuggestionAction.OpenGames, L.T("قائمة الألعاب", "Games list")));

        // ---------- Windows settings that hold games back
        foreach (var c in windows ?? [])
            if (c.Status == CheckStatus.Issue && c.CanFix)
                list.Add(new($"win:{c.Id}:{c.Current}", "⊞", L.T($"Windows: {c.Title}", $"Windows: {c.Title}"),
                    L.T($"الحالي «{c.Current}» والأفضل «{c.Recommended}». {c.Why}", $"Now \"{c.Current}\", better \"{c.Recommended}\". {c.Why}"),
                    85, SuggestionAction.FixWindows, L.T("أصلحه", "Fix it"), Arg: c.Id));

        // ---------- per game
        var perGame = new List<Suggestion>();
        foreach (var g in games)
        {
            var s = g.Settings;
            var t = g.Tier;

            // pending changes for a managed game (e.g. an update wiped them, or a new rule)
            if (p.IsSelected(g.Id))
            {
                GamePlan? plan = null;
                try { plan = ChangePlanner.Plan(g, p, scan.Profile, svc.States.Load(g.Id), svc.ModeFor(g)); } catch { }
                if (plan is { CanApply: true, Changes.Count: > 0 })
                    perGame.Add(new($"apply:{g.Id}:{plan.Changes.Count}", "✎", L.T($"{g.Name}: {plan.Changes.Count} تعديل جاهز", $"{g.Name}: {plan.Changes.Count} change(s) ready"),
                        L.Join(plan.Changes.Select(c => c.Reason).Distinct().Take(3)) + (plan.Changes.Count > 3 ? "…" : ""),
                        80, SuggestionAction.ApplyGame, L.T("طبّق", "Apply"), g.Id));
            }

            // a frame cap below the screen's refresh rate that is safe to lift
            try
            {
                var a = svc.AnalyzeFps(g);
                // only worth it when the game can actually go faster than the cap
                if (a is { IsCapped: true, Risk: FpsRisk.Safe, BlockReason: null } && a.LowestCap is int cap && cap > 0 && cap < a.Target - 5 &&
                    (t is not { Tier: not Tier.Unknown } || t.EstimatedNativeFps > cap + 10 || t.Plan.OutputFps > cap + 10))
                {
                    double can = t is { Tier: not Tier.Unknown } ? Math.Min(Math.Max(t.EstimatedNativeFps, t.Plan.OutputFps), 999) : 0;
                    bool viaUpscale = t is not null && t.EstimatedNativeFps < cap;
                    perGame.Add(new($"fps:{g.Id}:{cap}", "⇡", L.T($"{g.Name}: الإطارات محبوسة على {cap}", $"{g.Name}: frame rate is capped at {cap}"),
                        L.T($"شاشتك {hz}Hz" + (can > 0 ? $" واللعبة تقدر توصل حوالي {can:0}" + (viaUpscale ? " مع رفع الدقة" : "") : "") + $". ارفع الحد إلى {a.Target} (مع باك أب).",
                            $"Your screen is {hz}Hz" + (can > 0 ? $" and the game can reach about {can:0}" + (viaUpscale ? " with upscaling" : "") : "") + $". Raise the cap to {a.Target} (backed up first)."),
                        75, SuggestionAction.UnlockFps, L.T("افتح الحد", "Unlock"), g.Id));
                }
            }
            catch { }

            if (s is null || !s.HasSignals || t is null || t.Tier == Tier.Unknown) continue;

            // heavy game with no upscaling / frame generation found in its settings
            if (t.Tier is Tier.Heavy or Tier.VeryHeavy && t.Plan.Mode is not ("DLAA" or "Native AA" or "?"))
            {
                bool noUpscaler = s.Upscaler is null or "" || s.Upscaler.Equals("TAA", StringComparison.OrdinalIgnoreCase);
                bool wantFg = t.Plan.FrameGen > 1 && s.Toggles[Feature.FrameGeneration] != Toggle.On;
                if (noUpscaler || wantFg)
                {
                    var what = L.Join([noUpscaler ? $"{t.Plan.Upscaler} {t.Plan.Mode}" : null, wantFg ? $"{t.Plan.FrameGenName} ×{t.Plan.FrameGen}" : null]);
                    perGame.Add(new($"upscale:{g.Id}:{t.Plan.Mode}:{t.Plan.FrameGen}", "⤢", L.T($"{g.Name}: جرّب {what}", $"{g.Name}: try {what}"),
                        L.T($"ثقيلة على جهازك: تقريباً {t.EstimatedNativeFps:0} فريم بدون رفع دقة على {hw.Display.Width}×{hw.Display.Height}، ومعها توصل حوالي {t.Plan.OutputFps:0}." +
                                (noUpscaler ? " ما لقيت رفع دقة مفعّل في ملف إعداداتها." : "") + " فعّلها من قائمة اللعبة.",
                            $"Heavy on your PC: about {t.EstimatedNativeFps:0} FPS without upscaling at {hw.Display.Width}×{hw.Display.Height}; with it, about {t.Plan.OutputFps:0}." +
                                (noUpscaler ? " No upscaler was found on in its settings file." : "") + " Turn it on in the game's menu."),
                        t.Tier == Tier.VeryHeavy ? 65 : 60, SuggestionAction.OpenGame, L.T("صفحة اللعبة", "Game page"), g.Id));
                }
            }

            // multiplayer game without anti-cheat: competitive mode
            var genres = g.Store?.Genres ?? [];
            bool online = genres.Any(x => x.Equals("Massively Multiplayer", StringComparison.OrdinalIgnoreCase) || x.Equals("Free To Play", StringComparison.OrdinalIgnoreCase));
            if (online && g.Engine?.AntiCheat is null && p.IsSelected(g.Id) && svc.ModeFor(g) == PlayMode.Balanced)
                perGame.Add(new($"comp:{g.Id}", "🎯", L.T($"{g.Name}: الوضع التنافسي؟", $"{g.Name}: competitive mode?"),
                    L.T("لعبة أونلاين: التنافسي يطفّي المؤثرات اللي تخفي الخصوم و V-Sync عشان أقل تأخير.", "An online game: competitive mode turns off effects that hide enemies and V-Sync, for the lowest latency."),
                    50, SuggestionAction.SetMode, L.T("فعّل التنافسي", "Use competitive"), g.Id, nameof(PlayMode.Competitive)));

            // light Unreal game kept on low/medium settings: cinematic mode raises them
            if (t.Tier == Tier.Light && s.QualityAverage is < 0.7 && g.Engine?.Engine == Games.GameEngine.Unreal && p.IsSelected(g.Id) && svc.ModeFor(g) == PlayMode.Balanced)
                perGame.Add(new($"cine:{g.Id}", "🎬", L.T($"{g.Name}: ارفع الجودة", $"{g.Name}: raise the quality"),
                    L.T($"خفيفة على جهازك (تقريباً {Math.Min(t.EstimatedNativeFps, 999):0} فريم) وإعداداتها حالياً {s.QualityAverage:P0} من الأعلى. الوضع السينمائي يرفعها.",
                        $"Light on your PC (about {Math.Min(t.EstimatedNativeFps, 999):0} FPS) and its settings are at {s.QualityAverage:P0} of max. Cinematic mode raises them."),
                    45, SuggestionAction.SetMode, L.T("فعّل السينمائي", "Use cinematic"), g.Id, nameof(PlayMode.Cinematic)));

            // very light game running uncapped: a driver cap saves heat and noise
            if (nvidia && t.Tier == Tier.Light && t.EstimatedNativeFps > hz * 2 && s.FpsLimit is null or <= 0 && s.Toggles[Feature.VSync] != Toggle.On)
                perGame.Add(new($"cap:{g.Id}", "🌡", L.T($"{g.Name}: حدّد الإطارات على {capHz}", $"{g.Name}: cap the frame rate at {capHz}"),
                    L.T($"تطلع تقريباً {Math.Min(t.EstimatedNativeFps, 999):0} فريم وشاشتك {hz}Hz بس، يعني الكرت يشتغل على الفاضي. حد من برنامج التشغيل يقلل الحرارة والصوت بدون ما تحس بفرق.",
                        $"It runs at about {Math.Min(t.EstimatedNativeFps, 999):0} FPS on a {hz}Hz screen, so the GPU works for nothing. A driver cap cuts heat and noise with no visible difference."),
                    30, SuggestionAction.OpenGame, L.T("صفحة اللعبة", "Game page"), g.Id));
        }
        // a handful per kind, the strongest first, so one kind cannot fill the whole card
        list.AddRange(perGame.GroupBy(x => x.Id.Split(':')[0]).SelectMany(grp => grp.OrderByDescending(x => x.Priority).Take(4)));

        // ---------- V-Sync on in several games with a high-refresh screen
        if (hz >= 100 && (!p.Rules.TryGetValue(Feature.VSync, out var vs) || vs == Toggle.Unknown))
        {
            var vsOn = tuned.Where(g => g.Settings!.Toggles[Feature.VSync] == Toggle.On).Select(g => g.Name).ToList();
            if (vsOn.Count >= 3)
                list.Add(new($"vsync:{vsOn.Count}", "⏱", L.T($"V-Sync شغّال في {vsOn.Count} ألعاب", $"V-Sync is on in {vsOn.Count} games"),
                    L.T($"مع شاشة {hz}Hz و G-Sync/FreeSync، V-Sync يزيد التأخير بدون فايدة. اجعله «معطّل دائماً» وحد الإطارات {capHz}. منها: {L.Join(vsOn.Take(4))}{(vsOn.Count > 4 ? "…" : "")}",
                        $"On a {hz}Hz G-Sync/FreeSync screen V-Sync only adds latency. Make it \"always off\" and cap at {capHz}. ({L.Join(vsOn.Take(4))}{(vsOn.Count > 4 ? "…" : "")})"),
                    55, SuggestionAction.SetRule, L.T("اجعله معطّلاً دائماً", "Always off"), Arg: "VSync=Off"));
        }

        // ---------- what the app learned, but is not a rule yet
        foreach (var fp in scan.Profile.Features)
        {
            if (!UserProfile.EnforceableFeatures.Contains(fp.Feature) || fp.Feature == Feature.VSync) continue;
            if (p.Rules.TryGetValue(fp.Feature, out var r) && r != Toggle.Unknown) continue;
            if (fp.Verdict == Verdict.Dislike && fp.Confidence >= 0.8 && fp.OffCount >= 4)
                list.Add(new($"rule:{fp.Feature}", "✕", L.T($"تطفّي {HtmlReport.FeatureAr[fp.Feature]} دائماً؟", $"Always turn off {HtmlReport.FeatureAr[fp.Feature]}?"),
                    L.T($"لاحظت إنك مطفّيه في {fp.OffCount} من {fp.OffCount + fp.OnCount} ألعاب. خلّه قاعدة ثابتة عشان ينطبق على كل الألعاب الجديدة.",
                        $"You have it off in {fp.OffCount} of {fp.OffCount + fp.OnCount} games. Make it a fixed rule so it applies to every new game too."),
                    35, SuggestionAction.SetRule, L.T("اجعلها قاعدة", "Make it a rule"), Arg: $"{fp.Feature}=Off"));
        }

        // ---------- laptop
        if (hw.Gpu.Laptop && !p.AutoBatteryMode)
            list.Add(new("battery", "🔋", L.T("وضع البطارية التلقائي", "Automatic battery mode"),
                L.T("جهازك لابتوب: لما تفصل الشاحن يحدد الإطارات على 60 ويخفف الإعدادات، ويرجعها لما توصله.", "Your PC is a laptop: when unplugged it caps at 60 FPS and lightens settings, and switches back when plugged in."),
                40, SuggestionAction.EnableAutoBattery, L.T("فعّله", "Turn it on")));

        // ---------- games whose settings could not be read
        var missing = games.Where(g => g.Settings?.HasSignals != true && g.Engine?.AntiCheat is null).ToList();
        if (missing.Count > 0)
            list.Add(new($"missing:{missing.Count}", "🔍", L.T($"{missing.Count} ألعاب ما لقيت ملف إعداداتها", $"{missing.Count} games have no settings file found"),
                L.T($"مثل {L.Join(missing.Take(3).Select(g => g.Name))}. افتح صفحتها واضغط «اكتشاف ملف الإعدادات الآن» ثم العبها مرة.",
                    $"Such as {L.Join(missing.Take(3).Select(g => g.Name))}. Open its page, press \"Find the settings file now\" and play it once."),
                20, SuggestionAction.OpenGame, L.T("أول لعبة", "First game"), missing[0].Id));

        // ---------- hardware
        if (hw.Bottlenecks.Count > 0)
            list.Add(new($"bottleneck:{string.Join(",", hw.Bottlenecks)}", "⚙", L.T("نقطة ضعف في جهازك", "A weak spot in your PC"),
                L.Join(hw.Bottlenecks) + L.T(". رفع الدقة وتوليد الإطارات يعوّضونها أكثر من تنزيل الإعدادات.", ". Upscaling and frame generation make up for it better than lowering settings."),
                15));
        if (hw.RamBytes > 0 && hw.RamBytes < 15L * 1024 * 1024 * 1024)
            list.Add(new("ram", "▤", L.T("الرام قليلة للألعاب الحديثة", "Low RAM for modern games"),
                L.T($"عندك {hw.RamBytes / 1024.0 / 1024 / 1024:0} GB. سكّر المتصفح والبرامج اللي بالخلفية قبل اللعب، والترقية لـ 32 GB تفرق كثير في الألعاب الثقيلة.",
                    $"You have {hw.RamBytes / 1024.0 / 1024 / 1024:0} GB. Close the browser and background apps before playing; 32 GB makes a big difference in heavy games."),
                15));

        var dismissed = p.DismissedSuggestions.ToHashSet();
        return list.Where(x => !dismissed.Contains(x.Id)).OrderByDescending(x => x.Priority).ThenBy(x => x.Title).ToList();
    }
}
