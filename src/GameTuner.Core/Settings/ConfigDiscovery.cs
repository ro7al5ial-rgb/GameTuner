using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using GameTuner.Core.Scanning;
using GameTuner.Core.Writing;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace GameTuner.Core.Settings;

/// <summary>Settings locations learned by watching a game while it ran.</summary>
public sealed class DiscoveredConfig
{
    public required string GameId { get; init; }
    public required string GameName { get; init; }
    public List<string> Files { get; init; } = [];
    /// <summary>"HKCU\Software\Company\Product" keys (Unity PlayerPrefs and similar).</summary>
    public List<string> RegistryKeys { get; init; } = [];
    public DateTime FoundAt { get; init; } = DateTime.Now;
}

/// <summary>discovered.json: what the discovery sessions found, keyed by game id.</summary>
public sealed class DiscoveryStore(string path)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public string Path { get; } = path;

    public static DiscoveryStore InDataDir(string dataDir) => new(System.IO.Path.Combine(dataDir, "discovered.json"));

    public Dictionary<string, DiscoveredConfig> Load()
    {
        try
        {
            if (File.Exists(Path))
                return JsonSerializer.Deserialize<Dictionary<string, DiscoveredConfig>>(File.ReadAllText(Path), Json)
                       ?? new(StringComparer.OrdinalIgnoreCase);
        }
        catch { }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    public DiscoveredConfig? Get(string gameId) => Load().GetValueOrDefault(gameId);

    public void Save(DiscoveredConfig d)
    {
        var all = new Dictionary<string, DiscoveredConfig>(Load(), StringComparer.OrdinalIgnoreCase) { [d.GameId] = d };
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        AtomicFile.WriteAllText(Path, JsonSerializer.Serialize(all, Json));
    }

    public void Forget(string gameId)
    {
        var all = new Dictionary<string, DiscoveredConfig>(Load(), StringComparer.OrdinalIgnoreCase);
        if (!all.Remove(gameId)) return;
        AtomicFile.WriteAllText(Path, JsonSerializer.Serialize(all, Json));
    }
}

/// <param name="Related">The path is inside the game's folder or carries the game's name.</param>
public sealed record DiscoveryCandidate(string Path, int Score, bool IsRegistry, string Why, bool Related = false);

/// <summary>
/// Finds a game's settings by watching what changes on disk while it runs.
/// Built to cost nothing while the player is in game: during the session we only receive change
/// notifications from Windows (no disk scanning, no file reading). Everything heavy happens in Finish(),
/// which runs after the game is closed.
/// </summary>
public sealed class DiscoverySession : IDisposable
{
    private const int MaxTracked = 3000;

    private static readonly HashSet<string> WatchedExt = new(StringComparer.OrdinalIgnoreCase)
        { ".ini", ".cfg", ".json", ".xml", ".txt", ".settings", ".conf", ".config", ".yaml", ".yml", ".toml" };

    // Paths that change all the time and are never a game's settings
    private static readonly string[] NoisePaths =
    [
        @"\Temp\", @"\Microsoft\", @"\Packages\Microsoft.", @"\Google\", @"\Mozilla\", @"\BraveSoftware\", @"\Opera Software\",
        @"\NVIDIA", @"\AMD\", @"\Intel\", @"\Discord", @"\Spotify\", @"\Steam\htmlcache", @"\Steam\logs", @"\Steam\config\",
        @"\EpicGamesLauncher\", @"\Battle.net\", @"\Origin\", @"\Electronic Arts\EA Desktop", @"\Ubisoft Game Launcher\",
        @"\CrashReport", @"\CrashDumps", @"\D3DSCache", @"\GPUCache", @"\Code Cache", @"\Cache\", @"\cache\", @"\Logs\",
        @"\GameTuner\", @"\Claude", @"\.vscode", @"\JetBrains\", @"\NuGet\", @"\npm", @"\pip\", @"\OneDrive\logs",
        @"\Overwolf\", @"\MSI\", @"\Razer\", @"\Logitech", @"\SteelSeries", @"\Corsair", @"\obs-studio\",
    ];

    private static readonly Regex GraphicsWords = new(
        @"(resolution|fullscreen|full_screen|windowed|borderless|vsync|v_sync|framerate|frame_rate|fps|refresh|quality|shadow|texture|" +
        @"anti.?alias|\bfxaa|\btaa|\bdlss|\bfsr|motion.?blur|depth.?of.?field|bloom|brightness|gamma|\bfov\b|field.?of.?view|" +
        @"render|graphics|display|monitor|screen|width|height|hdr|reflection|ambient|occlusion|lod\b|draw.?distance|sharpen|grain)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SettingsName = new(
        @"(setting|config|option|graphic|video|display|render|pref|user|engine|quality|launcher|game|system)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BadName = new(
        @"(log|crash|dump|save|slot|progress|backup|cache|shader|achiev|telemetry|analytic|stats|session|manifest|\.bak|\.old|\.tmp|steam_autocloud|mod)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ConcurrentDictionary<string, byte> _changed = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly Dictionary<string, long> _registryBefore;
    private readonly List<string> _roots;
    private volatile bool _overflow;
    private readonly string? _installPrefix;
    private readonly List<string> _keys;

    public GameRecord Game { get; }
    public DateTime StartedUtc { get; }
    public bool Finished { get; private set; }

    private DiscoverySession(GameRecord game)
    {
        Game = game;
        StartedUtc = DateTime.UtcNow;
        _keys = NameKeys(game);
        _roots = Roots(game);
        if (game.InstallPath is { } ip) _installPrefix = System.IO.Path.GetFullPath(ip).TrimEnd('\\') + "\\";
        _registryBefore = RegistrySnapshot(); // a few hundred key timestamps, takes milliseconds
        foreach (var root in _roots)
        {
            try
            {
                var w = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                    InternalBufferSize = 32 * 1024,
                };
                w.Changed += (_, e) => Track(e.FullPath);
                w.Created += (_, e) => Track(e.FullPath);
                w.Renamed += (_, e) => Track(e.FullPath); // games often write settings.tmp then rename it
                w.Error += (_, _) => _overflow = true;
                w.EnableRaisingEvents = true;
                _watchers.Add(w);
            }
            catch { /* folder vanished or no access: skip it */ }
        }
    }

    /// <summary>Starts watching. Cheap: no disk scanning until Finish().</summary>
    public static DiscoverySession Start(GameRecord game) => new(game);

    public int TrackedCount => _changed.Count;
    public IReadOnlyCollection<string> TrackedPaths => _changed.Keys.ToList();

    // Runs on Windows' notification thread: keep it tiny (string checks only, no I/O)
    private void Track(string path)
    {
        if (_changed.Count >= MaxTracked) return;
        if (!WatchedExt.Contains(System.IO.Path.GetExtension(path))) return;
        if (IsNoise(path)) return;
        _changed.TryAdd(path, 0);
    }

    // anything inside the game's own folder, or under a folder named after the game, is never noise
    // (Xbox games live in Packages\Microsoft.<GameName>_..., which the noise list would otherwise drop)
    private bool IsNoise(string path) =>
        !(_installPrefix is not null && path.StartsWith(_installPrefix, StringComparison.OrdinalIgnoreCase)) &&
        NoisePaths.Any(n => path.Contains(n, StringComparison.OrdinalIgnoreCase)) &&
        !PathHasName(path, _keys);

    private static List<string> Roots(GameRecord g)
    {
        var roots = new List<string>(ConfigLocator.AllDocuments)
        {
            ConfigLocator.LocalAppData, ConfigLocator.RoamingAppData,
            ConfigLocator.LocalLow, ConfigLocator.SavedGames,
        };
        if (g.InstallPath is { } ip) roots.Add(ip);
        // Steam games often keep settings in Steam\userdata\<account>\<appid>\ (Steam Cloud), outside every folder above
        if (g.Steam is { } st && GameTuner.Core.Games.SteamLibraryScanner.FindSteamPath() is { } steam)
        {
            try
            {
                foreach (var acct in Directory.GetDirectories(System.IO.Path.Combine(steam, "userdata")))
                    roots.Add(System.IO.Path.Combine(acct, st.AppId.ToString()));
            }
            catch { }
        }
        // public documents: a few older games write there
        roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments));
        var full = roots.Where(r => !string.IsNullOrEmpty(r) && Directory.Exists(r))
                        .Select(r => System.IO.Path.GetFullPath(r).TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // drop roots nested in another root (e.g. LocalLow inside the user folder is fine, but install dir inside Documents is not)
        return full.Where(r => !full.Any(o => o != r && r.StartsWith(o + "\\", StringComparison.OrdinalIgnoreCase))).ToList();
    }

    /// <summary>Stops watching and ranks what changed. Call after the game is closed: this reads files.</summary>
    public List<DiscoveryCandidate> Finish()
    {
        StopWatching();
        Finished = true;

        var paths = new HashSet<string>(_changed.Keys, StringComparer.OrdinalIgnoreCase);
        // Windows dropped notifications (very busy disk, or the tracking list filled up): fall back to a
        // time-based search of the likely places
        if (_overflow || paths.Count == 0 || _changed.Count >= MaxTracked)
            foreach (var p in ModifiedSince(StartedUtc.AddSeconds(-5))) paths.Add(p);

        var keys = _keys;
        var result = new List<DiscoveryCandidate>();
        foreach (var p in paths)
            if (ScoreFile(p, keys) is { } c) result.Add(c);
        result.AddRange(ChangedRegistryKeys(keys));

        // notifications can be lost silently (network/OneDrive folders, some antivirus): if nothing convincing
        // came from them, check the files' timestamps directly before giving up
        if (!result.Any(c => c.Score >= 5))
            foreach (var p in ModifiedSince(StartedUtc.AddSeconds(-5)))
                if (paths.Add(p) && ScoreFile(p, keys) is { } c) result.Add(c);

        return result.OrderByDescending(c => c.Score).ThenBy(c => c.Path.Length).ToList();
    }

    /// <summary>Only the candidates good enough to trust automatically.</summary>
    public static List<DiscoveryCandidate> Accepted(IEnumerable<DiscoveryCandidate> all)
    {
        var ok = all.Where(c => c.Score >= 5).ToList();
        // other programs (or another game) may write settings-like files at the same time: when some files clearly
        // belong to this game, trust only those
        if (ok.Any(c => c.Related)) ok = ok.Where(c => c.Related).ToList();
        return ok.Take(6).ToList();
    }

    public DiscoveredConfig? ToResult(IEnumerable<DiscoveryCandidate> all)
    {
        var ok = Accepted(all);
        if (ok.Count == 0) return null;
        return new DiscoveredConfig
        {
            GameId = Game.Id,
            GameName = Game.Name,
            Files = ok.Where(c => !c.IsRegistry).Select(c => c.Path).ToList(),
            RegistryKeys = ok.Where(c => c.IsRegistry).Select(c => c.Path).ToList(),
        };
    }

    private void StopWatching()
    {
        foreach (var w in _watchers) { try { w.EnableRaisingEvents = false; w.Dispose(); } catch { } }
        _watchers.Clear();
    }

    public void Dispose() => StopWatching();

    // ---------------- scoring ----------------

    private static List<string> NameKeys(GameRecord g)
    {
        var names = new List<string> { g.Name };
        if (g.InstallPath is { } ip) names.Add(System.IO.Path.GetFileName(ip.TrimEnd('\\')));
        if (g.Steam?.InstallDir is { } sd) names.Add(sd);
        if (g.Engine is { } e)
        {
            names.AddRange(e.UnrealProjects);
            if (e.UnityCompany is { } c) names.Add(c);
            if (e.UnityProduct is { } p) names.Add(p);
        }
        return names.Select(ConfigLocator.Norm).Where(k => k.Length >= 3).Distinct().ToList();
    }

    private static bool PathHasName(string path, List<string> keys) =>
        path.Split('\\', StringSplitOptions.RemoveEmptyEntries)
            .Select(ConfigLocator.Norm)
            .Any(seg => keys.Any(k => ConfigLocator.NameMatches(seg, k)));

    private DiscoveryCandidate? ScoreFile(string path, List<string> keys)
    {
        FileInfo fi;
        try { fi = new FileInfo(path); if (!fi.Exists || fi.Length is 0 or > 2_000_000) return null; }
        catch { return null; }
        if (fi.LastWriteTimeUtc < StartedUtc.AddSeconds(-5)) return null;

        int score = 0;
        bool related = false;
        var why = new List<string>();
        var name = fi.Name;

        if (Game.InstallPath is { } ip && path.StartsWith(ip.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) { score += 3; related = true; why.Add(L.T("داخل مجلد اللعبة", "inside the game folder")); }
        if (PathHasName(path, keys)) { score += 4; related = true; why.Add(L.T("المسار يتضمن اسم اللعبة", "path contains the game name")); }
        if (Game.Steam is { } st && path.Contains($@"\userdata\", StringComparison.OrdinalIgnoreCase) &&
            path.Contains($@"\{st.AppId}\", StringComparison.OrdinalIgnoreCase)) { score += 4; related = true; why.Add(L.T("مجلد ستيم الخاص باللعبة", "the game's Steam folder")); }
        if (SettingsName.IsMatch(name)) { score += 2; why.Add(L.T("اسم الملف يدل على الإعدادات", "file name suggests settings")); }
        // "save" next to a strong settings word (user_engine_option_save.xml) is a settings file, not a save game
        bool strong = ConfigLocator.StrongSettingsName.IsMatch(name) &&
                      !Regex.IsMatch(name, @"(log|crash|dump|backup|cache|shader|achiev|telemetry|analytic|slot|progress)", RegexOptions.IgnoreCase);
        if (BadName.IsMatch(name) && !strong) { score -= 5; why.Add(L.T("الاسم يدل على ملف حفظ أو سجل", "name suggests a save or log file")); }
        if (fi.Extension is ".ini" or ".cfg") score += 1;

        int words = 0;
        try
        {
            var text = ConfigReaders.ReadAllTextShared(path);
            if (text.IndexOf('\0') >= 0) return null; // binary
            words = GraphicsWords.Matches(text).Select(m => m.Value.ToLowerInvariant()).Distinct().Count();
        }
        catch { return null; }
        if (words == 0) { score -= 3; why.Add(L.T("لا يحتوي على إعدادات رسومية", "no graphics settings")); }
        else { score += Math.Min(words, 5); why.Add(L.T($"يحتوي على {words} من مصطلحات الإعدادات الرسومية", $"{words} graphics setting keywords")); }

        return new DiscoveryCandidate(path, score, false, string.Join(L.Sep, why), related);
    }

    // ---------------- registry ----------------

    private static readonly HashSet<string> RegistryNoise = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Classes", "Policies", "Wow6432Node", "Google", "Mozilla", "Valve", "NVIDIA Corporation", "AMD", "ATI",
        "Intel", "Discord", "Spotify", "Epic Games", "Blizzard Entertainment", "Electronic Arts", "Ubisoft", "Razer", "Logitech",
        "Clients", "RegisteredApplications", "AppDataLow", "Chromium", "BraveSoftware", "JavaSoft", "Python", "GameTuner",
    };

    private static IEnumerable<(string Path, RegistryKey Key)> RegistryKeys()
    {
        using var soft = Registry.CurrentUser.OpenSubKey("Software");
        if (soft is null) yield break;
        foreach (var co in soft.GetSubKeyNames())
        {
            if (RegistryNoise.Contains(co)) continue;
            RegistryKey? ck = null;
            try { ck = soft.OpenSubKey(co); } catch { }
            if (ck is null) continue;
            using (ck)
            {
                string[] products;
                try { products = ck.GetSubKeyNames(); } catch { continue; }
                foreach (var pr in products)
                {
                    RegistryKey? pk = null;
                    try { pk = ck.OpenSubKey(pr); } catch { }
                    if (pk is null) continue;
                    yield return ($@"HKCU\Software\{co}\{pr}", pk);
                }
            }
        }
    }

    private static Dictionary<string, long> RegistrySnapshot()
    {
        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var (path, key) in RegistryKeys())
                using (key) map[path] = LastWrite(key);
        }
        catch { }
        return map;
    }

    private List<DiscoveryCandidate> ChangedRegistryKeys(List<string> keys)
    {
        var result = new List<DiscoveryCandidate>();
        try
        {
            foreach (var (path, key) in RegistryKeys())
                using (key)
                {
                    var t = LastWrite(key);
                    if (_registryBefore.TryGetValue(path, out var before) && t <= before) continue;
                    if (DateTime.FromFileTimeUtc(t) < StartedUtc) continue;

                    int score = 0;
                    bool related = PathHasName(path, keys);
                    var why = new List<string> { L.T("قيمة في السجل (Registry) تغيّرت أثناء اللعب", "a registry value changed while playing") };
                    if (related) { score += 4; why.Add(L.T("الاسم مطابق لاسم اللعبة", "name matches the game")); }
                    var names = key.GetValueNames();
                    if (names.Any(n => n.StartsWith("Screenmanager", StringComparison.OrdinalIgnoreCase) ||
                                       n.StartsWith("UnityGraphicsQuality", StringComparison.OrdinalIgnoreCase)))
                    { score += 3; why.Add(L.T("إعدادات Unity", "Unity settings")); }
                    int words = names.Select(n => GraphicsWords.Match(n)).Where(m => m.Success)
                                     .Select(m => m.Value.ToLowerInvariant()).Distinct().Count();
                    score += Math.Min(words, 4);
                    if (words == 0) score -= 3;
                    result.Add(new DiscoveryCandidate(path, score, true, string.Join(L.Sep, why), related));
                }
        }
        catch { }
        return result;
    }

    [DllImport("advapi32.dll")]
    private static extern int RegQueryInfoKey(SafeRegistryHandle hKey, IntPtr lpClass, IntPtr lpcchClass, IntPtr lpReserved,
        IntPtr lpcSubKeys, IntPtr lpcbMaxSubKeyLen, IntPtr lpcbMaxClassLen, IntPtr lpcValues, IntPtr lpcbMaxValueNameLen,
        IntPtr lpcbMaxValueLen, IntPtr lpcbSecurityDescriptor, out long lpftLastWriteTime);

    private static long LastWrite(RegistryKey k)
    {
        try
        {
            return RegQueryInfoKey(k.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                                   IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var ft) == 0 ? ft : 0;
        }
        catch { return 0; }
    }

    // ---------------- fallback ----------------

    private IEnumerable<string> ModifiedSince(DateTime utc)
    {
        var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 6, IgnoreInaccessible = true };
        foreach (var root in _roots)
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(root, "*", opts); } catch { continue; }
            foreach (var f in files)
            {
                if (!WatchedExt.Contains(System.IO.Path.GetExtension(f))) continue;
                if (IsNoise(f)) continue;
                DateTime t;
                try { t = File.GetLastWriteTimeUtc(f); } catch { continue; }
                if (t >= utc) yield return f;
            }
        }
    }
}

/// <summary>
/// Notices when a game whose settings we could not find is launched, watches it, and when it closes
/// reports what it found. Polls the process list every 15 s (a few ms of CPU), and only while such games exist.
/// </summary>
public sealed class LaunchWatcher : IDisposable
{
    private readonly DiscoveryStore _store;
    private readonly object _lock = new();
    private Dictionary<string, GameRecord> _byExe = new(StringComparer.OrdinalIgnoreCase);
    private Timer? _timer;
    private DiscoverySession? _session;
    private HashSet<string> _sessionExes = new(StringComparer.OrdinalIgnoreCase);
    private bool _sawRunning;
    private int _busy;

    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    /// <summary>A game was launched and is being watched.</summary>
    public event Action<GameRecord>? Started;
    /// <summary>The game closed. Result is null if nothing convincing was found.</summary>
    public event Action<GameRecord, DiscoveredConfig?, List<DiscoveryCandidate>>? Finished;

    public LaunchWatcher(DiscoveryStore store) => _store = store;

    public DiscoverySession? Current { get { lock (_lock) return _session; } }

    /// <summary>Which games to wait for: installed ones with no readable settings and nothing discovered yet.</summary>
    public void SetGames(IEnumerable<GameRecord> games)
    {
        var known = _store.Load();
        var targets = games.Where(g => g.Installed && !g.Excluded && g.InstallPath is not null &&
                                       g.Settings?.HasSignals != true && !known.ContainsKey(g.Id)).ToList();
        // listing exe names reads directories: do it off the UI thread and at low priority
        Task.Run(() =>
        {
            var map = new Dictionary<string, GameRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in targets)
                foreach (var n in GameProcess.ExeNames(g))
                    map.TryAdd(n, g);
            lock (_lock)
            {
                _byExe = map;
                if (map.Count > 0 || _session is not null) _timer ??= new Timer(_ => Tick(), null, TimeSpan.FromSeconds(3), Interval);
                else { _timer?.Dispose(); _timer = null; }
            }
        });
    }

    /// <summary>
    /// Start watching one game now (the "detect" button). It finishes when the game closes, or on FinishNow().
    /// The player's choice wins: a watch on another game that hasn't actually been played yet is dropped.
    /// Returns false only while another game is really running and being watched.
    /// </summary>
    public bool StartManual(GameRecord g)
    {
        DiscoverySession? dropped = null;
        lock (_lock)
        {
            if (_session is not null)
            {
                if (_session.Game.Id == g.Id) return true;
                if (_sawRunning && IsReallyRunning(_session.Game, _sessionExes)) return false;
                dropped = _session; // waiting for a game nobody launched (or a wrong guess): throw it away
            }
            _session = DiscoverySession.Start(g);
            _sessionExes = GameProcess.ExeNames(g);
            _sawRunning = false;
            _timer ??= new Timer(_ => Tick(), null, TimeSpan.FromSeconds(3), Interval);
        }
        dropped?.Dispose();
        Started?.Invoke(g);
        return true;
    }

    /// <summary>Stop the current watch without saving anything.</summary>
    public void Cancel()
    {
        DiscoverySession? s;
        lock (_lock) { s = _session; _session = null; }
        s?.Dispose();
    }

    // Exe names shared by many programs: a name alone never proves that this game is the one running
    // (Rockstar's launcher is Launcher.exe, plenty of games ship one too)
    private static readonly HashSet<string> GenericExe = new(StringComparer.OrdinalIgnoreCase)
    {
        "launcher", "launch", "start", "game", "play", "client", "bootstrapper", "eosbootstrapper", "start_protected_game",
        "easyanticheat", "easyanticheat_eos", "beservice", "battleye", "unitycrashhandler64", "unitycrashhandler32",
        "steam", "steamerrorreporter", "steamerrorreporter64", "updater", "update", "patcher", "config", "settings",
        "socialclubhelper", "rockstarservice", "uplaywebcore", "upc", "eadesktop", "epicwebhelper", "cefprocess", "helper",
    };

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr h, int flags, System.Text.StringBuilder name, ref int size);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);

    /// <summary>Full exe path of a process, or null when Windows won't tell (protected/anti-cheat processes).</summary>
    private static string? ImagePath(int pid)
    {
        var h = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new System.Text.StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    private static string? Folder(GameRecord g) =>
        (g.Steam?.InstallPath ?? g.InstallPath) is { } d ? System.IO.Path.GetFullPath(d).TrimEnd('\\') + "\\" : null;

    /// <summary>Does this running process belong to the game? Checks where the exe lives, not just its name.</summary>
    private static bool Belongs(GameRecord g, string name, string? path)
    {
        if (path is not null && Folder(g) is { } dir)
        {
            if (path.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) return true;
            // the same folder reached another way (junction, symlink, moved library, another drive letter):
            // the game's own folder name still appears in the exe's path
            var folderName = System.IO.Path.GetFileName(dir.TrimEnd('\\'));
            if (folderName.Length >= 3 && path.Contains("\\" + folderName + "\\", StringComparison.OrdinalIgnoreCase)) return true;
            // Game Pass games can run from the hidden WindowsApps copy instead of the folder we know
            if (!path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)) return false;
        }
        // path unknown (protected process): accept the name only if it is specific to games
        return !GenericExe.Contains(name);
    }

    private static bool IsReallyRunning(GameRecord g, HashSet<string> exes) =>
        Running().Any(p => exes.Contains(p.Name) && Belongs(g, p.Name, ImagePath(p.Pid)));

    public void FinishNow()
    {
        DiscoverySession? s;
        lock (_lock) { s = _session; _session = null; }
        if (s is not null) Task.Run(() => Complete(s));
    }

    private void Tick()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            var running = Running();
            DiscoverySession? done = null;
            GameRecord? launched = null;
            lock (_lock)
            {
                if (_session is not null)
                {
                    var g = _session.Game;
                    bool isRunning = running.Any(p => _sessionExes.Contains(p.Name) && Belongs(g, p.Name, ImagePath(p.Pid)));
                    if (isRunning) _sawRunning = true;
                    else if (_sawRunning) { done = _session; _session = null; } // game closed
                }
                else
                {
                    // only processes whose exe really sits in that game's folder
                    foreach (var p in running)
                    {
                        if (!_byExe.TryGetValue(p.Name, out var g)) continue;
                        var path = ImagePath(p.Pid);
                        if (!Belongs(g, p.Name, path))
                        {
                            // same exe name, other folder: maybe another target game owns it
                            g = path is null ? null : _byExe.Values.Distinct().FirstOrDefault(o => Folder(o) is { } d && path.StartsWith(d, StringComparison.OrdinalIgnoreCase));
                            if (g is null) continue;
                        }
                        launched = g;
                        _session = DiscoverySession.Start(launched);
                        _sessionExes = GameProcess.ExeNames(launched);
                        _sawRunning = true;
                        break;
                    }
                }
            }
            if (launched is not null) Started?.Invoke(launched);
            if (done is not null) Complete(done);
        }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }

    private void Complete(DiscoverySession s)
    {
        // the game is closed now, but stay polite: low priority while we read the candidate files
        var t = Thread.CurrentThread;
        var old = t.Priority;
        try
        {
            t.Priority = ThreadPriority.BelowNormal;
            var all = s.Finish();
            var result = s.ToResult(all);
            if (result is not null)
            {
                _store.Save(result);
                lock (_lock)
                    foreach (var k in _byExe.Where(kv => kv.Value.Id == s.Game.Id).Select(kv => kv.Key).ToList()) _byExe.Remove(k);
            }
            Finished?.Invoke(s.Game, result, all);
        }
        finally { t.Priority = old; s.Dispose(); }
    }

    private static List<(string Name, int Pid)> Running()
    {
        var list = new List<(string, int)>();
        foreach (var p in Process.GetProcesses())
            using (p)
                try { list.Add((p.ProcessName, p.Id)); } catch { }
        return list;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _timer?.Dispose();
            _timer = null;
            _session?.Dispose();
            _session = null;
        }
    }
}
