using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GameTuner.Core.FpsFixes;

/// <summary>
/// Looks for frame rate tools for a game on GitHub (public search API, no key: 10 searches a minute, plenty when run on demand).
/// Only results whose name/description mention the game AND frame rates are kept.
/// </summary>
public sealed class GithubSearch : IDisposable
{
    private readonly HttpClient _http;

    public GithubSearch()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("GameTuner/0.1");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    /// <summary>The repo must be about lifting a cap, not about FPS in general ("FPS booster", "FPS-style weapons"...).</summary>
    private static readonly Regex FpsWords = new(@"unlock|uncap|frame\s*-?rate|frame\s*(limit|cap|lock)|fps\s*(limit|cap|lock|unlock|uncap)|high\s*(fps|frame|refresh)|60\s*(fps|hz)|refresh\s*rate",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly HashSet<string> Stop = ["the", "of", "and", "a", "an", "edition", "remastered", "definitive", "goty", "game", "year", "complete", "enhanced", "special", "collection", "directors", "cut"];

    private static readonly Dictionary<string, string> Roman = new() { ["ii"] = "2", ["iii"] = "3", ["iv"] = "4", ["v"] = "5", ["vi"] = "6", ["vii"] = "7", ["viii"] = "8", ["ix"] = "9" };

    /// <summary>
    /// The words a result must contain, plus the series number if any.
    /// "Sekiro: Shadows Die Twice" → [sekiro]; "Dark Souls III" → [dark, souls] + 3;
    /// "The Elder Scrolls V: Skyrim" → [skyrim] (in a numbered series the subtitle is the real name).
    /// </summary>
    public static (List<string> Words, string? Number, List<string>? Subtitle) TitleWords(string name)
    {
        var parts = Regex.Split(name.Replace("™", "").Replace("®", ""), @"[:–—]| - ");
        List<string> Words(string s) => Regex.Matches(s.ToLowerInvariant(), "[a-z0-9]+").Select(m => m.Value).Where(w => !Stop.Contains(w)).ToList();
        var main = Words(parts[0]);
        string? number = main.Count > 1 && (Roman.TryGetValue(main[^1], out var r) ? r : Regex.IsMatch(main[^1], @"^\d{1,2}$") ? main[^1] : null) is { } n ? n : null;
        if (number is not null) main.RemoveAt(main.Count - 1);
        // numbered series with a subtitle: people also call it by the subtitle alone ("Skyrim", "Phantom Pain")
        List<string>? sub = number is not null && parts.Length > 1 && Words(parts[1]) is { Count: > 0 } s ? s.Take(2).ToList() : null;
        return (main.Take(2).ToList(), number, sub);
    }

    /// <summary>Typical bait repos that pass malware off as a game tool. Never shown.</summary>
    private static readonly Regex Bait = new(@"free\s*download|download\s*free|crack|keygen|cheat|aimbot|trainer|booster|optimi[sz]er|activator|loader\s*20\d\d|\b20\d\d\b.*\bdownload|unlocked performance|executor|spoofer|injector",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private const int MinStars = 5;

    /// <summary>Words of a repo name/description: "DarkSoulsIII-FPS" → dark, souls, 3, fps.</summary>
    private static HashSet<string> Tokens(string s)
    {
        s = Regex.Replace(s, "([a-z])([A-Z])|([a-zA-Z])([0-9])|([0-9])([a-zA-Z])", "$1$3$5 $2$4$6");
        return Regex.Matches(s.ToLowerInvariant(), "[a-z0-9]+").Select(m => Roman.TryGetValue(m.Value, out var d) ? d : m.Value).ToHashSet();
    }

    /// <exception cref="InvalidOperationException">The free search limit was reached (wait a minute).</exception>
    public async Task<List<RepoHit>?> SearchAsync(string gameName, CancellationToken ct = default)
    {
        var (words, number, sub) = TitleWords(gameName);
        if (words.Count == 0) return [];
        var q = Uri.EscapeDataString($"{string.Join(' ', sub ?? words)} fps in:name,description");
        try
        {
            using var resp = await _http.GetAsync($"https://api.github.com/search/repositories?q={q}&sort=stars&order=desc&per_page=30", ct);
            if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                throw new InvalidOperationException(L.T("وصلت لحد البحث المجاني في GitHub، جرّب بعد دقيقة.", "GitHub's free search limit was reached; try again in a minute."));
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var hits = new List<RepoHit>();
            foreach (var r in doc.RootElement.GetProperty("items").EnumerateArray())
            {
                var name = r.GetProperty("full_name").GetString() ?? "";
                var desc = r.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                if (r.TryGetProperty("archived", out var arch) && arch.GetBoolean() && hits.Count >= 3) continue;
                var hay = name + " " + desc;
                var flat = PcgwClient.Key(hay); // "EldenRingFpsUnlock" → "eldenringfpsunlock"
                if (Bait.IsMatch(hay) || r.GetProperty("stargazers_count").GetInt32() < MinStars) continue;
                if (!FpsWords.IsMatch(Regex.Replace(hay, "([a-z])([A-Z])", "$1 $2"))) continue;
                // "Dark Souls III" must not list Dark Souls 1 tools; "Elder Scrolls V: Skyrim" also matches plain "Skyrim"
                bool byTitle = words.All(w => flat.Contains(w)) && (number is null || Tokens(hay).Contains(number));
                bool bySubtitle = sub is not null && sub.All(w => flat.Contains(w));
                if (!byTitle && !bySubtitle) continue;
                hits.Add(new RepoHit(name, r.GetProperty("html_url").GetString()!, desc,
                    r.GetProperty("stargazers_count").GetInt32(), r.GetProperty("pushed_at").GetDateTime()));
                if (hits.Count == 6) break;
            }
            return hits;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (HttpRequestException) { return null; }
    }

    public void Dispose() => _http.Dispose();
}
