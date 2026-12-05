using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace GameTuner.Core.Safety;

public enum HistoryKind
{
    Applied, FpsUnlocked, Restored, PlayerChanged, GameUpdated, GuardReverted,
    GpuChanged, Driver, SavesBackedUp, SavesRestored, AiMapping,
}

/// <summary>Who made the change.</summary>
public enum HistoryActor { App, Player, Game }

public sealed class HistoryEvent
{
    public DateTime At { get; init; }
    public HistoryKind Kind { get; init; }
    public HistoryActor Actor { get; init; }
    public required string Title { get; init; }
    public List<string> Details { get; init; } = [];
    /// <summary>Settings backup taken just before this change: restoring it goes back to before this point.</summary>
    public string? BackupId { get; init; }
    /// <summary>Save-game copy made at this point.</summary>
    public string? SaveBackupId { get; init; }
}

/// <summary>A timeline per game: what changed, when, and who changed it (the app, the player, or a game update).</summary>
public sealed class HistoryStore(string dir)
{
    public const int Max = 300;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private readonly object _lock = new();

    private string PathFor(string gameId) => Path.Combine(dir, Regex.Replace(gameId, @"[^\w\-]+", "_") + ".json");

    /// <summary>Newest first.</summary>
    public List<HistoryEvent> List(string gameId)
    {
        try
        {
            var p = PathFor(gameId);
            if (File.Exists(p)) return JsonSerializer.Deserialize<List<HistoryEvent>>(File.ReadAllText(p), Json) ?? [];
        }
        catch (Exception ex) { ErrorLog.Write(ex, "Unreadable history for " + gameId); }
        return [];
    }

    /// <summary>Never throws: a history that can't be written must not break the change itself.</summary>
    public void Add(string gameId, HistoryKind kind, HistoryActor actor, string title, IEnumerable<string>? details = null,
                    string? backupId = null, string? saveBackupId = null)
    {
        try
        {
            lock (_lock)
            {
                var list = List(gameId);
                list.Insert(0, new HistoryEvent
                {
                    At = DateTime.Now, Kind = kind, Actor = actor, Title = title,
                    Details = details?.Take(60).ToList() ?? [], BackupId = backupId, SaveBackupId = saveBackupId,
                });
                if (list.Count > Max) list.RemoveRange(Max, list.Count - Max);
                Directory.CreateDirectory(dir);
                AtomicFile.WriteAllText(PathFor(gameId), JsonSerializer.Serialize(list, Json));
            }
        }
        catch (Exception ex) { ErrorLog.Write(ex, "Could not write history for " + gameId); }
    }

    public void Clear(string gameId)
    {
        try { File.Delete(PathFor(gameId)); } catch { }
    }

    public static string KindText(HistoryKind k) => k switch
    {
        HistoryKind.Applied => L.T("تطبيق القواعد", "Rules applied"),
        HistoryKind.FpsUnlocked => L.T("فتح الإطارات", "Frame rate unlocked"),
        HistoryKind.Restored => L.T("استعادة نسخة", "Backup restored"),
        HistoryKind.PlayerChanged => L.T("تعديل منك داخل اللعبة", "Changed by you in-game"),
        HistoryKind.GameUpdated => L.T("تحديث اللعبة", "Game update"),
        HistoryKind.GuardReverted => L.T("الحارس أرجع التعديل", "Undone by the crash guard"),
        HistoryKind.GpuChanged => L.T("كرت الشاشة", "Graphics card"),
        HistoryKind.Driver => L.T("إعدادات التعريف", "Driver settings"),
        HistoryKind.SavesBackedUp => L.T("نسخة للحفظ", "Saves backed up"),
        HistoryKind.SavesRestored => L.T("استعادة الحفظ", "Saves restored"),
        HistoryKind.AiMapping => L.T("ربط بالذكاء الاصطناعي", "AI mapping"),
        _ => k.ToString(),
    };

    public static string ActorText(HistoryActor a) => a switch
    {
        HistoryActor.Player => L.T("أنت", "You"),
        HistoryActor.Game => L.T("اللعبة", "The game"),
        _ => L.T("البرنامج", "The app"),
    };
}
