using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using GameTuner.Core.Writing;
using Microsoft.Win32;

namespace GameTuner.Core.Safety;

/// <summary>One value GameTuner wrote, so we can later tell whether the player changed it.</summary>
public sealed class AppliedValue
{
    public required ChangeTarget Target { get; init; }
    public required string File { get; init; }
    public required string Section { get; init; }
    public required string Key { get; init; }
    public string? Inner { get; init; }
    public required string Value { get; init; }
    public required string SettingId { get; init; }   // "MotionBlur" or "quality:sg.ShadowQuality"
    public bool EngineLevel { get; init; }
    public DateTime At { get; init; }
}

/// <summary>A setting the player changed themselves after GameTuner set it. GameTuner never touches it again.</summary>
public sealed class PlayerOverride
{
    public required string SettingId { get; init; }
    public required string Detail { get; init; }
    public DateTime At { get; init; }
    /// <summary>The play mode it was made in ("Competitive"...). Null = older records, they count in every mode.</summary>
    public string? Mode { get; init; }
}

/// <summary>A value as it was before a non-balanced play mode changed it, so going back to balanced can put it back.</summary>
public sealed class PreModeValue
{
    public required ChangeTarget Target { get; init; }
    public required string File { get; init; }
    public required string Section { get; init; }
    public required string Key { get; init; }
    public string? Inner { get; init; }
    public string? Value { get; init; }      // null = the line did not exist
    public required string SettingId { get; init; }
}

/// <summary>A game update GameTuner noticed.</summary>
public sealed class GameUpdateEvent
{
    public DateTime At { get; init; }
    public string? From { get; init; }
    public required string To { get; init; }
    public List<string> Lost { get; init; } = [];          // our values the update wiped
    public List<string> NewSettings { get; init; } = [];   // settings that appeared with the update
}

/// <summary>A change that broke the game's launch <see cref="CrashGuard.FailuresToBlock"/> times. Never applied again to this game.</summary>
public sealed class BlockedChange
{
    public required string Key { get; init; }
    public required string Detail { get; init; }
    public DateTime At { get; init; }
}

public sealed class GameState
{
    public List<AppliedValue> Applied { get; set; } = [];
    public List<PlayerOverride> Overrides { get; set; } = [];
    public bool EngineReverted { get; set; }

    /// <summary>Change key → how many guarded launches it was part of that failed.</summary>
    public Dictionary<string, int> FailCounts { get; set; } = [];
    public List<BlockedChange> Blocked { get; set; } = [];

    public bool IsBlocked(string key) => Blocked.Any(b => b.Key == key);

    /// <summary>Menu-level values as they were after our last apply ("file|section|key" → value). Any later difference = the player.</summary>
    public Dictionary<string, string> Baseline { get; set; } = [];

    /// <summary>The play mode of the values we last wrote. The player's in-game changes are remembered per mode.</summary>
    public string? LastMode { get; set; }
    /// <summary>The mode being planned right now (not saved). Falls back to <see cref="LastMode"/>.</summary>
    [JsonIgnore] public string? ActiveMode { get; set; }

    public Dictionary<string, PreModeValue> PreMode { get; set; } = [];

    /// <summary>Game version as last seen ("steam:12345" or a fingerprint of its exe files).</summary>
    public string? Version { get; set; }
    public List<GameUpdateEvent> Updates { get; set; } = [];

    public bool OverrideApplies(PlayerOverride o)
    {
        var mode = ActiveMode ?? LastMode;
        return o.Mode is null || mode is null || o.Mode.Equals(mode, StringComparison.OrdinalIgnoreCase);
    }

    public bool IsOverridden(string settingId) =>
        Overrides.Any(o => o.SettingId.Equals(settingId, StringComparison.OrdinalIgnoreCase) && OverrideApplies(o));
}

public sealed class GameStateStore(string dir)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    private string PathFor(string gameId) => System.IO.Path.Combine(dir, Regex.Replace(gameId, @"[^\w\-]+", "_") + ".json");

    public GameState Load(string gameId)
    {
        try { var p = PathFor(gameId); if (File.Exists(p)) return JsonSerializer.Deserialize<GameState>(File.ReadAllText(p), Json) ?? new(); }
        catch (Exception ex) { ErrorLog.Write(ex, "Unreadable game state for " + gameId); }
        return new GameState();
    }

    public void Save(string gameId, GameState s)
    {
        Directory.CreateDirectory(dir);
        AtomicFile.WriteAllText(PathFor(gameId), JsonSerializer.Serialize(s, Json));
    }

    /// <summary>
    /// Compares what we wrote with what is there now. A menu-level value that differs = the player changed it
    /// (becomes a permanent override). An engine-level value that vanished = the game rewrote Engine.ini.
    /// </summary>
    public GameState Refresh(string gameId)
    {
        var s = Load(gameId);
        bool changed = false;
        foreach (var a in s.Applied.ToList())
        {
            var now = ReadCurrent(a);
            if (now == a.Value) continue;
            s.Applied.Remove(a);
            changed = true;
            if (a.EngineLevel) { s.EngineReverted = true; continue; }
            if (!s.IsOverridden(a.SettingId))
                s.Overrides.Add(new PlayerOverride
                {
                    SettingId = a.SettingId,
                    Detail = $"{a.Key}{(a.Inner is null ? "" : "." + a.Inner)}: {a.Value} → {now ?? L.T("(محذوف)", "(removed)")}",
                    At = DateTime.Now, Mode = s.LastMode,
                });
        }

        // anything else the player changed in-game since our last apply (e.g. shadows): remember it as their choice
        if (s.Baseline.Count > 0)
        {
            var now = Snapshot(s.Baseline.Keys.Select(k => k.Split('|')[0]).Distinct(StringComparer.OrdinalIgnoreCase));
            foreach (var (k, old) in s.Baseline)
            {
                if (!now.TryGetValue(k, out var cur) || cur.Value == old) continue;
                if (!s.IsOverridden(cur.SettingId))
                    s.Overrides.Add(new PlayerOverride
                    {
                        SettingId = cur.SettingId,
                        Detail = $"{k.Split('|')[2]}: {old} → {cur.Value}",
                        At = DateTime.Now, Mode = s.LastMode,
                    });
                changed = true;
            }
            if (changed) s.Baseline = now.ToDictionary(kv => kv.Key, kv => kv.Value.Value);
        }
        if (changed) Save(gameId, s);
        return s;
    }

    public void RecordApplied(string gameId, IEnumerable<SettingChange> changes)
    {
        var s = Load(gameId);
        foreach (var c in changes)
        {
            s.Applied.RemoveAll(a => Same(a, c));
            if (c.Target == ChangeTarget.IniRemove) continue;
            s.Applied.Add(new AppliedValue
            {
                Target = c.Target, File = c.File, Section = c.Section, Key = c.Key, Inner = c.Inner, Value = c.NewValue,
                SettingId = c.SettingId ?? c.Key, EngineLevel = c.EngineLevel, At = DateTime.Now,
            });
        }
        if (changes.Any(c => c.EngineLevel)) s.EngineReverted = false;
        Save(gameId, s);
    }

    /// <summary>After a restore nothing we wrote is in place anymore; overrides are kept.</summary>
    /// <summary>Remembers the current menu-level values so later in-game changes can be detected.</summary>
    public void CaptureBaseline(string gameId, IEnumerable<string> menuFiles)
    {
        var s = Load(gameId);
        s.Baseline = Snapshot(menuFiles).ToDictionary(kv => kv.Key, kv => kv.Value.Value);
        Save(gameId, s);
    }

    /// <summary>Settings GameTuner understands (on/off effects + Unreal quality groups) in the given INI files.</summary>
    private static Dictionary<string, (string Value, string SettingId)> Snapshot(IEnumerable<string> files)
    {
        var result = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files.Where(File.Exists))
        {
            if (Path.GetExtension(f).ToLowerInvariant() is ".json" or ".xml") continue;
            if (Path.GetFileName(f).Equals("Engine.ini", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var e in Settings.ConfigReaders.ReadFile(f))
            {
                string? id = Settings.SettingClassifier.MatchToggle(e.Key, e.Value) is var (feat, _) ? feat.ToString()
                           : Settings.SettingClassifier.IsScalabilityQualityKey(e.Key) ? "quality:" + e.Key
                           : Writing.FpsUnlocker.IsCapKey(e.Key) ? Writing.FpsUnlocker.SettingId
                           : null;
                if (id is null) continue;
                result[$"{f}|{e.Section}|{e.Key}"] = (e.Value, id);
            }
        }
        return result;
    }

    public void ClearApplied(string gameId)
    {
        var s = Load(gameId);
        s.Applied.Clear();
        s.EngineReverted = false;
        Save(gameId, s);
    }

    /// <summary>The crash guard put these values back: forget that we wrote them (so they don't look like the player's change).</summary>
    public void RemoveApplied(string gameId, IEnumerable<string> keys)
    {
        var set = keys.ToHashSet();
        var s = Load(gameId);
        if (s.Applied.RemoveAll(a => set.Contains(CrashGuard.KeyOf(a.SettingId, a.Inner, a.Value))) > 0) Save(gameId, s);
    }

    /// <summary>Counts a failed launch against each change. Returns the details of changes that just became blocked.</summary>
    public List<string> RecordFailure(string gameId, IEnumerable<GuardedChange> changes, int threshold)
    {
        var s = Load(gameId);
        var newly = new List<string>();
        foreach (var c in changes)
        {
            int n = s.FailCounts[c.Key] = s.FailCounts.GetValueOrDefault(c.Key) + 1;
            if (n < threshold || s.IsBlocked(c.Key)) continue;
            s.Blocked.Add(new BlockedChange { Key = c.Key, Detail = c.Detail, At = DateTime.Now });
            newly.Add(c.Detail);
        }
        Save(gameId, s);
        return newly;
    }

    /// <summary>The player wants to try the blocked changes again.</summary>
    public void Unblock(string gameId)
    {
        var s = Load(gameId);
        s.Blocked.Clear();
        s.FailCounts.Clear();
        Save(gameId, s);
    }

    /// <summary>
    /// Compares the game's version with the last one seen. After an update, values the update wiped are no longer ours
    /// and do not count as the player's change, and settings that appeared are reported. Must run before <see cref="Refresh"/>.
    /// </summary>
    public UpdateCheck? CheckUpdate(Scanning.GameRecord g)
    {
        var v = Games.UpdateDetector.CurrentVersion(g);
        if (v is null) return null;
        var s = Load(g.Id);
        if (s.Version == v) return null;
        if (s.Version is null) { s.Version = v; Save(g.Id, s); return null; } // first time: just remember it

        var lost = s.Applied.Where(a => ReadCurrent(a) != a.Value).ToList();
        foreach (var a in lost) s.Applied.Remove(a);
        var now = Snapshot(g.ConfigFiles);
        var newKeys = s.Baseline.Count == 0 ? [] : now.Keys.Where(k => !s.Baseline.ContainsKey(k)).Select(k => k.Split('|')[2]).ToList();
        if (s.Baseline.Count > 0) s.Baseline = now.ToDictionary(kv => kv.Key, kv => kv.Value.Value);

        var ev = new GameUpdateEvent
        {
            At = DateTime.Now, From = s.Version, To = v,
            Lost = lost.Select(a => $"{a.Key}{(a.Inner is null ? "" : "." + a.Inner)}={a.Value}").ToList(),
            NewSettings = newKeys,
        };
        s.Updates.Insert(0, ev);
        if (s.Updates.Count > 10) s.Updates.RemoveRange(10, s.Updates.Count - 10);
        s.Version = v;
        Save(g.Id, s);
        return new UpdateCheck(g, ev);
    }

    public void SetLastMode(string gameId, string mode)
    {
        var s = Load(gameId);
        if (s.LastMode == mode) return;
        s.LastMode = mode;
        Save(gameId, s);
    }

    /// <summary>Before a non-balanced mode writes a line, remember what was there (only the first time).</summary>
    public void CapturePreMode(string gameId, IEnumerable<SettingChange> changes)
    {
        var s = Load(gameId);
        bool changed = false;
        foreach (var c in changes)
        {
            var k = PreModeKey(c.File, c.Section, c.Key, c.Inner);
            if (s.PreMode.ContainsKey(k)) continue;
            s.PreMode[k] = new PreModeValue
            {
                Target = c.Target == ChangeTarget.IniRemove ? ChangeTarget.IniPlain : c.Target,
                File = c.File, Section = c.Section, Key = c.Key, Inner = c.Inner, Value = c.OldValue,
                SettingId = c.SettingId ?? c.Key,
            };
            changed = true;
        }
        if (changed) Save(gameId, s);
    }

    /// <summary>Forgets pre-mode values that are back in place (restored, or the line now has them again).</summary>
    public void PrunePreMode(string gameId)
    {
        var s = Load(gameId);
        int n = 0;
        foreach (var (k, pm) in s.PreMode.ToList())
            if (ReadValue(pm.Target, pm.File, pm.Section, pm.Key, pm.Inner) == pm.Value) { s.PreMode.Remove(k); n++; }
        if (n > 0) Save(gameId, s);
    }

    public static string PreModeKey(string file, string section, string key, string? inner) =>
        $"{file}|{section}|{key}|{inner}".ToLowerInvariant();

    public void RemoveOverride(string gameId, string settingId)
    {
        var s = Load(gameId);
        if (s.Overrides.RemoveAll(o => o.SettingId.Equals(settingId, StringComparison.OrdinalIgnoreCase)) > 0) Save(gameId, s);
    }

    public void ClearOverrides(string gameId)
    {
        var s = Load(gameId);
        s.Overrides.Clear();
        Save(gameId, s);
    }

    public bool WeWrote(string gameId, string file, string section, string key) =>
        Load(gameId).Applied.Any(a => a.File.Equals(file, StringComparison.OrdinalIgnoreCase) &&
                                      a.Section.Equals(section, StringComparison.OrdinalIgnoreCase) &&
                                      a.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    private static bool Same(AppliedValue a, SettingChange c) =>
        a.File.Equals(c.File, StringComparison.OrdinalIgnoreCase) && a.Section.Equals(c.Section, StringComparison.OrdinalIgnoreCase) &&
        a.Key.Equals(c.Key, StringComparison.OrdinalIgnoreCase) && string.Equals(a.Inner, c.Inner, StringComparison.OrdinalIgnoreCase);

    private static string? ReadCurrent(AppliedValue a) => ReadValue(a.Target, a.File, a.Section, a.Key, a.Inner);

    /// <summary>The value on disk / in the registry right now (null if missing).</summary>
    public static string? ReadValue(ChangeTarget target, string file, string section, string key, string? inner)
    {
        try
        {
            if (target == ChangeTarget.Registry)
            {
                using var k = Registry.CurrentUser.OpenSubKey(file);
                return k?.GetValue(key)?.ToString();
            }
            if (!File.Exists(file)) return null;
            var doc = IniDocument.Load(file);
            return target switch
            {
                ChangeTarget.IniStruct => doc.GetStructField(section, key, inner!),
                ChangeTarget.IniTuple => doc.GetTupleField(section, key, inner!),
                _ => doc.Get(section, key),
            };
        }
        catch { return null; }
    }
}
