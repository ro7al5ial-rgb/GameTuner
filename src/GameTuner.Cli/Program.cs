using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GameTuner.Core;
using GameTuner.Core.Profile;
using GameTuner.Core.Reporting;
using GameTuner.Core.Safety;
using GameTuner.Core.Scanning;
using GameTuner.Core.Settings;
using GameTuner.Core.Writing;

Console.OutputEncoding = Encoding.UTF8;

var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameTuner");
var profilePath = UserProfile.DefaultPath(dataDir);
var profile = UserProfile.Load(profilePath);
var backups = new BackupManager(Path.Combine(dataDir, "Backups"), profile.KeepBackups);
var states = new GameStateStore(Path.Combine(dataDir, "state"));
var guard = new CrashGuard(dataDir, backups, states); // the CLI only arms it; the tray app does the watching

var flags = args.Where(a => a.StartsWith("--")).ToHashSet(StringComparer.OrdinalIgnoreCase);
var words = new List<string>();
for (int i = 0; i < args.Length; i++)
{
    if (args[i] is "--out" or "--to") { i++; continue; }
    if (!args[i].StartsWith("--")) words.Add(args[i]);
}
string? Opt(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }

var cmd = words.Count > 0 ? words[0].ToLowerInvariant() : "scan";
var rest = words.Skip(1).ToList();

try
{
    return cmd switch
    {
        "scan" => await Scan(),
        "games" => await Games(),
        "select" => await Select(),
        "rules" => Rules(),
        "plan" => await PlanCmd(apply: false),
        "apply" => await PlanCmd(apply: true),
        "backups" => await Backups(),
        "restore" => await Restore(),
        "overrides" => await Overrides(),
        "fps" => await Fps(),
        "fpsfix" => await FpsFixCmd(),
        "fpsfix-bundle" => await FpsFixBundle(),
        "selftest" => SelfTest(),
        "discover" => await Discover(),
        "discovertest" => DiscoverTest(),
        "launchtest" => LaunchTest(),
        "guard" => await GuardCmd(),
        "guardtest" => GuardTest(),
        "updates" => await UpdatesCmd(),
        "updatetest" => UpdateTest(),
        "wincheck" => WinCheckCmd(),
        "suggest" => await SuggestCmd(),
        "mode" => await ModeCmd(),
        "modetest" => ModeTest(),
        "driver" => await DriverCmd(),
        "drivertest" => DriverTest(),
        "gpu" => await GpuCmd(),
        "gputest" => GpuTest(),
        "saves" => await SavesCmd(),
        "history" => await HistoryCmd(),
        "ai" => await AiCmd(),
        _ => Help(),
    };
}
catch (Exception ex)
{
    Console.WriteLine($"Error: {ex.Message}");
    return 1;
}

// ---------------- commands ----------------

async Task<ScanResult> RunScan(bool verbose) =>
    await new Scanner(new ScanOptions { Online = !flags.Contains("--offline"), Log = verbose ? Console.WriteLine : null, DataDir = dataDir }).RunAsync();

IEnumerable<GameRecord> AllGames(ScanResult r) => r.Games.Concat(r.OtherGames);

async Task<int> Scan()
{
    Console.WriteLine("GameTuner - scan (read-only, nothing is modified)\n");
    var sw = Stopwatch.StartNew();
    var result = await RunScan(verbose: true);
    var outDir = Opt("--out") is { } o ? Path.GetFullPath(o) : Path.Combine(dataDir, "reports");
    Directory.CreateDirectory(outDir);
    var htmlPath = Path.Combine(outDir, "report.html");
    var jsonPath = Path.Combine(outDir, "scan.json");
    await File.WriteAllTextAsync(htmlPath, HtmlReport.Render(result), Encoding.UTF8);
    await File.WriteAllTextAsync(jsonPath, JsonSerializer.Serialize(result, new JsonSerializerOptions
    {
        WriteIndented = true, Converters = { new JsonStringEnumConverter() }, IncludeFields = true,
    }), Encoding.UTF8);

    Console.WriteLine($"\nDone in {sw.Elapsed.TotalSeconds:0.0}s");
    Console.WriteLine($"Hardware score: {result.Hardware.OverallScore}");
    foreach (var t in result.Games.Where(g => g.Tier is not null).GroupBy(g => g.Tier!.Tier).OrderBy(g => g.Key))
        Console.WriteLine($"  {t.Key,-10} {t.Count()} games");
    Console.WriteLine($"Preferences learned from {result.Profile.GamesAnalyzed} games");
    Console.WriteLine($"\nReport: {htmlPath}\nData:   {jsonPath}");
    if (flags.Contains("--open")) Process.Start(new ProcessStartInfo(htmlPath) { UseShellExecute = true });
    return 0;
}

async Task<int> Games()
{
    var r = await RunScan(false);
    Console.WriteLine($"Selection mode: {profile.Mode}\n");
    Console.WriteLine($"{"",2} {"ID",-22} {"TIER",-10} {"CONFIG",-7} NAME");
    foreach (var g in AllGames(r).OrderBy(g => g.Tier?.Tier ?? GameTuner.Core.Analysis.Tier.Unknown).ThenBy(g => g.Name))
    {
        var sel = profile.IsSelected(g.Id) ? "✔" : " ";
        var cfg = g.Settings?.HasSignals == true ? "yes" : "-";
        var tier = g.Excluded ? "excluded" : g.Tier?.Tier.ToString() ?? "-";
        Console.WriteLine($"{sel,2} {g.Id,-22} {tier,-10} {cfg,-7} {g.Name}");
    }
    return 0;
}

async Task<int> Select()
{
    var sub = rest.FirstOrDefault()?.ToLowerInvariant();
    if (sub is "mode")
    {
        profile.Mode = rest.ElementAtOrDefault(1)?.ToLowerInvariant() == "all" ? SelectionMode.All : SelectionMode.Selected;
        profile.Save(profilePath);
        Console.WriteLine($"Selection mode: {profile.Mode}");
        return 0;
    }
    if (sub is "list" or null)
    {
        Console.WriteLine($"Mode: {profile.Mode}");
        Console.WriteLine("Selected: " + (profile.Selected.Count == 0 ? "(none)" : string.Join(", ", profile.Selected)));
        Console.WriteLine("Excluded: " + (profile.Excluded.Count == 0 ? "(none)" : string.Join(", ", profile.Excluded)));
        return 0;
    }
    var query = string.Join(' ', rest.Skip(1));
    var r = await RunScan(false);
    var g = Find(AllGames(r), query);
    if (g is null) return 1;
    switch (sub)
    {
        case "add":
            profile.Excluded.RemoveAll(x => x.Equals(g.Id, StringComparison.OrdinalIgnoreCase));
            if (!profile.Selected.Contains(g.Id)) profile.Selected.Add(g.Id);
            break;
        case "remove":
            profile.Selected.RemoveAll(x => x.Equals(g.Id, StringComparison.OrdinalIgnoreCase));
            break;
        case "exclude":
            profile.Selected.RemoveAll(x => x.Equals(g.Id, StringComparison.OrdinalIgnoreCase));
            if (!profile.Excluded.Contains(g.Id)) profile.Excluded.Add(g.Id);
            break;
        default:
            return Help();
    }
    profile.Save(profilePath);
    Console.WriteLine($"{sub}: {g.Name} ({g.Id})");
    return 0;
}

int Rules()
{
    if (rest.FirstOrDefault()?.ToLowerInvariant() == "set" && rest.Count >= 3 &&
        Enum.TryParse<Feature>(rest[1], true, out var f))
    {
        var v = rest[2].ToLowerInvariant();
        if (v == "clear") profile.Rules.Remove(f);
        else profile.Rules[f] = v == "on" ? Toggle.On : Toggle.Off;
        profile.Save(profilePath);
    }
    Console.WriteLine("Your rules (explicit):");
    foreach (var (k, v) in profile.Rules) Console.WriteLine($"  {k,-20} {v}");
    Console.WriteLine($"\nUse learned preferences: {profile.UseLearned} (min confidence {profile.LearnedMinConfidence:P0})");
    Console.WriteLine($"Max quality on light games: {profile.MaxQualityOnLightGames}");
    Console.WriteLine($"Unreal Engine.ini overrides: {profile.UseEngineIniOverrides}");
    Console.WriteLine($"Skip anti-cheat games: {profile.SkipAntiCheatGames}");
    Console.WriteLine($"\nFeatures: {string.Join(", ", UserProfile.EnforceableFeatures)}");
    Console.WriteLine("Change: rules set MotionBlur off|on|clear");
    return 0;
}

async Task<int> PlanCmd(bool apply)
{
    var r = await RunScan(false);
    List<GameRecord> targets;
    if (flags.Contains("--selected") || rest.Count == 0)
        targets = AllGames(r).Where(g => profile.IsSelected(g.Id)).ToList();
    else
    {
        var g = Find(AllGames(r), string.Join(' ', rest));
        if (g is null) return 1;
        targets = [g];
    }
    if (targets.Count == 0)
    {
        Console.WriteLine("No games selected. Use: select add <game>  or  select mode all");
        return 1;
    }

    var rules = profile.EffectiveRules(r.Profile);
    Console.WriteLine("Active rules: " + string.Join(", ", rules.Select(x => $"{x.Feature}={x.Desired} ({x.Source})")) + "\n");

    bool confirmed = flags.Contains("--yes");
    int total = 0;
    foreach (var g in targets)
    {
        var st = states.Refresh(g.Id); // detects values the player changed since we applied
        if (st.Baseline.Count == 0 && profile.IsSelected(g.Id) || st.Baseline.Count == 0 && rest.Count > 0)
        {
            states.CaptureBaseline(g.Id, g.ConfigFiles); // start watching this game's in-game changes from now on
            st = states.Load(g.Id);
        }
        var plan = ChangePlanner.Plan(g, profile, r.Profile, st);
        Console.WriteLine($"== {g.Name} ({g.Id})");
        if (!plan.CanApply) { Console.WriteLine($"   skipped: {plan.BlockReason}\n"); continue; }
        foreach (var w in plan.Warnings) Console.WriteLine($"   ! {w}");
        foreach (var n in plan.Notes) Console.WriteLine($"   · {n}");
        if (plan.Changes.Count == 0) { Console.WriteLine("   nothing to change\n"); continue; }
        // engine-level values we wrote disappeared => the game rewrote Engine.ini (the player can't edit it from the menu)
        if (st.EngineReverted && !flags.Contains("--lock") && !profile.LockEngineIni.Contains(g.Id))
            Console.WriteLine("   ! the game rewrote Engine.ini. Try: apply <game> --lock --yes (makes Engine.ini read-only)");
        foreach (var c in plan.Changes)
            Console.WriteLine($"   {Path.GetFileName(c.File),-24} {Applier.Describe(c)}   [{c.Reason}]");
        total += plan.Changes.Count;

        if (apply && confirmed)
        {
            bool lockIt = flags.Contains("--lock") || profile.LockEngineIni.Contains(g.Id);
            if (flags.Contains("--lock") && !profile.LockEngineIni.Contains(g.Id)) { profile.LockEngineIni.Add(g.Id); profile.Save(profilePath); }
            lockIt &= plan.Changes.Any(c => c.EngineLevel && c.Target != ChangeTarget.IniRemove);
            var res = Applier.Apply(plan, backups, lockIt, states, guard);
            if (res.Success && lockIt && res.Applied > 0) Console.WriteLine("   Engine.ini locked (read-only)");
            Console.WriteLine($"   => {(res.Success ? "OK" : "FAILED")}: {res.Message}" + (res.BackupId is { } b ? $"  (backup {b})" : ""));
            foreach (var f in res.Failed) Console.WriteLine($"      not applied: {f}");
        }
        Console.WriteLine();
    }

    if (apply && !confirmed && total > 0)
        Console.WriteLine("Dry run only. Re-run with --yes to apply (a backup is taken first).");
    return 0;
}

async Task<int> Backups()
{
    IEnumerable<(string Id, string Name)> games;
    if (rest.Count > 0)
    {
        var g = Find(AllGames(await RunScan(false)), string.Join(' ', rest));
        if (g is null) return 1;
        games = [(g.Id, g.Name)];
    }
    else
    {
        games = backups.GamesWithBackups();
    }
    bool any = false;
    foreach (var (id, name) in games)
    {
        var list = backups.List(id);
        if (list.Count == 0) continue;
        any = true;
        Console.WriteLine($"== {name} ({id})");
        foreach (var b in list)
            Console.WriteLine($"   {b.Id,-22} {(b.IsOriginal ? "ORIGINAL" : b.Created.ToString("yyyy-MM-dd HH:mm:ss")),-20} {b.Files.Count(f => f.Existed)} files  {b.Reason}");
    }
    if (!any) Console.WriteLine("No backups yet.");
    return 0;
}

async Task<int> Restore()
{
    var g = Find(AllGames(await RunScan(false)), string.Join(' ', rest));
    if (g is null) return 1;
    if (GameProcess.IsRunning(g)) { Console.WriteLine("The game is running. Close it first."); return 1; }
    var list = backups.List(g.Id);
    if (list.Count == 0) { Console.WriteLine("No backups for this game."); return 1; }
    var id = Opt("--to") ?? list.First(b => !b.IsOriginal && !b.Reason.StartsWith("قبل الاسترجاع") && !b.Reason.StartsWith("Before restoring")).Id;
    if (!flags.Contains("--yes"))
    {
        Console.WriteLine($"Would restore {g.Name} to backup '{id}'. Re-run with --yes to do it.");
        return 0;
    }
    var info = backups.Restore(g.Id, id);
    states.ClearApplied(g.Id);
    guard.Disarm(g.Id);
    Console.WriteLine($"Restored {g.Name} to '{info.Id}' ({info.Files.Count(f => f.Existed)} files). The state before restoring was backed up too.");
    return 0;
}

async Task<int> Fps()
{
    var r = await RunScan(false);
    var targets = rest.Count > 0 ? [Find(AllGames(r), string.Join(' ', rest))!] : r.Games.Where(g => g.Installed).ToList();
    if (targets.Any(t => t is null)) return 1;
    foreach (var g in targets)
    {
        var a = FpsUnlocker.Analyze(g!, r.Hardware);
        if (rest.Count == 0 && !a.IsCapped) continue;
        Console.WriteLine($"== {g!.Name}: {(a.IsCapped ? $"capped at {a.LowestCap}" : a.BlockReason ?? "no cap found")}  risk={a.Risk}");
        foreach (var c in a.Caps) Console.WriteLine($"   {Path.GetFileName(c.File),-24} {c.Key}={c.OldValue}");
        foreach (var w in a.Warnings) Console.WriteLine($"   ! {w.Replace("**", "")}");
        foreach (var v in a.VSyncLines) Console.WriteLine($"   vsync {Path.GetFileName(v.File),-18} [{v.Section}] {v.Key}={v.OldValue} (off: {v.OffValue})");
        if (a.CanManual) Console.WriteLine("   manual edit available (own risk)");
        if (rest.Count > 0 && flags.Contains("--unlock") && a.IsCapped)
        {
            if (a.Risk != FpsRisk.Safe && !flags.Contains("--i-understand-the-risk"))
            { Console.WriteLine("   Risky game: add --i-understand-the-risk to continue."); continue; }
            if (!flags.Contains("--yes")) { Console.WriteLine($"   Would unlock to {a.Target}. Re-run with --yes."); continue; }
            var plan = FpsUnlocker.BuildPlan(a);
            var res = Applier.Apply(plan, backups, false, states, guard);
            Console.WriteLine($"   => {(res.Success ? "OK" : "FAILED")}: {res.Message}");
        }
    }
    return 0;
}

// fpsfix [game] [--github] : what is known about lifting the built-in cap. fpsfix "Name" --wiki "Page title" looks up a page directly.
async Task<int> FpsFixCmd()
{
    if (Opt("--wiki") is { } title)
    {
        using var wiki = new GameTuner.Core.FpsFixes.PcgwClient();
        PrintFix(await wiki.LookupAsync(null, [title]));
        return 0;
    }
    var r = await RunScan(false);
    var g = Find(AllGames(r), string.Join(' ', rest));
    if (g is null) return 1;
    using var svc = new GameTuner.Core.FpsFixes.FpsFixService(dataDir);
    var sw = Stopwatch.StartNew();
    Console.WriteLine($"== {g.Name}  (known now: {svc.Known(g)?.Source ?? "nothing"}, needs refresh: {svc.NeedsRefresh(g)})");
    PrintFix(await svc.RefreshAsync(g));
    Console.WriteLine($"   wiki lookup: {sw.ElapsedMilliseconds} ms");
    if (flags.Contains("--github"))
    {
        sw.Restart();
        var hits = await svc.SearchGithubAsync(g);
        Console.WriteLine($"   github ({sw.ElapsedMilliseconds} ms):");
        foreach (var h in hits ?? []) Console.WriteLine($"     * {h.Name} ({h.Stars} stars, {h.Updated:yyyy-MM}) {h.Description}");
    }
    return 0;
}

void PrintFix(GameTuner.Core.FpsFixes.FpsFixInfo? f)
{
    if (f is null) { Console.WriteLine("   (offline / wiki not reachable)"); return; }
    if (!f.Found) { Console.WriteLine("   no wiki page"); return; }
    Console.WriteLine($"   {f.PageTitle} [{f.Source}] engine={f.Engine} 60fps={f.Fps60} 120fps={f.Fps120}");
    if (f.Notes is not null) Console.WriteLine("   note: " + f.Notes.Replace("\n", " / "));
    foreach (var s in f.Steps) Console.WriteLine("   step: " + s.Replace("\n", " / "));
    foreach (var l in f.Links) Console.WriteLine($"   link: {l.Title} -> {l.Url}");
}

// fpsfix-bundle <titles.txt> --out <fpsfixes.json> : builds the list shipped with the app from PCGamingWiki
async Task<int> FpsFixBundle()
{
    if (rest.Count == 0 || Opt("--out") is not { } outPath) { Console.WriteLine("usage: fpsfix-bundle <titles.txt> --out <fpsfixes.json>"); return 1; }
    var list = await GameTuner.Core.FpsFixes.FpsFixService.BuildBundleAsync(File.ReadAllLines(rest[0]), Console.WriteLine);
    File.WriteAllText(outPath, JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }));
    Console.WriteLine($"{list.Count} games -> {outPath} ({new FileInfo(outPath).Length / 1024} KB)");
    return 0;
}

async Task<int> Overrides()
{
    var g = Find(AllGames(await RunScan(false)), string.Join(' ', rest));
    if (g is null) return 1;
    var st = states.Refresh(g.Id);
    if (flags.Contains("--clear")) { states.ClearOverrides(g.Id); Console.WriteLine("Cleared. GameTuner may manage those settings again."); return 0; }
    Console.WriteLine($"== {g.Name}: settings you changed yourself (GameTuner won't touch them)");
    if (st.Overrides.Count == 0) Console.WriteLine("   (none)");
    foreach (var o in st.Overrides) Console.WriteLine($"   {o.SettingId,-28} {o.Detail}   ({o.At:yyyy-MM-dd HH:mm})");
    return 0;
}

// Copies real Unreal configs to a temp folder, applies changes there, restores, and checks byte-for-byte.
// Never touches the real game files.
int SelfTest()
{
    var tmp = Path.Combine(Path.GetTempPath(), "GameTuner-selftest-" + Guid.NewGuid().ToString("N")[..8]);
    var tb = new BackupManager(Path.Combine(tmp, "_backups"), 10);
    var testProfile = new UserProfile
    {
        Rules = new() { [Feature.MotionBlur] = Toggle.Off, [Feature.LensFlare] = Toggle.Off, [Feature.DepthOfField] = Toggle.On },
        UseLearned = false, SkipAntiCheatGames = false,
    };
    int fails = 0;
    foreach (var (name, dir) in ConfigLocator.AllUnrealConfigDirs())
    {
        var src = ConfigLocator.UnrealFiles(dir);
        if (src.Count == 0) continue;
        var dst = Path.Combine(tmp, name);
        Directory.CreateDirectory(dst);
        foreach (var f in src) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)));
        var files = Directory.GetFiles(dst).ToList();
        var before = files.ToDictionary(f => f, BackupManager.Hash);
        var engineCopy = Path.Combine(dst, "Engine.ini");
        bool origReadOnly = File.Exists(engineCopy) && File.GetAttributes(engineCopy).HasFlag(FileAttributes.ReadOnly);

        var g = new GameRecord
        {
            Name = name, Platform = "Other", ConfigFiles = files,
            Engine = new GameTuner.Core.Games.EngineInfo(GameTuner.Core.Games.GameEngine.Unreal, ["__selftest__"], null, null, null),
        };
        var ts = new GameStateStore(Path.Combine(tmp, "_state"));
        var plan = ChangePlanner.Plan(g, testProfile, null, ts.Refresh(g.Id));
        if (plan.Changes.Count == 0) continue;
        bool engineChanges = plan.Changes.Any(c => c.EngineLevel);
        var res = Applier.Apply(plan, tb, lockEngineIni: engineChanges, ts);
        var engine = Path.Combine(dst, "Engine.ini");
        bool locked = !engineChanges || File.GetAttributes(engine).HasFlag(FileAttributes.ReadOnly);
        var after = ChangePlanner.Plan(g, testProfile, null, ts.Refresh(g.Id)).Changes.Count;

        // simulate the player switching one menu setting back in-game: GameTuner must leave it alone afterwards
        string overrideCheck = "n/a";
        var menu = plan.Changes.FirstOrDefault(c => !c.EngineLevel && c.OldValue is not null);
        if (menu is not null)
        {
            var doc = IniDocument.Load(menu.File);
            _ = menu.Target switch
            {
                ChangeTarget.IniStruct => doc.SetStructField(menu.Section, menu.Key, menu.Inner!, menu.OldValue!),
                ChangeTarget.IniTuple => doc.SetTupleField(menu.Section, menu.Key, menu.Inner!, menu.OldValue!),
                _ => doc.Set(menu.Section, menu.Key, menu.OldValue!),
            };
            doc.Save();
            var st = ts.Refresh(g.Id);
            var again = ChangePlanner.Plan(g, testProfile, null, st);
            bool respected = st.IsOverridden(menu.SettingId!) && !again.Changes.Any(c => c.SettingId == menu.SettingId);
            overrideCheck = respected ? "respected" : "IGNORED";
        }

        // simulate the player lowering a quality setting GameTuner never touched (e.g. shadows): must be remembered
        var gus = files.FirstOrDefault(f => Path.GetFileName(f).Equals("GameUserSettings.ini", StringComparison.OrdinalIgnoreCase));
        if (gus is not null)
        {
            var qd = IniDocument.Load(gus);
            var qEntry = ConfigReaders.ReadFile(gus).FirstOrDefault(e => e.Kind == EntryKind.Plain && SettingClassifier.IsScalabilityQualityKey(e.Key) &&
                                                                        !plan.Changes.Any(c => c.Key == e.Key));
            if (qEntry is not null)
            {
                qd.Set(qEntry.Section, qEntry.Key, qEntry.Value == "1" ? "2" : "1");
                qd.Save();
                bool learnedIt = ts.Refresh(g.Id).IsOverridden("quality:" + qEntry.Key);
                if (!learnedIt) overrideCheck = "IGNORED";
                else if (overrideCheck == "n/a") overrideCheck = "respected";
            }
        }
        tb.Restore(g.Id, res.BackupId!);
        var restored = files.All(f => before[f] == BackupManager.Hash(f)) &&
                       !File.Exists(Path.Combine(dst, "Engine.ini")) == !before.ContainsKey(Path.Combine(dst, "Engine.ini"));
        // after restore the read-only flag must be back to what the original file had
        bool attrsBack = !File.Exists(engine) || !before.ContainsKey(engine) ||
                         File.GetAttributes(engine).HasFlag(FileAttributes.ReadOnly) == origReadOnly;
        bool ok = res.Success && after == 0 && restored && locked && attrsBack && overrideCheck != "IGNORED";
        if (!ok) fails++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name,-28} applied {res.Applied}/{plan.Changes.Count}, left after apply {after}, your change {overrideCheck}, restored identical: {restored}" +
                          (res.Success ? "" : $"  ({res.Message})") + (res.Failed.Count > 0 ? $"  failed: {string.Join("; ", res.Failed)}" : ""));
    }
    // frame-cap unlock on copies of every capped config
    var hwInfo = GameTuner.Core.Hardware.HardwareDetector.Detect(GameTuner.Core.Hardware.HardwareDatabase.Load());
    foreach (var (name, dir) in ConfigLocator.AllUnrealConfigDirs())
    {
        var dst = Path.Combine(tmp, "_fps", name);
        Directory.CreateDirectory(dst);
        foreach (var f in ConfigLocator.UnrealFiles(dir)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)));
        var files = Directory.GetFiles(dst).ToList();
        var g = new GameRecord { Name = name, Platform = "Other", ConfigFiles = files, LocalId = "fpstest:" + name,
                                 Engine = new GameTuner.Core.Games.EngineInfo(GameTuner.Core.Games.GameEngine.Unreal, ["__selftest__"], null, null, null) };
        var a = FpsUnlocker.Analyze(g, hwInfo);
        if (!a.IsCapped) continue;
        var before = files.ToDictionary(f => f, BackupManager.Hash);
        var res = Applier.Apply(FpsUnlocker.BuildPlan(a), tb, false, new GameStateStore(Path.Combine(tmp, "_state")));
        bool unlocked = !FpsUnlocker.Analyze(g, hwInfo).IsCapped;
        tb.Restore(g.Id, res.BackupId!);
        bool restored = files.All(f => before[f] == BackupManager.Hash(f));
        bool ok = res.Success && unlocked && restored;
        if (!ok) fails++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  fps {name,-24} {a.LowestCap} -> {a.Target}, unlocked: {unlocked}, restored identical: {restored}");
    }

    foreach (var f in Directory.EnumerateFiles(tmp, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
    Directory.Delete(tmp, true);
    Console.WriteLine(fails == 0 ? "\nAll passed." : $"\n{fails} failed.");
    return fails == 0 ? 0 : 1;
}

GameRecord? Find(IEnumerable<GameRecord> all, string query)
{
    var list = all.ToList();
    if (string.IsNullOrWhiteSpace(query)) { Console.WriteLine("Which game? Give a name or id."); return null; }
    var exact = list.FirstOrDefault(g => g.Id.Equals(query, StringComparison.OrdinalIgnoreCase) ||
                                         g.Name.Equals(query, StringComparison.OrdinalIgnoreCase));
    if (exact is not null) return exact;
    var q = ConfigLocator.Norm(query);
    var hits = list.Where(g => ConfigLocator.Norm(g.Name).Contains(q)).ToList();
    if (hits.Count == 1) return hits[0];
    if (hits.Count == 0) Console.WriteLine($"No game matches '{query}'.");
    else
    {
        Console.WriteLine($"'{query}' matches several games, use the id:");
        foreach (var h in hits) Console.WriteLine($"  {h.Id,-22} {h.Name}");
    }
    return null;
}

async Task<int> Discover()
{
    var store = DiscoveryStore.InDataDir(dataDir);
    var r = await RunScan(false);
    var g = Find(AllGames(r), string.Join(' ', rest));
    if (g is null) return 1;
    if (flags.Contains("--forget")) { store.Forget(g.Id); Console.WriteLine($"Forgot what was found for {g.Name}."); return 0; }

    using var s = DiscoverySession.Start(g);
    Console.WriteLine($"Watching for {g.Name}.");
    Console.WriteLine("1) Start the game  2) change any setting and save/apply  3) close the game  4) press Enter here.");
    Console.ReadLine();
    var all = s.Finish();
    Console.WriteLine($"\n{s.TrackedCount} settings-like files changed. Candidates:");
    foreach (var c in all.Take(10)) Console.WriteLine($"  {c.Score,3}  {c.Path}\n       {c.Why}");
    var res = s.ToResult(all);
    if (res is null) { Console.WriteLine("\nNothing convincing. Did you change and save a setting before closing?"); return 1; }
    store.Save(res);
    Console.WriteLine($"\nSaved. Next scan reads {g.Name} settings from:\n  " + string.Join("\n  ", res.Files.Concat(res.RegistryKeys)));
    return 0;
}

int DiscoverTest()
{
    // A fake game writes its settings, a log, and a save while being watched. Only the settings must be picked.
    var tag = "GTFakeGame" + Guid.NewGuid().ToString("N")[..6];
    var install = Path.Combine(ConfigLocator.LocalAppData, "GTInstall" + Guid.NewGuid().ToString("N")[..6]);
    var data = Path.Combine(ConfigLocator.LocalAppData, tag);
    var regPath = $@"Software\GTFakeStudio\{tag}";
    Directory.CreateDirectory(install);
    var fake = new GameRecord { Name = tag, Platform = "Other", LocalId = "local:" + tag.ToLowerInvariant(), InstallPath = install };
    int fails = 0;
    void Check(bool ok, string what) { Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) fails++; }
    try
    {
        var sw = Stopwatch.StartNew();
        using var s = DiscoverySession.Start(fake);
        Console.WriteLine($"Start took {sw.ElapsedMilliseconds} ms");
        Thread.Sleep(300);

        Directory.CreateDirectory(Path.Combine(data, "Saved"));
        var settings = Path.Combine(data, "Saved", "GraphicsSettings.ini");
        File.WriteAllText(settings, "[Graphics]\nResolutionX=2560\nResolutionY=1440\nFullscreen=1\nVSync=0\nShadowQuality=3\nMotionBlur=0\n");
        File.WriteAllText(Path.Combine(data, "Saved", "output_log.txt"), "Loaded level 1\nresolution changed\n");
        File.WriteAllText(Path.Combine(data, "Saved", "save_slot1.json"), "{\"level\":3,\"hp\":100}");
        File.WriteAllText(Path.Combine(install, "launcher_options.cfg"), "language=en\nwindowed=0\nrefresh=165\n");
        using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(regPath))
        {
            k.SetValue("Screenmanager Resolution Width_h182942802", 2560);
            k.SetValue("QualityLevel_h123", 4);
        }
        Thread.Sleep(1000); // let Windows deliver the notifications

        sw.Restart();
        var all = s.Finish();
        Console.WriteLine($"Finish took {sw.ElapsedMilliseconds} ms, {s.TrackedCount} files tracked");
        if (flags.Contains("--verbose")) { Console.WriteLine("install: " + install); foreach (var t in s.TrackedPaths) Console.WriteLine("  tracked: " + t); }
        foreach (var c in all.Take(8)) Console.WriteLine($"  {c.Score,3}  {c.Path}  ({c.Why})");
        var res = s.ToResult(all);
        Check(res is not null, "found something");
        Check(res?.Files.Contains(settings, StringComparer.OrdinalIgnoreCase) == true, "settings file picked");
        Check(res?.Files.Any(f => f.Contains("output_log")) == false, "log file ignored");
        Check(res?.Files.Any(f => f.Contains("save_slot")) == false, "save file ignored");
        Check(res?.Files.Any(f => f.EndsWith("launcher_options.cfg")) == true, "file in install folder picked");
        Check(res?.RegistryKeys.Any(k => k.EndsWith(tag)) == true, "registry settings picked");
    }
    finally
    {
        try { Directory.Delete(install, true); } catch { }
        try { Directory.Delete(data, true); } catch { }
        try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\GTFakeStudio", false); } catch { }
    }
    Console.WriteLine(fails == 0 ? "\nAll discovery checks passed" : $"\n{fails} discovery checks failed");
    return fails == 0 ? 0 : 1;
}

int LaunchTest()
{
    // End to end: a fake game exe starts, LaunchWatcher notices it, the "game" writes settings, then exits.
    var tag = "GTFakeGame" + Guid.NewGuid().ToString("N")[..6];
    var install = Path.Combine(ConfigLocator.LocalAppData, "GTInstall" + Guid.NewGuid().ToString("N")[..6]);
    var data = Path.Combine(ConfigLocator.LocalAppData, tag);
    var storePath = Path.Combine(Path.GetTempPath(), tag + "_discovered.json");
    Directory.CreateDirectory(install);
    var exe = Path.Combine(install, tag + ".exe");
    File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), exe);
    var fake = new GameRecord { Name = tag, Platform = "Other", LocalId = "local:" + tag.ToLowerInvariant(), InstallPath = install };
    var store = new DiscoveryStore(storePath);
    using var w = new LaunchWatcher(store);
    var started = new ManualResetEventSlim();
    var finished = new ManualResetEventSlim();
    DiscoveredConfig? result = null;
    w.Started += g => { Console.WriteLine($"  started watching {g.Name}"); started.Set(); };
    w.Finished += (g, r, all) => { result = r; finished.Set(); };
    Process? game = null;
    try
    {
        w.SetGames([fake]);
        Thread.Sleep(500);
        var cpu0 = Process.GetCurrentProcess().TotalProcessorTime;
        game = Process.Start(new ProcessStartInfo(exe, "-n 25 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true });
        Console.WriteLine("  fake game launched, waiting for the watcher...");
        bool ok1 = started.Wait(TimeSpan.FromSeconds(25));
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "settings.ini"), "[Video]\nWidth=2560\nHeight=1440\nVSync=0\nQuality=High\n");
        game?.Kill(); game?.WaitForExit();
        bool ok2 = finished.Wait(TimeSpan.FromSeconds(25));
        var cpu = (Process.GetCurrentProcess().TotalProcessorTime - cpu0).TotalMilliseconds;
        Console.WriteLine($"  CPU used by watching the whole time: {cpu:0} ms");
        bool ok3 = result?.Files.Any(f => f.EndsWith("settings.ini")) == true && store.Get(fake.Id) is not null;
        Console.WriteLine($"  {(ok1 ? "PASS" : "FAIL")}  noticed the launch");
        Console.WriteLine($"  {(ok2 ? "PASS" : "FAIL")}  noticed the game closed");
        Console.WriteLine($"  {(ok3 ? "PASS" : "FAIL")}  found and saved settings.ini");
        return ok1 && ok2 && ok3 ? 0 : 1;
    }
    finally
    {
        try { if (game is { HasExited: false }) game.Kill(); } catch { }
        Thread.Sleep(300);
        try { Directory.Delete(install, true); } catch { }
        try { Directory.Delete(data, true); } catch { }
        try { File.Delete(storePath); } catch { }
    }
}

async Task<int> GuardCmd()
{
    var pending = guard.Pending();
    if (rest.Count >= 2 && rest[0].Equals("unblock", StringComparison.OrdinalIgnoreCase))
    {
        var r = await RunScan(false);
        var g = Find(AllGames(r), string.Join(' ', rest.Skip(1)));
        if (g is null) return 1;
        states.Unblock(g.Id);
        Console.WriteLine($"{g.Name}: blocked changes cleared, the next apply will try them again (still guarded).");
        return 0;
    }

    Console.WriteLine(pending.Count == 0 ? "No game is waiting for its first launch after an apply." : "Waiting for the first launch after an apply:");
    foreach (var e in pending)
    {
        Console.WriteLine($"  {e.GameName}  (applied {e.ArmedAt:yyyy-MM-dd HH:mm}, backup {e.BackupId}{(e.FirstSeen is null ? "" : ", running now")})");
        foreach (var c in e.Changes) Console.WriteLine($"     {c.Detail}");
    }
    var stateDir = Path.Combine(dataDir, "state");
    var blocked = Directory.Exists(stateDir)
        ? Directory.GetFiles(stateDir, "*.json").Select(f => (Id: Path.GetFileNameWithoutExtension(f), S: states.Load(Path.GetFileNameWithoutExtension(f))))
                   .Where(x => x.S.Blocked.Count > 0).ToList()
        : [];
    if (blocked.Count > 0)
    {
        Console.WriteLine("\nBlocked (broke the game's launch twice, never applied again):");
        foreach (var (id, s) in blocked)
            foreach (var b in s.Blocked) Console.WriteLine($"  {id}: {b.Detail}  ({b.At:yyyy-MM-dd})");
        Console.WriteLine("Use: guard unblock <game>  to try them again.");
    }
    if (pending.Count > 0) Console.WriteLine("\nThe GameTuner tray app does the watching; keep it running while you play.");
    return 0;
}

int GuardTest()
{
    // A fake game (a copy of cmd.exe) crashes, quits too early, and runs cleanly after guarded applies.
    var tag = "GTGuard" + Guid.NewGuid().ToString("N")[..6];
    var root = Path.Combine(Path.GetTempPath(), tag);
    var install = Path.Combine(root, "install");
    var data = Path.Combine(root, "data");
    Directory.CreateDirectory(install);
    var exe = Path.Combine(install, tag + ".exe");
    File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), exe);
    var ini = Path.Combine(root, "settings.ini");
    File.WriteAllText(ini, "[Video]\nMotionBlur=1\nVignette=1\nBloom=1\n");

    var fake = new GameRecord { Name = tag, Platform = "Other", LocalId = "local:" + tag.ToLowerInvariant(), InstallPath = install };
    var tb = new BackupManager(Path.Combine(data, "Backups"));
    var ts = new GameStateStore(Path.Combine(data, "state"));
    using var g = new CrashGuard(data, tb, ts)
    {
        MinRun = TimeSpan.FromSeconds(2), Interval = TimeSpan.FromMilliseconds(400), EventLogDelay = TimeSpan.Zero,
    };
    GuardResult? last = null;
    var done = new AutoResetEvent(false);
    g.Finished += r => { last = r; done.Set(); };
    g.Start();

    int fails = 0;
    void Check(bool ok, string what) { Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) fails++; }
    string Value(string key) => IniDocument.Load(ini).Get("Video", key) ?? "";
    ApplyResult ApplyOne(string key)
    {
        var plan = new GamePlan { Game = fake };
        plan.Changes.Add(new SettingChange(ChangeTarget.IniPlain, ini, "Video", key, null, "1", "0", "test", key));
        return Applier.Apply(plan, tb, false, ts, g);
    }
    GuardResult? Play(string cmdArgs)
    {
        last = null;
        using var p = Process.Start(new ProcessStartInfo(exe, cmdArgs) { CreateNoWindow = true, UseShellExecute = false })!;
        p.WaitForExit();
        return done.WaitOne(TimeSpan.FromSeconds(15)) ? last : null;
    }
    const string Crash = "/c ping -n 5 127.0.0.1 >nul & exit -1073741819"; // ~4 s (long enough), then 0xC0000005 (access violation)
    const string Clean = "/c ping -n 5 127.0.0.1 >nul & exit 0";          // ~4 s, normal exit
    const string Quick = "/c ping -n 2 127.0.0.1 >nul & exit 0";          // ~1 s, normal exit but too short

    try
    {
        Console.WriteLine("1) crash after an apply");
        var a1 = ApplyOne("MotionBlur");
        Check(a1.Success && Value("MotionBlur") == "0", "apply wrote MotionBlur=0");
        Check(g.Pending().Any(e => e.GameId == fake.Id), "guard armed");
        var r1 = Play(Crash);
        Check(r1?.Outcome == GuardOutcome.RolledBack, $"rolled back ({r1?.Reason})");
        Check(r1?.Reason.Contains("0xC0000005") == true, "caught by the crash exit code (not just a short run)");
        Check(Value("MotionBlur") == "1", "file is back to MotionBlur=1");
        Check(!ts.Load(fake.Id).IsBlocked("MotionBlur=0"), "not blocked after one failure");
        Check(ts.Load(fake.Id).Overrides.Count == 0, "rollback not mistaken for the player's change");
        Check(g.Pending().Count == 0, "guard cleared");

        Console.WriteLine("2) same change crashes again");
        ApplyOne("MotionBlur");
        var r2 = Play(Crash);
        Check(r2?.Outcome == GuardOutcome.RolledBack && r2.NewlyBlocked.Count == 1, "rolled back and blocked");
        Check(ts.Load(fake.Id).IsBlocked("MotionBlur=0"), "MotionBlur=0 blocked for this game");
        var a3 = ApplyOne("MotionBlur");
        Check(a3.Applied == 0 && Value("MotionBlur") == "1", $"blocked change is not written again ({a3.Message})");

        Console.WriteLine("3) game closes too quickly");
        ApplyOne("Bloom");
        var r3 = Play(Quick);
        Check(r3?.Outcome == GuardOutcome.RolledBack && Value("Bloom") == "1", $"short run rolled back ({r3?.Reason})");

        Console.WriteLine("4) clean launch");
        ApplyOne("Vignette");
        var r4 = Play(Clean);
        Check(r4?.Outcome == GuardOutcome.Confirmed, "confirmed");
        Check(Value("Vignette") == "0", "change kept");

        Console.WriteLine("5) restore by hand disarms");
        var a5 = ApplyOne("Bloom");
        g.Disarm(fake.Id);
        Check(g.Pending().Count == 0, "nothing pending");
    }
    finally
    {
        g.Dispose();
        Thread.Sleep(300);
        try { Directory.Delete(root, true); } catch { }
    }
    Console.WriteLine(fails == 0 ? "\nAll crash guard checks passed" : $"\n{fails} crash guard checks failed");
    return fails == 0 ? 0 : 1;
}

// ---------------- game updates ----------------

async Task<int> UpdatesCmd()
{
    var svc = new AppService(dataDir);
    await svc.ScanAsync(!flags.Contains("--offline"));
    svc.Updated += (u, r) =>
    {
        Console.WriteLine($"  {u.Game.Name}: updated ({u.Event.From} -> {u.Event.To})");
        foreach (var l in u.Event.Lost) Console.WriteLine($"     wiped: {l}");
        if (u.Event.NewSettings.Count > 0) Console.WriteLine($"     new settings: {string.Join(", ", u.Event.NewSettings)}");
        if (r is not null) Console.WriteLine($"     re-applied: {r.Message}");
    };
    int n = svc.CheckUpdates();
    Console.WriteLine(n == 0 ? "No game changed version since the last check." : $"{n} game(s) updated.");
    return 0;
}

int UpdateTest()
{
    var tag = "GTUpd" + Guid.NewGuid().ToString("N")[..6];
    var root = Path.Combine(Path.GetTempPath(), tag);
    var install = Path.Combine(root, "install");
    Directory.CreateDirectory(install);
    var exe = Path.Combine(install, tag + ".exe");
    File.WriteAllText(exe, "v1");
    var ini = Path.Combine(root, "GameUserSettings.ini");
    File.WriteAllText(ini, "[ScalabilityGroups]\nsg.ShadowQuality=3\n[Video]\nbMotionBlur=True\n");
    var fake = new GameRecord { Name = tag, Platform = "Other", LocalId = "local:" + tag.ToLowerInvariant(), InstallPath = install, ConfigFiles = [ini] };
    var ts = new GameStateStore(Path.Combine(root, "state"));
    var tb = new BackupManager(Path.Combine(root, "Backups"));
    int fails = 0;
    void Check(bool ok, string what) { Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) fails++; }
    try
    {
        Check(ts.CheckUpdate(fake) is null && ts.Load(fake.Id).Version is not null, "first look only remembers the version");
        var plan = new GamePlan { Game = fake };
        plan.Changes.Add(new SettingChange(ChangeTarget.IniPlain, ini, "Video", "bMotionBlur", null, "True", "False", "test", "MotionBlur"));
        Applier.Apply(plan, tb, false, ts);
        Check(ts.CheckUpdate(fake) is null, "no update while nothing changed");

        // the "update": new exe, settings file reset, and a new setting appears
        File.WriteAllText(exe, "v2 is bigger");
        File.WriteAllText(ini, "[ScalabilityGroups]\nsg.ShadowQuality=3\nsg.GlobalIlluminationQuality=2\n[Video]\nbMotionBlur=True\n");
        var u = ts.CheckUpdate(fake);
        Check(u is not null, "update noticed");
        Check(u?.Event.Lost.Any(l => l.StartsWith("bMotionBlur")) == true, "wiped value reported");
        Check(u?.Event.NewSettings.Contains("sg.GlobalIlluminationQuality") == true, "new setting reported");
        Check(ts.Refresh(fake.Id).Overrides.Count == 0, "wiped value not mistaken for the player's change");
        Check(ChangePlanner.Plan(fake, new UserProfile(), null, ts.Load(fake.Id)).Changes.Any(c => c.Key == "bMotionBlur"), "plan puts it back");
        Check(ts.CheckUpdate(fake) is null, "same version again: nothing");
    }
    finally { try { Directory.Delete(root, true); } catch { } }
    Console.WriteLine(fails == 0 ? "\nAll update checks passed" : $"\n{fails} update checks failed");
    return fails == 0 ? 0 : 1;
}

// ---------------- Windows check ----------------

int WinCheckCmd()
{
    var wc = new GameTuner.Core.Platform.WindowsChecker(dataDir);
    if (rest.Count >= 2 && rest[0] is "fix" or "undo")
    {
        Console.WriteLine(rest[0] == "fix" ? wc.Fix(rest[1]) : wc.Undo(rest[1]));
        return 0;
    }
    foreach (var c in wc.Run())
    {
        var mark = c.Status switch { GameTuner.Core.Platform.CheckStatus.Good => "OK  ", GameTuner.Core.Platform.CheckStatus.Issue => "FIX ", _ => "info" };
        Console.WriteLine($"  {mark} {c.Id,-10} {c.Title}: {c.Current} (recommended: {c.Recommended})" +
                          (c.CanFix ? "  [fix]" : "") + (c.CanUndo ? "  [undo]" : "") + (c.NeedsAdmin ? "  admin" : "") + (c.NeedsRestart ? "  restart" : ""));
    }
    return 0;
}

// ---------------- smart suggestions ----------------

async Task<int> SuggestCmd()
{
    var svc = new AppService(dataDir);
    if (flags.Contains("--rescan") || !svc.LoadLastScan()) await svc.ScanAsync(!flags.Contains("--offline"));
    var win = new GameTuner.Core.Platform.WindowsChecker(dataDir, () => svc.Last?.Hardware.Gpu.Name).Run();
    var list = GameTuner.Core.Analysis.SuggestionEngine.Build(svc, win);
    Console.WriteLine($"{list.Count} suggestion(s) from the scan of {svc.Last!.ScannedAt:yyyy-MM-dd HH:mm}\n");
    foreach (var s in list)
        Console.WriteLine($"[{s.Priority,3}] {s.Icon} {s.Title}\n      {s.Why}\n      -> {s.Action}{(s.Arg is null ? "" : " " + s.Arg)}   ({s.Id})\n");
    return 0;
}

// ---------------- quick modes ----------------

async Task<int> ModeCmd()
{
    var names = Enum.GetNames<PlayMode>();
    if (Opt("--default") is { } dm)
    {
        if (!Enum.TryParse<PlayMode>(dm, true, out var d)) { Console.WriteLine("Modes: " + string.Join(", ", names)); return 1; }
        profile.DefaultMode = d; profile.Save(profilePath);
        Console.WriteLine($"Default mode: {d}. Run 'apply --selected --yes' to apply it.");
        return 0;
    }
    if (rest.Count == 0)
    {
        Console.WriteLine($"Default mode: {profile.DefaultMode}. Battery mode while unplugged: {(profile.AutoBatteryMode ? "on" : "off")} (on battery now: {GameTuner.Core.Platform.Power.OnBattery})");
        foreach (var (id, m) in profile.GameModes) Console.WriteLine($"  {id}: {m}");
        return 0;
    }
    var want = rest[^1];
    var r = await RunScan(false);
    var g = Find(AllGames(r), string.Join(' ', rest.SkipLast(1)));
    if (g is null) return 1;
    if (want.Equals("default", StringComparison.OrdinalIgnoreCase)) profile.GameModes.Remove(g.Id);
    else if (Enum.TryParse<PlayMode>(want, true, out var m)) profile.GameModes[g.Id] = m;
    else { Console.WriteLine("Modes: " + string.Join(", ", names) + ", default"); return 1; }
    profile.Save(profilePath);
    Console.WriteLine($"{g.Name}: {profile.ModeOf(g.Id)}. Run 'apply \"{g.Name}\" --yes' to apply it.");
    return 0;
}

int ModeTest()
{
    var tag = "GTMode" + Guid.NewGuid().ToString("N")[..6];
    var root = Path.Combine(Path.GetTempPath(), tag);
    var install = Path.Combine(root, "install");
    Directory.CreateDirectory(install);
    File.WriteAllText(Path.Combine(install, tag + ".exe"), "x");
    var ini = Path.Combine(root, "GameUserSettings.ini");
    File.WriteAllText(ini, "[ScalabilityGroups]\nsg.ShadowQuality=2\nsg.TextureQuality=3\nsg.EffectsQuality=3\n" +
                           "[/Script/Engine.GameUserSettings]\nFrameRateLimit=0.000000\nbUseVSync=True\n");
    var fake = new GameRecord { Name = tag, Platform = "Other", LocalId = "local:" + tag.ToLowerInvariant(), InstallPath = install, ConfigFiles = [ini] };
    var svc = new AppService(Path.Combine(root, "data"));
    svc.Profile.AutoBatteryMode = false;
    svc.Profile.Rules.Clear();
    int fails = 0;
    void Check(bool ok, string what) { Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) fails++; }
    string V(string s, string k) => IniDocument.Load(ini).Get(s, k) ?? "(none)";
    const string Sg = "ScalabilityGroups", Gus = "/Script/Engine.GameUserSettings";
    try
    {
        Check(svc.Plan(fake).Plan.Changes.Count == 0, "balanced, no rules: nothing to change");

        svc.SetMode(fake, PlayMode.Competitive);
        var r1 = svc.Apply(fake);
        Check(V(Sg, "sg.ShadowQuality") == "1" && V(Sg, "sg.EffectsQuality") == "1", $"competitive: shadows/effects low ({r1.Message})");
        Check(V(Sg, "sg.TextureQuality") == "3", "competitive: textures kept");
        Check(V(Gus, "bUseVSync") == "False", "competitive: V-Sync off");

        svc.SetMode(fake, PlayMode.Cinematic);
        svc.Apply(fake);
        Check(V(Sg, "sg.ShadowQuality") == "3" && V(Sg, "sg.EffectsQuality") == "3", "cinematic: everything high");

        svc.SetMode(fake, PlayMode.Battery);
        svc.Apply(fake);
        Check(V(Gus, "FrameRateLimit") == "60.000000", "battery: frames capped at 60");
        Check(V(Sg, "sg.ShadowQuality") == "1" && V(Sg, "sg.TextureQuality") == "3", "battery: low settings, textures kept");

        svc.SetMode(fake, PlayMode.Competitive);
        svc.Apply(fake);
        Check(V(Gus, "FrameRateLimit") == "0.000000", "battery -> competitive: the 60 cap goes away (competitive does not decide it)");
        Check(V(Sg, "sg.ShadowQuality") == "1" && V(Gus, "bUseVSync") == "False", "battery -> competitive: competitive settings");

        svc.SetMode(fake, null); // back to the default (balanced)
        var back = svc.Apply(fake);
        Check(V(Sg, "sg.ShadowQuality") == "2" && V(Sg, "sg.EffectsQuality") == "3", $"balanced: quality back to the player's own ({back.Message})");
        Check(V(Gus, "FrameRateLimit") == "0.000000" && V(Gus, "bUseVSync") == "True", "balanced: frame cap and V-Sync back");
        Check(svc.States.Load(fake.Id).PreMode.Count == 0 && svc.Plan(fake).Plan.Changes.Count == 0, "nothing left to restore");

        // the player's own change in a mode is kept for that mode only
        svc.SetMode(fake, PlayMode.Competitive);
        svc.Apply(fake);
        File.WriteAllText(ini, File.ReadAllText(ini).Replace("sg.ShadowQuality=1", "sg.ShadowQuality=2"));
        var again = svc.Plan(fake).Plan;
        Check(!again.Changes.Any(c => c.Key == "sg.ShadowQuality"), "competitive: the player's shadows respected");
        svc.SetMode(fake, PlayMode.Cinematic);
        Check(svc.Plan(fake).Plan.Changes.Any(c => c.Key == "sg.ShadowQuality" && c.NewValue == "3"), "cinematic: that override does not carry over");
    }
    finally { svc.Guard.Dispose(); try { Directory.Delete(root, true); } catch { } }
    Console.WriteLine(fails == 0 ? "\nAll mode checks passed" : $"\n{fails} mode checks failed");
    return fails == 0 ? 0 : 1;
}

// ---------------- NVIDIA driver profiles ----------------

async Task<int> DriverCmd()
{
    var nv = new GameTuner.Core.Drivers.NvidiaProfiles(dataDir);
    var r = await RunScan(false);
    var g = Find(AllGames(r), string.Join(' ', rest));
    if (g is null) return 1;
    if (flags.Contains("--undo")) { Console.WriteLine(nv.Undo(g)); return 0; }
    var v = nv.Read(g);
    if (!v.Supported) { Console.WriteLine($"Not available: {v.Error}"); return 1; }
    bool change = Opt("--fps") is not null || Opt("--lowlat") is not null || Opt("--vsync") is not null || Opt("--dlss") is not null;
    if (change)
    {
        var c = v.Current with
        {
            FpsLimit = Opt("--fps") is { } f ? int.Parse(f) : v.Current.FpsLimit,
            LowLatency = Opt("--lowlat") is { } l ? l == "on" : v.Current.LowLatency,
            VSync = Opt("--vsync") is { } vs ? Enum.Parse<GameTuner.Core.Drivers.VSyncChoice>(vs, true) : v.Current.VSync,
            DlssLatest = Opt("--dlss") is { } d ? d == "on" : v.Current.DlssLatest,
        };
        Console.WriteLine(nv.Apply(g, c));
        v = nv.Read(g);
    }
    Console.WriteLine($"{g.Name}  exe: {string.Join(", ", v.Exes)}");
    Console.WriteLine($"  profile: {v.ProfileName ?? "(none, the global one applies)"}{(v.Predefined ? " (NVIDIA's own)" : "")}{(v.Managed ? ", changed by GameTuner" : "")}");
    Console.WriteLine($"  frame limit: {(v.Current.FpsLimit == 0 ? "off" : v.Current.FpsLimit)}, low latency: {v.Current.LowLatency}, V-Sync: {v.Current.VSync}, DLSS latest model: {v.Current.DlssLatest}");
    if (v.FromGlobal is { Count: > 0 } gl) Console.WriteLine($"  from your global NVIDIA settings: {string.Join(", ", gl)}");
    return 0;
}

int DriverTest()
{
    var tag = "gametunertest" + Guid.NewGuid().ToString("N")[..6];
    var root = Path.Combine(Path.GetTempPath(), tag);
    var install = Path.Combine(root, "install");
    Directory.CreateDirectory(install);
    File.WriteAllText(Path.Combine(install, tag + ".exe"), "x");
    var fake = new GameRecord { Name = tag, Platform = "Other", LocalId = "local:" + tag, InstallPath = install };
    var nv = new GameTuner.Core.Drivers.NvidiaProfiles(Path.Combine(root, "data"));
    int fails = 0;
    void Check(bool ok, string what) { Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) fails++; }
    try
    {
        var v0 = nv.Read(fake);
        if (!v0.Supported) { Console.WriteLine($"  SKIP  NVIDIA driver not available: {v0.Error}"); return 0; }
        Check(v0.ProfileName is null, "test exe has no profile yet");

        var msg = nv.Apply(fake, new(90, true, GameTuner.Core.Drivers.VSyncChoice.Off, true));
        Console.WriteLine("     " + msg);
        var v1 = nv.Read(fake);
        Check(v1.ProfileName == $"GameTuner - {tag}", "profile created for the exe");
        Check(v1.Current.FpsLimit == 90, "frame limit 90");
        Check(v1.Current.LowLatency, "low latency on");
        Check(v1.Current.VSync == GameTuner.Core.Drivers.VSyncChoice.Off, "V-Sync forced off");
        Check(v1.Current.DlssLatest, "DLSS latest model");
        Check(Directory.GetFiles(Path.Combine(root, "data", "Backups", "_nvidia"), "*.nip").Length > 0, "driver database backed up first");

        nv.Apply(fake, new(0, true, GameTuner.Core.Drivers.VSyncChoice.App, false));
        var v2 = nv.Read(fake);
        bool Global(string tag) => v2.FromGlobal?.Contains(tag) == true;
        Check(v2.Current.LowLatency && !Global("lowlat"), "partial change: low latency kept in the game's profile");
        Check((v2.Current.FpsLimit == 0 || Global("fps")) && (v2.Current.VSync == GameTuner.Core.Drivers.VSyncChoice.App || Global("vsync")),
              $"partial change: cleared ones went back to your global settings (global: {string.Join(", ", v2.FromGlobal ?? [])})");

        Console.WriteLine("     " + nv.Undo(fake));
        Check(nv.Read(fake).ProfileName is null, "undo removed the test profile");
    }
    catch (Exception ex) { Console.WriteLine($"  FAIL  {ex.Message}"); fails++; try { nv.Undo(fake); } catch { } }
    finally { try { Directory.Delete(root, true); } catch { } }
    Console.WriteLine(fails == 0 ? "\nAll driver checks passed" : $"\n{fails} driver checks failed");
    return fails == 0 ? 0 : 1;
}

// ---------------- graphics card, saves, history, AI ----------------

async Task<(GameTuner.Core.AppService Svc, GameRecord? Game)> SvcGame(string name)
{
    var svc = new GameTuner.Core.AppService(dataDir);
    if (!svc.LoadLastScan() || flags.Contains("--rescan")) await svc.ScanAsync(online: !flags.Contains("--offline"));
    return (svc, name.Length == 0 ? null : Find(svc.AllGames, name));
}

async Task<int> GpuCmd()
{
    var adapters = GameTuner.Core.Platform.GpuPreferences.Adapters();
    var strongest = GameTuner.Core.Platform.GpuPreferences.Strongest(adapters);
    Console.WriteLine("Graphics cards:");
    foreach (var a in adapters)
        Console.WriteLine($"  {a.Name}  {a.VramGb} GB  index {a.PerfIndex:0}  windows: {a.Preference switch { 1 => "power saving", 2 => "high performance", _ => "not selectable" }}{(a == strongest ? "  <- strongest" : "")}");
    var words2 = rest.ToList();
    var choiceWord = words2.Count > 1 && words2[^1].ToLowerInvariant() is "auto" or "power" or "high" or "windows" or "undo" ? words2[^1].ToLowerInvariant() : null;
    if (choiceWord is not null) words2.RemoveAt(words2.Count - 1);
    if (words2.Count == 0) return 0;
    var (svc, g) = await SvcGame(string.Join(' ', words2));
    if (g is null) return 1;
    if (choiceWord == "undo") Console.WriteLine(svc.UndoGpu(g));
    else if (choiceWord is not null)
    {
        var c = choiceWord switch { "power" => GameTuner.Core.Platform.GpuChoice.PowerSaving, "high" => GameTuner.Core.Platform.GpuChoice.HighPerformance,
                                    "windows" => GameTuner.Core.Platform.GpuChoice.Windows, _ => GameTuner.Core.Platform.GpuChoice.Auto };
        Console.WriteLine(svc.SetGpu(g, c));
    }
    var st = svc.Gpu.Status(g);
    Console.WriteLine($"{g.Name}: choice {st.State?.Choice.ToString() ?? "(not set by GameTuner)"}, Windows value: {(st.Mixed ? "mixed" : st.CurrentPreference?.ToString() ?? "none")}");
    foreach (var e in st.Exes) Console.WriteLine($"  {e}");
    return 0;
}

int GpuTest()
{
    var tag = "gametunertest" + Guid.NewGuid().ToString("N")[..6];
    var root = Path.Combine(Path.GetTempPath(), tag);
    var install = Path.Combine(root, "install");
    Directory.CreateDirectory(install);
    var exe = Path.Combine(install, tag + ".exe");
    File.WriteAllText(exe, "x");
    var fake = new GameRecord { Name = tag, Platform = "Other", LocalId = "local:" + tag, InstallPath = install };
    var gp = new GameTuner.Core.Platform.GpuPreferences(Path.Combine(root, "data"));
    int fails = 0;
    void Check(bool ok, string what) { Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) fails++; }
    string? Value() { using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(GameTuner.Core.Platform.GpuPreferences.RegKey); return k?.GetValue(exe) as string; }
    try
    {
        var cards = GameTuner.Core.Platform.GpuPreferences.Adapters();
        if (cards.Count(a => a.Preference > 0) < 2) { Console.WriteLine("  SKIP  only one selectable graphics card"); return 0; }
        Check(Value() is null, "fake exe has no setting yet");
        gp.Apply(fake, GameTuner.Core.Platform.GpuChoice.Auto);
        var strongest = GameTuner.Core.Platform.GpuPreferences.Strongest(cards)!;
        Check(Value() == $"GpuPreference={strongest.Preference};", $"auto puts it on the strongest card ({strongest.Name})");
        gp.Apply(fake, GameTuner.Core.Platform.GpuChoice.PowerSaving);
        Check(Value() == "GpuPreference=1;", "a picked card wins");
        Check(gp.EnsureAuto(fake) is null, "auto does not override the player's pick");
        gp.Undo(fake);
        Check(Value() is null, "undo removes the value it added");
        using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(GameTuner.Core.Platform.GpuPreferences.RegKey)) k.SetValue(exe, "AppStatus=0;");
        gp.Apply(fake, GameTuner.Core.Platform.GpuChoice.HighPerformance);
        Check(Value() == "AppStatus=0;GpuPreference=2;", "other Windows fields are kept");
        gp.Undo(fake);
        Check(Value() == "AppStatus=0;", "undo restores the exact old value");
    }
    finally
    {
        using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(GameTuner.Core.Platform.GpuPreferences.RegKey, writable: true)) k?.DeleteValue(exe, false);
        try { Directory.Delete(root, true); } catch { }
    }
    Console.WriteLine(fails == 0 ? "gputest: all passed" : $"gputest: {fails} failed");
    return fails == 0 ? 0 : 1;
}

async Task<int> SavesCmd()
{
    if (rest.FirstOrDefault()?.ToLowerInvariant() == "import")
    {
        var folder = string.Join(' ', rest.Skip(1));
        var (s3, _) = await SvcGame("");
        var r = s3.ImportLudusavi(folder);
        Console.WriteLine($"{r.Games} game(s), {r.Copies} copies imported, {r.AlreadyThere} already there, {r.RegistrySkipped} with registry saves (not imported)");
        if (r.AddedRedirect is { } red) Console.WriteLine($"Restore redirect added: {red.From} => {red.To}");
        foreach (var p in r.Problems) Console.WriteLine("  problem: " + p);
        return r.Problems.Count == 0 ? 0 : 1;
    }
    if (rest.FirstOrDefault()?.ToLowerInvariant() == "scan")
    {
        var (s2, _) = await SvcGame("");
        var sw = Stopwatch.StartNew();
        var all = s2.FindAllSaves();
        Console.WriteLine($"{all.Count(x => x.Location.Found)} games with saves found in {sw.Elapsed.TotalSeconds:0.0}s (of {all.Count} checked)");
        foreach (var x in all.Where(x => x.Location.Found).OrderByDescending(x => x.Location.Bytes))
            Console.WriteLine($"  {(x.Scanned ? "installed" : x.Custom ? "custom   " : "saves    ")}  {GameTuner.Core.AppService.SizeText(x.Location.Bytes),9}  {x.Location.Files.Count,5} files  {x.Name}");
        return 0;
    }
    var sub = rest.Count > 0 && rest[0].ToLowerInvariant() is "backup" or "restore" or "list" ? rest[0].ToLowerInvariant() : "list";
    var name = string.Join(' ', rest.Skip(sub == rest.FirstOrDefault()?.ToLowerInvariant() ? 1 : 0));
    var (svc, g) = await SvcGame(name);
    if (g is null) return 1;
    var loc = svc.LocateSaves(g);
    Console.WriteLine($"{g.Name}: {(loc.Found ? $"{loc.Files.Count} save file(s), {GameTuner.Core.AppService.SizeText(loc.Bytes)}" : "no save location known")}");
    foreach (var r in loc.Roots) Console.WriteLine($"  folder: {r}");
    foreach (var k in loc.RegistryKeys) Console.WriteLine($"  registry: HKCU\\{k}");
    if (sub == "backup")
    {
        var b = svc.BackupSaves(g);
        Console.WriteLine(b is null ? "Nothing to back up." : $"Backed up {b.Files.Count} file(s) as {b.Id}");
    }
    else if (sub == "restore")
    {
        var id = Opt("--to") ?? svc.Saves.List(g.Id).FirstOrDefault()?.Id;
        if (id is null) { Console.WriteLine("No copies yet."); return 1; }
        if (!flags.Contains("--yes")) { Console.WriteLine($"Would restore {id}. Add --yes to do it."); return 0; }
        var info = svc.RestoreSaves(g, id);
        Console.WriteLine($"Restored {info.Files.Count} file(s) from {info.Id}");
    }
    Console.WriteLine("Copies:");
    foreach (var b in svc.Saves.List(g.Id))
        Console.WriteLine($"  {b.Id}  {(b.Auto ? "auto" : "hand")}  {b.Files.Count} file(s) {GameTuner.Core.AppService.SizeText(b.TotalBytes)}  {b.Reason}");
    return 0;
}

async Task<int> HistoryCmd()
{
    var (svc, g) = await SvcGame(string.Join(' ', rest));
    if (g is null) return 1;
    var list = svc.History.List(g.Id);
    if (list.Count == 0) Console.WriteLine("No history yet.");
    foreach (var e in list)
    {
        Console.WriteLine($"{e.At:yyyy-MM-dd HH:mm}  [{GameTuner.Core.Safety.HistoryStore.ActorText(e.Actor)}] {GameTuner.Core.Safety.HistoryStore.KindText(e.Kind)}: {e.Title}{(e.BackupId is null ? "" : $"  (restore point {e.BackupId})")}");
        foreach (var d in e.Details) Console.WriteLine($"      {d}");
    }
    return 0;
}

async Task<int> AiCmd()
{
    var sub = rest.FirstOrDefault()?.ToLowerInvariant() ?? "";
    var name = string.Join(' ', rest.Skip(1));
    var ai = new GameTuner.Core.Ai.AiMapper(dataDir);
    switch (sub)
    {
        case "key":
            if (name.Length == 0) { Console.WriteLine(ai.HasKey ? "A key is saved (or ANTHROPIC_API_KEY is set)." : "No key."); return 0; }
            if (name == "forget") { ai.ForgetKey(); Console.WriteLine("Key removed."); return 0; }
            ai.SaveKey(name); Console.WriteLine("Key saved, encrypted for this Windows user."); return 0;
        case "preview":
        case "map":
        case "approve":
        case "reject":
        case "show":
        case "forget":
            break;
        default:
            Console.WriteLine("ai key [<sk-ant-...>|forget] | ai preview|map|show|approve|reject|forget <game>");
            return 1;
    }
    var (svc, g) = await SvcGame(name);
    if (g is null) return 1;
    if (sub == "preview") { Console.WriteLine(GameTuner.Core.Ai.AiMapper.Preview(g, GameTuner.Core.Ai.AiMapper.UnknownLines(g))); return 0; }
    if (sub == "forget") { svc.Ai.Forget(g.Id); Console.WriteLine("Mapping removed."); return 0; }
    if (sub == "map") await svc.MapWithAiAsync(g);
    if (sub is "approve" or "reject") svc.ApproveAi(g, sub == "approve");
    var m = svc.Ai.Get(g.Id);
    if (m is null) { Console.WriteLine("No mapping for this game yet."); return 0; }
    Console.WriteLine($"{g.Name}: {m.Items.Count} link(s) from {m.Model}, {m.Created:yyyy-MM-dd HH:mm}");
    foreach (var i in m.Items)
        Console.WriteLine($"  {(i.Approved ? "[approved]" : "[pending] ")} {Path.GetFileName(i.File)} [{i.Section}] {i.Key} = {i.Current} -> {i.Feature} (on {i.OnValue} / off {i.OffValue}, {i.Confidence})  {i.Note}");
    return 0;
}

int Help()
{
    Console.WriteLine("""
GameTuner commands
  scan [--out DIR] [--open] [--offline]   read-only scan + HTML report
  games                                   list games, tiers, and which are selected
  select add|remove|exclude <game>        choose which games GameTuner manages
  select mode all|selected                manage all games, or only the selected ones
  select list
  rules [set <Feature> off|on|clear]      show / change your rules
  plan [<game>|--selected]                show what would change (writes nothing)
  apply [<game>|--selected] --yes         back up, then apply
        add --lock for games that rewrite Engine.ini on launch (makes it read-only)
  backups [<game>]                        list backups
  restore <game> [--to ID|original] --yes put a backup back
  fps [<game>] [--unlock --yes]           find frame caps / lift one (risky games need --i-understand-the-risk)
  overrides <game> [--clear]              settings you changed in-game (GameTuner leaves them alone)
  discover <game> [--forget]              find a game's settings by watching what it writes while you play
  discovertest                            self-test for discover (fake game, cleans up after itself)
  guard [unblock <game>]                  games waiting for their first launch after an apply, and blocked changes
  guardtest                               self-test for the crash guard (fake game, cleans up after itself)
  updates                                 check every game for a new version (re-applies wiped settings if enabled)
  updatetest                              self-test for update detection (fake game)
  wincheck [fix|undo <id>]                Windows settings that affect games, and fixing/undoing them
  mode [<game> balanced|competitive|cinematic|battery|default] | mode --default <m>   quick modes
  modetest                                self-test for quick modes (fake game)
  driver <game> [--fps N] [--lowlat on|off] [--vsync app|off|on] [--dlss on|off] [--undo]   NVIDIA driver profile
  drivertest                              self-test for NVIDIA driver profiles (temporary test profile, removed after)
  gpu [<game> [auto|power|high|windows|undo]]   graphics cards, and which one a game runs on
  gputest                                 self-test for the graphics card choice (fake game, cleans up after itself)
  saves scan                              every game with saves on this PC (whole Ludusavi list)
  saves import <folder>                   import a Ludusavi backup folder (e.g. from another PC)
  saves [backup|restore|list] <game> [--to ID] [--yes]   save-game copies
  history <game>                          what changed in the game, when, and by whom
  ai key [<sk-ant-...>|forget]            Anthropic API key for the AI mapping (stored encrypted)
  ai preview|map|show|approve|reject|forget <game>   AI links for settings GameTuner doesn't know
""");
    return 0;
}
