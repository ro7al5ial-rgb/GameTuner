using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using GameTuner.Core.Scanning;
using GameTuner.Core.Settings;

namespace GameTuner.Core.Safety;

public sealed class SaveFile
{
    public required string Path { get; init; }
    public required string Stored { get; init; }   // file name inside the copy's "files" folder or files.zip
    public required string Sha256 { get; init; }
    public long Size { get; init; }
}

public sealed class SaveBackupInfo
{
    public required string Id { get; init; }
    public required string GameId { get; init; }
    public required string GameName { get; init; }
    public DateTime Created { get; init; }
    public required string Reason { get; init; }
    /// <summary>True for copies that may be pruned (made by the app, or by "back up all"); false = made by hand, kept until deleted.</summary>
    public bool Auto { get; init; }
    /// <summary>The files are in files.zip instead of a "files" folder.</summary>
    public bool Zip { get; init; }
    public List<SaveFile> Files { get; init; } = [];
    public List<BackupRegKey> Registry { get; init; } = [];
    public long TotalBytes => Files.Sum(f => f.Size);
    /// <summary>A fingerprint of the content, to skip a copy identical to the previous one.</summary>
    public string Fingerprint { get; init; } = "";
}

/// <summary>Where a game keeps its saves on this PC.</summary>
public sealed record SaveLocation(List<string> Roots, List<string> Files, List<string> RegistryKeys)
{
    public static SaveLocation None { get; } = new([], [], []);
    public bool Found => Files.Count > 0 || RegistryKeys.Count > 0;
    public long Bytes => Files.Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
}

/// <summary>A game the player added by hand with its own save folders/files (environment variables and * allowed).</summary>
public sealed class CustomSaveGame
{
    public required string Name { get; set; }
    public List<string> Paths { get; set; } = [];
    public string Id => "custom:" + ConfigLocator.Norm(Name);
}

/// <summary>Restore files from one place to another (a new user name, another drive...): paths starting with From go to To.</summary>
public sealed class SaveRedirect
{
    public required string From { get; set; }
    public required string To { get; set; }
}

/// <summary>Options of the save backup tab.</summary>
public sealed class SaveSettings
{
    /// <summary>Where copies are kept. Null = %LocalAppData%\GameTuner\SaveBackups. A OneDrive/Dropbox folder syncs them to the cloud.</summary>
    public string? Root { get; set; }
    /// <summary>How many prunable copies to keep per game.</summary>
    public int Keep { get; set; } = 10;
    /// <summary>Store each copy as one compressed ZIP file.</summary>
    public bool Zip { get; set; } = true;
    /// <summary>Games left out of "back up all" and of automatic copies.</summary>
    public List<string> Ignored { get; set; } = [];
    /// <summary>File name patterns never copied (e.g. *.log).</summary>
    public List<string> SkipPatterns { get; set; } = ["*.log", "*.tmp", "*.dmp"];
    public List<CustomSaveGame> Custom { get; set; } = [];
    public List<SaveRedirect> Redirects { get; set; } = [];
    /// <summary>Back up every game with saves every N hours (0 = off).</summary>
    public int ScheduleHours { get; set; }
    public DateTime? LastScheduled { get; set; }
    /// <summary>Copy a game's saves when you close it.</summary>
    public bool AfterPlay { get; set; } = true;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public static string PathIn(string dataDir) => System.IO.Path.Combine(dataDir, "saves-settings.json");

    public static SaveSettings Load(string dataDir)
    {
        try { var p = PathIn(dataDir); if (File.Exists(p)) return JsonSerializer.Deserialize<SaveSettings>(File.ReadAllText(p), Json) ?? new(); }
        catch (Exception ex) { ErrorLog.Write(ex, "Unreadable saves-settings.json"); }
        return new();
    }

    public void Save(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        AtomicFile.WriteAllText(PathIn(dataDir), JsonSerializer.Serialize(this, Json));
    }

    public bool Skips(string file)
    {
        var name = System.IO.Path.GetFileName(file);
        return SkipPatterns.Any(p => p.Trim() is { Length: > 0 } t &&
            Regex.IsMatch(name, "^" + Regex.Escape(t).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase));
    }
}

/// <summary>
/// Copies of a game's save files (and registry saves), found through the Ludusavi manifest's "save" locations or the
/// player's own custom games. Every file is checked with SHA-256 when copied and when restored; the current saves are
/// copied first before any restore; copies identical to the newest one are skipped; the newest <see cref="Keep"/>
/// prunable copies are kept (copies made by hand stay until deleted by hand).
/// </summary>
public sealed class SaveBackups(string root, int keep = 10, bool zip = false)
{
    public const long MaxBytes = 4L * 1024 * 1024 * 1024; // a game with more than 4 GB of saves is skipped
    private const int MaxFiles = 20000;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public string Root { get; } = root;
    public int Keep { get; } = keep;
    public bool UseZip { get; } = zip;

    public string GameDir(string gameId) => System.IO.Path.Combine(Root, Regex.Replace(gameId, @"[^\w\-]+", "_"));

    // ===================== finding the saves =====================

    public static SaveLocation Locate(GameRecord g, LudusaviManifest manifest, SaveSettings? settings = null)
    {
        if (settings?.Custom.FirstOrDefault(c => c.Id == g.Id || c.Name.Equals(g.Name, StringComparison.OrdinalIgnoreCase)) is { } custom)
            return LocateCustom(custom, settings);
        var install = g.Steam?.InstallPath ?? g.InstallPath;
        var e = manifest.Find(g.Steam?.AppId, g.Name, install);
        return e is null ? SaveLocation.None : LocateEntry(e, install, settings);
    }

    public static SaveLocation LocateCustom(CustomSaveGame c, SaveSettings? settings = null)
    {
        var roots = new List<string>();
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in c.Paths)
            foreach (var hit in LudusaviManifest.Glob(System.IO.Path.GetFullPath(Environment.ExpandEnvironmentVariables(p.Trim().Trim('"')))))
                AddHit(hit, null, roots, files);
        return Filter(new(roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), files.ToList(), []), settings);
    }

    /// <summary>The save files of one manifest entry that exist on this PC.</summary>
    public static SaveLocation LocateEntry(LudusaviEntry e, string? install, SaveSettings? settings = null)
    {
        var roots = new List<string>();
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pattern in e.Saves)
            foreach (var expanded in LudusaviManifest.Expand(pattern, install))
                foreach (var hit in LudusaviManifest.Glob(expanded))
                {
                    if (files.Count >= MaxFiles) break;
                    AddHit(hit, install, roots, files);
                }

        var keys = new List<string>();
        foreach (var r in e.SaveRegistry)
        {
            var parts = r.Split('/');
            if (parts.Length < 3 || !parts[0].Equals("HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase) || r.Contains('*')) continue;
            var sub = string.Join('\\', parts.Skip(1));
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(sub);
                if (k is not null) keys.Add(sub);
            }
            catch { }
        }
        return Filter(new(roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), files.ToList(), keys), settings);
    }

    private static void AddHit(string hit, string? install, List<string> roots, HashSet<string> files)
    {
        if (File.Exists(hit)) { files.Add(System.IO.Path.GetFullPath(hit)); roots.Add(System.IO.Path.GetDirectoryName(hit)!); return; }
        if (!Directory.Exists(hit)) return;
        // a save folder that holds the game's own install folder would copy the whole game: skip it
        if (install is not null && IsSameOrParent(hit, install)) return;
        roots.Add(hit);
        try
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var f in Directory.EnumerateFiles(hit, "*", opts).Take(MaxFiles - files.Count)) files.Add(System.IO.Path.GetFullPath(f));
        }
        catch { }
    }

    private static SaveLocation Filter(SaveLocation loc, SaveSettings? s) =>
        s is null || s.SkipPatterns.Count == 0 ? loc : loc with { Files = loc.Files.Where(f => !s.Skips(f)).ToList() };

    private static bool IsSameOrParent(string dir, string install)
    {
        var a = System.IO.Path.GetFullPath(dir).TrimEnd('\\') + "\\";
        var b = System.IO.Path.GetFullPath(install).TrimEnd('\\') + "\\";
        return b.StartsWith(a, StringComparison.OrdinalIgnoreCase);
    }

    // ===================== backup =====================

    /// <summary>
    /// Copies the saves. Returns null when there is nothing to copy, or when <paramref name="skipIfUnchanged"/>
    /// and the saves are the same as in the newest copy.
    /// </summary>
    public SaveBackupInfo? Create(GameRecord g, SaveLocation loc, string reason, bool auto, bool skipIfUnchanged = true)
    {
        if (!loc.Found) return null;
        if (loc.Bytes > MaxBytes)
            throw new InvalidOperationException(L.T($"حجم ملفات الحفظ كبير جداً ({loc.Bytes / 1024 / 1024} ميغابايت)", $"The save files are too big ({loc.Bytes / 1024 / 1024} MB)"));

        var id = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        var dir = System.IO.Path.Combine(GameDir(g.Id), id);
        Directory.CreateDirectory(dir);
        try
        {
            var saved = new List<SaveFile>();
            int n = 0;
            ZipArchive? archive = UseZip ? ZipFile.Open(System.IO.Path.Combine(dir, "files.zip"), ZipArchiveMode.Create) : null;
            try
            {
                foreach (var path in loc.Files)
                {
                    if (!File.Exists(path)) continue;
                    var stored = $"{n++:00000}_{System.IO.Path.GetFileName(path)}";
                    using var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    string hash; long size;
                    if (archive is not null)
                    {
                        using var dst = archive.CreateEntry(stored, CompressionLevel.Optimal).Open();
                        (hash, size) = CopyHashed(src, dst);
                    }
                    else
                    {
                        var filesDir = System.IO.Path.Combine(dir, "files");
                        Directory.CreateDirectory(filesDir);
                        using var dst = File.Create(System.IO.Path.Combine(filesDir, stored));
                        (hash, size) = CopyHashed(src, dst);
                    }
                    saved.Add(new SaveFile { Path = path, Stored = stored, Sha256 = hash, Size = size });
                }
            }
            finally { archive?.Dispose(); }

            var regs = loc.RegistryKeys.Select(BackupManager.ExportKey).ToList();
            var fp = Fingerprint(saved, regs);
            if (skipIfUnchanged && List(g.Id).FirstOrDefault() is { } last && last.Fingerprint == fp)
            {
                Directory.Delete(dir, recursive: true);
                return null;
            }

            var info = new SaveBackupInfo
            {
                Id = id, GameId = g.Id, GameName = g.Name, Created = DateTime.Now, Reason = reason, Auto = auto, Zip = UseZip,
                Files = saved, Registry = regs, Fingerprint = fp,
            };
            AtomicFile.WriteAllText(System.IO.Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(info, Json));
            Prune(g.Id);
            return info;
        }
        catch
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Adds a copy made elsewhere (an imported Ludusavi backup). Each file comes from <c>open</c>; when an expected SHA-1
    /// is given and the content differs, the whole copy is refused. Null when an identical copy is already there.
    /// </summary>
    public SaveBackupInfo? Import(string gameId, string gameName, DateTime createdLocal, string reason,
                                  IEnumerable<(string Path, Func<Stream> Open, string? Sha1)> files)
    {
        var id = createdLocal.ToString("yyyyMMdd-HHmmss-fff") + "-imported";
        var dir = System.IO.Path.Combine(GameDir(gameId), id);
        if (Directory.Exists(dir)) return null; // imported before
        Directory.CreateDirectory(dir);
        try
        {
            var saved = new List<SaveFile>();
            int n = 0;
            ZipArchive? archive = UseZip ? ZipFile.Open(System.IO.Path.Combine(dir, "files.zip"), ZipArchiveMode.Create) : null;
            try
            {
                foreach (var (path, open, sha1) in files)
                {
                    var stored = $"{n++:00000}_{System.IO.Path.GetFileName(path)}";
                    using var src = open();
                    using var sha1Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                    using var tee = new HashingStream(src, sha1Hash);
                    string hash; long size;
                    if (archive is not null)
                    {
                        using var dst = archive.CreateEntry(stored, CompressionLevel.Optimal).Open();
                        (hash, size) = CopyHashed(tee, dst);
                    }
                    else
                    {
                        var filesDir = System.IO.Path.Combine(dir, "files");
                        Directory.CreateDirectory(filesDir);
                        using var dst = File.Create(System.IO.Path.Combine(filesDir, stored));
                        (hash, size) = CopyHashed(tee, dst);
                    }
                    if (sha1 is { Length: > 0 } && !Convert.ToHexString(sha1Hash.GetHashAndReset()).Equals(sha1, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException(L.T($"ملف تالف في النسخة: {path}", $"Damaged file in the backup: {path}"));
                    saved.Add(new SaveFile { Path = path, Stored = stored, Sha256 = hash, Size = size });
                }
            }
            finally { archive?.Dispose(); }

            var fp = Fingerprint(saved, []);
            if (List(gameId).Any(b => b.Fingerprint == fp)) { Directory.Delete(dir, recursive: true); return null; }
            var info = new SaveBackupInfo
            {
                Id = id, GameId = gameId, GameName = gameName, Created = createdLocal, Reason = reason, Auto = false, Zip = UseZip,
                Files = saved, Fingerprint = fp,
            };
            AtomicFile.WriteAllText(System.IO.Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(info, Json));
            return info;
        }
        catch
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            throw;
        }
    }

    /// <summary>Feeds everything read through a second hash on the way.</summary>
    private sealed class HashingStream(Stream inner, IncrementalHash hash) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = inner.Read(buffer, offset, count);
            if (n > 0) hash.AppendData(buffer, offset, n);
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static (string Hash, long Size) CopyHashed(Stream src, Stream dst)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new byte[81920];
        long total = 0;
        int read;
        while ((read = src.Read(buf, 0, buf.Length)) > 0)
        {
            sha.AppendData(buf, 0, read);
            dst.Write(buf, 0, read);
            total += read;
        }
        return (Convert.ToHexString(sha.GetHashAndReset()), total);
    }

    private static string HashOf(Stream s) => Convert.ToHexString(SHA256.HashData(s));

    private static string Fingerprint(List<SaveFile> files, List<BackupRegKey> regs)
    {
        var text = string.Join("\n", files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).Select(f => $"{f.Path.ToLowerInvariant()}|{f.Sha256}")) + "\n#" +
                   JsonSerializer.Serialize(regs);
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
    }

    public List<SaveBackupInfo> List(string gameId)
    {
        var dir = GameDir(gameId);
        if (!Directory.Exists(dir)) return [];
        return Directory.GetDirectories(dir)
            .Select(d => System.IO.Path.Combine(d, "manifest.json"))
            .Where(File.Exists)
            .Select(m => { try { return JsonSerializer.Deserialize<SaveBackupInfo>(File.ReadAllText(m), Json); } catch (Exception ex) { ErrorLog.Write(ex, "Unreadable save backup " + m); return null; } })
            .Where(b => b is not null).Select(b => b!)
            .OrderByDescending(b => b.Created).ToList();
    }

    /// <summary>Total size on disk of every copy (all games).</summary>
    public long DiskBytes()
    {
        if (!Directory.Exists(Root)) return 0;
        try { return Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length); }
        catch { return 0; }
    }

    // ===================== restore =====================

    /// <summary>Opens each stored file of a copy (from its folder or its ZIP).</summary>
    private sealed class StoredReader : IDisposable
    {
        private readonly string _dir;
        private readonly ZipArchive? _zip;
        public StoredReader(string dir, bool zip)
        {
            _dir = dir;
            _zip = zip ? ZipFile.OpenRead(System.IO.Path.Combine(dir, "files.zip")) : null;
        }
        public Stream Open(SaveFile f) =>
            _zip is not null ? (_zip.GetEntry(f.Stored) ?? throw new InvalidDataException(f.Path)).Open()
                             : File.OpenRead(System.IO.Path.Combine(_dir, "files", f.Stored));
        public void Dispose() => _zip?.Dispose();
    }

    /// <summary>
    /// Puts the saves back exactly as they were in the copy. The whole copy is checked first. Unless restoring into
    /// another folder, the current saves are copied first so the restore can be undone. Files created after the copy
    /// are left where they are.
    /// </summary>
    /// <param name="redirects">Path prefixes to swap (another user name or drive).</param>
    /// <param name="intoFolder">Put the files under this folder instead (C:\Users\... → folder\C\Users\...); registry saves are skipped.</param>
    public SaveBackupInfo Restore(GameRecord g, string backupId, SaveLocation current, IEnumerable<SaveRedirect>? redirects = null, string? intoFolder = null)
    {
        var info = List(g.Id).FirstOrDefault(b => b.Id == backupId)
                   ?? throw new InvalidOperationException(L.T("لم يتم العثور على النسخة", "Backup not found"));
        var dir = System.IO.Path.Combine(GameDir(g.Id), info.Id);
        using var reader = new StoredReader(dir, info.Zip);

        foreach (var f in info.Files)
            using (var s = reader.Open(f))
                if (HashOf(s) != f.Sha256)
                    throw new InvalidDataException(L.T($"النسخة تالفة: {f.Path}", $"The backup is damaged: {f.Path}"));

        string Target(string path)
        {
            if (intoFolder is not null)
                return System.IO.Path.Combine(intoFolder, path.Replace(":", "").TrimStart('\\'));
            foreach (var r in redirects ?? [])
                if (r.From.Length > 0 && path.StartsWith(r.From.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                    return r.To.TrimEnd('\\') + path[r.From.TrimEnd('\\').Length..];
            return path;
        }

        if (intoFolder is null)
        {
            var targets = info.Files.Select(f => Target(f.Path)).ToList();
            var before = current with
            {
                Files = current.Files.Union(targets.Where(File.Exists), StringComparer.OrdinalIgnoreCase).ToList(),
                RegistryKeys = current.RegistryKeys.Union(info.Registry.Select(r => r.Key), StringComparer.OrdinalIgnoreCase).ToList(),
            };
            Create(g, before, L.T($"قبل الاسترجاع إلى نسخة {info.Created:yyyy-MM-dd HH:mm}", $"Before restoring the {info.Created:yyyy-MM-dd HH:mm} copy"), auto: true, skipIfUnchanged: false);
        }

        foreach (var f in info.Files)
        {
            var dest = Target(f.Path);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dest)!);
            if (File.Exists(dest)) BackupManager.ClearReadOnly(dest);
            using (var s = reader.Open(f)) AtomicFile.WriteFrom(dest, s);
            if (BackupManager.Hash(dest) != f.Sha256) throw new IOException(L.T($"فشل التحقق بعد الاستعادة: {dest}", $"Verification failed after restoring: {dest}"));
        }
        if (intoFolder is null)
            foreach (var r in info.Registry) BackupManager.ImportKey(r);
        return info;
    }

    public void Delete(string gameId, string backupId)
    {
        var dir = System.IO.Path.Combine(GameDir(gameId), backupId);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    /// <summary>Keeps the newest <see cref="Keep"/> prunable copies; copies made by hand stay until deleted by hand.</summary>
    private void Prune(string gameId)
    {
        foreach (var b in List(gameId).Where(b => b.Auto).Skip(Keep))
            try { Delete(gameId, b.Id); } catch (Exception ex) { ErrorLog.Write(ex, "Could not prune save backup " + b.Id); }
    }

    /// <summary>Copies every game's copies to a new folder, checks them, then removes the old ones. Returns how many copies moved.</summary>
    public static int MoveAll(string from, string to)
    {
        if (!Directory.Exists(from)) return 0;
        if (System.IO.Path.GetFullPath(from).TrimEnd('\\').Equals(System.IO.Path.GetFullPath(to).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return 0;
        int n = 0;
        foreach (var manifest in Directory.EnumerateFiles(from, "manifest.json", SearchOption.AllDirectories))
        {
            var copyDir = System.IO.Path.GetDirectoryName(manifest)!;
            var rel = System.IO.Path.GetRelativePath(from, copyDir);
            var dest = System.IO.Path.Combine(to, rel);
            foreach (var f in Directory.EnumerateFiles(copyDir, "*", SearchOption.AllDirectories))
            {
                var target = System.IO.Path.Combine(dest, System.IO.Path.GetRelativePath(copyDir, f));
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
                File.Copy(f, target, overwrite: true);
                if (BackupManager.Hash(f) != BackupManager.Hash(target)) throw new IOException("Copy check failed: " + target);
            }
            Directory.Delete(copyDir, recursive: true);
            n++;
        }
        return n;
    }
}
