using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GameTuner.Core.Games;

public sealed record StoreInfo(
    int AppId,
    string? Type,
    string? Name,
    int? ReleaseYear,
    string? RecommendedGraphics,
    string? MinimumGraphics,
    List<string> Genres,
    double? StorageGb = null); // disk space the store page asks for (recommended, else minimum)

/// <summary>Reads public game info (type, release year, PC requirements) from the Steam store, cached on disk.</summary>
public sealed class SteamStoreClient : IDisposable
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromDays(30);
    private readonly HttpClient _http;
    private readonly string _cacheDir;
    private DateTime _lastRequest = DateTime.MinValue;

    public SteamStoreClient(string cacheDir)
    {
        _cacheDir = cacheDir;
        Directory.CreateDirectory(_cacheDir);
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("GameTuner/0.1");
    }

    public async Task<StoreInfo?> GetAsync(int appId, bool allowNetwork, CancellationToken ct = default)
    {
        var cache = Path.Combine(_cacheDir, $"{appId}.json");
        string? json = null;
        if (File.Exists(cache) && (!allowNetwork || DateTime.UtcNow - File.GetLastWriteTimeUtc(cache) < CacheTtl))
            json = await File.ReadAllTextAsync(cache, ct);

        if (json is null && allowNetwork)
        {
            json = await FetchAsync(appId, ct);
            if (json is not null) await File.WriteAllTextAsync(cache, json, ct);
        }
        return json is null ? null : Parse(appId, json);
    }

    /// <summary>Finds the Steam app id for a game bought elsewhere (Game Pass, Epic...) so we can read its requirements.</summary>
    public async Task<int?> FindAppIdAsync(string name, bool allowNetwork, CancellationToken ct = default)
    {
        var key = System.Text.RegularExpressions.Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]", "");
        if (key.Length < 3) return null;
        var cache = Path.Combine(_cacheDir, $"search_{key}.txt");
        if (File.Exists(cache)) return int.TryParse(await File.ReadAllTextAsync(cache, ct), out var c) && c > 0 ? c : null;
        if (!allowNetwork) return null;

        var wait = TimeSpan.FromMilliseconds(350) - (DateTime.UtcNow - _lastRequest);
        if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
        _lastRequest = DateTime.UtcNow;
        int? found = null;
        try
        {
            var url = $"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(name)}&l=english&cc=us";
            using var doc = JsonDocument.Parse(await _http.GetStringAsync(url, ct));
            foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
            {
                var n = System.Text.RegularExpressions.Regex.Replace((item.GetProperty("name").GetString() ?? "").ToLowerInvariant(), "[^a-z0-9]", "");
                // only accept a clear match: same name, or one name fully containing the other
                if (n == key || (key.Length >= 6 && (n.StartsWith(key) || key.StartsWith(n))))
                {
                    found = item.GetProperty("id").GetInt32();
                    break;
                }
            }
        }
        catch { return null; } // network error: don't cache
        await File.WriteAllTextAsync(cache, (found ?? 0).ToString(), ct);
        return found;
    }

    private async Task<string?> FetchAsync(int appId, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var wait = TimeSpan.FromMilliseconds(350) - (DateTime.UtcNow - _lastRequest);
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            _lastRequest = DateTime.UtcNow;
            try
            {
                using var resp = await _http.GetAsync($"https://store.steampowered.com/api/appdetails?appids={appId}&l=english&cc=us", ct);
                if (resp.StatusCode == HttpStatusCode.TooManyRequests) { await Task.Delay(TimeSpan.FromSeconds(30), ct); continue; }
                if (!resp.IsSuccessStatusCode) return null;
                var body = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);
                var entry = doc.RootElement.GetProperty(appId.ToString());
                if (!entry.GetProperty("success").GetBoolean()) return "{}";
                return entry.GetProperty("data").GetRawText();
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (HttpRequestException) { return null; }
        }
        return null;
    }

    private static StoreInfo? Parse(int appId, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var d = doc.RootElement;
            if (d.ValueKind != JsonValueKind.Object || !d.TryGetProperty("type", out var typeEl)) return new(appId, null, null, null, null, null, []);

            int? year = null;
            if (d.TryGetProperty("release_date", out var rd) && rd.TryGetProperty("date", out var date) &&
                Regex.Match(date.GetString() ?? "", @"(19|20)\d\d") is { Success: true } ym)
                year = int.Parse(ym.Value);

            string? rec = null, min = null;
            double? storage = null;
            if (d.TryGetProperty("pc_requirements", out var req) && req.ValueKind == JsonValueKind.Object)
            {
                if (req.TryGetProperty("recommended", out var r)) { rec = GraphicsLine(r.GetString()); storage = StorageGb(r.GetString()); }
                if (req.TryGetProperty("minimum", out var m)) { min = GraphicsLine(m.GetString()); storage ??= StorageGb(m.GetString()); }
            }

            var genres = d.TryGetProperty("genres", out var g) && g.ValueKind == JsonValueKind.Array
                ? g.EnumerateArray().Select(x => x.GetProperty("description").GetString() ?? "").ToList()
                : [];

            return new(appId, typeEl.GetString(), d.TryGetProperty("name", out var n) ? n.GetString() : null,
                       year, rec, min, genres, storage);
        }
        catch { return null; }
    }

    /// <summary>"Storage: 4 GB available space" → 4. Null if the page does not say.</summary>
    internal static double? StorageGb(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var text = WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", " "));
        var m = Regex.Match(text, @"(Storage|Hard Drive|Hard Disk Space|Hard Disk|HDD|Disk Space)\s*:\s*([\d.,]+)\s*(GB|MB|TB)", RegexOptions.IgnoreCase);
        if (!m.Success || !double.TryParse(m.Groups[2].Value.Replace(",", ""), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)) return null;
        return m.Groups[3].Value.ToUpperInvariant() switch { "MB" => v / 1024, "TB" => v * 1024, _ => v };
    }

    /// <summary>Extracts the "Graphics:" line from Steam's requirements HTML.</summary>
    internal static string? GraphicsLine(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var text = Regex.Replace(html, @"<br\s*/?>|</li>|</p>", "\n", RegexOptions.IgnoreCase);
        text = WebUtility.HtmlDecode(Regex.Replace(text, "<[^>]+>", ""));
        foreach (var line in text.Split('\n'))
        {
            var m = Regex.Match(line, @"^\s*(Graphics|Video Card|Video|GPU|Graphics Card)\s*:\s*(.+)$", RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups[2].Value.Trim();
        }
        return null;
    }

    public void Dispose() => _http.Dispose();
}
