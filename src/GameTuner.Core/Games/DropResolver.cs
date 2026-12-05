using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using GameTuner.Core.Platform;
using GameTuner.Core.Scanning;

namespace GameTuner.Core.Games;

public enum DropKind
{
    /// <summary>One exe was found: add it.</summary>
    Exe,
    /// <summary>Several exes look alike: the player picks one of <see cref="DropResult.Candidates"/>.</summary>
    Choose,
    /// <summary>The game is already in the list (<see cref="DropResult.GameId"/>).</summary>
    Known,
    /// <summary>Nothing usable; <see cref="DropResult.Message"/> says why.</summary>
    Fail,
}

public sealed record DropResult(DropKind Kind, string Source)
{
    public string? Exe { get; init; }
    /// <summary>A better name than the exe's, when the source carries one (Epic, Xbox).</summary>
    public string? Name { get; init; }
    /// <summary>Best first.</summary>
    public IReadOnlyList<string> Candidates { get; init; } = [];
    /// <summary>The folder the candidates were looked for in (for "browse" in the picker).</summary>
    public string? Folder { get; init; }
    public string? GameId { get; init; }
    public string? Message { get; init; }
}

/// <summary>
/// Turns whatever the player drags onto the window into the game's exe:
/// the exe itself, a desktop shortcut (.lnk), a Steam / Epic launch link (.url), or the game's folder.
/// </summary>
public static class DropResolver
{
    public static DropResult Resolve(string path, IEnumerable<GameRecord> known) => Resolve(path, known.ToList(), 0);

    private static DropResult Resolve(string path, List<GameRecord> known, int hops)
    {
        if (hops > 3) return Fail(path, L.T("الاختصار يشير إلى اختصار آخر بشكل متكرر", "The shortcut points to another shortcut in a loop"));
        try
        {
            if (Directory.Exists(path)) return FromFolder(path, path);
            if (!File.Exists(path)) return Fail(path, L.T("الملف غير موجود", "The file does not exist"));

            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".exe": return FromExe(path, path);
                case ".lnk": return FromLnk(path, known, hops);
                case ".url": return FromUrlFile(path, known, hops);
                default:
                    return Fail(path, L.T("هذا الملف ليس لعبة. اسحب ملف exe الخاص باللعبة، أو اختصارها، أو مجلدها.",
                                          "This file is not a game. Drag the game's exe, its shortcut, or its folder."));
            }
        }
        catch (Exception ex) { return Fail(path, ex.Message); }
    }

    // ---------- exe ----------

    /// <summary>
    /// An exe the player chose. Launchers / crash reporters are swapped for the real game exe when the
    /// game's folder has one clear winner; otherwise the player picks, with their exe among the options.
    /// </summary>
    private static DropResult FromExe(string exe, string source)
    {
        if (!InstallIndex.NotAGameExe.IsMatch(Path.GetFileNameWithoutExtension(exe)))
            return new DropResult(DropKind.Exe, source) { Exe = exe };

        var root = InstallIndex.RootOf(Path.GetFullPath(exe)).Root;
        var inFolder = FromFolder(root, source);
        if (inFolder.Kind == DropKind.Exe) return inFolder;
        var options = inFolder.Candidates.Where(c => !c.Equals(exe, StringComparison.OrdinalIgnoreCase)).Prepend(exe).ToList();
        return new DropResult(DropKind.Choose, source) { Candidates = options, Folder = root };
    }

    // ---------- shortcuts ----------

    private static DropResult FromLnk(string lnk, List<GameRecord> known, int hops)
    {
        var (target, args) = ReadShortcut(lnk);

        // Steam's own desktop shortcuts on older installs: steam.exe -applaunch <id> / steam://rungameid/<id>
        if (Regex.Match(args ?? "", @"(?:-applaunch\s+|rungameid/)(\d+)") is { Success: true } m)
            return FromSteamId(int.Parse(m.Groups[1].Value), lnk, known);

        if (string.IsNullOrWhiteSpace(target))
            return Fail(lnk, L.T("لا يمكن قراءة وجهة هذا الاختصار (اختصارات متجر مايكروسوفت لا تشير لملف). اسحب مجلد اللعبة بدلاً منه.",
                                 "This shortcut's target can't be read (Microsoft Store shortcuts don't point to a file). Drag the game's folder instead."));
        if (!File.Exists(target) && !Directory.Exists(target))
            return Fail(lnk, L.T($"الاختصار يشير إلى ملف غير موجود:\n{target}", $"The shortcut points to a file that no longer exists:\n{target}"));
        if (Path.GetFileName(target).Equals("steam.exe", StringComparison.OrdinalIgnoreCase))
            return Fail(lnk, L.T("هذا اختصار لبرنامج Steam نفسه، وليس للعبة.", "This is a shortcut to Steam itself, not to a game."));

        var r = Resolve(target, known, hops + 1);
        return r with { Source = lnk };
    }

    /// <summary>
    /// Target and arguments of a .lnk. OneDrive "online-only" shortcuts (e.g. on a synced desktop) read as empty
    /// through the shell, so those are read again from a local copy of their bytes.
    /// </summary>
    private static (string? Target, string? Args) ReadShortcut(string lnk)
    {
        var r = ReadShortcutFile(lnk);
        if (!string.IsNullOrWhiteSpace(r.Target)) return r;
        var copy = Path.Combine(Path.GetTempPath(), $"gametuner-{Guid.NewGuid():N}.lnk");
        try
        {
            File.WriteAllBytes(copy, File.ReadAllBytes(lnk));
            return ReadShortcutFile(copy);
        }
        catch { return r; }
        finally { try { File.Delete(copy); } catch { } }
    }

    /// <summary>Unicode read: WScript.Shell turned non-English paths (e.g. an Arabic game folder) into "?".</summary>
    private static (string? Target, string? Args) ReadShortcutFile(string lnk) => ShellLink.Read(lnk);

    /// <summary>Internet shortcuts: steam://rungameid/&lt;id&gt;, com.epicgames.launcher://apps/…, or file:///….</summary>
    private static DropResult FromUrlFile(string file, List<GameRecord> known, int hops)
    {
        var url = File.ReadLines(file).Select(l => l.Trim())
            .FirstOrDefault(l => l.StartsWith("URL=", StringComparison.OrdinalIgnoreCase))?[4..].Trim();
        if (string.IsNullOrEmpty(url)) return Fail(file, L.T("الاختصار لا يحتوي على رابط", "The shortcut has no link in it"));

        if (Regex.Match(url, @"^steam://(?:rungameid|run|launch)/(\d+)", RegexOptions.IgnoreCase) is { Success: true } s)
            return FromSteamId(int.Parse(s.Groups[1].Value), file, known);

        if (url.StartsWith("com.epicgames.launcher://apps/", StringComparison.OrdinalIgnoreCase))
            return FromEpic(url, file);

        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.IsFile)
            return Resolve(u.LocalPath, known, hops + 1) with { Source = file };

        return Fail(file, L.T($"هذا رابط لا أعرف كيف أصل منه إلى اللعبة:\n{url}", $"This link doesn't lead to a game I can find:\n{url}"));
    }

    private static DropResult FromSteamId(int appId, string source, List<GameRecord> known)
    {
        if (known.FirstOrDefault(g => g.Steam?.AppId == appId) is { } g)
            return new DropResult(DropKind.Known, source) { GameId = g.Id };
        return Fail(source, L.T($"لعبة Steam هذه (رقم {appId}) غير مثبّتة، أو لم يجدها الفحص. ثبّتها ثم اضغط \"فحص الآن\".",
                                $"This Steam game (app {appId}) is not installed, or the scan didn't find it. Install it, then press \"Scan now\"."));
    }

    /// <summary>
    /// Epic links end in "&lt;namespace&gt;:&lt;catalog id&gt;:&lt;app name&gt;" (URL-encoded), or just the app name on old ones;
    /// the launcher's install manifests map that app name to the game's folder and exe.
    /// </summary>
    private static DropResult FromEpic(string url, string source)
    {
        var tail = url["com.epicgames.launcher://apps/".Length..].Split('?')[0];
        var appName = Uri.UnescapeDataString(tail).Split(':').Last();
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (Directory.Exists(dir))
            foreach (var f in Directory.EnumerateFiles(dir, "*.item"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(f));
                    var r = doc.RootElement;
                    string? Str(string p) => r.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    if (!string.Equals(Str("AppName"), appName, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(Str("MainGameAppName"), appName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (Str("InstallLocation") is not { } loc) continue;
                    var exe = Str("LaunchExecutable") is { Length: > 0 } le ? Path.Combine(loc, le) : null;
                    if (exe is not null && File.Exists(exe)) return new DropResult(DropKind.Exe, source) { Exe = exe, Name = Str("DisplayName") };
                    return FromFolder(loc, source) with { Name = Str("DisplayName") };
                }
                catch { }
            }
        return Fail(source, L.T("لعبة Epic هذه غير مثبّتة على هذا الجهاز.", "This Epic game is not installed on this PC."));
    }

    // ---------- folders ----------

    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "_CommonRedist", "CommonRedist", "Redist", "Redistributables", "Redistributable", "_Redist", "Prerequisites", "Prereqs",
        "Support", "DirectX", "vcredist", "Installer", "Installers", "__Installer", "_Installer", "EasyAntiCheat", "BattlEye",
        "ThirdParty", "Extras", "Tools", "Docs", "Manual", "Soundtrack", "OST", "Artbook", "Mods", "Logs", "Saves", "Screenshots",
        "MonoBleedingEdge", "D3D12", "steamapps", "$RECYCLE.BIN", "System Volume Information",
    };

    /// <summary>Folders that hold many games: dropping one of these is almost certainly a mistake.</summary>
    private static readonly HashSet<string> LibraryDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "common", "steamapps", "SteamLibrary", "Steam", "XboxGames", "Epic Games", "GOG Galaxy", "GOG Games", "Games",
        "Program Files", "Program Files (x86)", "WindowsApps",
    };

    private const int MaxDepth = 5;
    private const int MaxExes = 400;

    private static DropResult FromFolder(string dir, string source)
    {
        dir = Path.GetFullPath(dir).TrimEnd('\\');
        if (Path.GetPathRoot(dir)?.TrimEnd('\\').Equals(dir, StringComparison.OrdinalIgnoreCase) == true ||
            LibraryDirs.Contains(Path.GetFileName(dir)))
            return Fail(source, L.T("هذا مجلد يحتوي ألعاباً كثيرة. اسحب مجلد لعبة واحدة.", "This folder holds many games. Drag one game's folder."));

        // Xbox / Game Pass layout: <Game>\Content\MicrosoftGame.config names the exe.
        foreach (var xboxDir in new[] { dir, Path.GetDirectoryName(dir) ?? dir })
            if (InstallIndex.XboxGame(xboxDir) is { } xbox)
                return new DropResult(DropKind.Exe, source) { Exe = xbox.Item1, Name = xbox.Item2 };

        var exes = new List<(string Path, int Depth)>();
        Collect(dir, 0, exes);
        if (exes.Count == 0)
            return Fail(source, L.T("لم أجد ملف تشغيل (exe) في هذا المجلد.", "No program (exe) was found in this folder.")) with { Folder = dir };

        var gameName = Norm(Path.GetFileName(dir));
        var ranked = exes.Select(e => (e.Path, Score: Score(e.Path, e.Depth, gameName)))
                         .OrderByDescending(e => e.Score).ToList();
        var games = ranked.Where(e => !InstallIndex.NotAGameExe.IsMatch(Path.GetFileNameWithoutExtension(e.Path))).ToList();

        if (games.Count == 1 || (games.Count > 1 && games[0].Score - games[1].Score >= 15))
            return new DropResult(DropKind.Exe, source) { Exe = games[0].Path, Folder = dir };

        // Unclear (or only launchers / tools): let the player pick, likeliest first.
        var options = (games.Count > 0 ? games.Concat(ranked.Except(games)) : ranked).Take(12).Select(e => e.Path).ToList();
        return new DropResult(DropKind.Choose, source) { Candidates = options, Folder = dir };
    }

    private static void Collect(string dir, int depth, List<(string, int)> into)
    {
        if (into.Count >= MaxExes) return;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*.exe"))
            {
                into.Add((f, depth));
                if (into.Count >= MaxExes) return;
            }
            if (depth >= MaxDepth) return;
            foreach (var d in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(d);
                if (SkipDirs.Contains(name) || name.StartsWith('.')) continue;
                if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) continue; // junctions can loop
                Collect(d, depth + 1, into);
            }
        }
        catch { } // locked / no access: skip that folder
    }

    /// <summary>How likely this exe is the game itself (higher is likelier).</summary>
    private static int Score(string exe, int depth, string gameName)
    {
        var stem = Path.GetFileNameWithoutExtension(exe);
        var score = 0;

        if (Regex.IsMatch(stem, @"-(Win64|WinGDK|Win32)-Shipping$", RegexOptions.IgnoreCase)) score += 50; // Unreal's real game exe
        if (exe.Contains(@"\Engine\", StringComparison.OrdinalIgnoreCase)) score -= 30;                   // Unreal's engine tools

        var n = Norm(Regex.Replace(stem, @"-(Win64|WinGDK|Win32)-Shipping$", "", RegexOptions.IgnoreCase));
        score += Similarity(n, gameName, 40, 25);

        try
        {
            var info = FileVersionInfo.GetVersionInfo(exe);
            score += Similarity(Norm(info.ProductName ?? ""), gameName, 20, 12);
            if (Regex.IsMatch(info.FileDescription ?? "", @"launcher|installer|setup|crash|updater", RegexOptions.IgnoreCase)) score -= 20;
        }
        catch { }

        var parent = Path.GetFileName(Path.GetDirectoryName(exe) ?? "");
        if (Regex.IsMatch(parent, @"^(win64|x64|bin|bin64|bin_x64|x64_dx12|x64_dx11|retail|shipping)$", RegexOptions.IgnoreCase)) score += 10;

        try
        {
            var mb = new FileInfo(exe).Length / (1024.0 * 1024.0);
            score += (int)Math.Clamp(Math.Log2(Math.Max(mb, 1)) * 2, 0, 20); // the game is usually the biggest exe
        }
        catch { }

        return score - depth * 2;
    }

    private static int Similarity(string a, string b, int same, int partial)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a == b) return same;
        if (Math.Min(a.Length, b.Length) >= 3 && (a.Contains(b) || b.Contains(a))) return partial;
        // Initials: "RDR2" for "Red Dead Redemption 2" is covered by the size and folder hints instead.
        return 0;
    }

    private static string Norm(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    private static DropResult Fail(string source, string message) => new(DropKind.Fail, source) { Message = message };
}
