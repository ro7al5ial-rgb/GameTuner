using System.Text;
using GameTuner.Core.Ai;
using GameTuner.Core.FpsFixes;
using GameTuner.Core.Platform;
using GameTuner.Core.Games;
using GameTuner.Core.Profile;
using GameTuner.Core.Reporting;
using GameTuner.Core.Safety;
using GameTuner.Core.Scanning;
using GameTuner.Core.Settings;
using GameTuner.Core.Writing;

namespace GameTuner.Core;

/// <summary>Everything the UI (and CLI) needs, in one place: scan, plan, apply, restore, profile.</summary>
public sealed class AppService
{
    public string DataDir { get; }
    public string ProfilePath { get; }
    public UserProfile Profile { get; private set; }
    public BackupManager Backups { get; }
    public GameStateStore States { get; }
    public CrashGuard Guard { get; }
    /// <summary>Known fixes for frame caps built into the game itself (bundled list + PCGamingWiki + GitHub on demand).</summary>
    public FpsFixService FpsFixes { get; }
    public ScanResult? Last { get; private set; }
    /// <summary>Which graphics card each game runs on.</summary>
    public GpuPreferences Gpu { get; }
    /// <summary>Options of the save backup tab (folder, ZIP, schedule, custom games...).</summary>
    public SaveSettings SaveSettings { get; private set; }
    public string DefaultSaveRoot => Path.Combine(DataDir, "SaveBackups");
    /// <summary>Copies of save games, in the folder and format the player chose.</summary>
    public SaveBackups Saves => new(SaveSettings.Root ?? DefaultSaveRoot, SaveSettings.Keep, SaveSettings.Zip);
    /// <summary>What changed in each game, when, and by whom.</summary>
    public HistoryStore History { get; }
    /// <summary>Links between unknown setting lines and the dictionary, proposed by Claude and approved by the player.</summary>
    public AiMapper Ai { get; }

    public AppService(string? dataDir = null)
    {
        DataDir = dataDir ?? Path.Combine(ConfigLocator.LocalAppData, "GameTuner");
        ProfilePath = UserProfile.DefaultPath(DataDir);
        Profile = UserProfile.Load(ProfilePath);
        Backups = new BackupManager(Path.Combine(DataDir, "Backups"), Profile.KeepBackups);
        States = new GameStateStore(Path.Combine(DataDir, "state"));
        Guard = new CrashGuard(DataDir, Backups, States);
        FpsFixes = new FpsFixService(DataDir);
        Gpu = new GpuPreferences(DataDir);
        SaveSettings = SaveSettings.Load(DataDir);
        History = new HistoryStore(Path.Combine(DataDir, "history"));
        Ai = new AiMapper(DataDir);
        Guard.Finished += r =>
        {
            if (r.Outcome == GuardOutcome.RolledBack)
                History.Add(r.Entry.GameId, HistoryKind.GuardReverted, HistoryActor.App,
                            L.T("تعطّلت اللعبة بعد التعديل، فأرجع الحارس الإعدادات", "The game broke after the change, so the guard put the settings back"),
                            r.Entry.Changes.Select(c => c.Detail).Prepend(r.Reason));
        };
    }

    public IEnumerable<GameRecord> AllGames => Last is null ? [] : Last.Games.Concat(Last.OtherGames);

    public async Task<ScanResult> ScanAsync(bool online = true, Action<string>? log = null)
    {
        Last = await Task.Run(() => new Scanner(new ScanOptions { Online = online, Log = log, DataDir = DataDir }).RunAsync());
        SaveLastScan(Last);
        return Last;
    }

    // ===================== last scan on disk =====================

    private string LastScanPath => Path.Combine(DataDir, "last_scan.json");

    private static readonly System.Text.Json.JsonSerializerOptions ScanJson = new()
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }, IncludeFields = true,
        // GameSettingsSnapshot's toggles/levels are get-only collections: fill them instead of skipping them
        PreferredObjectCreationHandling = System.Text.Json.Serialization.JsonObjectCreationHandling.Populate,
    };

    private void SaveLastScan(ScanResult r)
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            var tmp = LastScanPath + ".tmp";
            File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(r, ScanJson));
            File.Move(tmp, LastScanPath, overwrite: true);
        }
        catch { /* only a speed-up for the next start */ }
    }

    /// <summary>Loads the previous scan's results without scanning (for "don't scan on open"). False when there is none or it can't be read.</summary>
    public bool LoadLastScan()
    {
        try
        {
            if (!File.Exists(LastScanPath)) return false;
            var r = System.Text.Json.JsonSerializer.Deserialize<ScanResult>(File.ReadAllText(LastScanPath), ScanJson);
            if (r is null) return false;
            Last = r;
            return true;
        }
        catch { return false; }
    }

    public void SaveProfile() => Profile.Save(ProfilePath);

    // ===================== hand-added games =====================

    public ManualGameStore ManualGames => ManualGameStore.InDataDir(DataDir);

    /// <summary>The game an exe belongs to, before adding it (name suggestion, and whether the scan already has it).</summary>
    public (InstalledGame Game, GameRecord? Existing) PreviewManualGame(string exe)
    {
        var ig = InstallIndex.FromExe(exe);
        var root = Path.GetFullPath(ig.Root).TrimEnd('\\');
        var existing = Last?.Games.FirstOrDefault(g => g.InstallPath is { } p &&
            Path.GetFullPath(p).TrimEnd('\\').Equals(root, StringComparison.OrdinalIgnoreCase));
        return (ig, existing);
    }

    /// <summary>Saves the game to the hand-added list. A rescan makes it show up.</summary>
    public void AddManualGame(string exe, string name) => ManualGames.Add(new ManualGame(name.Trim(), Path.GetFullPath(exe)));

    public bool RemoveManualGame(GameRecord g) => g.InstallPath is { } p && ManualGames.Remove(p);

    /// <summary>What would change for this game right now. Also starts watching in-game changes for managed games.</summary>
    public (GamePlan Plan, GameState State) Plan(GameRecord g)
    {
        HandleUpdate(g); // first: an update's wiped values must not look like the player's changes
        var st = RefreshState(g);
        if (st.Baseline.Count == 0 && Profile.IsSelected(g.Id))
        {
            States.CaptureBaseline(g.Id, g.ConfigFiles);
            st = States.Load(g.Id);
        }
        return (ChangePlanner.Plan(g, Profile, Last?.Profile, st, ModeFor(g), Ai.Approved(g.Id)), st);
    }

    /// <summary>Refreshes the game's state and writes the player's new in-game changes to its history.</summary>
    private GameState RefreshState(GameRecord g)
    {
        int before = States.Load(g.Id).Overrides.Count;
        var st = States.Refresh(g.Id);
        foreach (var o in st.Overrides.Skip(before))
            History.Add(g.Id, HistoryKind.PlayerChanged, HistoryActor.Player,
                        L.T("غيّرت إعداداً داخل اللعبة، وسيحترمه البرنامج", "You changed a setting in-game; the app will respect it"), [o.Detail]);
        return st;
    }

    public ApplyResult Apply(GameRecord g, bool? lockEngineIni = null)
    {
        if (lockEngineIni is bool l)
        {
            Profile.LockEngineIni.RemoveAll(x => x == g.Id);
            if (l) Profile.LockEngineIni.Add(g.Id);
            SaveProfile();
        }
        var (plan, _) = Plan(g);
        var mode = ModeFor(g);
        bool lockIt = Profile.LockEngineIni.Contains(g.Id) &&
                      plan.Changes.Any(c => c.EngineLevel && c.Target != ChangeTarget.IniRemove);
        if (mode != PlayMode.Balanced && plan.CanApply) States.CapturePreMode(g.Id, plan.Changes);
        string? saveId = null;
        if (plan.CanApply && plan.Changes.Count > 0 && Profile.AutoSaveBackup && !GameProcess.IsRunning(g))
            saveId = TryBackupSaves(g, L.T("تلقائياً قبل تعديل الإعدادات", "Automatically, before changing settings"));
        var res = Applier.Apply(plan, Backups, lockIt, States, Guard);
        if (res.Success && plan.CanApply)
        {
            States.SetLastMode(g.Id, mode.ToString());
            States.PrunePreMode(g.Id);
        }
        if (res.Success && res.Applied > 0)
            History.Add(g.Id, HistoryKind.Applied, HistoryActor.App, res.Message,
                        plan.Changes.Where(c => !res.Failed.Contains(Applier.Describe(c))).Select(c => $"{Path.GetFileName(c.File)}  {Applier.Describe(c)}  ({c.Reason})"),
                        res.BackupId, saveId);
        if (res.Success && Profile.AutoGpu && plan.CanApply) TryAutoGpu(g);
        return res;
    }

    // ===================== graphics card =====================

    private void TryAutoGpu(GameRecord g)
    {
        try
        {
            if (Gpu.EnsureAuto(g) is { } msg)
                History.Add(g.Id, HistoryKind.GpuChanged, HistoryActor.App, msg, [L.T("تلقائياً: أقوى كرت في الجهاز", "Automatic: the strongest card in this PC")]);
        }
        catch (Exception ex) { ErrorLog.Write(ex, "Auto GPU for " + g.Name); }
    }

    public string SetGpu(GameRecord g, GpuChoice choice)
    {
        var msg = Gpu.Apply(g, choice);
        History.Add(g.Id, HistoryKind.GpuChanged, HistoryActor.Player, msg, [GpuChoiceText(choice)]);
        return msg;
    }

    public string UndoGpu(GameRecord g)
    {
        var msg = Gpu.Undo(g);
        History.Add(g.Id, HistoryKind.GpuChanged, HistoryActor.Player, msg);
        return msg;
    }

    public static string GpuChoiceText(GpuChoice c) => c switch
    {
        GpuChoice.Auto => L.T("تلقائي (أقوى كرت)", "Automatic (strongest card)"),
        GpuChoice.PowerSaving => L.T("الكرت الموفّر للطاقة", "Power-saving card"),
        GpuChoice.HighPerformance => L.T("الكرت عالي الأداء", "High-performance card"),
        _ => L.T("حسب Windows", "Let Windows decide"),
    };

    // ===================== save games =====================

    private LudusaviManifest? _manifest;

    /// <summary>The save locations list (from the cache; the scan refreshes it).</summary>
    public LudusaviManifest Manifest => _manifest ??= LudusaviManifest.LoadAsync(DataDir, online: false).GetAwaiter().GetResult();

    public SaveLocation LocateSaves(GameRecord g) => SaveBackups.Locate(g, Manifest, SaveSettings);

    public void SaveSaveSettings() => SaveSettings.Save(DataDir);

    public bool IsSaveIgnored(string gameId) => SaveSettings.Ignored.Contains(gameId);

    /// <summary>Every game with saves on this PC (scanned, the whole Ludusavi list, custom games). Slow: run it in the background.</summary>
    public List<SaveGameEntry> FindAllSaves(Action<int, int>? progress = null, CancellationToken ct = default)
    {
        var list = SaveCenter.FindAll(Manifest, AllGames, SaveSettings, progress, ct);
        SaveCenter.SaveIndex(DataDir, list);
        return list;
    }

    /// <summary>Copies every listed game that has saves and isn't ignored. Unchanged saves are skipped.</summary>
    public List<(SaveGameEntry Game, SaveBackupInfo? Copy, string? Error)> BackupAllSaves(IEnumerable<SaveGameEntry> games, string reason,
                                                                                         Action<int, int, string>? progress = null)
    {
        var list = games.Where(x => x.Location.Found && !IsSaveIgnored(x.Id)).ToList();
        var result = new List<(SaveGameEntry, SaveBackupInfo?, string?)>();
        for (int i = 0; i < list.Count; i++)
        {
            var x = list[i];
            progress?.Invoke(i, list.Count, x.Name);
            try
            {
                x.Location = SaveBackups.Locate(x.Game, Manifest, SaveSettings) is { Found: true } fresh ? fresh : x.Location;
                result.Add((x, BackupSavesAt(x.Game, x.Location, reason, auto: true), null));
            }
            catch (Exception ex) { ErrorLog.Write(ex, "Save backup of " + x.Name); result.Add((x, null, ex.Message)); }
        }
        progress?.Invoke(list.Count, list.Count, "");
        return result;
    }

    /// <summary>Copies one game's saves from a known location (custom or uninstalled games have no game page).</summary>
    public SaveBackupInfo? BackupSavesAt(GameRecord g, SaveLocation loc, string reason, bool auto)
    {
        var info = Saves.Create(g, loc, reason, auto, skipIfUnchanged: auto);
        if (info is not null)
            History.Add(g.Id, HistoryKind.SavesBackedUp, auto ? HistoryActor.App : HistoryActor.Player, info.Reason,
                        [L.T($"{info.Files.Count} ملف، {SizeText(info.TotalBytes)}", $"{info.Files.Count} file(s), {SizeText(info.TotalBytes)}")], saveBackupId: info.Id);
        return info;
    }

    /// <summary>Restores a copy: to where the saves were (with the redirects), or into another folder.</summary>
    public SaveBackupInfo RestoreSavesAt(GameRecord g, SaveLocation current, string backupId, string? intoFolder = null)
    {
        if (g.Installed && GameProcess.IsRunning(g)) throw new InvalidOperationException(L.T("اللعبة قيد التشغيل، يُرجى إغلاقها أولاً", "The game is running; please close it first"));
        var info = Saves.Restore(g, backupId, current, SaveSettings.Redirects, intoFolder);
        History.Add(g.Id, HistoryKind.SavesRestored, HistoryActor.Player,
                    intoFolder is null ? L.T($"رجع الحفظ إلى نسخة {info.Created:yyyy-MM-dd HH:mm}", $"Saves restored to the {info.Created:yyyy-MM-dd HH:mm} copy")
                                       : L.T($"استُخرجت نسخة {info.Created:yyyy-MM-dd HH:mm} إلى {intoFolder}", $"The {info.Created:yyyy-MM-dd HH:mm} copy was extracted to {intoFolder}"),
                    [info.Reason]);
        return info;
    }

    public sealed record LudusaviImportResult(int Games, int Copies, int AlreadyThere, int RegistrySkipped, List<string> Problems, SaveRedirect? AddedRedirect);

    /// <summary>
    /// Imports a Ludusavi backup folder (e.g. from another PC): every full and differential backup of every game becomes
    /// a copy in the list, matched to the game here. Files are checked against Ludusavi's SHA-1. Registry saves are not
    /// imported. When the saves came from another Windows user name, a restore redirect to this user is added.
    /// The Ludusavi folder is only read.
    /// </summary>
    public LudusaviImportResult ImportLudusavi(string folder, Action<int, int, string>? progress = null)
    {
        var problems = new List<string>();
        var games = LudusaviImport.Read(folder, problems);
        if (games.Count == 0 && problems.Count == 0)
            throw new InvalidOperationException(L.T("لم يتم العثور على نسخ Ludusavi في هذا المجلد (ابحث عن المجلد اللي فيه مجلد لكل لعبة وداخله mapping.yaml)",
                                                    "No Ludusavi backups in this folder (pick the folder that holds one folder per game, each with a mapping.yaml)"));

        // the same id the game has here, so the copies sit with the game's own copies
        var byEntry = new Dictionary<Settings.LudusaviEntry, GameRecord>(ReferenceEqualityComparer.Instance);
        foreach (var g in AllGames.Where(g => g.Installed))
            if (Manifest.Find(g.Steam?.AppId, g.Name, g.Steam?.InstallPath ?? g.InstallPath) is { } e) byEntry.TryAdd(e, g);
        string IdFor(LudusaviGame lg)
        {
            if (Manifest.Find(null, lg.Name, null) is { } e && byEntry.TryGetValue(e, out var g)) return g.Id;
            if (SaveSettings.Custom.FirstOrDefault(c => c.Name.Equals(lg.Name, StringComparison.OrdinalIgnoreCase)) is { } c) return c.Id;
            return "saves:" + ConfigLocator.Norm(lg.Name);
        }

        int copies = 0, already = 0, regSkipped = 0, done = 0, total = games.Sum(g => g.Points.Count);
        var store = Saves;
        foreach (var lg in games)
        {
            var id = IdFor(lg);
            using var reader = new LudusaviImport.Reader(lg);
            foreach (var p in lg.Points)
            {
                progress?.Invoke(done++, total, lg.Name);
                if (p.HasRegistry) regSkipped++;
                if (p.Files.Count == 0) continue;
                try
                {
                    var reason = L.T($"مستوردة من Ludusavi ({(p.Differential ? "تفاضلية" : "كاملة")})", $"Imported from Ludusavi ({(p.Differential ? "differential" : "full")})") +
                                 (string.IsNullOrWhiteSpace(p.Comment) ? "" : " · " + p.Comment);
                    var info = store.Import(id, lg.Name, p.When.ToLocalTime(), reason,
                        p.Files.Select(f => (f.Key.Replace('/', '\\'), (Func<Stream>)(() => reader.Open(f.Key, f.Value.Container)), (string?)f.Value.Sha1)));
                    if (info is null) already++;
                    else
                    {
                        copies++;
                        History.Add(id, HistoryKind.SavesBackedUp, HistoryActor.Player, reason,
                                    [L.T($"{info.Files.Count} ملف، {SizeText(info.TotalBytes)}", $"{info.Files.Count} file(s), {SizeText(info.TotalBytes)}")], saveBackupId: info.Id);
                    }
                }
                catch (Exception ex) { problems.Add($"{lg.Name} ({p.Name}): {ex.Message}"); }
            }
        }
        progress?.Invoke(total, total, "");

        SaveRedirect? added = null;
        if (LudusaviImport.OtherUserFolder(games) is { } oldUser &&
            !SaveSettings.Redirects.Any(r => r.From.TrimEnd('\\').Equals(oldUser, StringComparison.OrdinalIgnoreCase)))
        {
            added = new SaveRedirect { From = oldUser, To = ConfigLocator.UserProfile };
            SaveSettings.Redirects.Add(added);
            SaveSaveSettings();
        }
        return new(games.Count, copies, already, regSkipped, problems, added);
    }

    /// <summary>Changes where copies are kept; moves the existing copies there first when asked.</summary>
    public int SetSaveRoot(string? root, bool moveExisting)
    {
        var from = SaveSettings.Root ?? DefaultSaveRoot;
        var to = string.IsNullOrWhiteSpace(root) ? DefaultSaveRoot : Path.GetFullPath(root);
        int moved = moveExisting ? SaveBackups.MoveAll(from, to) : 0;
        SaveSettings.Root = to.Equals(DefaultSaveRoot, StringComparison.OrdinalIgnoreCase) ? null : to;
        SaveSaveSettings();
        return moved;
    }

    /// <summary>Copies the game's saves now. Null when there was nothing (new) to copy.</summary>
    public SaveBackupInfo? BackupSaves(GameRecord g, string? reason = null, bool auto = false)
    {
        if (auto && IsSaveIgnored(g.Id)) return null;
        return BackupSavesAt(g, LocateSaves(g), reason ?? L.T("نسخة يدوية", "Made by hand"), auto);
    }

    private string? TryBackupSaves(GameRecord g, string reason)
    {
        try { return BackupSaves(g, reason, auto: true)?.Id ?? Saves.List(g.Id).FirstOrDefault()?.Id; }
        catch (Exception ex) { ErrorLog.Write(ex, "Automatic save backup for " + g.Name); return null; }
    }

    public SaveBackupInfo RestoreSaves(GameRecord g, string backupId)
    {
        if (GameProcess.IsRunning(g)) throw new InvalidOperationException(L.T("اللعبة قيد التشغيل، يُرجى إغلاقها أولاً", "The game is running; please close it first"));
        return RestoreSavesAt(g, LocateSaves(g), backupId);
    }

    public static string SizeText(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024 / 1024:0.0} GB",
        >= 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.0} MB",
        _ => $"{Math.Max(1, bytes / 1024)} KB",
    };

    // ===================== AI mapping =====================

    public async Task<AiMapping> MapWithAiAsync(GameRecord g, CancellationToken ct = default)
    {
        var m = await Ai.MapAsync(g, ct);
        History.Add(g.Id, HistoryKind.AiMapping, HistoryActor.App,
                    L.T($"اقترح الذكاء الاصطناعي {m.Items.Count} ربط، بانتظار موافقتك", $"The AI proposed {m.Items.Count} link(s), waiting for your approval"),
                    m.Items.Select(i => $"{i.Key} → {i.Feature} ({i.OnValue}/{i.OffValue})"));
        return m;
    }

    public void ApproveAi(GameRecord g, bool approved, IEnumerable<int>? indexes = null)
    {
        Ai.SetApproved(g.Id, approved, indexes);
        var m = Ai.Get(g.Id)!;
        History.Add(g.Id, HistoryKind.AiMapping, HistoryActor.Player,
                    approved ? L.T("وافقت على ربط الذكاء الاصطناعي", "You approved the AI links") : L.T("ألغيت الموافقة على ربط الذكاء الاصطناعي", "You withdrew approval of the AI links"),
                    m.Items.Where(i => i.Approved == approved).Select(i => $"{i.Key} → {i.Feature}"));
    }

    // ===================== play modes =====================

    /// <summary>The mode in effect for a game: battery while unplugged (if enabled), else its own or the default.</summary>
    public PlayMode ModeFor(GameRecord g) =>
        Profile.AutoBatteryMode && Platform.Power.OnBattery ? PlayMode.Battery : Profile.ModeOf(g.Id);

    public void SetMode(GameRecord g, PlayMode? mode)
    {
        if (mode is PlayMode m) Profile.GameModes[g.Id] = m; else Profile.GameModes.Remove(g.Id);
        SaveProfile();
    }

    /// <summary>Re-applies every managed game (after a mode or power change). Running games are returned to retry later.</summary>
    public (List<ApplyResult> Done, List<GameRecord> Running) ApplyManaged()
    {
        var done = new List<ApplyResult>();
        var running = new List<GameRecord>();
        foreach (var g in Last?.Games.Where(g => g.Installed && !g.Excluded && Profile.IsSelected(g.Id)) ?? [])
        {
            if (GameProcess.IsRunning(g)) { running.Add(g); continue; }
            done.Add(Apply(g));
        }
        return (done, running);
    }

    // ===================== game updates =====================

    /// <summary>A game was updated. The result is the automatic re-apply, if one was done.</summary>
    public event Action<UpdateCheck, ApplyResult?>? Updated;

    /// <summary>Looks at every installed game for a new version (after a scan, and every so often from the tray).</summary>
    public int CheckUpdates()
    {
        int n = 0;
        foreach (var g in Last?.Games.Where(g => g.Installed && !g.Excluded).ToList() ?? [])
            if (HandleUpdate(g)) n++;
        return n;
    }

    private bool HandleUpdate(GameRecord g)
    {
        var u = States.CheckUpdate(g);
        if (u is null) return false;
        History.Add(g.Id, HistoryKind.GameUpdated, HistoryActor.Game,
                    u.Event.Lost.Count > 0 ? L.T($"تحدّثت اللعبة وحذفت {u.Event.Lost.Count} من إعداداتك", $"The game updated and wiped {u.Event.Lost.Count} of your settings")
                                           : L.T("تحدّثت اللعبة", "The game was updated"),
                    u.Event.Lost.Select(x => L.T("حُذف: ", "wiped: ") + x).Concat(u.Event.NewSettings.Select(x => L.T("جديد: ", "new: ") + x)));
        if (Profile.AutoSaveBackup && !GameProcess.IsRunning(g)) TryBackupSaves(g, L.T("تلقائياً بعد تحديث اللعبة", "Automatically, after a game update"));
        ApplyResult? r = null;
        if (Profile.ReapplyAfterUpdate && Profile.IsSelected(g.Id) && u.Event.Lost.Count > 0 && !GameProcess.IsRunning(g))
            r = Apply(g);
        Updated?.Invoke(u, r);
        return true;
    }

    public FpsAnalysis AnalyzeFps(GameRecord g) => FpsUnlocker.Analyze(g, Last!.Hardware);

    /// <summary>Lifts the frame cap (the UI asks for confirmation first). Same backup → write → verify path as everything else.</summary>
    public ApplyResult UnlockFps(GameRecord g, int? target = null, bool vsyncOff = false)
    {
        RefreshState(g);
        var plan = FpsUnlocker.BuildPlan(AnalyzeFps(g), target, vsyncOff);
        if (plan.CanApply && plan.Changes.Count == 0)
            return new ApplyResult(g, true, L.T("لا توجد تغييرات (القيمة مطابقة)", "Nothing to change (same value)"), null, 0, []);
        var res = Applier.Apply(plan, Backups, lockEngineIni: false, States, Guard);
        if (res.Success && res.Applied > 0)
            History.Add(g.Id, HistoryKind.FpsUnlocked, HistoryActor.App, res.Message, plan.Changes.Select(c => $"{Path.GetFileName(c.File)}  {Applier.Describe(c)}"), res.BackupId);
        if (res.Success && res.Applied > 0)
        {
            States.RemoveOverride(g.Id, FpsUnlocker.SettingId); // the player asked for it explicitly
            if (vsyncOff) States.RemoveOverride(g.Id, nameof(Settings.Feature.VSync));
        }
        return res;
    }

    public BackupInfo Restore(GameRecord g, string backupId)
    {
        if (GameProcess.IsRunning(g)) throw new InvalidOperationException(L.T("اللعبة قيد التشغيل، يُرجى إغلاقها أولاً", "The game is running; please close it first"));
        var info = Backups.Restore(g.Id, backupId);
        States.ClearApplied(g.Id);
        Guard.Disarm(g.Id);
        History.Add(g.Id, HistoryKind.Restored, HistoryActor.Player,
                    info.IsOriginal ? L.T("رجعت الإعدادات الأصلية", "Back to the original settings")
                                    : L.T($"رجعت الإعدادات إلى نسخة {info.Created:yyyy-MM-dd HH:mm}", $"Settings restored to the {info.Created:yyyy-MM-dd HH:mm} backup"),
                    [info.Reason]);
        return info;
    }

    public string WriteReport()
    {
        if (Last is null) throw new InvalidOperationException("No scan yet");
        var dir = Path.Combine(DataDir, "reports");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "report.html");
        File.WriteAllText(path, HtmlReport.Render(Last), Encoding.UTF8);
        return path;
    }
}
