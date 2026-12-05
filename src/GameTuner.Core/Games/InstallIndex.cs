using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;

namespace GameTuner.Core.Games;

/// <summary>A game installed on this PC, wherever it came from.</summary>
public sealed record InstalledGame(
    string Name,
    string Root,
    string? Exe,
    string Source,            // "Steam" | "Xbox" | "Battle.net" | "Epic" | "EA" | "Ubisoft" | "GOG" | "Other"
    List<string> UnrealProjects,
    string? AntiCheat);

/// <summary>
/// Finds installed games from every source, not only Steam:
/// Windows' own game list (GameConfigStore: every exe Game Bar recognised as a game), Xbox/Game Pass folders,
/// Epic manifests. Works for games installed without any launcher.
/// </summary>
public static class InstallIndex
{
    private static readonly HashSet<string> WrapperDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "bin64", "bin32", "x64", "x86", "win64", "win32", "binaries", "retail", "_retail_", "_classic_",
        "game", "client_pc", "root", "pc", "build", "final", "x64_dx12", "x64_dx11", "shipping", "release",
    };

    internal static readonly Regex NotAGameExe = new(
        @"launcher|crash|setup|unins|install|redist|vc_redist|dxsetup|updater|helper|report|easyanticheat|battleye|cefprocess|uplaywebcore",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UserDataPath = new(
        @"\\AppData\\|\\Users\\Public\\|\\Documents\\|\\المستندات\\", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> ContainerDirs = new(StringComparer.OrdinalIgnoreCase)
        { "Games", "Game", "SteamLibrary", "common", "XboxGames", "Program Files", "Program Files (x86)", "Downloads", "Compressed" };

    private static readonly Regex JunkProductName = new(
        @"^(unrealgame|unreal engine|bootstrappackagedgame|unity|game|launcher|client|.{0,2})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<InstalledGame> Scan()
    {
        var exes = new List<(string Exe, string? Name, string? Source)>();
        exes.AddRange(FromGameConfigStore().Select(e => (e, (string?)null, (string?)null)));
        exes.AddRange(FromXbox());
        exes.AddRange(FromEpic());

        var byRoot = new Dictionary<string, InstalledGame>(StringComparer.OrdinalIgnoreCase);
        foreach (var (exe, metaName, metaSource) in exes)
        {
            if (!File.Exists(exe) || NotAGameExe.IsMatch(Path.GetFileNameWithoutExtension(exe))) continue;
            if (exe.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase)) continue;
            if (UserDataPath.IsMatch(exe)) continue;

            var (root, project) = RootOf(exe);
            if (byRoot.TryGetValue(root, out var existing))
            {
                if (project is not null && !existing.UnrealProjects.Contains(project, StringComparer.OrdinalIgnoreCase))
                    existing.UnrealProjects.Add(project);
                continue;
            }
            var source = metaSource ?? SourceOf(root);
            var projects = project is null ? new List<string>() : [project];
            byRoot[root] = new InstalledGame(
                metaName ?? NameOf(root, exe, project), root, exe, source, projects,
                source == "Battle.net" ? "Blizzard" : null);
        }
        return byRoot.Values.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ---------- sources ----------

    private static IEnumerable<string> FromGameConfigStore()
    {
        var list = new List<string>();
        try
        {
            using var children = Registry.CurrentUser.OpenSubKey(@"System\GameConfigStore\Children");
            if (children is null) return list;
            foreach (var sub in children.GetSubKeyNames())
            {
                using var k = children.OpenSubKey(sub);
                if (k?.GetValue("MatchedExeFullPath") is string p && p.Length > 3) list.Add(p);
            }
        }
        catch { }
        return list;
    }

    /// <summary>
    /// Xbox app / Game Pass: &lt;drive&gt;\&lt;folder&gt;\&lt;Name&gt;\Content\MicrosoftGame.config.
    /// The folder is "XboxGames" by default, but the Xbox app lets the player rename it per drive
    /// ("G:\xbox", "E:\gamepass"...); the chosen name is stored in the hidden file &lt;drive&gt;\.GamingRoot.
    /// These are ordinary folders, so no admin rights or WindowsApps access are needed.
    /// </summary>
    private static IEnumerable<(string, string?, string?)> FromXbox()
    {
        var list = new List<(string, string?, string?)>();
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
        {
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "XboxGames" };
            roots.UnionWith(GamingRootFolders(drive.RootDirectory.FullName));
            foreach (var name in roots)
            {
                var xbox = Path.Combine(drive.RootDirectory.FullName, name);
                if (!Directory.Exists(xbox)) continue;
                foreach (var dir in SafeDirs(xbox))
                    if (XboxGame(dir) is { } g) list.Add(g);
            }
        }
        return list;
    }

    /// <summary>One Xbox game folder (the one holding Content\MicrosoftGame.config) → its main exe and display name.</summary>
    internal static (string, string?, string?)? XboxGame(string dir)
    {
        var content = Path.Combine(dir, "Content");
        var config = Path.Combine(content, "MicrosoftGame.config");
        if (!File.Exists(config)) return null;
        try
        {
            var doc = XDocument.Load(config);
            var exes = doc.Descendants().Where(e => e.Name.LocalName == "Executable")
                .Select(e => e.Attribute("Name")?.Value).OfType<string>()
                .Select(n => Path.GetFullPath(Path.Combine(content, n)))
                .Where(File.Exists).ToList();
            // Prefer the real game exe over anti-cheat / launch stubs when several are declared.
            var exe = exes.FirstOrDefault(e => !NotAGameExe.IsMatch(Path.GetFileNameWithoutExtension(e)) &&
                                               !Regex.IsMatch(Path.GetFileName(e), @"^(start_protected_game|gamelaunchhelper)\.exe$", RegexOptions.IgnoreCase))
                      ?? exes.FirstOrDefault();
            if (exe is null) return null;
            var display = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "ShellVisuals")?.Attribute("DefaultDisplayName")?.Value;
            if (string.IsNullOrWhiteSpace(display) || display.StartsWith("ms-resource", StringComparison.OrdinalIgnoreCase)) display = Path.GetFileName(dir);
            return (exe, display.Trim(), "Xbox");
        }
        catch { return null; }
    }

    /// <summary>
    /// Folder names from &lt;drive&gt;\.GamingRoot, the Xbox app's record of its install folder on that drive.
    /// Format: "RGBX" magic, a uint32 count, then null-terminated UTF-16 paths relative to the drive root.
    /// </summary>
    private static IEnumerable<string> GamingRootFolders(string driveRoot)
    {
        try
        {
            var bytes = File.ReadAllBytes(Path.Combine(driveRoot, ".GamingRoot"));
            if (bytes.Length <= 8 || bytes[0] != 'R' || bytes[1] != 'G' || bytes[2] != 'B' || bytes[3] != 'X') return [];
            return System.Text.Encoding.Unicode.GetString(bytes, 8, (bytes.Length - 8) & ~1)
                .Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => s.TrimStart('\\', '/'))
                .Where(s => s.Length > 0 && s.IndexOfAny(Path.GetInvalidPathChars()) < 0)
                .ToList();
        }
        catch { return []; }
    }

    private static IEnumerable<(string, string?, string?)> FromEpic()
    {
        var list = new List<(string, string?, string?)>();
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (!Directory.Exists(dir)) return list;
        foreach (var f in Directory.EnumerateFiles(dir, "*.item"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(f));
                var r = doc.RootElement;
                var loc = r.GetProperty("InstallLocation").GetString();
                var exe = r.TryGetProperty("LaunchExecutable", out var le) ? le.GetString() : null;
                if (loc is null || exe is null) continue;
                list.Add((Path.Combine(loc, exe), r.TryGetProperty("DisplayName", out var dn) ? dn.GetString() : null, "Epic"));
            }
            catch { }
        }
        return list;
    }

    /// <summary>A game from an exe the player picked by hand (no launcher/exe-name filtering).</summary>
    public static InstalledGame FromExe(string exe, string? name = null)
    {
        var (root, project) = RootOf(Path.GetFullPath(exe));
        var source = SourceOf(root);
        return new InstalledGame(
            string.IsNullOrWhiteSpace(name) ? NameOf(root, exe, project) : name.Trim(), root, exe, source,
            project is null ? [] : [project], source == "Battle.net" ? "Blizzard" : null);
    }

    // ---------- helpers ----------

    /// <summary>Game root folder and, for Unreal, the project name (…\&lt;Project&gt;\Binaries\Win64\&lt;Project&gt;-Win64-Shipping.exe).</summary>
    public static (string Root, string? Project) RootOf(string exe)
    {
        var dir = Path.GetDirectoryName(exe)!;
        var steamRoot = SteamCommonRoot(dir);
        var m = Regex.Match(dir, @"^(?<proj>.+)\\Binaries\\(Win64|WinGDK|Win32)$", RegexOptions.IgnoreCase);
        if (m.Success)
        {
            var projDir = m.Groups["proj"].Value;
            var root = Path.GetDirectoryName(projDir) ?? projDir;
            if (Path.GetFileName(root).Equals("Content", StringComparison.OrdinalIgnoreCase)) root = Path.GetDirectoryName(root) ?? root; // Xbox layout
            var stem = Path.GetFileNameWithoutExtension(exe);
            var project = Regex.Match(stem, @"^(.+?)-(Win64|WinGDK|Win32)-Shipping$", RegexOptions.IgnoreCase) is { Success: true } sm
                ? sm.Groups[1].Value : Path.GetFileName(projDir);
            return (steamRoot ?? root, project);
        }

        if (steamRoot is not null) return (steamRoot, null);
        for (int i = 0; i < 4 && WrapperDirs.Contains(Path.GetFileName(dir)); i++)
            dir = Path.GetDirectoryName(dir) ?? dir;
        if (Path.GetFileName(dir).Equals("Content", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(Path.Combine(dir, "MicrosoftGame.config")))
            dir = Path.GetDirectoryName(dir) ?? dir;
        return (dir, null);
    }

    private static string? SteamCommonRoot(string path)
    {
        var m = Regex.Match(path, @"^(.+\\steamapps\\common\\[^\\]+)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    public static string SourceOf(string root)
    {
        bool Has(string name) => File.Exists(Path.Combine(root, name)) || Directory.Exists(Path.Combine(root, name));
        if (Regex.IsMatch(root, @"\\steamapps\\common\\", RegexOptions.IgnoreCase)) return "Steam";
        if (Regex.IsMatch(root, @"\\XboxGames\\|\\WindowsApps\\|\\ModifiableWindowsApps\\", RegexOptions.IgnoreCase) || Has("MicrosoftGame.config")) return "Xbox";
        if (Has(".build.info") || Has("_retail_")) return "Battle.net";
        if (Has(".egstore")) return "Epic";
        if (Has("__Installer")) return "EA";
        if (Has("uplay_install.state") || root.Contains("Ubisoft Game Launcher", StringComparison.OrdinalIgnoreCase)) return "Ubisoft";
        try { if (Directory.EnumerateFiles(root, "goggame-*.info").Any()) return "GOG"; } catch { }
        return "Other";
    }

    private static string NameOf(string root, string exe, string? project)
    {
        if (project is not null && Codenames.TryGet(project) is { } known) return known;
        try
        {
            var product = FileVersionInfo.GetVersionInfo(exe).ProductName?.Trim();
            if (!string.IsNullOrEmpty(product) && !JunkProductName.IsMatch(product) &&
                !product.Equals(Path.GetFileNameWithoutExtension(exe), StringComparison.OrdinalIgnoreCase) &&
                !product.Contains("Unreal", StringComparison.OrdinalIgnoreCase))
                return product;
        }
        catch { }
        var folder = Path.GetFileName(root);
        var parent = Path.GetDirectoryName(root);
        var parentName = parent is null ? null : Path.GetFileName(parent);
        bool technical = Regex.IsMatch(folder, @"^[a-z0-9]+([-_.][a-z0-9]+)+$") || Regex.IsMatch(folder, @"(?i)port|windows|win64|\d+\.\d+");
        if (technical && !string.IsNullOrEmpty(parentName) && parent!.Length > 3 && !ContainerDirs.Contains(parentName))
            return Pretty(parentName);
        return Pretty(folder);
    }

    /// <summary>"StyxShardsofDarknessG2rrA" style folder names → readable-ish text.</summary>
    public static string Pretty(string folder)
    {
        var s = folder.Replace('_', ' ').Replace('.', ' ');
        s = Regex.Replace(s, @"(?<=[a-z])(?=[A-Z])", " ");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    private static IEnumerable<string> SafeDirs(string p)
    {
        try { return Directory.GetDirectories(p); } catch { return []; }
    }
}

/// <summary>Unreal project / folder codenames → real game names (only ones we are sure about).</summary>
public static class Codenames
{
    private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["b1"] = "Black Myth: Wukong",
        ["Pal"] = "Palworld",
        ["BendGame"] = "Days Gone",
        ["DaysGone"] = "Days Gone",
        ["Sandfall"] = "Clair Obscur: Expedition 33",
        ["SwGame"] = "Star Wars Jedi: Survivor",
        ["SHf"] = "Silent Hill f",
        ["SHProto"] = "Silent Hill 2",
        ["SilentHill2"] = "Silent Hill 2",
        ["FinchGame"] = "What Remains of Edith Finch",
        ["Snowfall"] = "Ghostwire: Tokyo",
        ["GWT"] = "Ghostwire: Tokyo",
        ["Hellblade2"] = "Senua's Saga: Hellblade II",
        ["Phoenix"] = "Hogwarts Legacy",
        ["NWD"] = "Banishers: Ghosts of New Eden",
        ["Banishers"] = "Banishers: Ghosts of New Eden",
        ["Stalker2"] = "S.T.A.L.K.E.R. 2: Heart of Chornobyl",
        ["Gears5"] = "Gears 5",
        ["MGSDelta"] = "Metal Gear Solid Delta: Snake Eater",
        ["MGSDelta_Nightmare"] = "Metal Gear Solid Delta (Fox Hunt)",
        ["Remnant"] = "Remnant: From the Ashes",
        ["Remnant2"] = "Remnant II",
        ["AtomicHeart"] = "Atomic Heart",
        ["CallistoProtocol"] = "The Callisto Protocol",
        ["ChernobylGame"] = "Chernobylite",
        ["Cronos"] = "Cronos: The New Dawn",
        ["DeadIsland"] = "Dead Island 2",
        ["Redfall"] = "Redfall",
        ["AbioticFactor"] = "Abiotic Factor",
        ["AmidEvil"] = "Amid Evil",
        ["Styx2"] = "Styx: Shards of Darkness",
        ["TheAscent"] = "The Ascent",
        ["Wardogs"] = "WARDOGS",
        ["Dawnwalker"] = "The Blood of Dawnwalker",
        ["RoboCop"] = "RoboCop: Rogue City",
        ["Returnal"] = "Returnal",
        ["Subnautica2"] = "Subnautica 2",
        ["HellIsUs"] = "Hell is Us",
        ["LunaAbyss"] = "Luna Abyss",
        ["SouthOfMidnight"] = "South of Midnight",
        ["EscapeTheBackrooms"] = "Escape the Backrooms",
        ["Dungeons2"] = "Minecraft Dungeons II",
        ["Oblivion Remastered"] = "The Elder Scrolls IV: Oblivion Remastered",
        ["OblivionRemastered"] = "The Elder Scrolls IV: Oblivion Remastered",
        ["OakGame"] = "Borderlands",
        ["BrightMemoryInfinite"] = "Bright Memory: Infinite",
        ["Painkiller"] = "Painkiller",
        ["DeltaForceClient"] = "Delta Force",
    };

    public static string? TryGet(string codename) => Map.TryGetValue(codename, out var n) ? n : null;
}
