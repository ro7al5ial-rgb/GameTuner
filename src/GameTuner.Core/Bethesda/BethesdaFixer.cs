using System.Diagnostics;
using System.Text;
using System.Text.Json;
using GameTuner.Core.Safety;
using GameTuner.Core.Settings;
using GameTuner.Core.Games;
using GameTuner.Core.Platform;
using GameTuner.Core.Writing;

namespace GameTuner.Core.Bethesda;

public enum IniKind { Main, Prefs }

/// <summary>One INI line we set. An empty value is allowed (e.g. <c>sIntroSequence=</c>).</summary>
public sealed record IniEdit(IniKind File, string Section, string Key, string Value);

/// <summary>A known fix for Bethesda (Creation / Gamebryo engine) games.</summary>
public sealed record BethFix(string Id, string Title, string Why, IniEdit[] Edits, bool Launcher = false);

public sealed record BethGameDef(
    string Id, string Name, string ShortcutName, string Exe, string[] InstallFolders, string[] MyGamesFolders,
    string MainIni, string PrefsIni, string? Loader, BethFix[] Fixes);

/// <summary>A Bethesda game found on this PC.</summary>
public sealed class BethGame
{
    public required BethGameDef Def { get; init; }
    public required string ExePath { get; init; }
    public string GameDir => Path.GetDirectoryName(ExePath)!;
    public string? IniDir { get; init; }
    public string? MainIniPath => IniDir is null ? null : Path.Combine(IniDir, Def.MainIni);
    public string? PrefsIniPath => IniDir is null ? null : Path.Combine(IniDir, Def.PrefsIni);
    public string? LoaderPath => Def.Loader is { } l && File.Exists(Path.Combine(GameDir, l)) ? Path.Combine(GameDir, l) : null;
    public bool HasSettings => PrefsIniPath is { } p && File.Exists(p);
    public string BackupId => "bethesda-" + Def.Id;
    public string ProcessName => Path.GetFileNameWithoutExtension(Def.Exe);
    public bool IsRunning => Process.GetProcessesByName(ProcessName).Length > 0;
}

/// <summary>
/// Fixes the usual problems of Bethesda games (Skyrim, Fallout, Oblivion) by editing their INI files
/// (with a backup first) and making a desktop shortcut that starts the game as a borderless window covering the screen.
/// </summary>
public sealed class BethesdaFixer(string dataDir, BackupManager backups)
{
    private string StorePath => Path.Combine(dataDir, "bethesda.json");
    public string LaunchersDir => Path.Combine(dataDir, "Launchers");
    public static string Desktop => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    // ===================== catalog =====================

    private static BethFix Borderless(bool hasBorderlessKey) => new("borderless",
        L.T("ملء الشاشة بدون حواف (أيقونة على سطح المكتب)", "Borderless full screen (desktop icon)"),
        L.T("ملء الشاشة الحقيقي في هذه الألعاب يسبب شاشة سوداء وتعليق عند التبديل بين النوافذ وأحياناً لا يغطي الشاشة. الأيقونة تشغّل اللعبة كنافذة بلا حواف تغطي الشاشة كاملة.",
            "True full screen in these games causes black screens and freezes when alt-tabbing and sometimes doesn't cover the screen. The icon starts the game as a borderless window that covers the whole screen."),
        hasBorderlessKey
            ? [new(IniKind.Prefs, "Display", "bFull Screen", "0"), new(IniKind.Prefs, "Display", "bBorderless", "1")]
            : [new(IniKind.Prefs, "Display", "bFull Screen", "0")],
        Launcher: true);

    private static readonly BethFix MouseModern = new("mouse",
        L.T("إلغاء تسارع الماوس", "Turn off mouse acceleration"),
        L.T("يجعل حركة الكاميرا ثابتة ودقيقة بدل أن تتسارع مع سرعة اليد.", "Makes the camera move evenly instead of speeding up with your hand."),
        [new(IniKind.Prefs, "Controls", "bMouseAcceleration", "0")]);

    private static readonly BethFix MouseOld = new("mouse",
        L.T("إلغاء تسارع الماوس", "Turn off mouse acceleration"),
        L.T("يجعل حركة الكاميرا ثابتة ودقيقة بدل أن تتسارع مع سرعة اليد.", "Makes the camera move evenly instead of speeding up with your hand."),
        [new(IniKind.Main, "Controls", "fForegroundMouseAccelBase", "0"), new(IniKind.Main, "Controls", "fForegroundMouseAccelTop", "0"),
         new(IniKind.Main, "Controls", "fForegroundMouseBase", "0"), new(IniKind.Main, "Controls", "fForegroundMouseMult", "0")]);

    private static BethFix VSync(IniKind file) => new("vsync",
        L.T("تفعيل المزامنة العمودية (حماية الفيزياء)", "Turn on V-Sync (protects the physics)"),
        L.T("محرك اللعبة يتعطل فوق 60 إطاراً (أجسام تطير، عربات مجنونة، تعليق عند الأبواب). إذا كانت شاشتك أعلى من 60 هرتز فحدد 60 إطاراً أيضاً من صفحة اللعبة في تبويب الألعاب.",
            "The engine breaks above 60 FPS (flying objects, crazy carts, stuck at doors). If your screen is above 60 Hz, also cap it at 60 FPS from the game's page in the Games tab."),
        [new(file, "Display", "iPresentInterval", "1")]);

    private static BethFix Intro(params IniEdit[] edits) => new("intro",
        L.T("تخطي فيديوهات البداية", "Skip the intro videos"),
        L.T("اللعبة تفتح على القائمة مباشرة.", "The game opens straight to the menu."), edits);

    private static readonly BethFix AlwaysActive = new("active",
        L.T("عدم إيقاف اللعبة عند التبديل لنافذة أخرى", "Keep running when you switch windows"),
        L.T("يمنع التجمد والشاشة السوداء عند الرجوع للعبة بعد Alt+Tab.", "Prevents freezes and black screens when coming back after Alt+Tab."),
        [new(IniKind.Main, "General", "bAlwaysActive", "1")]);

    private static readonly BethFix Fo4MotionBlur = new("motionblur",
        L.T("إلغاء ضبابية الحركة", "Turn off motion blur"),
        L.T("صورة أوضح أثناء تحريك الكاميرا.", "A clearer picture while turning the camera."),
        [new(IniKind.Prefs, "ImageSpace", "bMBEnable", "0")]);

    private static readonly BethFix Fo4Debris = new("debris",
        L.T("إلغاء حطام الأسلحة (NVIDIA Flex)", "Turn off weapon debris (NVIDIA Flex)"),
        L.T("هذا الخيار يسبب انهيار اللعبة على كروت NVIDIA الحديثة (سلسلة 20 وما بعدها).", "This option crashes the game on newer NVIDIA cards (20 series and later)."),
        [new(IniKind.Prefs, "NVFlex", "bNVFlexEnable", "0")]);

    private static readonly IniEdit IntroModern = new(IniKind.Main, "General", "sIntroSequence", "");

    public static readonly BethGameDef[] Catalog =
    [
        new("skyrimse", "Skyrim Special Edition", "Skyrim Fullscreen", "SkyrimSE.exe",
            ["Skyrim Special Edition", "The Elder Scrolls V Skyrim Special Edition", "Skyrim Anniversary Edition"],
            ["Skyrim Special Edition", "Skyrim Special Edition GOG", "Skyrim Special Edition EPIC", "Skyrim Special Edition MS"],
            "Skyrim.ini", "SkyrimPrefs.ini", "skse64_loader.exe",
            [Borderless(true), MouseModern, VSync(IniKind.Prefs), Intro(IntroModern), AlwaysActive]),
        new("skyrim", "Skyrim (Legendary Edition)", "Skyrim LE Fullscreen", "TESV.exe",
            ["Skyrim", "The Elder Scrolls V Skyrim"], ["Skyrim"],
            "Skyrim.ini", "SkyrimPrefs.ini", "skse_loader.exe",
            [Borderless(false), MouseModern, VSync(IniKind.Prefs), Intro(IntroModern), AlwaysActive]),
        new("fallout4", "Fallout 4", "Fallout 4 Fullscreen", "Fallout4.exe",
            ["Fallout 4", "Fallout4"], ["Fallout4"],
            "Fallout4.ini", "Fallout4Prefs.ini", "f4se_loader.exe",
            [Borderless(true), MouseModern, VSync(IniKind.Prefs), Intro(IntroModern), AlwaysActive, Fo4MotionBlur, Fo4Debris]),
        new("falloutnv", "Fallout: New Vegas", "Fallout New Vegas Fullscreen", "FalloutNV.exe",
            ["Fallout New Vegas", "FalloutNV", "Fallout New Vegas Ultimate Edition"], ["FalloutNV"],
            "Fallout.ini", "FalloutPrefs.ini", "nvse_loader.exe",
            [Borderless(false), MouseOld, VSync(IniKind.Main), Intro(new IniEdit(IniKind.Main, "General", "SIntroSequence", ""))]),
        new("fallout3", "Fallout 3", "Fallout 3 Fullscreen", "Fallout3.exe",
            ["Fallout 3", "Fallout 3 goty", "Fallout3", "Fallout 3 Game of the Year Edition"], ["Fallout3"],
            "Fallout.ini", "FalloutPrefs.ini", "fose_loader.exe",
            [Borderless(false), MouseOld, VSync(IniKind.Main), Intro(new IniEdit(IniKind.Main, "General", "SIntroSequence", ""))]),
        new("oblivion", "Oblivion", "Oblivion Fullscreen", "Oblivion.exe",
            ["Oblivion", "The Elder Scrolls IV Oblivion", "Oblivion GOTY"], ["Oblivion"],
            "Oblivion.ini", "Oblivion.ini", "obse_loader.exe",
            [Borderless(false), VSync(IniKind.Main),
             Intro(new IniEdit(IniKind.Main, "General", "SIntroSequence", ""), new IniEdit(IniKind.Main, "General", "SMainMenuMovieIntro", ""))]),
    ];

    // ===================== detection =====================

    public List<BethGame> Find()
    {
        var found = new Dictionary<string, BethGame>();
        void Try(string exePath)
        {
            if (!File.Exists(exePath)) return;
            var def = Catalog.FirstOrDefault(d => d.Exe.Equals(Path.GetFileName(exePath), StringComparison.OrdinalIgnoreCase));
            if (def is null || found.ContainsKey(def.Id)) return;
            found[def.Id] = new BethGame { Def = def, ExePath = exePath, IniDir = FindIniDir(def) };
        }

        foreach (var p in LoadStore().Exes) Try(p); // games the player picked by hand win

        var roots = new List<string>();
        try
        {
            if (SteamLibraryScanner.FindSteamPath() is { } steam)
                roots.AddRange(SteamLibraryScanner.GetLibraries(steam).Select(l => Path.Combine(l, "steamapps", "common")));
        }
        catch { }
        string[] subRoots = ["", "Games", "Game", "GOG Games", @"GOG Galaxy\Games", @"SteamLibrary\steamapps\common", @"Steam\steamapps\common",
                             @"Program Files (x86)\Steam\steamapps\common", "Program Files (x86)", "Program Files", @"Program Files (x86)\Bethesda Softworks", "Bethesda"];
        foreach (var d in DriveInfo.GetDrives())
        {
            try { if (d.DriveType != DriveType.Fixed || !d.IsReady) continue; } catch { continue; }
            roots.AddRange(subRoots.Select(s => Path.Combine(d.RootDirectory.FullName, s)));
        }

        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root)) continue;
            foreach (var def in Catalog)
            {
                if (found.ContainsKey(def.Id)) continue;
                foreach (var folder in def.InstallFolders) Try(Path.Combine(root, folder, def.Exe));
            }
            if (found.Count == Catalog.Length) break;
            // any folder name: look one level down for the exe (e.g. E:\Games\<anything>\SkyrimSE.exe)
            IEnumerable<string> dirs;
            try { dirs = Directory.EnumerateDirectories(root).ToList(); } catch { continue; }
            foreach (var dir in dirs)
                foreach (var def in Catalog)
                    if (!found.ContainsKey(def.Id)) Try(Path.Combine(dir, def.Exe));
        }

        return Catalog.Where(d => found.ContainsKey(d.Id)).Select(d => found[d.Id]).ToList();
    }

    /// <summary>Remembers a game exe the player picked by hand. Returns null if it is not a supported game.</summary>
    public BethGameDef? AddManual(string exePath)
    {
        var def = Catalog.FirstOrDefault(d => d.Exe.Equals(Path.GetFileName(exePath), StringComparison.OrdinalIgnoreCase));
        if (def is null) return null;
        var s = LoadStore();
        s.Exes.RemoveAll(p => Path.GetFileName(p).Equals(def.Exe, StringComparison.OrdinalIgnoreCase));
        s.Exes.Insert(0, exePath);
        SaveStore(s);
        return def;
    }

    private static string? FindIniDir(BethGameDef def)
    {
        var dirs = def.MyGamesFolders.Select(f => Path.Combine(ConfigLocator.MyGames, f))
                      .Where(d => File.Exists(Path.Combine(d, def.PrefsIni))).ToList();
        if (dirs.Count == 0) return def.MyGamesFolders.Select(f => Path.Combine(ConfigLocator.MyGames, f)).FirstOrDefault(Directory.Exists)
                                    ?? Path.Combine(ConfigLocator.MyGames, def.MyGamesFolders[0]);
        return dirs.OrderByDescending(d => File.GetLastWriteTimeUtc(Path.Combine(d, def.PrefsIni))).First();
    }

    // ===================== state =====================

    private string? PathOf(BethGame g, IniKind k) => k == IniKind.Main ? g.MainIniPath : g.PrefsIniPath;

    /// <summary>True when every INI line of the fix already has our value (and, for the launcher fix, the icon exists).</summary>
    public bool IsApplied(BethGame g, BethFix f)
    {
        if (f.Launcher && !File.Exists(ShortcutPath(g))) return false;
        foreach (var grp in f.Edits.GroupBy(e => e.File))
        {
            var path = PathOf(g, grp.Key);
            if (path is null || !File.Exists(path)) return false;
            var doc = IniDocument.Load(path);
            if (grp.Any(e => (doc.Get(e.Section, e.Key) ?? "\0") != e.Value)) return false;
        }
        return true;
    }

    public string ShortcutPath(BethGame g) => Path.Combine(Desktop, g.Def.ShortcutName + ".lnk");
    private string ScriptPath(BethGame g) => Path.Combine(LaunchersDir, g.Def.Id + ".ps1");

    // ===================== apply / undo =====================

    /// <summary>Applies the chosen fixes. Returns a short report (one line per thing done).</summary>
    public List<string> Apply(BethGame g, IReadOnlyCollection<string> fixIds, bool useLoader)
    {
        if (g.IsRunning) throw new InvalidOperationException(L.T($"أغلق {g.Def.Name} أولاً، فاللعبة تكتب فوق إعداداتها عند الإغلاق.", $"Close {g.Def.Name} first; the game overwrites its settings when it exits."));
        var fixes = g.Def.Fixes.Where(f => fixIds.Contains(f.Id)).ToList();
        var report = new List<string>();

        var edits = fixes.SelectMany(f => f.Edits).ToList();
        if (edits.Count > 0)
        {
            if (!g.HasSettings)
                report.Add(L.T("⚠ لم أجد ملفات إعدادات اللعبة. شغّل اللعبة مرة واحدة حتى القائمة الرئيسية ثم اضغط الزر مرة أخرى.",
                               "⚠ The game's settings files were not found. Start the game once (to the main menu), then press the button again."));
            else
            {
                var files = edits.Select(e => PathOf(g, e.File)!).Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists).ToList();
                backups.Create(g.BackupId, g.Def.Name, files, [], L.T("قبل إصلاحات بيثسدا", "Before Bethesda fixes"));
                int n = 0;
                foreach (var grp in edits.GroupBy(e => PathOf(g, e.File)!, StringComparer.OrdinalIgnoreCase))
                {
                    if (!File.Exists(grp.Key)) continue;
                    var doc = IniDocument.Load(grp.Key);
                    foreach (var e in grp)
                        if (doc.Get(e.Section, e.Key) != e.Value) { doc.Set(e.Section, e.Key, e.Value, addIfMissing: true); n++; }
                    doc.Save();
                }
                foreach (var f in fixes.Where(f => f.Edits.Length > 0)) report.Add("✔ " + f.Title);
                if (n == 0) report.Add(L.T("(كانت الإعدادات مضبوطة من قبل)", "(the settings were already set)"));
            }
        }

        if (fixes.Any(f => f.Launcher))
        {
            CreateLauncher(g, useLoader);
            report.Add(L.T($"✔ أيقونة \"{g.Def.ShortcutName}\" على سطح المكتب. شغّل اللعبة منها من الآن.",
                           $"✔ \"{g.Def.ShortcutName}\" icon on the desktop. Start the game from it from now on."));
        }
        return report;
    }

    /// <summary>Puts back the INI files from before the first fix and removes our icon.</summary>
    public string Restore(BethGame g)
    {
        if (g.IsRunning) throw new InvalidOperationException(L.T($"أغلق {g.Def.Name} أولاً.", $"Close {g.Def.Name} first."));
        bool any = false;
        if (backups.List(g.BackupId).Any(b => b.IsOriginal)) { backups.Restore(g.BackupId, BackupManager.OriginalId); any = true; }
        if (IsOurShortcut(g)) { File.Delete(ShortcutPath(g)); any = true; }
        try { if (File.Exists(ScriptPath(g))) File.Delete(ScriptPath(g)); } catch { }
        return any ? L.T("تمت استعادة الإعدادات الأصلية وحذف الأيقونة ✔", "Original settings restored and the icon removed ✔")
                   : L.T("لم يغيّر البرنامج شيئاً في هذه اللعبة", "The app has not changed anything for this game");
    }

    public bool HasBackup(BethGame g) => backups.List(g.BackupId).Count > 0 || IsOurShortcut(g);

    private bool IsOurShortcut(BethGame g)
    {
        var lnk = ShortcutPath(g);
        if (!File.Exists(lnk)) return false;
        try
        {
            var bytes = File.ReadAllBytes(lnk);
            // UTF-16 strings in a .lnk can start at an odd offset, so decode both alignments
            var text = Encoding.Unicode.GetString(bytes) + "\n" + Encoding.Unicode.GetString(bytes, 1, bytes.Length - 1);
            return text.Contains(Path.Combine("Launchers", Path.GetFileName(ScriptPath(g))), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // ===================== launcher =====================

    private void CreateLauncher(BethGame g, bool useLoader)
    {
        Directory.CreateDirectory(LaunchersDir);
        var start = useLoader && g.LoaderPath is { } l ? l : g.ExePath;
        static string Q(string? s) => "'" + (s ?? "").Replace("'", "''") + "'";
        var script = $"""
            # GameTuner: starts {g.Def.Name} as a borderless window that covers the whole main screen.
            $start = {Q(start)}
            $gameDir = {Q(g.GameDir)}
            $procName = {Q(g.ProcessName)}
            $prefs = {Q(g.PrefsIniPath)}

            """ + LauncherBody;
        var path = ScriptPath(g);
        AtomicFile.WriteAllText(path, script.Replace("\r\n", "\n").Replace("\n", "\r\n"), new UTF8Encoding(true));

        ShellLink.Create(ShortcutPath(g),
            Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{path}\"",
            g.GameDir, g.ExePath,
            L.T($"{g.Def.Name} بملء الشاشة (GameTuner)", $"{g.Def.Name} full screen (GameTuner)"));
    }

    private const string LauncherBody = """
        # Windowed mode at the screen's logical size (Windows scales it up to fill the screen)
        Add-Type -AssemblyName System.Windows.Forms
        $logical = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
        if ($prefs -and (Test-Path -LiteralPath $prefs)) {
            $c = [IO.File]::ReadAllText($prefs)
            $c = $c -replace 'bFull Screen=\d', 'bFull Screen=0' -replace 'bBorderless=\d', 'bBorderless=1'
            $c = $c -replace 'iSize W=\d+', "iSize W=$($logical.Width)" -replace 'iSize H=\d+', "iSize H=$($logical.Height)"
            [IO.File]::WriteAllText($prefs, $c)
        }

        Add-Type @"
        using System; using System.Runtime.InteropServices;
        public class GtWin {
          [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int i);
          [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int i, int v);
          [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr a, int x, int y, int cx, int cy, uint f);
          [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);
          [DllImport("user32.dll")] public static extern int GetSystemMetrics(int i);
        }
        "@
        [GtWin]::SetProcessDpiAwarenessContext([IntPtr]-4) | Out-Null
        $w = [GtWin]::GetSystemMetrics(0); $h = [GtWin]::GetSystemMetrics(1)   # physical size of main screen

        Start-Process -FilePath $start -WorkingDirectory $gameDir

        # Wait for the game window, then keep fixing it for a while (the game may reset it while loading)
        $deadline = (Get-Date).AddSeconds(120)
        while ((Get-Date) -lt $deadline) {
            $p = Get-Process $procName -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
            if ($p) {
                $hwnd = $p.MainWindowHandle
                $style = [GtWin]::GetWindowLong($hwnd, -16)
                $new = ($style -band (-bnot 0x00CF0000)) -bor 0x80000000   # drop caption/borders, make popup
                if ($new -ne $style) { [GtWin]::SetWindowLong($hwnd, -16, $new) | Out-Null }
                [GtWin]::SetWindowPos($hwnd, [IntPtr]::Zero, 0, 0, $w, $h, 0x0020 -bor 0x0040 -bor 0x0004) | Out-Null
            }
            Start-Sleep -Seconds 2
        }
        """;

    // ===================== store =====================

    private sealed class Store { public List<string> Exes { get; set; } = []; }

    private Store LoadStore()
    {
        try { if (File.Exists(StorePath)) return JsonSerializer.Deserialize<Store>(File.ReadAllText(StorePath)) ?? new(); }
        catch (Exception ex) { ErrorLog.Write(ex, "Unreadable Bethesda store " + StorePath); }
        return new();
    }

    private void SaveStore(Store s)
    {
        Directory.CreateDirectory(dataDir);
        AtomicFile.WriteAllText(StorePath, JsonSerializer.Serialize(s));
    }
}
