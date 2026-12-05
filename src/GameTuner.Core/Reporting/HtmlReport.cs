using System.Globalization;
using System.Net;
using System.Text;
using GameTuner.Core.Analysis;
using GameTuner.Core.Games;
using GameTuner.Core.Scanning;
using GameTuner.Core.Settings;

namespace GameTuner.Core.Reporting;

/// <summary>Self-contained Arabic (RTL) HTML report of the first scan.</summary>
public static class HtmlReport
{
    private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
    private static string N(double v, string f = "0") => v.ToString(f, CultureInfo.InvariantCulture);

    public static readonly Dictionary<Feature, string> FeatureAr = new()
    {
        [Feature.MotionBlur] = L.T("ضبابية الحركة (Motion Blur)", "Motion blur"),
        [Feature.FilmGrain] = L.T("تحبّب الصورة (Film Grain)", "Film grain"),
        [Feature.ChromaticAberration] = L.T("الانحراف اللوني", "Chromatic aberration"),
        [Feature.DepthOfField] = L.T("عمق المجال (DOF)", "Depth of field"),
        [Feature.Vignette] = L.T("التظليل الجانبي (Vignette)", "Vignette"),
        [Feature.LensFlare] = L.T("توهّج العدسة", "Lens flare"),
        [Feature.Bloom] = "Bloom",
        [Feature.Sharpening] = L.T("الحدّة", "Sharpening"),
        [Feature.VSync] = "V-Sync",
        [Feature.RayTracing] = L.T("تتبّع الأشعة", "Ray tracing"),
        [Feature.FrameGeneration] = L.T("توليد الإطارات (Frame Generation)", "Frame generation"),
        [Feature.Reflex] = L.T("Reflex / تقليل زمن الاستجابة", "Reflex / low latency"),
    };

    private static readonly Dictionary<Tier, (string Name, string Css, string Strategy)> TierInfo = new()
    {
        [Tier.Light] = (L.T("خفيفة", "Light"), "t-light", L.T("الدقة الأصلية وأعلى الإعدادات، دون توليد الإطارات", "Native resolution and maximum settings, no frame generation")),
        [Tier.Medium] = (L.T("متوسطة", "Medium"), "t-medium", L.T("إعدادات عالية مع رفع دقة خفيف عند الحاجة", "High settings with light upscaling when needed")),
        [Tier.Heavy] = (L.T("ثقيلة", "Heavy"), "t-heavy", L.T("رفع الدقة مع توليد الإطارات للوصول إلى معدّل تحديث الشاشة", "Upscaling plus frame generation to reach your refresh rate")),
        [Tier.VeryHeavy] = (L.T("ثقيلة جداً", "Very heavy"), "t-vheavy", L.T("رفع دقة أقوى وتوليد إطارات أعلى، مع تخفيف الإعدادات المُكلفة", "Stronger upscaling, higher frame generation and lighter expensive settings")),
        [Tier.Unknown] = (L.T("غير مصنّفة", "Unclassified"), "t-unknown", L.T("لا تتوفر بيانات كافية، وسيتم تصنيفها بعد قياس الإطارات", "Not enough data; will be classified after measuring frame rate")),
    };

    public static string Render(ScanResult r)
    {
        var sb = new StringBuilder();
        sb.Append(L.En ? "<!doctype html>\n<html lang=\"en\" dir=\"ltr\">" : "<!doctype html>\n<html lang=\"ar\" dir=\"rtl\">");
        sb.Append("""
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<style>
:root{
  --bg:#f3f2ee;--card:#fbfaf7;--ink:#272a30;--muted:#646b77;--line:#e1dfd9;--accent:#3f6fbf;
  --light:#3a8f5f;--medium:#b08a2a;--heavy:#c2703a;--vheavy:#b9514b;--unknown:#7d8592;
  --chip:#ecebe6;--bar:#e4e2dc;
}
@media (prefers-color-scheme: dark){
  :root{--bg:#16191e;--card:#1d2128;--ink:#dde1e7;--muted:#939ba8;--line:#2b3039;--accent:#86a9e6;
    --light:#6cbf8e;--medium:#d6b763;--heavy:#df9a6b;--vheavy:#d9817b;--unknown:#8b93a0;--chip:#252a33;--bar:#2a303a;}
}
*{box-sizing:border-box}
body{margin:0;background:var(--bg);color:var(--ink);font-family:"Segoe UI",Tahoma,"Noto Sans Arabic",sans-serif;line-height:1.75;font-size:15px}
.wrap{max-width:1180px;margin:0 auto;padding:28px 16px 60px}
h1{font-size:28px;margin:0 0 4px}
h2{font-size:21px;margin:36px 0 14px}
h3{font-size:17px;margin:0 0 10px}
.sub{color:var(--muted);font-size:14px}
.grid{display:grid;gap:14px;grid-template-columns:repeat(auto-fill,minmax(270px,1fr))}
.card{background:var(--card);border:1px solid var(--line);border-radius:14px;padding:18px}
.kv{display:flex;justify-content:space-between;gap:10px;padding:5px 0;border-bottom:1px dashed var(--line);font-size:14px}
.kv:last-child{border-bottom:0}
.kv b{font-weight:600}
.ltr{direction:ltr;unicode-bidi:isolate}
.chips{display:flex;flex-wrap:wrap;gap:6px;margin-top:8px}
.chip{background:var(--chip);border-radius:999px;padding:2px 10px;font-size:12.5px;color:var(--ink)}
.chip.off{text-decoration:line-through;color:var(--muted)}
.chip.warn{background:transparent;border:1px solid var(--heavy);color:var(--heavy)}
.score{font-size:44px;font-weight:700;line-height:1}
.bar{height:8px;background:var(--bar);border-radius:6px;overflow:hidden;margin-top:6px}
.bar>span{display:block;height:100%;background:var(--accent);border-radius:6px}
.pref{display:grid;grid-template-columns:170px 1fr 120px;gap:12px;align-items:center;padding:10px 0;border-bottom:1px solid var(--line)}
.pref:last-child{border-bottom:0}
.pill{display:inline-block;border-radius:999px;padding:1px 10px;font-size:12.5px;font-weight:600}
.p-dislike{background:color-mix(in srgb,var(--vheavy) 18%,transparent);color:var(--vheavy)}
.p-like{background:color-mix(in srgb,var(--light) 18%,transparent);color:var(--light)}
.p-mixed{background:var(--chip);color:var(--muted)}
.tier{border-inline-start:5px solid var(--unknown)}
.t-light{border-color:var(--light)} .t-medium{border-color:var(--medium)} .t-heavy{border-color:var(--heavy)}
.t-vheavy{border-color:var(--vheavy)} .t-unknown{border-color:var(--unknown)}
.tier-head{display:flex;align-items:baseline;gap:10px;margin:30px 0 4px}
.tier-head .dot{width:12px;height:12px;border-radius:50%;display:inline-block}
.game h3{font-size:15.5px}
.plan{font-size:13.5px;margin-top:6px}
.fps{font-weight:700}
.muted{color:var(--muted)}
.small{font-size:12.5px}
.persona{font-size:16px}
.persona li{margin:4px 0}
details summary{cursor:pointer;color:var(--accent)}
code{font-family:Consolas,monospace;font-size:12px;background:var(--chip);padding:1px 5px;border-radius:4px}
@media (max-width:640px){.pref{grid-template-columns:1fr}.score{font-size:36px}}
</style>
</head>
<body><div class="wrap">
""");

        sb.Insert(sb.ToString().IndexOf("<style>", StringComparison.Ordinal), $"<title>{L.T("تقرير الفحص", "Scan report")}</title>\n");
        sb.Append($"<h1>{L.T("تقرير الفحص", "Scan report")}</h1><div class=\"sub\">{E(r.ScannedAt.ToString("yyyy-MM-dd HH:mm"))} · {L.T("قراءة فقط، دون تعديل أي ملف", "Read-only, no files changed")} · ")
          .Append(r.Online ? L.T("مع بيانات متجر Steam", "with Steam store data") : L.T("دون اتصال بالإنترنت", "offline")).Append("</div>");

        RenderPersona(sb, r);
        RenderHardware(sb, r);
        RenderPreferences(sb, r.Profile);
        RenderTiers(sb, r);
        RenderOthers(sb, r);
        RenderNotes(sb);

        sb.Append("</div></body></html>");
        return sb.ToString();
    }

    // ---------- "Your personality" summary ----------
    private static void RenderPersona(StringBuilder sb, ScanResult r)
    {
        var p = r.Profile;
        var dislikes = p.Features.Where(f => f.Verdict == Verdict.Dislike && f.Feature <= Feature.Sharpening)
                                 .OrderByDescending(f => f.Confidence).Select(f => FeatureAr[f.Feature]).ToList();
        var lines = new List<string>();
        if (dislikes.Count > 0) lines.Add($"{L.T("تفضّل إيقاف", "You turn off")}: <b>{E(string.Join(L.Sep, dislikes))}</b>");
        if (p.AverageQuality is double q)
            lines.Add(q >= 0.9 ? L.T("تفضّل الإعدادات <b>القصوى</b>", "You prefer <b>maximum</b> settings") : q >= 0.65 ? L.T("تفضّل الإعدادات <b>العالية</b>", "You prefer <b>high</b> settings") : L.T("توازن بين <b>الجودة والأداء</b>", "You balance <b>quality and performance</b>"));
        if (p.Top(p.Upscalers) is { } up)
            lines.Add($"{L.T("تستخدم", "You use")} <b class=\"ltr\">{E(up)}</b>" + (p.Top(p.UpscalerModes) is { } m ? $" {L.T("غالباً بوضع", "mostly on")} <b class=\"ltr\">{E(m)}</b>" : ""));
        if (p.Get(Feature.FrameGeneration) is { OnCount: > 0 } fg)
            lines.Add(L.T($"تفعّل توليد الإطارات في {fg.OnCount} ألعاب", $"You turn on frame generation in {fg.OnCount} games") +
                      (p.FrameGenMultipliers.Count > 0 ? $" ({L.T("المضاعف الأكثر استخداماً", "most used multiplier")}: <b class=\"ltr\">×{p.FrameGenMultipliers.MaxBy(k => k.Value).Key}</b>)" : ""));
        if (p.Get(Feature.VSync) is { Verdict: Verdict.Dislike }) lines.Add(L.T("تفضّل إيقاف <b>V-Sync</b>", "You turn off <b>V-Sync</b>"));
        if (p.Get(Feature.Reflex) is { Verdict: Verdict.Like }) lines.Add(L.T("تفعّل <b>Reflex</b>", "You turn on <b>Reflex</b>"));
        if (p.Top(p.DisplayModes) is { } dm) lines.Add($"{L.T("وضع العرض المفضّل", "Preferred display mode")}: <b>{E(DisplayAr(dm))}</b>");

        sb.Append($"<h2>{L.T("ملف تفضيلاتك", "Your player profile")}</h2><div class=\"card\">");
        sb.Append($"<div class=\"sub\">{L.T($"بناءً على تحليل إعدادات {p.GamesAnalyzed} لعبة على جهازك", $"Based on the settings of {p.GamesAnalyzed} games on your PC")}</div><ul class=\"persona\">");
        foreach (var l in lines) sb.Append("<li>").Append(l).Append("</li>");
        if (lines.Count == 0) sb.Append($"<li class=\"muted\">{L.T("لا تتوفر إعدادات كافية للتعلّم منها", "Not enough settings to learn from")}</li>");
        sb.Append("</ul></div>");
    }

    private static string DisplayAr(string m) => m switch
    {
        "Borderless" => L.T("نافذة بدون حواف (Borderless)", "Borderless window"),
        "Fullscreen" => L.T("ملء الشاشة الحصري", "Exclusive fullscreen"),
        "Windowed" => L.T("نافذة", "Windowed"),
        _ => m,
    };

    // ---------- Hardware ----------
    private static void RenderHardware(StringBuilder sb, ScanResult r)
    {
        var h = r.Hardware;
        string ClassAr(string c) => c switch { "enthusiast" => L.T("الفئة الأعلى", "Enthusiast"), "high" => L.T("فئة عليا", "High-end"), "mid" => L.T("فئة متوسطة", "Mid-range"), _ => L.T("الفئة الأساسية", "Entry-level") };
        double gb(long b) => b / 1024.0 / 1024 / 1024;

        sb.Append($"<h2>{L.T("جهازك", "Your PC")}</h2><div class=\"grid\">");

        sb.Append($"<div class=\"card\"><h3>{L.T("الأداء العام", "Overall power")}</h3>");
        sb.Append($"<div class=\"score ltr\">{N(h.OverallScore)}</div><div class=\"sub\">{L.T("من 100 (المرجع: RTX 5080 + 9800X3D = 100)", "out of 100 (reference: RTX 5080 + 9800X3D = 100)")}</div>");
        sb.Append($"<div class=\"bar\"><span style=\"width:{N(Math.Min(100, h.OverallScore))}%\"></span></div>");
        var bn = h.Bottlenecks.Select(b => b switch
        {
            "cpu" => L.T("المعالج أضعف من بطاقة الرسوميات", "CPU is weaker than the GPU"),
            "gpu" => L.T("بطاقة الرسوميات أضعف من المعالج", "GPU is weaker than the CPU"),
            "ram" => L.T("الذاكرة العشوائية أقل من 16GB", "Less than 16GB of RAM"),
            "vram" => L.T("ذاكرة بطاقة الرسوميات غير كافية لهذه الدقة", "Low VRAM for this resolution"),
            _ => b,
        }).ToList();
        sb.Append($"<div class=\"kv\"><span>{L.T("عنق الزجاجة", "Bottleneck")}</span><b>{E(bn.Count == 0 ? L.T("لا يوجد، الجهاز متوازن", "None, the PC is balanced") : string.Join(L.Sep, bn))}</b></div></div>");

        sb.Append($"<div class=\"card\"><h3>{L.T("بطاقة الرسوميات", "Graphics card")}</h3>");
        sb.Append($"<div class=\"kv\"><span>{L.T("الاسم", "Name")}</span><b class=\"ltr\">{E(h.Gpu.Name)}</b></div>");
        sb.Append($"<div class=\"kv\"><span>{L.T("الذاكرة", "Memory")}</span><b class=\"ltr\">{N(gb(h.Gpu.VramBytes))} GB</b></div>");
        sb.Append($"<div class=\"kv\"><span>{L.T("الأداء النسبي", "Relative performance")}</span><b><span class=\"ltr\">{N(h.Gpu.PerfIndex)}</span> · {ClassAr(h.GpuClass)}</b></div>");
        sb.Append($"<div class=\"bar\"><span style=\"width:{N(Math.Min(100, h.Gpu.PerfIndex / 2.5))}%\"></span></div>");
        sb.Append("<div class=\"chips\">");
        foreach (var c in new[] { h.Gpu.Features.Upscaler, h.Gpu.Features.NativeAa, $"{h.Gpu.Features.FrameGenName} {L.T("حتى", "up to")} ×{h.Gpu.Features.MaxFrameGen}" }
                     .Concat(h.Gpu.Features.Reflex ? ["Reflex"] : []).Concat(h.Gpu.Features.AntiLag ? ["Anti-Lag"] : []))
            sb.Append($"<span class=\"chip ltr\">{E(c)}</span>");
        sb.Append("</div></div>");

        sb.Append($"<div class=\"card\"><h3>{L.T("المعالج والذاكرة", "CPU and memory")}</h3>");
        sb.Append($"<div class=\"kv\"><span>{L.T("المعالج", "CPU")}</span><b class=\"ltr\">{E(h.Cpu.Name)}</b></div>");
        sb.Append($"<div class=\"kv\"><span>{L.T("الأنوية", "Cores")}</span><b class=\"ltr\">{h.Cpu.Cores}C / {h.Cpu.Threads}T</b></div>");
        sb.Append($"<div class=\"kv\"><span>{L.T("أداء الألعاب", "Gaming performance")}</span><b><span class=\"ltr\">{N(h.Cpu.PerfIndex)}</span> · {ClassAr(h.CpuClass)}</b></div>");
        sb.Append($"<div class=\"kv\"><span>{L.T("الذاكرة العشوائية", "RAM")}</span><b class=\"ltr\">{N(gb(h.RamBytes))} GB{(h.RamSpeedMhz is int s ? $" @ {s} MT/s" : "")}</b></div></div>");

        sb.Append($"<div class=\"card\"><h3>{L.T("الشاشة ونظام Windows", "Display and Windows")}</h3>");
        sb.Append($"<div class=\"kv\"><span>{L.T("الدقة", "Resolution")}</span><b class=\"ltr\">{h.Display.Width}×{h.Display.Height}</b></div>");
        sb.Append($"<div class=\"kv\"><span>{L.T("معدّل التحديث (هدف الإطارات)", "Refresh rate (FPS target)")}</span><b class=\"ltr\">{h.Display.RefreshHz} Hz</b></div>");
        sb.Append($"<div class=\"kv\"><span>Game Mode</span><b>{OnOff(h.Windows.GameMode)}</b></div>");
        sb.Append($"<div class=\"kv\"><span>{L.T("HAGS (جدولة بطاقة الرسوميات)", "HAGS (GPU scheduling)")}</span><b>{OnOff(h.Windows.HardwareGpuScheduling)}</b></div></div>");

        sb.Append("</div>");
    }

    private static string OnOff(bool? b) => b switch { true => L.T("مفعّل", "On"), false => L.T("معطّل", "Off"), _ => L.T("غير معروف", "Unknown") };

    // ---------- Preferences detail ----------
    private static void RenderPreferences(StringBuilder sb, PreferenceProfile p)
    {
        sb.Append($"<h2>{L.T("تفضيلاتك بالتفصيل", "Your preferences in detail")}</h2><div class=\"card\">");
        var rows = p.Features.Where(f => f.OffCount + f.OnCount > 0)
                    .OrderBy(f => f.Verdict switch { Verdict.Dislike => 0, Verdict.Like => 1, _ => 2 })
                    .ThenByDescending(f => f.Confidence);
        foreach (var f in rows)
        {
            int n = f.OffCount + f.OnCount;
            var (pill, css) = f.Verdict switch
            {
                Verdict.Dislike => (L.T("تُوقفه", "You turn it off"), "p-dislike"),
                Verdict.Like => (L.T("تُفعّله", "You turn it on"), "p-like"),
                _ => (L.T("متفاوت", "Mixed"), "p-mixed"),
            };
            sb.Append("<div class=\"pref\">");
            sb.Append($"<div><b>{E(FeatureAr[f.Feature])}</b><br><span class=\"pill {css}\">{pill}</span></div>");
            sb.Append($"<div><div class=\"small muted\">{L.T($"معطّل في {f.OffCount} من {n} ألعاب", $"Off in {f.OffCount} of {n} games")}</div>");
            sb.Append($"<div class=\"bar\"><span style=\"width:{N(f.OffShare * 100)}%;background:var(--vheavy)\"></span></div>");
            var on = f.OnGames.Take(6).ToList();
            if (on.Count > 0 && f.Verdict == Verdict.Dislike)
                sb.Append($"<div class=\"small muted\">{L.T("مفعّل في", "On in")}: {E(string.Join(L.Sep, on))}</div>");
            sb.Append("</div>");
            sb.Append($"<div class=\"small\">{L.T("الثقة", "Confidence")}<br><b class=\"ltr\">{N(f.Confidence * 100)}%</b></div>");
            sb.Append("</div>");
        }
        sb.Append("</div>");

        sb.Append("<div class=\"grid\" style=\"margin-top:14px\">");
        sb.Append($"<div class=\"card\"><h3>{L.T("الجودة ورفع الدقة", "Quality and upscaling")}</h3>");
        if (p.AverageQuality is double q)
            sb.Append($"<div class=\"kv\"><span>{L.T("متوسط الجودة", "Average quality")}</span><b class=\"ltr\">{N(Math.Min(q, 1.33) * 100)}%</b></div><div class=\"bar\"><span style=\"width:{N(Math.Min(100, q * 100))}%\"></span></div>");
        foreach (var (k, v) in p.Upscalers.OrderByDescending(x => x.Value))
            sb.Append($"<div class=\"kv\"><span class=\"ltr\">{E(k)}</span><b>{v} {L.T("ألعاب", "games")}</b></div>");
        foreach (var (k, v) in p.UpscalerModes.OrderByDescending(x => x.Value))
            sb.Append($"<div class=\"kv\"><span class=\"ltr\">{E(k)}</span><b>{v} {L.T("ألعاب", "games")}</b></div>");
        sb.Append("</div>");

        sb.Append($"<div class=\"card\"><h3>{L.T("وضع العرض والإطارات", "Display and frame rate")}</h3>");
        foreach (var (k, v) in p.Resolutions.OrderByDescending(x => x.Value).Take(3))
            sb.Append($"<div class=\"kv\"><span class=\"ltr\">{E(k)}</span><b>{v} {L.T("ألعاب", "games")}</b></div>");
        foreach (var (k, v) in p.DisplayModes.OrderByDescending(x => x.Value))
            sb.Append($"<div class=\"kv\"><span>{E(DisplayAr(k))}</span><b>{v} {L.T("ألعاب", "games")}</b></div>");
        foreach (var (k, v) in p.FrameGenMultipliers.OrderBy(x => x.Key))
            sb.Append($"<div class=\"kv\"><span>{L.T("توليد الإطارات", "Frame generation")} <span class=\"ltr\">×{k}</span></span><b>{v} {L.T("ألعاب", "games")}</b></div>");
        sb.Append("</div>");

        if (p.EngineTweaks.Count > 0)
        {
            sb.Append($"<div class=\"card\"><h3>{L.T("تعديلات يدوية في Engine.ini", "Manual Engine.ini tweaks")}</h3>");
            sb.Append($"<div class=\"sub\">{L.T($"تم العثور على {p.EngineTweaks.Count} تعديل يدوي، مما يدل على أنك تعدّل الإعدادات بنفسك", $"Found {p.EngineTweaks.Count} manual tweaks, a strong sign that you tune settings yourself")}</div><details><summary>{L.T("عرض", "Show")}</summary>");
            foreach (var g in p.EngineTweaks.GroupBy(t => t.Game))
            {
                sb.Append($"<div class=\"small\" style=\"margin-top:8px\"><b>{E(g.Key)}</b></div>");
                foreach (var t in g.Take(12)) sb.Append($"<div class=\"ltr small\"><code>{E(t.Tweak)}</code></div>");
            }
            sb.Append("</details></div>");
        }
        sb.Append("</div>");
    }

    // ---------- Games by tier ----------
    private static void RenderTiers(StringBuilder sb, ScanResult r)
    {
        var active = r.Games.Where(g => !g.Excluded && g.Tier is not null).ToList();
        var res = $"<span class=\"ltr\">{r.Hardware.Display.Width}×{r.Hardware.Display.Height}</span>";
        sb.Append($"<h2>{L.T("ألعابك مصنّفة حسب حملها على جهازك", "Your games by load on your PC")}</h2><div class=\"sub\">{L.T($"{active.Count} لعبة مثبّتة من جميع المنصات. الأرقام تقديرية للدقة {res} بأعلى الإعدادات، وسيتم تصحيحها لاحقاً بقياس الإطارات الفعلي", $"{active.Count} installed games from all platforms. Figures are estimates for {res} at maximum settings and will be corrected later by real frame-rate measurement")}</div>");

        foreach (var tier in new[] { Tier.Light, Tier.Medium, Tier.Heavy, Tier.VeryHeavy, Tier.Unknown })
        {
            var list = active.Where(g => g.Tier!.Tier == tier).OrderByDescending(g => g.Tier!.Headroom).ToList();
            if (list.Count == 0) continue;
            var (name, css, strategy) = TierInfo[tier];
            string color = css switch { "t-light" => "var(--light)", "t-medium" => "var(--medium)", "t-heavy" => "var(--heavy)", "t-vheavy" => "var(--vheavy)", _ => "var(--unknown)" };
            sb.Append($"<div class=\"tier-head\"><span class=\"dot\" style=\"background:{color}\"></span><h3 style=\"margin:0\">{name} ({list.Count})</h3><span class=\"sub\">{E(strategy)}</span></div>");
            sb.Append("<div class=\"grid\">");
            foreach (var g in list) RenderGame(sb, g, css);
            sb.Append("</div>");
        }

        var excluded = r.Games.Where(g => g.Excluded).ToList();
        if (excluded.Count > 0)
        {
            sb.Append($"<details style=\"margin-top:18px\"><summary>{L.T("مستثناة من التصنيف", "Excluded from classification")} (").Append(excluded.Count).Append(")</summary><div class=\"chips\">");
            foreach (var g in excluded) sb.Append($"<span class=\"chip\">{E(g.Name)} · {E(g.ExcludeReason)}</span>");
            sb.Append("</div></details>");
        }
    }

    private static void RenderGame(StringBuilder sb, GameRecord g, string css)
    {
        var t = g.Tier!;
        sb.Append($"<div class=\"card tier {css} game\"><h3>{E(g.Name)}</h3>");
        var meta = new List<string>();
        if (g.Engine?.Engine is GameEngine.Unreal) meta.Add("Unreal");
        if (g.Engine?.Engine is GameEngine.Unity) meta.Add("Unity");
        meta.Insert(0, g.Platform == "Other" ? L.T("بدون منصة", "No platform") : g.Platform);
        if (g.Store?.ReleaseYear is int y) meta.Add(y.ToString());
        if (g.DriveType is { } d) meta.Add(d);
        sb.Append($"<div class=\"small muted ltr\" style=\"text-align:{(L.En ? "left" : "right")}\">{E(string.Join(" · ", meta))}</div>");

        if (t.Tier != Tier.Unknown)
        {
            sb.Append($"<div class=\"plan\">{L.T("بدون رفع الدقة: حوالي", "Without upscaling: about")} <span class=\"fps ltr\">{N(t.EstimatedNativeFps)} FPS</span></div>");
            sb.Append($"<div class=\"plan\">{L.T("المقترح", "Suggested")}: <b class=\"ltr\">{E(PlanText(t.Plan))}</b></div>");
            if (t.Plan.ReduceSettings) sb.Append($"<div class=\"plan\" style=\"color:var(--vheavy)\">{L.T("يتطلب تخفيف بعض الإعدادات المُكلفة", "Needs some expensive settings lowered")}</div>");
        }
        foreach (var reason in t.Reasons) sb.Append($"<div class=\"small muted\">{E(reason)}</div>");

        sb.Append("<div class=\"chips\">");
        var s = g.Settings;
        if (s is null || !s.HasSignals) sb.Append($"<span class=\"chip warn\">{L.T("لم يتم العثور على ملف الإعدادات", "Settings file not found")}</span>");
        else
        {
            foreach (var f in new[] { Feature.MotionBlur, Feature.FilmGrain, Feature.ChromaticAberration, Feature.DepthOfField, Feature.Vignette, Feature.VSync, Feature.RayTracing })
                if (s.Toggles[f] != Toggle.Unknown)
                    sb.Append($"<span class=\"chip{(s.Toggles[f] == Toggle.Off ? " off" : "")}\">{E(FeatureAr[f])}</span>");
            if (s.Upscaler is not null) sb.Append($"<span class=\"chip ltr\">{E(s.Upscaler)} {E(s.UpscalerMode)}</span>");
            if (s.FrameGenMultiplier is int fg) sb.Append($"<span class=\"chip ltr\">FG ×{fg}</span>");
            if (s.QualityAverage is double q) sb.Append($"<span class=\"chip\">{L.T("الجودة", "Quality")} <span class=\"ltr\">{N(Math.Min(q, 1.33) * 100)}%</span></span>");
        }
        if (g.Engine?.AntiCheat is { } ac) sb.Append($"<span class=\"chip warn ltr\">{E(ac)}</span>");
        if (g.SteamCloud) sb.Append("<span class=\"chip\">Steam Cloud</span>");
        if (g.DriveType == "HDD") sb.Append($"<span class=\"chip warn\">{L.T("على قرص HDD", "On HDD")}</span>");
        sb.Append("</div>");

        if (g.ConfigFiles.Count > 0)
        {
            sb.Append($"<details class=\"small\" style=\"margin-top:8px\"><summary>{L.T("الملفات", "Files")}</summary>");
            foreach (var f in g.ConfigFiles) sb.Append($"<div class=\"ltr\"><code>{E(f)}</code></div>");
            sb.Append("</details>");
        }
        sb.Append("</div>");
    }

    public static string PlanText(Plan p)
    {
        var up = p.Mode is "DLAA" or "Native AA" ? $"{p.Mode} (native)" : $"{p.Upscaler} {p.Mode}";
        var fg = p.FrameGen > 1 ? $" + {p.FrameGenName} ×{p.FrameGen}" : "";
        return $"{up}{fg} → ~{N(p.OutputFps)} FPS" + (p.FrameGen > 1 ? $" (base ~{N(p.BaseFps)})" : "");
    }

    // ---------- Non-Steam games ----------
    private static void RenderOthers(StringBuilder sb, ScanResult r)
    {
        if (r.OtherGames.Count == 0) return;
        sb.Append($"<h2>{L.T("ألعاب محذوفة", "Uninstalled games")} ({r.OtherGames.Count})</h2><div class=\"sub\">{L.T("غير مثبّتة حالياً، لكن إعداداتها ما زالت محفوظة. يتعلّم البرنامج منها تفضيلاتك دون تعديلها", "No longer installed, but their settings remain. The app learns your preferences from them without changing them")}</div><div class=\"grid\" style=\"margin-top:12px\">");
        foreach (var g in r.OtherGames.OrderBy(g => g.Name))
        {
            var s = g.Settings!;
            sb.Append($"<div class=\"card\"><h3 class=\"ltr\" style=\"text-align:{(L.En ? "left" : "right")}\">{E(g.Name)}</h3><div class=\"chips\">");
            foreach (var f in new[] { Feature.MotionBlur, Feature.FilmGrain, Feature.ChromaticAberration, Feature.DepthOfField, Feature.Vignette, Feature.VSync, Feature.RayTracing })
                if (s.Toggles[f] != Toggle.Unknown)
                    sb.Append($"<span class=\"chip{(s.Toggles[f] == Toggle.Off ? " off" : "")}\">{E(FeatureAr[f])}</span>");
            if (s.Upscaler is not null) sb.Append($"<span class=\"chip ltr\">{E(s.Upscaler)} {E(s.UpscalerMode)}</span>");
            if (s.FrameGenMultiplier is int fg) sb.Append($"<span class=\"chip ltr\">FG ×{fg}</span>");
            if (s.QualityAverage is double q) sb.Append($"<span class=\"chip\">{L.T("الجودة", "Quality")} <span class=\"ltr\">{N(Math.Min(q, 1.33) * 100)}%</span></span>");
            sb.Append("</div></div>");
        }
        sb.Append("</div>");
    }

    private static void RenderNotes(StringBuilder sb)
    {
        sb.Append(L.En ? """
<h2>Notes</h2>
<div class="card small">
<div>• This scan is <b>read-only</b>; no files or registry values are changed.</div>
<div>• A struck-through setting means it is turned off in that game.</div>
<div>• Classification is an estimate based on Steam requirements, release year, resolution and ray tracing. It will be corrected by real frame-rate measurement in a later stage.</div>
<div>• "Settings file not found" means the game stores its settings in a location or format that is not supported yet and needs a dedicated profile.</div>
</div>
""" : """
<h2>ملاحظات</h2>
<div class="card small">
<div>• هذا الفحص <b>للقراءة فقط</b>، ولا يُعدّل أي ملف أو قيمة في السجل (Registry).</div>
<div>• الإعداد المشطوب يعني أنه معطّل في تلك اللعبة.</div>
<div>• التصنيف تقديري، ويعتمد على متطلبات Steam وسنة الإصدار والدقة وتتبّع الأشعة. وسيتم تصحيحه في مرحلة لاحقة بقياس الإطارات الفعلي.</div>
<div>• عبارة "لم يتم العثور على ملف الإعدادات" تعني أن اللعبة تحفظ إعداداتها في موقع أو صيغة غير مدعومة حالياً، وتحتاج إلى ملف تعريف خاص.</div>
</div>
""");
    }
}
