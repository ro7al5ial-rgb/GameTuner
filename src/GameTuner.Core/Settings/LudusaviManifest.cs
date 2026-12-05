using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GameTuner.Core.Games;

namespace GameTuner.Core.Settings;

/// <summary>One game's Windows settings locations, as listed by the Ludusavi manifest.</summary>
public sealed class LudusaviEntry
{
    public string Name { get; set; } = "";
    public List<int> SteamIds { get; set; } = [];
    public List<string> InstallDirs { get; set; } = [];
    /// <summary>Paths tagged "config", with Ludusavi placeholders such as &lt;winLocalAppData&gt;. Files, folders or globs.</summary>
    public List<string> Files { get; set; } = [];
    /// <summary>"HKEY_CURRENT_USER/SOFTWARE/..." keys tagged "config".</summary>
    public List<string> Registry { get; set; } = [];
    /// <summary>Paths tagged "save" (save games), same placeholders as <see cref="Files"/>.</summary>
    public List<string> Saves { get; set; } = [];
    /// <summary>"HKEY_CURRENT_USER/..." keys tagged "save".</summary>
    public List<string> SaveRegistry { get; set; } = [];
}

/// <summary>
/// Where games keep their settings, from the community Ludusavi manifest (built from PCGamingWiki data,
/// https://github.com/mtkennerly/ludusavi-manifest). The 18 MB YAML is downloaded at most every two weeks and
/// boiled down to a small JSON index of the Windows "config" paths only.
/// </summary>
public sealed class LudusaviManifest
{
    private const string Url = "https://raw.githubusercontent.com/mtkennerly/ludusavi-manifest/master/data/manifest.yaml";
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(14);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private readonly Dictionary<int, LudusaviEntry> _bySteam = [];
    private readonly Dictionary<string, LudusaviEntry> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LudusaviEntry> _byInstallDir = new(StringComparer.OrdinalIgnoreCase);

    public int Count { get; }
    /// <summary>Every game in the list.</summary>
    public IReadOnlyList<LudusaviEntry> Entries { get; }

    private LudusaviManifest(List<LudusaviEntry> entries)
    {
        Count = entries.Count;
        Entries = entries;
        foreach (var e in entries)
        {
            foreach (var id in e.SteamIds) _bySteam.TryAdd(id, e);
            _byName.TryAdd(ConfigLocator.Norm(e.Name), e);
            foreach (var d in e.InstallDirs) _byInstallDir.TryAdd(d, e);
        }
    }

    public static LudusaviManifest Empty { get; } = new([]);

    /// <summary>Loads the cached index, refreshing it from the internet when it is old (and we may go online).
    /// Never throws: with no cache and no network it returns an empty manifest.</summary>
    public static async Task<LudusaviManifest> LoadAsync(string dataDir, bool online, Action<string>? log = null, CancellationToken ct = default)
    {
        var path = Path.Combine(dataDir, "cache", "ludusavi-v2.json"); // v2: save locations too
        List<LudusaviEntry>? entries = null;
        bool fresh = false;
        try
        {
            if (File.Exists(path))
            {
                entries = JsonSerializer.Deserialize<List<LudusaviEntry>>(File.ReadAllText(path), Json);
                fresh = DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < MaxAge;
            }
            else if (Path.Combine(dataDir, "cache", "ludusavi-config.json") is var old && File.Exists(old))
                entries = JsonSerializer.Deserialize<List<LudusaviEntry>>(File.ReadAllText(old), Json); // settings only, until it is refreshed
        }
        catch { entries = null; }

        if (online && (entries is null || !fresh))
        {
            try
            {
                log?.Invoke("Downloading the Ludusavi settings-location list...");
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("GameTuner/0.1");
                await using var stream = await http.GetStreamAsync(Url, ct);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var parsed = Parse(reader);
                if (parsed.Count > 1000) // a truncated download must not replace a good cache
                {
                    entries = parsed;
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var tmp = path + ".tmp";
                    File.WriteAllText(tmp, JsonSerializer.Serialize(entries, Json));
                    File.Move(tmp, path, overwrite: true);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { log?.Invoke($"  Ludusavi list unavailable ({ex.Message}); using what is cached"); }
        }
        return entries is { Count: > 0 } ? new LudusaviManifest(entries) : Empty;
    }

    /// <summary>Finds the game by Steam app id first, then by name or install folder name.</summary>
    public LudusaviEntry? Find(int? steamAppId, string name, string? installPath)
    {
        if (steamAppId is int id && _bySteam.TryGetValue(id, out var e)) return e;
        if (_byName.TryGetValue(ConfigLocator.Norm(name), out e)) return e;
        if (installPath is not null && _byInstallDir.TryGetValue(Path.GetFileName(installPath.TrimEnd('\\')), out e)) return e;
        return null;
    }

    // ---------------- resolving paths on this PC ----------------

    private static readonly HashSet<string> SettingsExt = new(StringComparer.OrdinalIgnoreCase)
        { ".ini", ".cfg", ".txt", ".json", ".xml", ".settings", ".conf", ".config", ".yaml", ".yml", ".toml", ".lua", "" };
    private static readonly Regex NotSettings = new(@"(^|[^a-z])(log|crash|dump|backup|cache|shader|achiev|telemetry|analytic)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// The entry's config files that exist on this PC.
    /// Exact: files the manifest names one by one (only the folders above them may be wildcards): trusted as they are.
    /// Loose: what a folder or "*.cfg" entry leads to. Many entries name a whole folder, which also holds add-ons,
    /// readmes and engine leftovers, so these are filtered by name and meant only as a last resort.
    /// </summary>
    public static (List<string> Exact, List<string> Loose) ResolveFiles(LudusaviEntry e, string? installPath)
    {
        var exact = new List<string>();
        var loose = new List<string>();
        foreach (var pattern in e.Files)
        {
            bool namedFile = pattern.Split('/')[^1].IndexOfAny(['*', '?']) < 0;
            foreach (var expanded in Expand(pattern, installPath))
                foreach (var hit in Glob(expanded))
                {
                    if (File.Exists(hit))
                    {
                        if (namedFile) { if (IsSettingsFile(hit, explicitName: true)) exact.Add(hit); }
                        else if (IsSettingsFile(hit, explicitName: false)) loose.Add(hit);
                    }
                    else if (Directory.Exists(hit)) loose.AddRange(FromFolder(hit));
                }
        }
        static List<string> Clean(List<string> l) => l.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToList();
        return (Clean(exact), Clean(loose));
    }

    private static IEnumerable<string> FromFolder(string dir)
    {
        try
        {
            // an Unreal Saved\Config folder: only the two files that hold the player's settings
            var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true };
            var gus = Directory.EnumerateFiles(dir, "GameUserSettings.ini", opts)
                               .Where(f => !f.Contains(@"\CrashReport", StringComparison.OrdinalIgnoreCase))
                               .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            if (gus is not null) return ConfigLocator.UnrealFiles(Path.GetDirectoryName(gus)!);

            var shallow = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 1, IgnoreInaccessible = true };
            return Directory.EnumerateFiles(dir, "*", shallow)
                            .Where(f => ConfigLocator.LooksLikeSettingsFile(Path.GetFileName(f)) && IsSettingsFile(f, explicitName: false))
                            .Take(8).ToList();
        }
        catch { return []; }
    }

    /// <summary>The entry's registry keys in the "Company\Product" form Unity uses, when they exist.</summary>
    public static List<(string Company, string Product)> ResolveRegistry(LudusaviEntry e)
    {
        var list = new List<(string, string)>();
        foreach (var r in e.Registry)
        {
            var parts = r.Split('/');
            if (parts.Length == 4 && parts[0].Equals("HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase) &&
                parts[1].Equals("SOFTWARE", StringComparison.OrdinalIgnoreCase) && !parts[2].Contains('*') && !parts[3].Contains('*'))
                list.Add((parts[2], parts[3]));
        }
        return list;
    }

    private static bool IsSettingsFile(string f, bool explicitName)
    {
        try
        {
            var fi = new FileInfo(f);
            if (fi.Length is 0 or > 2_000_000) return false;
            if (!SettingsExt.Contains(fi.Extension)) return false;
            // a file the manifest names exactly is trusted; inside a folder, skip logs and caches
            if (!explicitName && NotSettings.IsMatch(fi.Name)) return false;
            var head = new char[512];
            using var r = new StreamReader(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            int n = r.Read(head, 0, head.Length);
            return Array.IndexOf(head, '\0', 0, n) < 0; // binary files can't be read or edited
        }
        catch { return false; }
    }

    internal static IEnumerable<string> Expand(string p, string? installPath)
    {
        if (p.Contains("<xdg") || p.StartsWith("<home>/Library", StringComparison.Ordinal)) yield break;
        if ((p.Contains("<base>") || p.Contains("<game>")) && installPath is null) yield break;
        string? steam = p.Contains("<root>") ? SteamLibraryScanner.FindSteamPath() : null;
        if (p.Contains("<root>") && steam is null) yield break;

        var docs = p.Contains("<winDocuments>") ? ConfigLocator.AllDocuments : [ConfigLocator.Documents];
        foreach (var d in docs)
        {
            var s = p.Replace("<base>", installPath ?? "")
                     .Replace("<game>", installPath is null ? "" : Path.GetFileName(installPath.TrimEnd('\\')))
                     .Replace("<root>", steam ?? "")
                     .Replace("<storeUserId>", "*")
                     .Replace("<osUserName>", Environment.UserName)
                     .Replace("<winLocalAppData>", ConfigLocator.LocalAppData)
                     .Replace("<winAppData>", ConfigLocator.RoamingAppData)
                     .Replace("<winDocuments>", d)
                     .Replace("<winProgramData>", Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData))
                     .Replace("<winPublic>", Path.Combine(Path.GetDirectoryName(ConfigLocator.UserProfile) ?? @"C:\Users", "Public"))
                     .Replace("<winDir>", Environment.GetFolderPath(Environment.SpecialFolder.Windows))
                     .Replace("<home>", ConfigLocator.UserProfile);
            if (s.Contains('<')) continue; // a placeholder we don't know
            yield return s.Replace('/', '\\');
        }
    }

    /// <summary>Expands * ? and ** in a Windows path. Capped so a broad pattern can't walk the whole disk.</summary>
    internal static List<string> Glob(string path)
    {
        if (path.IndexOfAny(['*', '?']) < 0) return File.Exists(path) || Directory.Exists(path) ? [path] : [];
        var parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var current = new List<string> { parts[0] + "\\" };
        for (int i = 1; i < parts.Length && current.Count > 0; i++)
        {
            var seg = parts[i];
            var next = new List<string>();
            foreach (var dir in current)
            {
                if (!Directory.Exists(dir)) continue;
                try
                {
                    if (seg == "**")
                    {
                        next.Add(dir);
                        var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true };
                        next.AddRange(Directory.EnumerateDirectories(dir, "*", opts).Take(200));
                    }
                    else if (seg.IndexOfAny(['*', '?']) >= 0)
                        next.AddRange(Directory.EnumerateFileSystemEntries(dir, seg).Take(50));
                    else
                    {
                        var c = Path.Combine(dir, seg);
                        if (File.Exists(c) || Directory.Exists(c)) next.Add(c);
                    }
                }
                catch { }
            }
            current = next.Distinct(StringComparer.OrdinalIgnoreCase).Take(300).ToList();
        }
        return current;
    }

    // ---------------- parsing ----------------

    /// <summary>
    /// A small line-based reader for the manifest's fixed layout (block style, 2-space indents). Keeps only
    /// games with Windows (or any-OS) "config" files or registry keys.
    /// </summary>
    public static List<LudusaviEntry> Parse(TextReader reader)
    {
        var result = new List<LudusaviEntry>();
        LudusaviEntry? game = null;
        string section = "";      // level-2 key: files, registry, steam, id, installDir...
        string sub = "";          // level-4 key inside id: (steamExtra)
        string? pathKey = null;   // current files:/registry: entry
        bool isConfig = false;
        bool isSave = false;
        string inner = "";        // tags or when
        var whenOs = new List<string?>(); // one slot per "when" item; null = no os given

        void FlushPath()
        {
            if (game is null || pathKey is null) { pathKey = null; return; }
            bool windows = whenOs.Count == 0 || whenOs.Any(o => o is null || o == "windows");
            if (isConfig && windows)
                (section == "registry" ? game.Registry : game.Files).Add(pathKey);
            if (isSave && windows)
                (section == "registry" ? game.SaveRegistry : game.Saves).Add(pathKey);
            pathKey = null; isConfig = false; isSave = false; inner = ""; whenOs.Clear();
        }
        void FlushGame()
        {
            FlushPath();
            if (game is not null && (game.Files.Count > 0 || game.Registry.Count > 0 || game.Saves.Count > 0 || game.SaveRegistry.Count > 0)) result.Add(game);
            game = null;
        }

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0 || line.TrimStart().StartsWith('#')) continue;
            int indent = 0;
            while (indent < line.Length && line[indent] == ' ') indent++;
            var text = line[indent..];

            if (indent == 0)
            {
                FlushGame();
                game = new LudusaviEntry { Name = Key(text) ?? "" };
                section = ""; sub = "";
                continue;
            }
            if (game is null) continue;

            if (indent == 2) { FlushPath(); section = Key(text) ?? ""; sub = ""; continue; }

            switch (section)
            {
                case "files" or "registry":
                    if (indent == 4) { FlushPath(); pathKey = Key(text); }
                    else if (indent == 6) inner = Key(text) ?? "";
                    else if (pathKey is not null && inner == "tags" && text.StartsWith("- ") && text[2..].Trim() is var tag && tag is "config" or "save")
                    {
                        if (tag == "config") isConfig = true; else isSave = true;
                    }
                    else if (pathKey is not null && inner == "when")
                    {
                        if (indent == 8 && text.StartsWith("- ")) { whenOs.Add(null); text = text[2..]; }
                        if (whenOs.Count > 0 && text.StartsWith("os:")) whenOs[^1] = text[3..].Trim();
                    }
                    break;
                case "steam":
                    if (indent == 4 && text.StartsWith("id:") && int.TryParse(text[3..].Trim(), out var sid)) game.SteamIds.Add(sid);
                    break;
                case "id":
                    if (indent == 4) sub = Key(text) ?? "";
                    else if (sub == "steamExtra" && text.StartsWith("- ") && int.TryParse(text[2..].Trim(), out var xid)) game.SteamIds.Add(xid);
                    break;
                case "installDir":
                    if (indent == 4 && Key(text) is { Length: > 0 } dir) game.InstallDirs.Add(dir);
                    break;
            }
        }
        FlushGame();
        return result;
    }

    /// <summary>The key of a "key: value" / "key:" line, unquoted.</summary>
    private static string? Key(string text)
    {
        if (text.StartsWith('"'))
        {
            var sb = new StringBuilder();
            for (int i = 1; i < text.Length; i++)
            {
                if (text[i] == '\\' && i + 1 < text.Length) { sb.Append(text[++i]); continue; }
                if (text[i] == '"') return sb.ToString();
                sb.Append(text[i]);
            }
            return sb.ToString();
        }
        int c = text.IndexOf(": ", StringComparison.Ordinal);
        if (c < 0) c = text.EndsWith(':') ? text.Length - 1 : -1;
        return c < 0 ? null : text[..c];
    }
}
