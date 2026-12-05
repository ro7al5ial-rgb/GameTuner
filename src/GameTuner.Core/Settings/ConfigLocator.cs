using System.Text.RegularExpressions;

namespace GameTuner.Core.Settings;

/// <summary>Finds where a game keeps its settings. Never writes anything.</summary>
public static class ConfigLocator
{
    public static readonly string LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public static readonly string RoamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    public static readonly string Documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    public static readonly string UserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static readonly string LocalLow = Path.Combine(UserProfile, "AppData", "LocalLow");
    public static readonly string SavedGames = Path.Combine(UserProfile, "Saved Games");
    public static readonly string MyGames = Path.Combine(Documents, "My Games");

    /// <summary>
    /// When Windows moved Documents into OneDrive, many games still write to the old C:\Users\X\Documents
    /// (they cached the path, or hard-code %USERPROFILE%\Documents). Search both.
    /// </summary>
    public static readonly string[] AllDocuments = new[] { Documents, Path.Combine(UserProfile, "Documents") }
        .Where(d => !string.IsNullOrEmpty(d) && Directory.Exists(d))
        .Select(d => Path.GetFullPath(d).TrimEnd('\\'))
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    public static readonly string[] AllMyGames = AllDocuments.Select(d => Path.Combine(d, "My Games")).ToArray();

    private static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "EpicGamesLauncher", "CrashReportClient", "UnrealEngine", "UnrealEditor", "EpicOnlineServicesUIHelper",
        "UnrealVersionSelector", "Microsoft", "Google", "Packages", "Temp", "NVIDIA", "AMD", "Discord",
    };

    private static readonly Regex SettingsFileName = new(
        @"(setting|config|option|graphic|video|display|render|pref|user|profile|engine|system)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BadFileName = new(
        @"(log|crash|dump|save|backup|cache|shader|achiev|telemetry|analytic|keybind|input|controls|copy|\.bak|\.old|mods)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    /// <summary>Names that say "settings" strongly enough to outweigh a "save" in them (user_engine_option_save.xml).</summary>
    internal static readonly Regex StrongSettingsName = new(
        @"(setting|config|option|graphic|video|display|engine)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HardBadFileName = new(
        @"(log|crash|dump|backup|cache|shader|achiev|telemetry|analytic|\.bak|\.old)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool LooksLikeSettingsFile(string fileName) =>
        SettingsFileName.IsMatch(fileName) &&
        (!BadFileName.IsMatch(fileName) || (StrongSettingsName.IsMatch(fileName) && !HardBadFileName.IsMatch(fileName)));
    private static readonly HashSet<string> SettingsExt = new(StringComparer.OrdinalIgnoreCase)
        { ".ini", ".cfg", ".txt", ".json", ".xml", ".settings", ".conf" };

    // ---------- Unreal ----------

    /// <summary>Returns the Saved/Config/&lt;platform&gt; folder holding GameUserSettings.ini, preferring the newest.</summary>
    public static string? FindUnrealConfigDir(IEnumerable<string> names)
    {
        var bases = new List<string>();
        foreach (var n in names.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            bases.Add(Path.Combine(LocalAppData, n, "Saved", "Config"));
            foreach (var mg in AllMyGames)
            {
                bases.Add(Path.Combine(mg, n, "Saved", "Config"));
                bases.Add(Path.Combine(mg, n, n, "Saved", "Config"));
            }
        }
        return bases.Select(BestPlatformDir).Where(d => d is not null)
                    .OrderByDescending(d => File.GetLastWriteTimeUtc(Path.Combine(d!, "GameUserSettings.ini")))
                    .FirstOrDefault();
    }

    private static string? BestPlatformDir(string configBase)
    {
        if (!Directory.Exists(configBase)) return null;
        var dirs = new List<string>();
        if (File.Exists(Path.Combine(configBase, "GameUserSettings.ini"))) dirs.Add(configBase);
        try
        {
            dirs.AddRange(Directory.GetDirectories(configBase)
                .Where(d => !Path.GetFileName(d).StartsWith("CrashReport", StringComparison.OrdinalIgnoreCase))
                .Where(d => File.Exists(Path.Combine(d, "GameUserSettings.ini"))));
        }
        catch { }
        return dirs.OrderByDescending(d => File.GetLastWriteTimeUtc(Path.Combine(d, "GameUserSettings.ini"))).FirstOrDefault();
    }

    /// <summary>Every Unreal game on this PC that has a GameUserSettings.ini (Steam, Game Pass, Epic...).</summary>
    public static List<(string Name, string Dir)> AllUnrealConfigDirs()
    {
        var result = new List<(string, string)>();
        foreach (var root in AllMyGames.Prepend(LocalAppData))
        {
            if (!Directory.Exists(root)) continue;
            string[] games;
            try { games = Directory.GetDirectories(root); } catch { continue; }
            foreach (var g in games)
            {
                var name = Path.GetFileName(g);
                if (NotGames.Contains(name)) continue;
                var dir = BestPlatformDir(Path.Combine(g, "Saved", "Config"));
                if (dir is not null) result.Add((name, dir));
            }
        }
        return result;
    }

    public static List<string> UnrealFiles(string dir) =>
        new[] { "GameUserSettings.ini", "Engine.ini" }.Select(f => Path.Combine(dir, f)).Where(File.Exists).ToList();

    public static bool UsesSteamCloud(string dir) =>
        File.Exists(Path.Combine(dir, "steam_autocloud.vdf")) ||
        File.Exists(Path.Combine(Path.GetDirectoryName(dir) ?? dir, "steam_autocloud.vdf"));

    // ---------- Unity ----------

    public static List<string> UnityLocalLowFiles(string company, string product) =>
        SettingsFilesUnder(Path.Combine(LocalLow, company, product), 3);

    // ---------- Generic (name-matched folders) ----------

    /// <summary>Looks for settings-like files in folders whose name matches the game.</summary>
    public static List<string> FindGenericConfigFiles(params string[] gameNames)
    {
        var keys = gameNames.Select(Norm).Where(k => k.Length >= 3).Distinct().ToList();
        if (keys.Count == 0) return [];

        var exact = new List<string>();
        var partial = new List<string>();
        foreach (var root in AllMyGames.Concat(AllDocuments).Concat([SavedGames, LocalAppData, RoamingAppData, LocalLow]))
        {
            if (!Directory.Exists(root)) continue;
            foreach (var dir in CandidateDirs(root))
            {
                var dn = Norm(Path.GetFileName(dir));
                if (keys.Contains(dn)) exact.Add(dir);
                else if (keys.Any(k => NameMatches(dn, k))) partial.Add(dir);
            }
        }
        // "Oblivion" must not pick up "Oblivion Remastered" when an exact folder exists
        var dirs = exact.Count > 0 ? exact : partial;
        return dirs.SelectMany(d => SettingsFilesUnder(d, 3)).Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToList();
    }

    private static IEnumerable<string> CandidateDirs(string root)
    {
        string[] level1;
        try { level1 = Directory.GetDirectories(root); } catch { yield break; }
        foreach (var d in level1)
        {
            if (NotGames.Contains(Path.GetFileName(d)) || Path.GetFileName(d).Equals("My Games", StringComparison.OrdinalIgnoreCase)) continue;
            yield return d;
            string[] level2;
            try { level2 = Directory.GetDirectories(d); } catch { continue; }
            foreach (var d2 in level2) yield return d2; // e.g. LocalAppData/CD Projekt Red/Cyberpunk 2077
        }
    }

    private static List<string> SettingsFilesUnder(string dir, int depth)
    {
        if (!Directory.Exists(dir)) return [];
        try
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = depth, IgnoreInaccessible = true };
            return Directory.EnumerateFiles(dir, "*", opts)
                .Where(f => SettingsExt.Contains(Path.GetExtension(f)))
                .Where(f => LooksLikeSettingsFile(Path.GetFileName(f)))
                .Where(f => { try { return new FileInfo(f).Length is > 0 and < 1_000_000; } catch { return false; } })
                .Take(8)
                .ToList();
        }
        catch { return []; }
    }

    public static string Norm(string s)
    {
        s = s.ToLowerInvariant();
        s = Regex.Replace(s, @"[™®©]", "");
        s = Regex.Replace(s, @"^the\s+", "");
        return Regex.Replace(s, @"[^a-z0-9]", "");
    }

    public static bool NameMatches(string dirNorm, string key)
    {
        if (dirNorm.Length < 3) return false;
        if (dirNorm == key) return true;
        if (dirNorm.Length >= 6 && key.Length >= 6 && (dirNorm.Contains(key) || key.Contains(dirNorm))) return true;
        return false;
    }
}
