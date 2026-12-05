using GameTuner.Core.Games;
using GameTuner.Core.Hardware;
using GameTuner.Core.Settings;

namespace GameTuner.Core.Analysis;

public enum Tier { Light, Medium, Heavy, VeryHeavy, Unknown }

public sealed record Plan(
    string Upscaler,
    string Mode,
    string FrameGenName,
    int FrameGen,            // 1 = off
    double BaseFps,
    double OutputFps,
    int FpsCap,
    bool ReduceSettings);

public sealed record TierResult(
    Tier Tier,
    double DemandIndex,
    double Headroom,
    string DemandSource,     // "recommended" | "minimum" | "year" | "none"
    double EstimatedNativeFps,
    Plan Plan,
    List<string> Reasons);

/// <summary>Classifies a game as light/medium/heavy *relative to this PC* and proposes a plan. All numbers are estimates.</summary>
public static class Tierer
{
    public const double MinBaseFps = 60; // below this, frame generation feels laggy

    /// <param name="installGb">Size of the installed game (Steam's own number), if known.</param>
    public static TierResult Evaluate(HardwareInfo hw, HardwareDatabase db, StoreInfo? store, GameSettingsSnapshot? snap, double? installGb = null)
    {
        var reasons = new List<string>();
        string source;
        double baseIdx;

        var rec = db.MatchGpus(store?.RecommendedGraphics);
        var min = db.MatchGpus(store?.MinimumGraphics);
        if (rec.Count > 0)
        {
            baseIdx = rec.Average(g => g.Index);
            source = "recommended";
            reasons.Add(L.T("بطاقة الرسوميات الموصى بها: ", "Recommended GPU: ") + $"{string.Join(" / ", rec.Select(g => g.Name).Distinct())}");
        }
        else if (min.Count > 0)
        {
            baseIdx = min.Average(g => g.Index) * 1.6;
            source = "minimum";
            reasons.Add(L.T("من متطلبات الحد الأدنى: ", "From minimum requirements: ") + $"{string.Join(" / ", min.Select(g => g.Name).Distinct())}");
        }
        else if (store?.ReleaseYear is int y)
        {
            baseIdx = YearGuess(y);
            source = "year";
            reasons.Add(L.T($"تقدير بناءً على سنة الإصدار ({y})", $"Estimated from release year ({y})"));
        }
        else
        {
            return new TierResult(Tier.Unknown, 0, 0, "none", 0,
                Planner.Make(hw, double.NaN), [L.T("لا تتوفر بيانات كافية عن متطلبات اللعبة", "Not enough data about the game's requirements")]);
        }

        // Small games are rarely heavy: indie studios tend to list generous "recommended" GPUs
        // (e.g. an RTX 3070 for a 10 GB game that runs on far less), and a year guess assumes a big game.
        bool small = false;
        double? size = installGb is > 0.05 ? installGb : store?.StorageGb;
        if (size is double gb && SizeCap(gb) is double cap && cap < baseIdx)
        {
            baseIdx = cap;
            small = true;
            reasons.Add(L.T($"حجم اللعبة صغير ({gb:0.#} GB)، فهي غالباً خفيفة", $"Small game ({gb:0.#} GB), so it is most likely light"));
        }

        int year = store?.ReleaseYear ?? 0;
        // Steam "recommended" usually means ~1080p/60 at high; newer big games scale harder to max settings,
        // small games don't have costly ultra presets
        double ultra = small ? 1.0 : year >= 2020 ? 1.3 : year >= 2015 ? 1.15 : year > 0 ? 1.0 : 1.2;
        double res = Math.Pow((double)hw.Display.Width * hw.Display.Height / (1920.0 * 1080), 0.7);
        double rt = snap?.Toggles[Feature.RayTracing] == Toggle.On ? 1.3 : 1.0;
        if (rt > 1) reasons.Add(L.T("تتبّع الأشعة مفعّل (+30% من الحمل)", "Ray tracing on (+30% load)"));

        double demand = baseIdx * ultra * res * rt;
        double headroom = hw.Gpu.PerfIndex / demand;
        double native = Math.Clamp(60 * headroom, 5, 1000);

        var tier = headroom switch
        {
            >= 2.0 => Tier.Light,
            >= 1.3 => Tier.Medium,
            >= 0.8 => Tier.Heavy,
            _ => Tier.VeryHeavy,
        };

        return new TierResult(tier, Math.Round(demand, 1), Math.Round(headroom, 2), source, Math.Round(native),
                              Planner.Make(hw, native), reasons);
    }

    /// <summary>Highest believable 1080p demand for a game of this size.</summary>
    private static double? SizeCap(double gb) => gb switch
    {
        < 3 => 6,
        < 8 => 12,
        < 20 => 25,
        < 40 => 45,
        _ => null,
    };

    private static double YearGuess(int y) => y switch
    {
        <= 2008 => 2,
        <= 2011 => 5,
        <= 2014 => 12,
        <= 2016 => 25,
        <= 2018 => 32,
        <= 2020 => 42,
        <= 2022 => 52,
        <= 2024 => 60,
        _ => 68,
    };
}

public static class Planner
{
    private static readonly (string Mode, double Gain)[] Modes =
        [("Quality", 1.45), ("Balanced", 1.65), ("Performance", 1.9)];

    private const double FgEfficiency = 0.92; // frame generation costs a bit of base fps

    public static Plan Make(HardwareInfo hw, double native)
    {
        var f = hw.Gpu.Features;
        int hz = hw.Display.RefreshHz;
        int cap = hz >= 100 ? hz - 3 : hz; // stay inside the VRR window
        if (double.IsNaN(native)) return new Plan(f.Upscaler, "?", f.FrameGenName, 1, 0, 0, cap, false);

        if (native >= cap) return new Plan(f.Upscaler, f.NativeAa, f.FrameGenName, 1, native, cap, cap, false);

        foreach (var (mode, gain) in Modes)
            if (native * gain >= cap) return new Plan(f.Upscaler, mode, f.FrameGenName, 1, native * gain, cap, cap, false);

        foreach (var (mode, gain) in Modes)
        {
            double b = native * gain;
            if (b < Tierer.MinBaseFps) continue;
            int fg = Math.Clamp((int)Math.Ceiling(cap / (b * FgEfficiency)), 2, f.MaxFrameGen);
            return new Plan(f.Upscaler, mode, f.FrameGenName, fg, b * FgEfficiency, Math.Min(b * FgEfficiency * fg, cap), cap, false);
        }

        // too heavy even at Performance: max FG and flag that some settings should come down
        double pb = native * Modes[^1].Gain * FgEfficiency;
        int maxFg = f.MaxFrameGen;
        return new Plan(f.Upscaler, Modes[^1].Mode, f.FrameGenName, maxFg, pb, Math.Min(pb * maxFg, cap), cap, true);
    }
}
