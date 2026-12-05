namespace GameTuner.Core.Games;

public enum GameEngine { Unknown, Unreal, Unity }

public sealed record EngineInfo(
    GameEngine Engine,
    List<string> UnrealProjects,
    string? UnityCompany,
    string? UnityProduct,
    string? AntiCheat);

public static class EngineDetector
{
    private static readonly EnumerationOptions Shallow = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    public static EngineInfo Detect(string installPath)
    {
        if (!Directory.Exists(installPath)) return new(GameEngine.Unknown, [], null, null, null);

        var antiCheat = DetectAntiCheat(installPath);

        // Unreal: <root>/Engine + <root>/<Project>/Content/Paks (sometimes one level deeper)
        var projects = new List<string>();
        foreach (var d in SafeDirs(installPath))
        {
            var name = Path.GetFileName(d);
            if (name.Equals("Engine", StringComparison.OrdinalIgnoreCase)) continue;
            if (Directory.Exists(Path.Combine(d, "Content", "Paks"))) projects.Add(name);
            else
                foreach (var d2 in SafeDirs(d))
                    if (Directory.Exists(Path.Combine(d2, "Content", "Paks")) &&
                        Directory.Exists(Path.Combine(d, "Engine")))
                        projects.Add(Path.GetFileName(d2));
        }
        bool hasEngine = Directory.Exists(Path.Combine(installPath, "Engine")) ||
                         SafeDirs(installPath).Any(d => Directory.Exists(Path.Combine(d, "Engine", "Binaries")));

        // the shipping exe carries the real project name (RoboCop ships as Game\Binaries\Win64\RoboCop-Win64-Shipping.exe)
        try
        {
            var opts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 4 };
            foreach (var exe in Directory.EnumerateFiles(installPath, "*-Shipping.exe", opts))
            {
                var m = System.Text.RegularExpressions.Regex.Match(Path.GetFileNameWithoutExtension(exe), @"^(.+?)-(Win64|WinGDK|Win32)-Shipping$");
                if (m.Success && !projects.Contains(m.Groups[1].Value, StringComparer.OrdinalIgnoreCase)) projects.Add(m.Groups[1].Value);
                hasEngine = true;
            }
        }
        catch { }

        if (projects.Count > 0 && hasEngine)
            return new(GameEngine.Unreal, projects.Distinct().ToList(), null, null, antiCheat);

        // Unity: UnityPlayer.dll or <Game>_Data/globalgamemanagers; app.info holds company + product
        var dataDir = SafeDirs(installPath).FirstOrDefault(d =>
            d.EndsWith("_Data", StringComparison.OrdinalIgnoreCase) &&
            (File.Exists(Path.Combine(d, "globalgamemanagers")) || File.Exists(Path.Combine(d, "data.unity3d")) ||
             File.Exists(Path.Combine(d, "app.info"))));
        if (File.Exists(Path.Combine(installPath, "UnityPlayer.dll")) || dataDir is not null)
        {
            string? company = null, product = null;
            var info = dataDir is null ? null : Path.Combine(dataDir, "app.info");
            if (info is not null && File.Exists(info))
            {
                var lines = File.ReadAllLines(info);
                if (lines.Length >= 2) { company = lines[0].Trim(); product = lines[1].Trim(); }
            }
            return new(GameEngine.Unity, [], company, product, antiCheat);
        }

        return new(GameEngine.Unknown, [], null, null, antiCheat);
    }

    private static string? DetectAntiCheat(string root)
    {
        var opts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 2 };
        try
        {
            foreach (var d in Directory.EnumerateDirectories(root, "*", opts))
            {
                var n = Path.GetFileName(d);
                if (n.StartsWith("EasyAntiCheat", StringComparison.OrdinalIgnoreCase)) return "EasyAntiCheat";
                if (n.Equals("BattlEye", StringComparison.OrdinalIgnoreCase)) return "BattlEye";
            }
            if (Directory.EnumerateFiles(root, "start_protected_game.exe", opts).Any()) return "EasyAntiCheat";
        }
        catch { }
        return null;
    }

    private static IEnumerable<string> SafeDirs(string path)
    {
        try { return Directory.GetDirectories(path, "*", Shallow); }
        catch { return []; }
    }
}
