using Microsoft.Win32;

namespace GameTuner.Core.Games;

public sealed record SteamApp(
    int AppId,
    string Name,
    string InstallDir,
    string InstallPath,
    string LibraryPath,
    long SizeOnDisk,
    DateTimeOffset? LastUpdated);

public static class SteamLibraryScanner
{
    /// <summary>App ids that are never games (redistributables, SDKs).</summary>
    private static readonly HashSet<int> NonGames = [228980, 1070560, 1391110, 1628350, 1493710];

    public static string? FindSteamPath()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (k?.GetValue("SteamPath") is string p && Directory.Exists(p)) return Path.GetFullPath(p);
        }
        catch { }
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam");
            if (k?.GetValue("InstallPath") is string p && Directory.Exists(p)) return p;
        }
        catch { }
        var def = @"C:\Program Files (x86)\Steam";
        return Directory.Exists(def) ? def : null;
    }

    public static List<string> GetLibraries(string steamPath)
    {
        var libs = new List<string> { steamPath };
        var vdf = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
        if (File.Exists(vdf))
        {
            var root = Vdf.Parse(File.ReadAllText(vdf)).Node("libraryfolders");
            if (root is not null)
                foreach (var lib in root.Children.Values)
                    if (lib.Str("path") is { } p && Directory.Exists(p)) libs.Add(p);
        }
        return libs.Select(p => Path.GetFullPath(p).TrimEnd('\\'))
                   .Distinct(StringComparer.OrdinalIgnoreCase)
                   .ToList();
    }

    public static List<SteamApp> Scan()
    {
        var steam = FindSteamPath();
        if (steam is null) return [];

        var apps = new Dictionary<int, SteamApp>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lib in GetLibraries(steam))
        {
            var steamapps = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(steamapps)) continue;
            foreach (var acf in Directory.EnumerateFiles(steamapps, "appmanifest_*.acf").Order())
            {
                try
                {
                    var st = Vdf.Parse(File.ReadAllText(acf)).Node("AppState");
                    if (st is null || !int.TryParse(st.Str("appid"), out var id)) continue;
                    if (NonGames.Contains(id) || apps.ContainsKey(id)) continue;
                    var dir = st.Str("installdir") ?? "";
                    var path = Path.Combine(steamapps, "common", dir);
                    if (!Directory.Exists(path) || !seenDirs.Add(path)) continue; // skip duplicates (e.g. separate MP app)
                    long.TryParse(st.Str("SizeOnDisk"), out var size);
                    DateTimeOffset? updated = long.TryParse(st.Str("LastUpdated"), out var lu) && lu > 0
                        ? DateTimeOffset.FromUnixTimeSeconds(lu) : null;
                    apps[id] = new SteamApp(id, st.Str("name") ?? dir, dir, path, lib, size, updated);
                }
                catch { /* corrupt manifest */ }
            }
        }
        return apps.Values.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
