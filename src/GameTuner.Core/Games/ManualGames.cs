using System.Text.Json;

namespace GameTuner.Core.Games;

/// <summary>A game the player added by hand because the scan did not find it.</summary>
public sealed record ManualGame(string Name, string Exe);

/// <summary>The hand-added games list (manual_games.json in the data folder).</summary>
public sealed class ManualGameStore(string path)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public string Path { get; } = path;

    public static ManualGameStore InDataDir(string dataDir) => new(System.IO.Path.Combine(dataDir, "manual_games.json"));

    public List<ManualGame> Load()
    {
        try
        {
            if (File.Exists(Path))
                return JsonSerializer.Deserialize<List<ManualGame>>(File.ReadAllText(Path), Json) ?? [];
        }
        catch { }
        return [];
    }

    /// <summary>Adds (or renames) the game whose exe is this one.</summary>
    public void Add(ManualGame g)
    {
        var all = Load();
        all.RemoveAll(x => x.Exe.Equals(g.Exe, StringComparison.OrdinalIgnoreCase));
        all.Add(g);
        Save(all);
    }

    /// <summary>Removes every hand-added entry that lives in this game folder.</summary>
    public bool Remove(string root)
    {
        var all = Load();
        int n = all.RemoveAll(x => SameRoot(x, root));
        if (n > 0) Save(all);
        return n > 0;
    }

    public static bool SameRoot(ManualGame g, string root) =>
        Norm(InstallIndex.RootOf(g.Exe).Root).Equals(Norm(root), StringComparison.OrdinalIgnoreCase);

    private static string Norm(string p) => System.IO.Path.GetFullPath(p).TrimEnd('\\');

    private void Save(List<ManualGame> all)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        AtomicFile.WriteAllText(Path, JsonSerializer.Serialize(all, Json));
    }
}
