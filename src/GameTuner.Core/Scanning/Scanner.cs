using GameTuner.Core.Analysis;
using GameTuner.Core.Games;
using GameTuner.Core.Hardware;
using GameTuner.Core.Settings;

namespace GameTuner.Core.Scanning;

public sealed class ScanOptions
{
    public bool Online { get; init; } = true;
    public Action<string>? Log { get; init; }
    public string DataDir { get; init; } = Path.Combine(ConfigLocator.LocalAppData, "GameTuner");
}

public sealed class GameRecord
{
    public required string Name { get; init; }
    /// <summary>Where it came from: "Steam" | "Xbox" | "Battle.net" | "Epic" | "EA" | "Ubisoft" | "GOG" | "Other".</summary>
    public required string Platform { get; init; }
    public string? LocalId { get; init; }
    public string Id => Steam is not null ? $"steam:{Steam.AppId}" : LocalId ?? $"other:{Name}";
    public SteamApp? Steam { get; init; }
    public string? InstallPath { get; init; }
    /// <summary>False = only leftover settings of a game that is no longer installed (used for learning only).</summary>
    public bool Installed { get; init; } = true;
    public EngineInfo? Engine { get; init; }
    public string? DriveType { get; set; }
    public List<string> ConfigFiles { get; init; } = [];
    public bool SteamCloud { get; init; }
    public GameSettingsSnapshot? Settings { get; set; }
    public StoreInfo? Store { get; set; }
    public TierResult? Tier { get; set; }
    public bool Excluded { get; set; }
    public string? ExcludeReason { get; set; }
    /// <summary>Added by hand by the player (not found by the scan).</summary>
    public bool Manual { get; set; }
}

public sealed class ScanResult
{
    public required HardwareInfo Hardware { get; init; }
    /// <summary>Every installed game, from any source.</summary>
    public required List<GameRecord> Games { get; init; }
    /// <summary>Settings left behind by games that are no longer installed. Learning only, never modified.</summary>
    public required List<GameRecord> OtherGames { get; init; }
    public required PreferenceProfile Profile { get; init; }
    public DateTime ScannedAt { get; init; } = DateTime.Now;
    public bool Online { get; init; }
}

/// <summary>Read-only scan: it never modifies any game file or registry value.</summary>
public sealed class Scanner(ScanOptions options)
{
    private void Log(string m) => options.Log?.Invoke(m);

    private readonly HashSet<string> _usedConfigDirs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<char, string?> _driveCache = [];
    private Dictionary<string, DiscoveredConfig> _discovered = [];
    private LudusaviManifest _ludusavi = LudusaviManifest.Empty;

    /// <summary>
    /// The same game installed in two folders (e.g. C:\XboxGames\X and an older D:\XboxGames\X) gets the same id.
    /// Two records with one id would share one state file, and each check would read the other copy's files as a
    /// "game update". Only the copy with the newest game files (the one being played) is kept. Nothing on disk is touched.
    /// </summary>
    public static List<(GameRecord Kept, GameRecord Dropped)> KeepOneCopyPerId(List<GameRecord> games)
    {
        var dropped = new List<(GameRecord, GameRecord)>();
        foreach (var group in games.GroupBy(g => g.Id, StringComparer.OrdinalIgnoreCase).Where(x => x.Count() > 1).ToList())
        {
            var ordered = group.OrderByDescending(g => NewestGameFile(g.InstallPath)).ToList();
            foreach (var extra in ordered.Skip(1))
            {
                games.Remove(extra);
                dropped.Add((ordered[0], extra));
            }
        }
        return dropped;
    }

    /// <summary>When the copy's game files last changed (its exes and data files, a few levels deep).</summary>
    public static DateTime NewestGameFile(string? root)
    {
        if (root is null || !Directory.Exists(root)) return DateTime.MinValue;
        try
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true };
            return Directory.EnumerateFiles(root, "*", opts).Take(5000)
                            .Select(File.GetLastWriteTimeUtc).DefaultIfEmpty(DateTime.MinValue).Max();
        }
        catch { return DateTime.MinValue; }
    }

    public async Task<ScanResult> RunAsync(CancellationToken ct = default)
    {
        var db = HardwareDatabase.Load();
        _discovered = DiscoveryStore.InDataDir(options.DataDir).Load();
        _ludusavi = await LudusaviManifest.LoadAsync(options.DataDir, options.Online, Log, ct);
        Log($"  Settings-location list: {_ludusavi.Count} games");

        Log("Detecting hardware...");
        var hw = HardwareDetector.Detect(db);
        Log($"  GPU: {hw.Gpu.Name}  |  CPU: {hw.Cpu.Name}  |  {hw.Display.Width}x{hw.Display.Height}@{hw.Display.RefreshHz}Hz");

        Log("Scanning Steam libraries...");
        var apps = SteamLibraryScanner.Scan();
        Log($"  {apps.Count} Steam apps");

        var games = new List<GameRecord>();
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in apps)
        {
            ct.ThrowIfCancellationRequested();
            roots.Add(Path.GetFullPath(app.InstallPath).TrimEnd('\\'));
            games.Add(Build(app.Name, "Steam", app.InstallPath, app, localId: null, extraNames: [app.InstallDir]));
        }

        Log("Finding games from other sources (Windows game list, Xbox, Epic...)...");
        var installed = InstallIndex.Scan();
        int added = 0;
        foreach (var ig in installed)
        {
            ct.ThrowIfCancellationRequested();
            var root = Path.GetFullPath(ig.Root).TrimEnd('\\');
            if (!roots.Add(root)) continue; // already known (e.g. a Steam manifest game)
            var rec = Build(ig.Name, ig.Source, ig.Root, null,
                            localId: "local:" + ConfigLocator.Norm(ig.UnrealProjects.FirstOrDefault() ?? Path.GetFileName(root)),
                            extraNames: [.. ig.UnrealProjects, Path.GetFileName(root)],
                            knownProjects: ig.UnrealProjects, antiCheat: ig.AntiCheat);
            games.Add(rec);
            added++;
        }
        Log($"  {added} more installed games outside Steam manifests");
        foreach (var (kept, dropped) in KeepOneCopyPerId(games))
            Log($"  {kept.Name}: two copies found; using {kept.InstallPath}, ignoring the older {dropped.InstallPath}");

        // games the player added by hand because the scan missed them
        foreach (var mg in ManualGameStore.InDataDir(options.DataDir).Load())
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(mg.Exe)) { Log($"  Hand-added game not found: {mg.Exe}"); continue; }
            var ig = InstallIndex.FromExe(mg.Exe, mg.Name);
            var root = Path.GetFullPath(ig.Root).TrimEnd('\\');
            if (!roots.Add(root))
            {
                // already found by the scan: just mark it so the player can see/remove their entry
                if (games.FirstOrDefault(g => g.InstallPath is { } p && Path.GetFullPath(p).TrimEnd('\\').Equals(root, StringComparison.OrdinalIgnoreCase)) is { } known)
                    known.Manual = true;
                continue;
            }
            var rec = Build(ig.Name, ig.Source, ig.Root, null,
                            localId: "manual:" + ConfigLocator.Norm(ig.UnrealProjects.FirstOrDefault() ?? Path.GetFileName(root)),
                            extraNames: [.. ig.UnrealProjects, Path.GetFileName(root), Path.GetFileNameWithoutExtension(mg.Exe)],
                            knownProjects: ig.UnrealProjects, antiCheat: ig.AntiCheat);
            rec.Manual = true;
            games.Add(rec);
        }

        // Settings left behind by games that are no longer installed: learn from them, never touch them
        var leftovers = new List<GameRecord>();
        foreach (var (folder, dir) in ConfigLocator.AllUnrealConfigDirs())
        {
            if (_usedConfigDirs.Contains(dir)) continue;
            var files = ConfigLocator.UnrealFiles(dir);
            var snap = SettingClassifier.Classify(files.SelectMany(f => ConfigReaders.ReadFile(f)));
            snap.Files.AddRange(files);
            if (!snap.HasSignals) continue;
            leftovers.Add(new GameRecord
            {
                Name = Codenames.TryGet(folder) ?? InstallIndex.Pretty(folder),
                Platform = dir.Contains("WinGDK", StringComparison.OrdinalIgnoreCase) ? "Xbox" : "Other",
                LocalId = $"other:{folder}",
                Installed = false,
                Engine = new EngineInfo(GameEngine.Unreal, [folder], null, null, null),
                ConfigFiles = files,
                Settings = snap,
            });
        }
        Log($"  {leftovers.Count} uninstalled games still have settings (used for learning only)");

        // Store data (type, release year, requirements). Non-Steam games are looked up by name.
        Log(options.Online ? "Reading Steam store requirements..." : "Offline: using cached store data only");
        using (var store = new SteamStoreClient(Path.Combine(options.DataDir, "cache", "steam")))
        {
            int i = 0;
            foreach (var g in games)
            {
                int? appId = g.Steam?.AppId ?? await store.FindAppIdAsync(g.Name, options.Online, ct);
                // product names like "TESV: Skyrim" don't match the store; try the install folder name too
                if (appId is null && g.Steam is null && g.InstallPath is { } ip)
                    appId = await store.FindAppIdAsync(InstallIndex.Pretty(Path.GetFileName(ip.TrimEnd('\\'))), options.Online, ct);
                if (appId is int id) g.Store = await store.GetAsync(id, options.Online, ct);
                if (++i % 10 == 0) Log($"  {i}/{games.Count}");
            }
        }

        foreach (var g in games)
        {
            if (g.Steam is not null && g.Store?.Type is { } t && !t.Equals("game", StringComparison.OrdinalIgnoreCase))
            {
                g.Excluded = true;
                g.ExcludeReason = t switch { "demo" => L.T("نسخة تجريبية", "Demo"), "application" or "tool" => L.T("برنامج وليس لعبة", "Application, not a game"), "dlc" => L.T("محتوى إضافي", "DLC"), _ => t };
                continue;
            }
            if (!g.Manual && (g.Name.Contains("Playtest", StringComparison.OrdinalIgnoreCase) ||
                g.Name.Contains("Technical Test", StringComparison.OrdinalIgnoreCase) ||
                g.Name.EndsWith(" Demo", StringComparison.OrdinalIgnoreCase)))
            {
                g.Excluded = true;
                g.ExcludeReason = g.Name.EndsWith(" Demo", StringComparison.OrdinalIgnoreCase) ? L.T("نسخة تجريبية", "Demo") : L.T("نسخة اختبار", "Test build");
                continue;
            }
            if (!g.Manual && g.Store?.Genres.Any(x => x is "Utilities" or "Software Training" or "Design & Illustration" or "Video Production" or "Animation & Modeling") == true)
            {
                g.Excluded = true;
                g.ExcludeReason = L.T("برنامج وليس لعبة", "Application, not a game");
                continue;
            }
            g.Tier = Tierer.Evaluate(hw, db, g.Store, g.Settings, g.Steam is { SizeOnDisk: > 0 } st ? st.SizeOnDisk / (1024.0 * 1024 * 1024) : null);
        }

        var profile = PreferenceAnalyzer.Analyze(
            games.Where(g => !g.Excluded && g.Settings is not null).Select(g => (g.Name, g.Settings!))
                 .Concat(leftovers.Select(g => (g.Name, g.Settings!))));

        return new ScanResult
        {
            Hardware = hw,
            Games = games.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            OtherGames = leftovers,
            Profile = profile,
            Online = options.Online,
        };
    }

    /// <summary>Detects engine + settings files for one installed game.</summary>
    private GameRecord Build(string name, string platform, string installPath, SteamApp? app, string? localId,
                             IEnumerable<string> extraNames, IEnumerable<string>? knownProjects = null, string? antiCheat = null)
    {
        var engine = EngineDetector.Detect(installPath);
        if (knownProjects is not null && engine.Engine == GameEngine.Unknown && knownProjects.Any())
            engine = engine with { Engine = GameEngine.Unreal, UnrealProjects = knownProjects.ToList() };
        if (antiCheat is not null && engine.AntiCheat is null) engine = engine with { AntiCheat = antiCheat };

        var files = new List<string>();
        List<SettingEntry> entries = [];
        bool cloud = false;

        // learned by watching the game while it ran (see ConfigDiscovery): this is what the game really wrote on
        // THIS PC, so it beats any name-based guess below (a guess can pick another game's or a stale folder)
        var id = app is not null ? $"steam:{app.AppId}" : localId ?? $"other:{name}";
        if (_discovered.TryGetValue(id, out var found))
        {
            files.AddRange(found.Files.Where(File.Exists));
            foreach (var rk in found.RegistryKeys)
            {
                var parts = rk.Split('\\');
                if (parts.Length != 4) continue; // HKCU\Software\Company\Product
                var reg = ConfigReaders.ReadUnityRegistry(parts[2], parts[3]);
                if (reg.Count > 0) { entries.AddRange(reg); files.Add(rk); }
            }
            foreach (var f in files.Where(f => Path.GetFileName(f).Equals("GameUserSettings.ini", StringComparison.OrdinalIgnoreCase)))
                _usedConfigDirs.Add(Path.GetDirectoryName(f)!);
        }

        bool learned = files.Count > 0;
        if (learned) { /* nothing to guess */ }
        else if (engine.Engine == GameEngine.Unreal)
        {
            var dir = ConfigLocator.FindUnrealConfigDir([.. engine.UnrealProjects, .. extraNames, name]);
            if (dir is not null && _usedConfigDirs.Add(dir))
            {
                cloud = ConfigLocator.UsesSteamCloud(dir);
                files.AddRange(ConfigLocator.UnrealFiles(dir));
            }
        }
        else if (engine.Engine == GameEngine.Unity && engine.UnityCompany is { } co && engine.UnityProduct is { } pr)
        {
            var reg = ConfigReaders.ReadUnityRegistry(co, pr);
            if (reg.Count > 0) { entries.AddRange(reg); files.Add($@"HKCU\Software\{co}\{pr}"); }
            files.AddRange(ConfigLocator.UnityLocalLowFiles(co, pr));
        }

        // the community list of where each game keeps its settings (Ludusavi / PCGamingWiki): catches games whose
        // folder name has nothing in common with the game's (Crimson Desert -> Pearl Abyss\CD\save\...)
        // Only files it names exactly are trusted ahead of the name-based search; folder entries are a last resort.
        List<string> ludLoose = [];
        if (files.Count == 0 && _ludusavi.Find(app?.AppId, name, installPath) is { } lud)
        {
            foreach (var (co, pr) in LudusaviManifest.ResolveRegistry(lud))
            {
                var reg = ConfigReaders.ReadUnityRegistry(co, pr);
                if (reg.Count > 0) { entries.AddRange(reg); files.Add($@"HKCU\Software\{co}\{pr}"); }
            }
            var (exact, loose) = LudusaviManifest.ResolveFiles(lud, installPath);
            bool Free(string f) => !_usedConfigDirs.Contains(Path.GetDirectoryName(f)!);
            files.AddRange(exact.Where(Free));
            ludLoose = loose.Where(Free).ToList();
        }

        if (files.Count == 0)
            files.AddRange(ConfigLocator.FindGenericConfigFiles([name, .. extraNames]));
        if (files.Count == 0)
            files.AddRange(ludLoose);

        // an Unreal folder found this way belongs to this game: don't list it again as "uninstalled"
        foreach (var f in files.Where(f => Path.GetFileName(f).Equals("GameUserSettings.ini", StringComparison.OrdinalIgnoreCase)))
            _usedConfigDirs.Add(Path.GetDirectoryName(f)!);

        foreach (var f in files.Where(File.Exists))
            entries.AddRange(ConfigReaders.ReadFile(f));

        var drive = char.ToUpperInvariant(installPath[0]);
        if (!_driveCache.TryGetValue(drive, out var media)) _driveCache[drive] = media = HardwareDetector.DriveMediaType(drive);

        var snap = entries.Count > 0 ? SettingClassifier.Classify(entries) : null;
        snap?.Files.AddRange(files);

        return new GameRecord
        {
            Name = name,
            Platform = platform,
            Steam = app,
            LocalId = localId,
            InstallPath = installPath,
            Engine = engine,
            DriveType = media,
            ConfigFiles = files,
            SteamCloud = cloud,
            Settings = snap,
        };
    }
}
