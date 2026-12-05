using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace GameTuner.Core.Safety;

/// <summary>One point in time of a Ludusavi backup: a full backup, or a differential one combined with its full backup.</summary>
public sealed class LudusaviPoint
{
    public required string Name { get; init; }
    public DateTime When { get; init; }
    public bool Differential { get; init; }
    public string? Comment { get; init; }
    /// <summary>Original path ("C:/Users/x/a.sav") → (sha1, size, the backup that holds the file).</summary>
    public Dictionary<string, (string Sha1, long Size, string Container)> Files { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public bool HasRegistry { get; init; }
}

/// <summary>One game folder of a Ludusavi backup.</summary>
public sealed class LudusaviGame
{
    public required string Folder { get; init; }
    public required string Name { get; init; }
    public Dictionary<string, string> Drives { get; init; } = [];
    public List<LudusaviPoint> Points { get; init; } = [];
}

/// <summary>
/// Reads backups made by Ludusavi (https://github.com/mtkennerly/ludusavi), e.g. copied over from another PC.
/// Layout: one folder per game with a mapping.yaml; each backup is the game folder itself ("."), a "backup-&lt;time&gt;" folder,
/// or a ZIP; files are stored as drive-C/Users/... ; differential backups list only changed files (null = deleted).
/// The backup is only read, never changed.
/// </summary>
public static class LudusaviImport
{
    /// <summary>All games in a Ludusavi backup folder (the folder that holds one folder per game, or one game folder).</summary>
    public static List<LudusaviGame> Read(string root, List<string>? problems = null)
    {
        var games = new List<LudusaviGame>();
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        var folders = File.Exists(Path.Combine(root, "mapping.yaml")) ? [root] : Directory.GetDirectories(root);
        foreach (var dir in folders)
        {
            var mapping = Path.Combine(dir, "mapping.yaml");
            if (!File.Exists(mapping)) continue; // Ludusavi itself ignores folders without one
            try { games.Add(ReadGame(dir, File.ReadAllText(mapping), File.GetLastWriteTimeUtc(mapping))); }
            catch (Exception ex) { problems?.Add($"{Path.GetFileName(dir)}: {ex.Message}"); }
        }
        return games;
    }

    public static LudusaviGame ReadGame(string dir, string yaml, DateTime fallbackUtc)
    {
        var doc = MiniYaml.Parse(yaml) as Dictionary<string, object?> ?? throw new InvalidDataException("mapping.yaml is empty");
        var name = Str(doc.GetValueOrDefault("name")) ?? Path.GetFileName(dir);
        var drives = (doc.GetValueOrDefault("drives") as Dictionary<string, object?> ?? [])
                     .ToDictionary(kv => kv.Key, kv => Str(kv.Value) ?? "", StringComparer.OrdinalIgnoreCase);
        var game = new LudusaviGame { Folder = dir, Name = name, Drives = drives };

        foreach (var fullObj in doc.GetValueOrDefault("backups") as List<object?> ?? [])
        {
            if (fullObj is not Dictionary<string, object?> full) continue;
            var fullName = Str(full.GetValueOrDefault("name")) ?? ".";
            var fullFiles = new Dictionary<string, (string, long, string)>(StringComparer.OrdinalIgnoreCase);
            foreach (var (path, v) in full.GetValueOrDefault("files") as Dictionary<string, object?> ?? [])
                if (v is Dictionary<string, object?> f) fullFiles[path] = (Str(f.GetValueOrDefault("hash")) ?? "", Long(f.GetValueOrDefault("size")), fullName);
            bool fullReg = full.GetValueOrDefault("registry") is Dictionary<string, object?> r && Str(r.GetValueOrDefault("hash")) is not null;
            game.Points.Add(new LudusaviPoint
            {
                Name = fullName, When = When(full, fullName, fallbackUtc), Comment = Str(full.GetValueOrDefault("comment")),
                Files = new(fullFiles, StringComparer.OrdinalIgnoreCase), HasRegistry = fullReg,
            });

            foreach (var diffObj in full.GetValueOrDefault("children") as List<object?> ?? [])
            {
                if (diffObj is not Dictionary<string, object?> diff) continue;
                var diffName = Str(diff.GetValueOrDefault("name")) ?? "";
                var files = new Dictionary<string, (string, long, string)>(fullFiles, StringComparer.OrdinalIgnoreCase);
                foreach (var (path, v) in diff.GetValueOrDefault("files") as Dictionary<string, object?> ?? [])
                {
                    if (v is Dictionary<string, object?> f) files[path] = (Str(f.GetValueOrDefault("hash")) ?? "", Long(f.GetValueOrDefault("size")), diffName);
                    else files.Remove(path); // null = the file was deleted in this backup
                }
                bool diffReg = diff.GetValueOrDefault("registry") is Dictionary<string, object?> dr ? Str(dr.GetValueOrDefault("hash")) is not null : fullReg;
                game.Points.Add(new LudusaviPoint
                {
                    Name = diffName, When = When(diff, diffName, fallbackUtc), Differential = true, Comment = Str(diff.GetValueOrDefault("comment")),
                    Files = files, HasRegistry = diffReg,
                });
            }
        }
        game.Points.Sort((a, b) => a.When.CompareTo(b.When));
        return game;
    }

    private static DateTime When(Dictionary<string, object?> b, string name, DateTime fallbackUtc)
    {
        if (Str(b.GetValueOrDefault("when")) is { } w &&
            DateTime.TryParse(w, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t))
            return t;
        var m = Regex.Match(name, @"(\d{8}T\d{6})Z");
        if (m.Success && DateTime.TryParseExact(m.Groups[1].Value, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture,
                                                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t))
            return t;
        return fallbackUtc;
    }

    private static string? Str(object? o) => o as string;
    private static long Long(object? o) => long.TryParse(o as string, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    // ===================== reading the stored files =====================

    /// <summary>Opens the backups of one game folder (folders and ZIPs), and finds each stored file.</summary>
    public sealed class Reader(LudusaviGame game) : IDisposable
    {
        private readonly Dictionary<string, ZipArchive?> _zips = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Where a path like C:/Users/x/a.sav is stored: drive-C/Users/x/a.sav.</summary>
        public string StoredPath(string original)
        {
            var p = original.Replace('\\', '/');
            foreach (var (folder, drive) in game.Drives.OrderByDescending(d => d.Value.Length))
            {
                var d = drive.Replace('\\', '/').TrimEnd('/');
                if (d.Length > 0 && p.StartsWith(d, StringComparison.OrdinalIgnoreCase) && (p.Length == d.Length || p[d.Length] == '/'))
                    return folder + "/" + p[d.Length..].TrimStart('/');
            }
            // no drives table: "C:/x" → drive-C/x
            var m = Regex.Match(p, @"^([A-Za-z]):/(.*)$");
            return m.Success ? $"drive-{m.Groups[1].Value.ToUpperInvariant()}/{m.Groups[2].Value}" : "drive-0/" + p.TrimStart('/');
        }

        public Stream Open(string original, string container)
        {
            var stored = StoredPath(original);
            if (container == "." || container.Length == 0)
                return File.OpenRead(Path.Combine(game.Folder, stored.Replace('/', Path.DirectorySeparatorChar)));
            var asFolder = Path.Combine(game.Folder, container);
            if (Directory.Exists(asFolder))
                return File.OpenRead(Path.Combine(asFolder, stored.Replace('/', Path.DirectorySeparatorChar)));
            var zip = Zip(container) ?? throw new FileNotFoundException(L.T($"لم يتم العثور على النسخة {container}", $"Backup {container} not found"));
            var entry = zip.GetEntry(stored) ?? zip.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/').Equals(stored, StringComparison.OrdinalIgnoreCase))
                        ?? throw new FileNotFoundException(original);
            return entry.Open();
        }

        private ZipArchive? Zip(string container)
        {
            if (_zips.TryGetValue(container, out var z)) return z;
            var path = new[] { Path.Combine(game.Folder, container), Path.Combine(game.Folder, container + ".zip") }.FirstOrDefault(File.Exists);
            return _zips[container] = path is null ? null : ZipFile.OpenRead(path);
        }

        public void Dispose() { foreach (var z in _zips.Values) z?.Dispose(); }
    }

    public static string Sha1(Stream s) => Convert.ToHexString(SHA1.HashData(s));

    /// <summary>
    /// The user folder the backup came from when it isn't this PC's (C:/Users/OldName), so restores can be redirected.
    /// </summary>
    public static string? OtherUserFolder(IEnumerable<LudusaviGame> games)
    {
        var mine = Environment.UserName;
        return games.SelectMany(g => g.Points).SelectMany(p => p.Files.Keys)
            .Select(k => Regex.Match(k.Replace('\\', '/'), @"^([A-Za-z]:/Users/)([^/]+)/", RegexOptions.IgnoreCase))
            .Where(m => m.Success && !m.Groups[2].Value.Equals(mine, StringComparison.OrdinalIgnoreCase) &&
                        !m.Groups[2].Value.Equals("Public", StringComparison.OrdinalIgnoreCase))
            .GroupBy(m => (m.Groups[1].Value + m.Groups[2].Value).Replace('/', '\\'), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(x => x.Count()).Select(x => x.Key).FirstOrDefault();
    }
}

/// <summary>
/// Just enough YAML for Ludusavi's mapping.yaml (block mappings and lists, plain or quoted scalars, ~ for null,
/// {} and [] when empty). Mappings become Dictionary&lt;string, object?&gt;, lists List&lt;object?&gt;, scalars string, null null.
/// </summary>
public static class MiniYaml
{
    private sealed record Line(int Indent, string Text);

    public static object? Parse(string yaml)
    {
        var lines = new List<Line>();
        foreach (var raw in yaml.Replace("\r\n", "\n").Split('\n'))
        {
            var t = raw.TrimEnd();
            var body = t.TrimStart(' ');
            if (body.Length == 0 || body.StartsWith('#') || body == "---") continue;
            lines.Add(new(t.Length - body.Length, body));
        }
        int i = 0;
        return lines.Count == 0 ? null : Block(lines, ref i, lines[0].Indent);
    }

    private static object? Block(List<Line> lines, ref int i, int indent)
    {
        if (i >= lines.Count) return null;
        return IsItem(lines[i].Text) ? Seq(lines, ref i, lines[i].Indent) : Map(lines, ref i, lines[i].Indent);
    }

    private static bool IsItem(string t) => t == "-" || t.StartsWith("- ");

    private static List<object?> Seq(List<Line> lines, ref int i, int indent)
    {
        var list = new List<object?>();
        while (i < lines.Count && lines[i].Indent == indent && IsItem(lines[i].Text))
        {
            var rest = lines[i].Text.Length > 1 ? lines[i].Text[2..].TrimStart() : "";
            int inner = indent + 2 + (lines[i].Text.Length > 1 ? lines[i].Text[2..].Length - rest.Length : 0);
            if (rest.Length == 0) { i++; list.Add(i < lines.Count && lines[i].Indent > indent ? Block(lines, ref i, lines[i].Indent) : null); }
            else if (IsItem(rest) || SplitKey(rest) is not null)
            {
                lines[i] = new Line(inner, rest); // "- key: value" starts a mapping one level in
                list.Add(Block(lines, ref i, inner));
            }
            else { list.Add(Scalar(rest)); i++; }
        }
        return list;
    }

    private static Dictionary<string, object?> Map(List<Line> lines, ref int i, int indent)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        while (i < lines.Count && lines[i].Indent == indent && !IsItem(lines[i].Text))
        {
            var kv = SplitKey(lines[i].Text) ?? throw new InvalidDataException($"YAML: expected 'key: value' at \"{lines[i].Text}\"");
            i++;
            if (kv.Value.Length > 0) { map[kv.Key] = Scalar(kv.Value); continue; }
            // nested block: deeper, or a list at the same indent (serde_yaml writes "key:\n- item")
            if (i < lines.Count && (lines[i].Indent > indent || (lines[i].Indent == indent && IsItem(lines[i].Text))))
                map[kv.Key] = Block(lines, ref i, lines[i].Indent);
            else map[kv.Key] = null;
        }
        return map;
    }

    /// <summary>"key: value" / "key:" with plain, "double" or 'single' quoted keys (C:/Users/... keeps its colon).</summary>
    private static (string Key, string Value)? SplitKey(string t)
    {
        string key;
        int pos;
        if (t.StartsWith('"') || t.StartsWith('\''))
        {
            int end = QuotedEnd(t);
            if (end < 0) return null;
            key = (string)Scalar(t[..(end + 1)])!;
            pos = end + 1;
            if (pos >= t.Length || t[pos] != ':') return null;
        }
        else
        {
            pos = -1;
            for (int k = 0; k < t.Length; k++)
                if (t[k] == ':' && (k + 1 == t.Length || t[k + 1] == ' ')) { pos = k; break; }
            if (pos < 0) return null;
            key = t[..pos].Trim();
        }
        var value = t[(pos + 1)..].Trim();
        int hash = value.StartsWith('"') || value.StartsWith('\'') ? -1 : value.IndexOf(" #", StringComparison.Ordinal);
        if (hash >= 0) value = value[..hash].TrimEnd();
        return (key, value);
    }

    private static int QuotedEnd(string t)
    {
        char q = t[0];
        for (int k = 1; k < t.Length; k++)
        {
            if (q == '"' && t[k] == '\\') { k++; continue; }
            if (t[k] == q)
            {
                if (q == '\'' && k + 1 < t.Length && t[k + 1] == '\'') { k++; continue; }
                return k;
            }
        }
        return -1;
    }

    private static object? Scalar(string v)
    {
        v = v.Trim();
        if (v is "~" or "null" or "Null" or "NULL") return null;
        if (v == "{}") return new Dictionary<string, object?>();
        if (v == "[]") return new List<object?>();
        if (v.StartsWith('\'') && v.EndsWith('\'') && v.Length >= 2) return v[1..^1].Replace("''", "'");
        if (v.StartsWith('"') && v.EndsWith('"') && v.Length >= 2)
        {
            var sb = new StringBuilder();
            var s = v[1..^1];
            for (int k = 0; k < s.Length; k++)
            {
                if (s[k] != '\\' || k + 1 >= s.Length) { sb.Append(s[k]); continue; }
                char c = s[++k];
                switch (c)
                {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case '0': sb.Append('\0'); break;
                    case 'x' when k + 2 < s.Length: sb.Append((char)Convert.ToInt32(s.Substring(k + 1, 2), 16)); k += 2; break;
                    case 'u' when k + 4 < s.Length: sb.Append((char)Convert.ToInt32(s.Substring(k + 1, 4), 16)); k += 4; break;
                    default: sb.Append(c); break; // \" \\ \/
                }
            }
            return sb.ToString();
        }
        return v;
    }
}
