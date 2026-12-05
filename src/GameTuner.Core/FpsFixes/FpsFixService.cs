using System.Reflection;
using System.Text.Json;
using GameTuner.Core.Scanning;

namespace GameTuner.Core.FpsFixes;

/// <summary>What the player said about a fix they tried.</summary>
public enum FixResult { Worked, Failed, TooFast }

/// <summary>
/// Finds out how to lift a game's built-in frame cap, as cheaply as possible:
/// 1) the list shipped with the app (instant, works offline),
/// 2) the local cache of earlier lookups (instant),
/// 3) a live PCGamingWiki lookup (two small requests, only when the game's page is opened, refreshed weekly),
/// 4) GitHub, only when the player presses the button.
/// Games with anti-cheat never get here (the caller checks). Nothing is ever downloaded or run: links open in the browser.
/// </summary>
public sealed class FpsFixService : IDisposable
{
    private static readonly TimeSpan Fresh = TimeSpan.FromDays(7), NotFoundFresh = TimeSpan.FromDays(3), RepoFresh = TimeSpan.FromDays(1);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _dir;
    private readonly Lazy<Dictionary<string, FpsFixInfo>> _bundled = new(LoadBundled);
    private PcgwClient? _wiki;
    private GithubSearch? _github;

    public FpsFixService(string dataDir)
    {
        _dir = Path.Combine(dataDir, "fpsfix");
        Directory.CreateDirectory(_dir);
    }

    // ===================== lookup =====================

    /// <summary>What is known right now, without any network (bundled list or cache). Null = nothing yet.</summary>
    public FpsFixInfo? Known(GameRecord g)
    {
        var cached = ReadCache<FpsFixInfo>(CachePath(g, "wiki"));
        if (cached is not null) return cached.Found || Bundled(g) is null ? cached : Bundled(g);
        return Bundled(g);
    }

    /// <summary>True when the info is missing or older than a week.</summary>
    public bool NeedsRefresh(GameRecord g)
    {
        var path = CachePath(g, "wiki");
        if (!File.Exists(path)) return true;
        var c = ReadCache<FpsFixInfo>(path);
        return c is null || DateTime.UtcNow - c.FetchedAt > (c.Found ? Fresh : NotFoundFresh);
    }

    /// <summary>Live lookup on PCGamingWiki (saved to the cache). Null = offline / site not reachable.</summary>
    public async Task<FpsFixInfo?> RefreshAsync(GameRecord g, CancellationToken ct = default)
    {
        _wiki ??= new PcgwClient();
        var info = await _wiki.LookupAsync(g.Steam?.AppId, Names(g), ct);
        if (info is null) return null;
        WriteCache(CachePath(g, "wiki"), info);
        return info.Found ? info : Bundled(g) ?? info;
    }

    /// <summary>Names to look the game up by: its own, then its install folder ("TESV: Skyrim" lives in "Skyrim Special Edition").</summary>
    private static List<string> Names(GameRecord g)
    {
        var names = new List<string> { g.Name };
        if ((g.Steam?.InstallPath ?? g.InstallPath) is { } dir && Path.GetFileName(Path.TrimEndingDirectorySeparator(dir)) is { Length: > 2 } folder &&
            PcgwClient.Key(folder) != PcgwClient.Key(g.Name))
            names.Add(folder);
        return names;
    }

    /// <summary>GitHub results from the last day, if any.</summary>
    public List<RepoHit>? KnownRepos(GameRecord g)
    {
        var path = CachePath(g, "github");
        return File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < RepoFresh ? ReadCache<List<RepoHit>>(path) : null;
    }

    public async Task<List<RepoHit>?> SearchGithubAsync(GameRecord g, CancellationToken ct = default)
    {
        if (KnownRepos(g) is { } known) return known;
        _github ??= new GithubSearch();
        var hits = await _github.SearchAsync(Known(g)?.PageTitle ?? g.Name, ct); // the wiki's title is the cleanest name
        if (hits is not null) WriteCache(CachePath(g, "github"), hits);
        return hits;
    }

    // ===================== what the player said =====================

    private string FeedbackPath => Path.Combine(_dir, "feedback.json");

    public Dictionary<string, FixResult> Feedback(GameRecord g) =>
        LoadFeedback().TryGetValue(g.Id, out var d) ? d : [];

    public void SetFeedback(GameRecord g, string url, FixResult? result)
    {
        var all = LoadFeedback();
        if (!all.TryGetValue(g.Id, out var d)) all[g.Id] = d = [];
        if (result is FixResult r) d[url] = r; else d.Remove(url);
        if (d.Count == 0) all.Remove(g.Id);
        WriteCache(FeedbackPath, all);
    }

    private Dictionary<string, Dictionary<string, FixResult>> LoadFeedback() =>
        ReadCache<Dictionary<string, Dictionary<string, FixResult>>>(FeedbackPath) ?? [];

    // ===================== bundled list =====================

    private FpsFixInfo? Bundled(GameRecord g)
    {
        var b = _bundled.Value;
        if (g.Steam?.AppId is int id && b.TryGetValue("steam:" + id, out var s)) return s;
        return b.TryGetValue("name:" + PcgwClient.Key(g.Name), out var n) ? n : null;
    }

    private static Dictionary<string, FpsFixInfo> LoadBundled()
    {
        var map = new Dictionary<string, FpsFixInfo>();
        try
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("GameTuner.Core.Data.fpsfixes.json");
            if (s is null) return map;
            foreach (var f in JsonSerializer.Deserialize<List<FpsFixInfo>>(s) ?? [])
            {
                f.Source = "bundled";
                if (f.SteamAppId is int id) map["steam:" + id] = f;
                if (f.PageTitle is { } t) map["name:" + PcgwClient.Key(t)] = f;
            }
        }
        catch { /* a broken list must not break the app */ }
        return map;
    }

    /// <summary>Builds the bundled list from PCGamingWiki (developer command). Keeps only games with a known cap/fix.</summary>
    public static async Task<List<FpsFixInfo>> BuildBundleAsync(IEnumerable<string> titles, Action<string>? log = null, CancellationToken ct = default)
    {
        using var wiki = new PcgwClient();
        var list = new List<FpsFixInfo>();
        foreach (var t in titles.Select(x => x.Trim()).Where(x => x.Length > 0 && !x.StartsWith('#')))
        {
            var info = await wiki.LookupAsync(null, [t], ct);
            if (info is null) { log?.Invoke($"  ! {t}: network error"); continue; }
            if (!info.Found) { log?.Invoke($"  ? {t}: no page"); continue; }
            bool capped = info.Fps120 is not FpsStatus.Yes || info.Fps60 is FpsStatus.Hackable or FpsStatus.No;
            log?.Invoke($"  {(capped ? "+" : "-")} {info.PageTitle}: 60={info.Fps60} 120={info.Fps120} steps={info.Steps.Count} links={info.Links.Count}");
            if (capped && list.All(x => x.PageTitle != info.PageTitle)) list.Add(info);
            await Task.Delay(1500, ct); // be gentle with the wiki (it refuses bursts)
        }
        return list;
    }

    // ===================== cache helpers =====================

    private string CachePath(GameRecord g, string kind)
    {
        var safe = string.Concat(g.Id.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c == ':' ? '_' : c));
        return Path.Combine(_dir, $"{safe}.{kind}.json");
    }

    private static T? ReadCache<T>(string path) where T : class
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null; }
        catch { return null; }
    }

    private static void WriteCache<T>(string path, T value)
    {
        try { File.WriteAllText(path, JsonSerializer.Serialize(value, Json)); }
        catch { /* cache only */ }
    }

    public void Dispose() { _wiki?.Dispose(); _github?.Dispose(); }
}
