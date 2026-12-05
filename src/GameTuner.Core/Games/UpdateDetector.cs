using System.Security.Cryptography;
using System.Text;
using GameTuner.Core.Safety;
using GameTuner.Core.Scanning;

namespace GameTuner.Core.Safety
{
    /// <summary>A game changed version since we last looked.</summary>
    public sealed record UpdateCheck(GameRecord Game, GameUpdateEvent Event);
}

namespace GameTuner.Core.Games
{
    /// <summary>
    /// Tells which version of a game is installed, so an update that wipes our settings can be noticed.
    /// Steam: the build id in appmanifest_*.acf. Everything else (Epic, Xbox, GOG...): a fingerprint of the
    /// exe files in the install folder (name + size + date), which changes whenever the game is patched.
    /// </summary>
    public static class UpdateDetector
    {
        public static string? CurrentVersion(GameRecord g)
        {
            if (!g.Installed) return null;
            if (g.Steam is { } s)
            {
                var acf = Path.Combine(s.LibraryPath, "steamapps", $"appmanifest_{s.AppId}.acf");
                try
                {
                    if (File.Exists(acf) && Vdf.Parse(File.ReadAllText(acf)).Node("AppState")?.Str("buildid") is { Length: > 0 } b)
                        return "steam:" + b;
                }
                catch { }
            }
            return Fingerprint(g.Steam?.InstallPath ?? g.InstallPath);
        }

        public static string? Fingerprint(string? dir)
        {
            if (dir is null || !Directory.Exists(dir)) return null;
            try
            {
                var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true };
                var parts = Directory.EnumerateFiles(dir, "*.exe", opts)
                    .Select(f => new FileInfo(f))
                    .Select(f => $"{Path.GetRelativePath(dir, f.FullName).ToLowerInvariant()}|{f.Length}|{f.LastWriteTimeUtc.Ticks}")
                    .Order(StringComparer.Ordinal)
                    .ToList();
                if (parts.Count == 0) return null;
                return "files:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", parts))))[..16];
            }
            catch { return null; }
        }
    }
}
