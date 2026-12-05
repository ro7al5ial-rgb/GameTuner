using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using GameTuner.Core.Scanning;
using GameTuner.Core.Writing;

namespace GameTuner.Core.Safety;

/// <summary>One change made by an apply that is still waiting for its first launch.</summary>
public sealed class GuardedChange
{
    public required string Key { get; init; }     // "MotionBlur=0": same change = same key
    public required string Detail { get; init; }  // "r.MotionBlurQuality: 4 → 0"
}

/// <summary>A game whose last apply has not been confirmed by a clean launch yet.</summary>
public sealed class GuardEntry
{
    public required string GameId { get; init; }
    public required string GameName { get; init; }
    public required string BackupId { get; init; }   // the state before the (first unconfirmed) apply
    public List<string> ExeNames { get; init; } = [];
    public List<string> MenuFiles { get; init; } = [];
    public List<GuardedChange> Changes { get; init; } = [];
    public bool QueryExitCode { get; init; }         // false for anti-cheat games: we never open a handle to them
    public DateTime ArmedAt { get; init; }
    public DateTime? FirstSeen { get; set; }
}

public enum GuardOutcome { Confirmed, RolledBack, RollbackFailed }

public sealed record GuardResult(GuardEntry Entry, GuardOutcome Outcome, string Reason, List<string> NewlyBlocked);

/// <summary>
/// Watches the first launch after an apply. If the game crashes, hangs, or closes within <see cref="MinRun"/>,
/// the backup taken before the apply is put back on its own. A change that fails twice is blocked for that game.
/// Pending games live in guard.json, so an apply from the CLI is guarded by the tray app too.
/// Costs one process-list read every few seconds, and only while a game is pending.
/// </summary>
public sealed class CrashGuard : IDisposable
{
    public const int FailuresToBlock = 2;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _path;
    private readonly BackupManager _backups;
    private readonly GameStateStore _states;
    private readonly object _lock = new();
    private readonly Dictionary<string, List<(int Pid, SafeProcessHandle Handle)>> _held = [];
    private readonly Dictionary<string, DateTime> _lastSeen = [];
    private List<GuardEntry> _entries = [];
    private DateTime _fileStamp;
    private Timer? _timer;
    private int _busy;

    /// <summary>A launch shorter than this counts as a failure.</summary>
    public TimeSpan MinRun { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>Windows writes the crash event a moment after the process dies.</summary>
    public TimeSpan EventLogDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The guarded game was launched.</summary>
    public event Action<GuardEntry>? Started;
    /// <summary>The guarded launch ended: confirmed, or rolled back.</summary>
    public event Action<GuardResult>? Finished;

    public CrashGuard(string dataDir, BackupManager backups, GameStateStore states)
    {
        _path = Path.Combine(dataDir, "guard.json");
        _backups = backups;
        _states = states;
    }

    public static string KeyOf(string settingId, string? inner, string value) => $"{settingId}{(inner is null ? "" : "." + inner)}={value}";
    public static string KeyOf(SettingChange c) => KeyOf(c.SettingId ?? c.Key, c.Inner, c.NewValue);

    public List<GuardEntry> Pending() { lock (_lock) { Reload(); return _entries.ToList(); } }

    /// <summary>Called after a successful apply. A second apply before playing keeps the older backup, so a rollback undoes both.</summary>
    public void Arm(GameRecord g, string backupId, IEnumerable<SettingChange> changes)
    {
        var list = changes.Select(c => new GuardedChange { Key = KeyOf(c), Detail = Applier.Describe(c) }).ToList();
        if (list.Count == 0) return;
        var exes = GameProcess.ExeNames(g).ToList();
        if (exes.Count == 0) return; // we could never tell when it runs

        lock (_lock)
        {
            Reload();
            var old = _entries.FirstOrDefault(e => e.GameId == g.Id);
            if (old is not null)
            {
                list = old.Changes.Where(o => list.All(n => n.Key != o.Key)).Concat(list).ToList();
                backupId = old.BackupId;
            }
            _entries.RemoveAll(e => e.GameId == g.Id);
            _entries.Add(new GuardEntry
            {
                GameId = g.Id, GameName = g.Name, BackupId = backupId, ExeNames = exes,
                MenuFiles = g.ConfigFiles.ToList(), Changes = list,
                QueryExitCode = g.Engine?.AntiCheat is null, ArmedAt = DateTime.Now,
            });
            Save();
        }
    }

    /// <summary>The player restored a backup themselves: nothing left to guard.</summary>
    public void Disarm(string gameId)
    {
        lock (_lock)
        {
            Reload();
            if (_entries.RemoveAll(e => e.GameId == gameId) > 0) Save();
            DropHeld(gameId);
        }
    }

    /// <summary>Starts watching (the tray app). The CLI only arms; it never needs this.</summary>
    public void Start()
    {
        lock (_lock) _timer ??= new Timer(_ => Tick(), null, TimeSpan.FromSeconds(1), Interval);
    }

    /// <summary>One watching step. Public so tests can drive it without a timer.</summary>
    public void Tick()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            List<GuardEntry> entries;
            lock (_lock) { Reload(); entries = _entries.ToList(); }
            if (entries.Count == 0) return;

            var procs = Process.GetProcesses();
            try
            {
                foreach (var e in entries)
                {
                    var names = new HashSet<string>(e.ExeNames, StringComparer.OrdinalIgnoreCase);
                    var mine = procs.Where(p => { try { return names.Contains(p.ProcessName); } catch { return false; } }).ToList();
                    if (mine.Count > 0)
                    {
                        bool first;
                        lock (_lock)
                        {
                            _lastSeen[e.GameId] = DateTime.Now;
                            if (e.QueryExitCode)
                            {
                                var held = _held.TryGetValue(e.GameId, out var h) ? h : _held[e.GameId] = [];
                                // a query-only handle keeps the exit code readable after the process is gone
                                foreach (var p in mine.Where(p => held.All(x => x.Pid != p.Id)))
                                {
                                    var handle = OpenProcess(ProcessQueryLimitedInformation | Synchronize, false, p.Id);
                                    if (handle.IsInvalid) handle.Dispose(); else held.Add((p.Id, handle));
                                }
                            }
                            first = e.FirstSeen is null;
                            if (first) { e.FirstSeen = DateTime.Now; Save(); }
                        }
                        if (first) Started?.Invoke(e);
                    }
                    else if (e.FirstSeen is not null)
                        Evaluate(e);
                }
            }
            finally
            {
                foreach (var p in procs) p.Dispose();
            }
        }
        catch { }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }

    private void Evaluate(GuardEntry e)
    {
        List<(int Pid, SafeProcessHandle Handle)> held;
        DateTime lastSeen;
        lock (_lock)
        {
            held = _held.Remove(e.GameId, out var h) ? h : [];
            lastSeen = _lastSeen.Remove(e.GameId, out var ls) ? ls : e.FirstSeen!.Value;
        }

        int? crashCode = null;
        var end = lastSeen;
        foreach (var (_, h) in held)
        {
            using (h)
            {
                if (!GetExitCodeProcess(h, out var code) || code == StillActive) continue;
                if (IsCrashCode(unchecked((int)code))) crashCode ??= unchecked((int)code);
                if (GetProcessTimes(h, out _, out var exitFt, out _, out _) && exitFt > 0)
                {
                    var exit = DateTime.FromFileTime(exitFt);
                    if (exit > end) end = exit;
                }
            }
        }
        var ran = end - e.FirstSeen!.Value;

        string? reason = crashCode is int cc ? L.T($"أُغلقت اللعبة برمز خطأ 0x{(uint)cc:X8}", $"The game exited with error code 0x{(uint)cc:X8}") : null;
        if (reason is null)
        {
            Thread.Sleep(EventLogDelay);
            reason = FindCrashEvent(e, e.FirstSeen.Value - Interval - TimeSpan.FromSeconds(5));
        }
        if (reason is null && ran < MinRun)
            reason = L.T($"أُغلقت اللعبة بعد {Math.Max(1, ran.TotalSeconds):0} ثانية فقط من تشغيلها", $"The game closed only {Math.Max(1, ran.TotalSeconds):0} seconds after starting");

        GuardResult result;
        if (reason is null)
            result = new(e, GuardOutcome.Confirmed, L.T("عملت دون مشاكل", "Ran without problems"), []);
        else
        {
            try
            {
                _backups.Restore(e.GameId, e.BackupId);
                _states.RemoveApplied(e.GameId, e.Changes.Select(c => c.Key));
                _states.CaptureBaseline(e.GameId, e.MenuFiles); // what we put back is not "the player's change"
                var blocked = _states.RecordFailure(e.GameId, e.Changes, FailuresToBlock);
                result = new(e, GuardOutcome.RolledBack, reason, blocked);
            }
            catch (Exception ex)
            {
                result = new(e, GuardOutcome.RollbackFailed, L.T($"{reason}، وتعذّرت استعادة الإعدادات: {ex.Message}", $"{reason}, and the settings could not be restored: {ex.Message}"), []);
            }
        }

        lock (_lock)
        {
            Reload();
            _entries.RemoveAll(x => x.GameId == e.GameId);
            Save();
        }
        Finished?.Invoke(result);
    }

    /// <summary>NTSTATUS errors (access violation, stack overflow...). Ctrl+C / closing the console is not a crash.</summary>
    public static bool IsCrashCode(int code)
    {
        uint u = unchecked((uint)code);
        return u >= 0xC0000000 && u != 0xC000013A;
    }

    /// <summary>"Application Error" (1000) or "Application Hang" (1002) for one of the game's exes since the launch.</summary>
    private static string? FindCrashEvent(GuardEntry e, DateTime since)
    {
        try
        {
            var xpath = $"*[System[(EventID=1000 or EventID=1002) and TimeCreated[@SystemTime>='{since.ToUniversalTime():yyyy-MM-ddTHH:mm:ss.fffZ}']]]";
            using var reader = new EventLogReader(new EventLogQuery("Application", PathType.LogName, xpath));
            for (var ev = reader.ReadEvent(); ev is not null; ev = reader.ReadEvent())
                using (ev)
                {
                    if (ev.ProviderName is not ("Application Error" or "Application Hang")) continue;
                    var app = ev.Properties.Count > 0 ? ev.Properties[0].Value?.ToString() : null;
                    if (app is null || !e.ExeNames.Contains(Path.GetFileNameWithoutExtension(app), StringComparer.OrdinalIgnoreCase)) continue;
                    return ev.Id == 1002 ? L.T("توقفت اللعبة عن الاستجابة ثم أُغلقت", "The game stopped responding and closed") : L.T("سجّل Windows تعطّلاً للعبة", "Windows logged a crash for the game");
                }
        }
        catch { }
        return null;
    }

    // ---------- guard.json ----------
    private void Reload()
    {
        try
        {
            if (!File.Exists(_path)) { _entries = []; _fileStamp = default; return; }
            var stamp = File.GetLastWriteTimeUtc(_path);
            if (stamp == _fileStamp) return;
            _entries = JsonSerializer.Deserialize<List<GuardEntry>>(File.ReadAllText(_path)) ?? [];
            _fileStamp = stamp;
        }
        catch { }
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_entries, Json));
        File.Move(tmp, _path, overwrite: true);
        _fileStamp = File.GetLastWriteTimeUtc(_path);
    }

    private void DropHeld(string gameId)
    {
        if (_held.Remove(gameId, out var h)) foreach (var (_, handle) in h) handle.Dispose();
        _lastSeen.Remove(gameId);
    }

    // ---------- native: read-only access to the game's process (no memory, no injection) ----------
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x00100000;
    private const uint StillActive = 259;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle h, out uint code);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle h, out long creation, out long exit, out long kernel, out long user);

    public void Dispose()
    {
        lock (_lock)
        {
            _timer?.Dispose();
            _timer = null;
            foreach (var id in _held.Keys.ToList()) DropHeld(id);
        }
    }
}
