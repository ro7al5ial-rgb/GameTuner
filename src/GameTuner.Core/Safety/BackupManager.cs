using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace GameTuner.Core.Safety;

public sealed class BackupFile
{
    public required string Path { get; init; }
    public string? Stored { get; init; }      // file name inside the backup folder (null if the file didn't exist)
    public bool Existed { get; init; }
    public string? Sha256 { get; init; }
    public bool ReadOnly { get; init; }
}

public sealed class BackupRegValue
{
    public required string Name { get; init; }
    public required RegistryValueKind Kind { get; init; }
    public required string Data { get; init; } // base64 of the raw bytes / UTF-8 text
}

public sealed class BackupRegKey
{
    public required string Key { get; init; }  // under HKCU, e.g. Software\Company\Product
    public bool Existed { get; init; }
    public List<BackupRegValue> Values { get; init; } = [];
}

public sealed class BackupInfo
{
    public required string Id { get; init; }
    public required string GameId { get; init; }
    public required string GameName { get; init; }
    public DateTime Created { get; init; }
    public required string Reason { get; init; }
    public List<BackupFile> Files { get; init; } = [];
    public List<BackupRegKey> Registry { get; init; } = [];
    public bool IsOriginal => Id == BackupManager.OriginalId;
}

/// <summary>
/// Copies a game's settings files / registry keys before any change and puts them back on request.
/// The very first backup of a game is also kept as "original" and is never pruned.
/// </summary>
public sealed class BackupManager(string root, int keep = 10)
{
    public const string OriginalId = "original";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public string Root { get; } = root;

    private string GameDir(string gameId) => Path.Combine(Root, Regex.Replace(gameId, @"[^\w\-]+", "_"));

    public BackupInfo Create(string gameId, string gameName, IEnumerable<string> files, IEnumerable<string> regKeys, string reason, bool prune = true)
    {
        var fileList = files.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var keyList = regKeys.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var gameDir = GameDir(gameId);

        // first time we touch this game: keep a pristine copy forever
        if (!File.Exists(Path.Combine(gameDir, OriginalId, "manifest.json")))
            Snapshot(gameId, gameName, OriginalId, fileList, keyList, L.T("الإعدادات الأصلية قبل أول تعديل", "Original settings before the first change"));

        var id = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        var info = Snapshot(gameId, gameName, id, fileList, keyList, reason);
        if (prune) Prune(gameId);
        return info;
    }

    private BackupInfo Snapshot(string gameId, string gameName, string id, List<string> files, List<string> regKeys, string reason)
    {
        var dir = Path.Combine(GameDir(gameId), id);
        Directory.CreateDirectory(dir);
        var info = new BackupInfo { Id = id, GameId = gameId, GameName = gameName, Created = DateTime.Now, Reason = reason };

        int n = 0;
        foreach (var path in files)
        {
            if (!File.Exists(path)) { info.Files.Add(new BackupFile { Path = path, Existed = false }); continue; }
            var stored = $"{n++:00}_{Path.GetFileName(path)}";
            var target = Path.Combine(dir, stored);
            using (var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var dst = File.Create(target))
                src.CopyTo(dst);
            info.Files.Add(new BackupFile
            {
                Path = path, Stored = stored, Existed = true, Sha256 = Hash(target),
                ReadOnly = File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly),
            });
        }

        foreach (var key in regKeys) info.Registry.Add(ExportKey(key));

        AtomicFile.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(info, Json));
        return info;
    }

    public List<BackupInfo> List(string gameId)
    {
        var gameDir = GameDir(gameId);
        if (!Directory.Exists(gameDir)) return [];
        return Directory.GetDirectories(gameDir)
            .Select(d => Path.Combine(d, "manifest.json"))
            .Where(File.Exists)
            .Select(m => { try { return JsonSerializer.Deserialize<BackupInfo>(File.ReadAllText(m)); } catch (Exception ex) { ErrorLog.Write(ex, "Unreadable backup manifest " + m); return null; } })
            .Where(b => b is not null)
            .Select(b => b!)
            .OrderByDescending(b => b.IsOriginal ? DateTime.MinValue : b.Created)
            .ToList();
    }

    /// <summary>(GameId, GameName) of every game that has at least one backup.</summary>
    public List<(string Id, string Name)> GamesWithBackups()
    {
        if (!Directory.Exists(Root)) return [];
        var result = new List<(string, string)>();
        foreach (var dir in Directory.GetDirectories(Root))
        {
            var manifest = Directory.GetDirectories(dir).Select(d => Path.Combine(d, "manifest.json")).FirstOrDefault(File.Exists);
            if (manifest is null) continue;
            try
            {
                var b = JsonSerializer.Deserialize<BackupInfo>(File.ReadAllText(manifest));
                if (b is not null) result.Add((b.GameId, b.GameName));
            }
            catch (Exception ex) { ErrorLog.Write(ex, "Unreadable backup manifest " + manifest); }
        }
        return result;
    }

    /// <summary>Puts files and registry back exactly as they were. Saves the current state first so a restore can be undone.</summary>
    public BackupInfo Restore(string gameId, string backupId)
    {
        var info = List(gameId).FirstOrDefault(b => b.Id == backupId)
                   ?? throw new InvalidOperationException($"Backup '{backupId}' not found for {gameId}");
        var dir = Path.Combine(GameDir(gameId), info.Id);

        Create(gameId, info.GameName, info.Files.Select(f => f.Path), info.Registry.Select(r => r.Key), L.T($"قبل الاسترجاع إلى {info.Id}", $"Before restoring to {info.Id}"), prune: false);

        foreach (var f in info.Files)
        {
            if (!f.Existed)
            {
                if (File.Exists(f.Path)) { ClearReadOnly(f.Path); File.Delete(f.Path); }
                continue;
            }
            var src = Path.Combine(dir, f.Stored!);
            if (Hash(src) != f.Sha256) throw new InvalidDataException($"Backup file corrupted: {src}");
            Directory.CreateDirectory(Path.GetDirectoryName(f.Path)!);
            if (File.Exists(f.Path)) ClearReadOnly(f.Path);
            AtomicFile.Copy(src, f.Path);
            if (f.ReadOnly) File.SetAttributes(f.Path, File.GetAttributes(f.Path) | FileAttributes.ReadOnly);
            if (Hash(f.Path) != f.Sha256) throw new IOException($"Restore verification failed: {f.Path}");
        }

        foreach (var r in info.Registry) ImportKey(r);
        Prune(gameId);
        return info;
    }

    private void Prune(string gameId)
    {
        var timed = List(gameId).Where(b => !b.IsOriginal).OrderByDescending(b => b.Created).Skip(keep);
        foreach (var b in timed)
            try { Directory.Delete(Path.Combine(GameDir(gameId), b.Id), recursive: true); } catch (Exception ex) { ErrorLog.Write(ex, "Could not prune backup " + b.Id); }
    }

    // ---------- registry ----------
    internal static BackupRegKey ExportKey(string key)
    {
        using var k = Registry.CurrentUser.OpenSubKey(key);
        if (k is null) return new BackupRegKey { Key = key, Existed = false };
        var values = new List<BackupRegValue>();
        foreach (var name in k.GetValueNames())
        {
            var kind = k.GetValueKind(name);
            var v = k.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            byte[] bytes = v switch
            {
                byte[] b => b,
                int i => BitConverter.GetBytes(i),
                long l => BitConverter.GetBytes(l),
                string s => System.Text.Encoding.UTF8.GetBytes(s),
                string[] arr => System.Text.Encoding.UTF8.GetBytes(string.Join("\0", arr)),
                _ => [],
            };
            values.Add(new BackupRegValue { Name = name, Kind = kind, Data = Convert.ToBase64String(bytes) });
        }
        return new BackupRegKey { Key = key, Existed = true, Values = values };
    }

    internal static void ImportKey(BackupRegKey r)
    {
        if (!r.Existed) return; // we never create keys, so nothing to undo
        using var k = Registry.CurrentUser.CreateSubKey(r.Key, writable: true);
        var keepNames = r.Values.Select(v => v.Name).ToHashSet();
        foreach (var name in k.GetValueNames().Where(n => !keepNames.Contains(n))) k.DeleteValue(name, false);
        foreach (var v in r.Values)
        {
            var b = Convert.FromBase64String(v.Data);
            object data = v.Kind switch
            {
                RegistryValueKind.DWord => BitConverter.ToInt32(b),
                RegistryValueKind.QWord => BitConverter.ToInt64(b),
                RegistryValueKind.String or RegistryValueKind.ExpandString => System.Text.Encoding.UTF8.GetString(b),
                RegistryValueKind.MultiString => System.Text.Encoding.UTF8.GetString(b).Split('\0'),
                _ => b,
            };
            k.SetValue(v.Name, data, v.Kind);
        }
    }

    // ---------- helpers ----------
    public static string Hash(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    internal static void ClearReadOnly(string path)
    {
        var a = File.GetAttributes(path);
        if (a.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(path, a & ~FileAttributes.ReadOnly);
    }
}
