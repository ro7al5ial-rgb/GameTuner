using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GameTuner.Core.FpsFixes;

/// <summary>
/// Reads one game's page from PCGamingWiki (public MediaWiki API, no key needed) and pulls out
/// the frame rate status, the note about it and the fix section with its links.
/// Two small requests per game; the caller caches the result.
/// </summary>
public sealed class PcgwClient : IDisposable
{
    private const string Site = "https://www.pcgamingwiki.com";
    private readonly HttpClient _http;

    public PcgwClient()
    {
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All })
        { Timeout = TimeSpan.FromSeconds(12) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) GameTuner/0.1");
    }

    /// <summary>Null = network problem (try again later). Found=false = the wiki has no page for it.</summary>
    /// <param name="names">The game's name first, then other names to try (e.g. its install folder).</param>
    public async Task<FpsFixInfo?> LookupAsync(int? steamAppId, IReadOnlyList<string> names, CancellationToken ct = default)
    {
        try
        {
            string? title = steamAppId is int id ? await TitleFromAppIdAsync(id, ct) : null;
            (string Title, string Text)? text = null;
            if (title is not null) text = await WikitextAsync(title, ct);
            else
                foreach (var name in names)
                {
                    text = await WikitextAsync(name, ct) ?? await WikitextAsync(await SearchTitleAsync(name, ct), ct);
                    if (text is not null) break;
                }
            if (text is null) return new FpsFixInfo { Found = false, FetchedAt = DateTime.UtcNow, SteamAppId = steamAppId };
            var info = Parse(text.Value.Title, text.Value.Text);
            info.SteamAppId ??= steamAppId;
            return info;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; } // timeout
        catch (HttpRequestException) { return null; }
    }

    private async Task<string?> TitleFromAppIdAsync(int appId, CancellationToken ct)
    {
        using var resp = await _http.GetAsync($"{Site}/api/appid.php?appid={appId}", ct);
        var loc = resp.Headers.Location?.ToString();
        if (loc is null || !loc.Contains("/wiki/")) return null;
        return Uri.UnescapeDataString(loc[(loc.IndexOf("/wiki/") + 6)..]).Replace('_', ' ');
    }

    private async Task<(string Title, string Text)?> WikitextAsync(string? title, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var url = $"{Site}/w/api.php?action=query&prop=revisions&rvprop=content&rvslots=main&redirects=1&format=json&formatversion=2&titles={Uri.EscapeDataString(title)}";
        using var doc = JsonDocument.Parse(await _http.GetStringAsync(url, ct));
        var page = doc.RootElement.GetProperty("query").GetProperty("pages")[0];
        if (page.TryGetProperty("missing", out _) || !page.TryGetProperty("revisions", out var revs)) return null;
        return (page.GetProperty("title").GetString()!, revs[0].GetProperty("slots").GetProperty("main").GetProperty("content").GetString() ?? "");
    }

    /// <summary>Games bought outside Steam: finds the page by name, only on a clear match.</summary>
    private async Task<string?> SearchTitleAsync(string name, CancellationToken ct)
    {
        var url = $"{Site}/w/api.php?action=query&list=search&srnamespace=0&srlimit=3&format=json&formatversion=2&srsearch={Uri.EscapeDataString(name)}";
        using var doc = JsonDocument.Parse(await _http.GetStringAsync(url, ct));
        var key = Key(name);
        foreach (var hit in doc.RootElement.GetProperty("query").GetProperty("search").EnumerateArray())
        {
            var t = hit.GetProperty("title").GetString() ?? "";
            var k = Key(t);
            if (k == key || (key.Length >= 6 && (k.StartsWith(key) || key.StartsWith(k)))) return t;
        }
        return null;
    }

    internal static string Key(string s) => Regex.Replace(s.ToLowerInvariant(), "[^a-z0-9]", "");

    // ===================== wikitext → info =====================

    public static FpsFixInfo Parse(string title, string text)
    {
        var info = new FpsFixInfo
        {
            PageTitle = title,
            PageUrl = $"{Site}/wiki/{Uri.EscapeDataString(title.Replace(' ', '_')).Replace("%2F", "/")}",
            FetchedAt = DateTime.UtcNow,
            Fps60 = Field(text, "60 fps")?.ToLowerInvariant(),
            Fps120 = Field(text, "120 fps")?.ToLowerInvariant(),
            Engine = Regex.Match(text, @"\{\{Infobox game/row/engine\|([^|}]+)") is { Success: true } em ? em.Groups[1].Value.Trim() : null,
        };
        if (int.TryParse(Field(text, "steam appid")?.Split(',')[0].Trim(), out var appId)) info.SteamAppId = appId;

        var links = new List<FixLink>();
        var rawNotes = Field(text, "120 fps notes") is { Length: > 0 } n120 ? n120 : Field(text, "60 fps notes");
        if (rawNotes is { Length: > 0 })
        {
            info.Notes = Clean(rawNotes, links);
            if (info.Notes.Length > 600) info.Notes = info.Notes[..600] + "…";
        }

        // the fix section: the one the note points to ("See [[#Anchor|...]]"), else the usual "High frame rate"
        var anchors = rawNotes is null ? [] : Regex.Matches(rawNotes, @"\[\[#([^|\]]+)").Select(m => m.Groups[1].Value.Trim()).ToList();
        anchors.Add("High frame rate");
        foreach (var anchor in anchors)
        {
            if (Section(text, anchor) is not { } sec) continue;
            foreach (var step in FixSteps(sec, links)) if (!info.Steps.Contains(step)) info.Steps.Add(step);
            break;
        }
        if (info.Steps.Count > 8) info.Steps = info.Steps.Take(8).ToList();
        info.Links = links.Where(l => !IsReference(l.Url)).DistinctBy(l => l.Url.TrimEnd('/')).Take(8).ToList();
        return info;
    }

    /// <summary>"|60 fps notes = ..." (one line; the wiki keeps these fields on one line).</summary>
    private static string? Field(string text, string name)
    {
        var m = Regex.Match(text, @"^\|\s*" + Regex.Escape(name) + @"\s*=[ \t]*(.*)$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        var v = m.Success ? m.Groups[1].Value.Trim() : null;
        return string.IsNullOrEmpty(v) ? null : v;
    }

    /// <summary>The body of the section whose heading matches the anchor (until the next heading of the same or a higher level).</summary>
    private static string? Section(string text, string anchor)
    {
        var want = Key(anchor);
        foreach (Match h in Regex.Matches(text, @"^(={2,5})\s*(.+?)\s*\1\s*$", RegexOptions.Multiline))
        {
            var heading = Regex.Replace(h.Groups[2].Value, @"\[\[(?:[^|\]]*\|)?([^\]]+)\]\]|\[\S+\s+([^\]]+)\]", "$1$2");
            if (Key(heading) != want) continue;
            int level = h.Groups[1].Length, start = h.Index + h.Length;
            var next = Regex.Matches(text[start..], @"^(={2,5})[^=\n].*?\1\s*$", RegexOptions.Multiline)
                            .FirstOrDefault(m => m.Groups[1].Length <= level);
            var body = next is null ? text[start..] : text.Substring(start, next.Index);
            return body.Length > 6000 ? body[..6000] : body;
        }
        return null;
    }

    /// <summary>The fix lines of a section: "{{Fixbox/fix|...}}" items and "# step" lines.</summary>
    private static IEnumerable<string> FixSteps(string section, List<FixLink> links)
    {
        // a sub-heading names the tool (e.g. "=== [https://github.com/... Tool] ===") — keep its link
        foreach (Match m in Regex.Matches(section, @"^={3,5}\s*(.+?)\s*={3,5}\s*$", RegexOptions.Multiline))
            Clean(m.Groups[1].Value, links);

        foreach (var line in section.Split('\n'))
        {
            var l = line.Trim();
            // "{{Fixbox|description=Use [https://... Tool]|ref=...|fix=" — the fix's title, usually with the tool's link
            if (Regex.Match(l, @"^\{\{Fixbox\s*\|\s*description\s*=\s*(.+?)(?:\|\s*(?:ref|fix)\s*=.*)?$", RegexOptions.IgnoreCase) is { Success: true } fb)
            {
                var c = Clean(fb.Groups[1].Value, links).Trim();
                if (c.Length is > 3 and < 400) yield return c;
                continue;
            }
            if (l.StartsWith("{{Fixbox/fix|", StringComparison.OrdinalIgnoreCase) || l.StartsWith("{{Fixbox/fix |", StringComparison.OrdinalIgnoreCase) ||
                l.StartsWith('#') || l.StartsWith("{{ii}}") || l.StartsWith("{{++}}") || l.StartsWith("{{--}}"))
            {
                var c = Clean(l.TrimStart('#', ' '), links).Trim();
                if (c.Length is > 3 and < 400) yield return c;
            }
        }
    }

    private static bool IsReference(string url) =>
        Regex.IsMatch(url, @"steamcommunity\.com/app/\d+/discussions|reddit\.com|youtube\.com|youtu\.be|archive\.org|twitter\.com|x\.com/", RegexOptions.IgnoreCase);

    // ===================== wiki markup → plain text =====================

    /// <summary>Turns wiki markup into readable text and collects the external links it contains.</summary>
    internal static string Clean(string s, List<FixLink> links)
    {
        s = Regex.Replace(s, @"<ref[^>/]*/>", "");
        s = Regex.Replace(s, @"<ref[^>]*>.*?</ref>", "", RegexOptions.Singleline);
        s = Templates(s);
        s = Regex.Replace(s, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"</?(code|nowiki|small|sup|span|div|b|i|u|s)[^>]*>", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\[\[(?:File|Image|Category):[^\]]*\]\]", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\[\[(?:[^|\]]*\|)?([^\]]+)\]\]", "$1");
        s = Regex.Replace(s, @"\[(https?://[^\s\]]+)(?:\s+([^\]]*))?\]", m =>
        {
            var url = m.Groups[1].Value;
            var label = m.Groups[2].Success && m.Groups[2].Value.Trim() is { Length: > 0 } t ? t : url;
            links.Add(new FixLink(label, url));
            return label;
        });
        s = s.Replace("'''", "").Replace("''", "");
        s = WebUtility.HtmlDecode(s);
        s = Regex.Replace(s, @"[ \t]+", " ");
        s = Regex.Replace(s, @"\s*\n\s*", "\n").Trim();
        return s;
    }

    /// <summary>Expands the few templates that carry text and drops the rest (references, icons...).</summary>
    private static string Templates(string s)
    {
        var sb = new StringBuilder();
        int i = 0;
        while (i < s.Length)
        {
            int open = s.IndexOf("{{", i, StringComparison.Ordinal);
            if (open < 0) { sb.Append(s, i, s.Length - i); break; }
            sb.Append(s, i, open - i);
            int depth = 0, j = open;
            for (; j < s.Length - 1; j++)
            {
                if (s[j] == '{' && s[j + 1] == '{') { depth++; j++; }
                else if (s[j] == '}' && s[j + 1] == '}') { depth--; j++; if (depth == 0) break; }
            }
            if (depth != 0) { sb.Append(s, open, s.Length - open); break; } // unbalanced: keep as is
            sb.Append(Template(s.Substring(open + 2, j - open - 3)));
            i = j + 1;
        }
        return sb.ToString();
    }

    private static string Template(string inner)
    {
        var parts = SplitTop(inner);
        var name = parts[0].Trim().ToLowerInvariant();
        string Arg(int k) => parts.Count > k ? Templates(parts[k]).Trim() : "";
        return name switch
        {
            "fixbox/fix" => Arg(1),
            "file" or "code" or "key" or "folder" or "registry" or "cvar" or "term" => Arg(1),
            "p" => "<" + Arg(1) + ">",
            "ii" or "++" or "--" or "mm" or "--+" or "+" => "• ",
            "infobox/row/engine" => Arg(1),
            _ => "",
        };
    }

    private static List<string> SplitTop(string s)
    {
        var parts = new List<string>();
        int depth = 0, start = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (i + 1 < s.Length && ((s[i] == '{' && s[i + 1] == '{') || (s[i] == '[' && s[i + 1] == '['))) { depth++; i++; }
            else if (i + 1 < s.Length && ((s[i] == '}' && s[i + 1] == '}') || (s[i] == ']' && s[i + 1] == ']'))) { depth--; i++; }
            else if (s[i] == '|' && depth == 0) { parts.Add(s[start..i]); start = i + 1; }
        }
        parts.Add(s[start..]);
        return parts;
    }

    public void Dispose() => _http.Dispose();
}
