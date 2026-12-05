using System.Runtime.InteropServices;
using System.Text.Json;

namespace GameTuner.Core.Cpu;

/// <summary>
/// Temporarily caps "Maximum processor state" (PROCTHROTTLEMAX) of the active Windows power plan.
/// 99% switches CPU turbo/boost off, which cuts power draw, heat and fan noise.
/// Uses the official power-plan API only (no drivers, never touches a game process).
/// Original values are written to disk BEFORE any change, so a crash is undone on next start.
/// </summary>
public sealed class ProcessorBoostControl
{
    private static readonly Guid SubProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid ProcThrottleMax = new("bc5038f7-23e0-4960-96da-33abaf5935ec");

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadACValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, out uint value);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadDCValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, out uint value);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteACValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, uint value);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteDCValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, uint value);

    public sealed class SavedScheme
    {
        public Guid Scheme { get; set; }
        public uint Ac { get; set; }
        public uint Dc { get; set; }
    }

    private readonly string _restorePath;
    private readonly object _lock = new();
    private readonly List<SavedScheme> _saved = [];

    public ProcessorBoostControl(string dataDir)
    {
        _restorePath = Path.Combine(dataDir, "shader-quiet-restore.json");
    }

    public bool IsCapped { get { lock (_lock) return _saved.Count > 0; } }

    public static (uint Ac, uint Dc)? ReadMaxState(Guid scheme)
    {
        Guid sub = SubProcessor, set = ProcThrottleMax;
        if (PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref set, out uint ac) != 0) return null;
        if (PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref set, out uint dc) != 0) dc = ac;
        return (ac, dc);
    }

    private static bool WriteMaxState(Guid scheme, uint ac, uint dc)
    {
        Guid sub = SubProcessor, set = ProcThrottleMax;
        bool ok = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref set, ac) == 0;
        PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref set, dc);
        return ok;
    }

    private static void ReapplyIfActive(Guid scheme)
    {
        var active = CpuShieldService.GetActivePowerSchemeGuid();
        if (active == scheme) CpuNative.PowerSetActiveScheme(IntPtr.Zero, ref scheme);
    }

    /// <summary>
    /// Caps the currently active plan to <paramref name="maxPercent"/>. Safe to call every tick:
    /// if another feature switched the plan meanwhile, the new plan gets capped (and remembered) too.
    /// </summary>
    public bool Cap(int maxPercent)
    {
        uint target = (uint)Math.Clamp(maxPercent, 50, 99);
        var active = CpuShieldService.GetActivePowerSchemeGuid();
        if (active == null) return false;

        lock (_lock)
        {
            if (_saved.Any(s => s.Scheme == active.Value)) return true;

            var cur = ReadMaxState(active.Value);
            if (cur == null) return false;
            if (cur.Value.Ac <= target && cur.Value.Dc <= target) return true; // already quiet, nothing to do

            _saved.Add(new SavedScheme { Scheme = active.Value, Ac = cur.Value.Ac, Dc = cur.Value.Dc });
            PersistLocked(); // write the undo record before changing anything

            if (!WriteMaxState(active.Value, Math.Min(cur.Value.Ac, target), Math.Min(cur.Value.Dc, target)))
            {
                _saved.RemoveAt(_saved.Count - 1);
                PersistLocked();
                return false;
            }
            ReapplyIfActive(active.Value);
            return true;
        }
    }

    /// <summary>Puts every plan we touched back to its original values.</summary>
    public void Restore()
    {
        lock (_lock)
        {
            foreach (var s in _saved)
            {
                try
                {
                    WriteMaxState(s.Scheme, s.Ac, s.Dc);
                    ReapplyIfActive(s.Scheme);
                }
                catch { }
            }
            _saved.Clear();
            PersistLocked();
        }
    }

    /// <summary>Undo a cap left behind by a crash or forced shutdown. Call once at startup.</summary>
    public bool RecoverAfterCrash()
    {
        try
        {
            if (!File.Exists(_restorePath)) return false;
            var list = JsonSerializer.Deserialize<List<SavedScheme>>(File.ReadAllText(_restorePath)) ?? [];
            lock (_lock)
            {
                _saved.Clear();
                _saved.AddRange(list);
            }
            Restore();
            return list.Count > 0;
        }
        catch { return false; }
    }

    private void PersistLocked()
    {
        try
        {
            if (_saved.Count == 0)
            {
                if (File.Exists(_restorePath)) File.Delete(_restorePath);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(_restorePath)!);
            AtomicFile.WriteAllText(_restorePath, JsonSerializer.Serialize(_saved));
        }
        catch { }
    }
}
