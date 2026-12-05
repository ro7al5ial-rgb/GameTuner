using System.Diagnostics;
using System.Text.Json;
using GameTuner.Core.Scanning;
using GameTuner.Core.Settings;

namespace GameTuner.Core.Safety;

/// <summary>One game in the save backup tab.</summary>
public sealed class SaveGameEntry
{
    public required GameRecord Game { get; init; }
    public required SaveLocation Location { get; set; }
    /// <summary>Installed and found by the scan (has a game page).</summary>
    public bool Scanned { get; init; }
    public bool Custom { get; init; }
    public string Id => Game.Id;
    public string Name => Game.Name;
}

/// <summary>The cached list of games with saves, so the tab opens instantly.</summary>
public sealed class SaveIndexItem
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public int? SteamId { get; init; }
    public string? InstallPath { get; init; }
    public bool Scanned { get; init; }
    public bool Custom { get; init; }
    public int Files { get; init; }
    public long Bytes { get; init; }
}

/// <summary>
/// Finds every game with saves on this PC: the scanned games, every other game in the Ludusavi list whose save
/// folders exist (installed or not, like Ludusavi does), and the player's custom games.
/// </summary>
public static class SaveCenter
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public static List<SaveGameEntry> FindAll(LudusaviManifest manifest, IEnumerable<GameRecord> scanned, SaveSettings settings,
                                              Action<int, int>? progress = null, CancellationToken ct = default)
    {
        var result = new List<SaveGameEntry>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenEntries = new HashSet<LudusaviEntry>(ReferenceEqualityComparer.Instance);

        foreach (var c in settings.Custom)
        {
            var g = new GameRecord { Name = c.Name, Platform = "Custom", LocalId = c.Id, Installed = false };
            result.Add(new SaveGameEntry { Game = g, Location = SaveBackups.LocateCustom(c, settings), Custom = true });
            seenNames.Add(ConfigLocator.Norm(c.Name));
        }

        foreach (var g in scanned.Where(g => g.Installed))
        {
            ct.ThrowIfCancellationRequested();
            if (!seenNames.Add(ConfigLocator.Norm(g.Name))) continue;
            var install = g.Steam?.InstallPath ?? g.InstallPath;
            var e = manifest.Find(g.Steam?.AppId, g.Name, install);
            if (e is not null) seenEntries.Add(e);
            var loc = e is null ? SaveLocation.None : SaveBackups.LocateEntry(e, install, settings);
            result.Add(new SaveGameEntry { Game = g, Location = loc, Scanned = true });
        }

        var entries = manifest.Entries.Where(e => e.Saves.Count > 0 || e.SaveRegistry.Count > 0).ToList();
        for (int i = 0; i < entries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (i % 200 == 0) progress?.Invoke(i, entries.Count);
            var e = entries[i];
            if (seenEntries.Contains(e) || seenNames.Contains(ConfigLocator.Norm(e.Name))) continue;
            // only locations that don't need the install folder (we don't know where an uninstalled game was)
            if (e.Saves.All(p => p.Contains("<base>") || p.Contains("<game>")) && e.SaveRegistry.Count == 0) continue;
            var loc = SaveBackups.LocateEntry(e, null, settings);
            if (!loc.Found) continue;
            seenNames.Add(ConfigLocator.Norm(e.Name));
            var g = new GameRecord
            {
                Name = e.Name, Platform = "Other", LocalId = "saves:" + ConfigLocator.Norm(e.Name), Installed = false,
                Steam = null,
            };
            result.Add(new SaveGameEntry { Game = g, Location = loc });
        }
        progress?.Invoke(entries.Count, entries.Count);
        return result;
    }

    // ===================== cache =====================

    private static string IndexPath(string dataDir) => Path.Combine(dataDir, "cache", "saves-index.json");

    public static void SaveIndex(string dataDir, IEnumerable<SaveGameEntry> list)
    {
        try
        {
            var items = list.Select(x => new SaveIndexItem
            {
                Id = x.Id, Name = x.Name, SteamId = x.Game.Steam?.AppId, InstallPath = x.Game.InstallPath,
                Scanned = x.Scanned, Custom = x.Custom, Files = x.Location.Files.Count, Bytes = x.Location.Bytes,
            }).ToList();
            Directory.CreateDirectory(Path.GetDirectoryName(IndexPath(dataDir))!);
            AtomicFile.WriteAllText(IndexPath(dataDir), JsonSerializer.Serialize(items, Json));
        }
        catch (Exception ex) { ErrorLog.Write(ex, "Could not save the saves index"); }
    }

    public static List<SaveIndexItem>? LoadIndex(string dataDir)
    {
        try { var p = IndexPath(dataDir); if (File.Exists(p)) return JsonSerializer.Deserialize<List<SaveIndexItem>>(File.ReadAllText(p), Json); }
        catch (Exception ex) { ErrorLog.Write(ex, "Unreadable saves index"); }
        return null;
    }
}

/// <summary>Notices when a game closes, so its saves can be copied right after playing.</summary>
public sealed class PlayWatcher
{
    private readonly Dictionary<string, HashSet<string>> _exes = [];
    private readonly HashSet<string> _running = [];

    /// <summary>The games that were running at the previous call and are not anymore.</summary>
    public List<GameRecord> Tick(IEnumerable<GameRecord> games)
    {
        HashSet<string> procs;
        try
        {
            procs = new(StringComparer.OrdinalIgnoreCase);
            foreach (var p in Process.GetProcesses()) using (p) procs.Add(p.ProcessName);
        }
        catch { return []; }

        var stopped = new List<GameRecord>();
        foreach (var g in games)
        {
            if (!_exes.TryGetValue(g.Id, out var names)) _exes[g.Id] = names = Writing.GameProcess.ExeNames(g);
            bool now = names.Count > 0 && names.Overlaps(procs);
            if (now) _running.Add(g.Id);
            else if (_running.Remove(g.Id)) stopped.Add(g);
        }
        return stopped;
    }
}
