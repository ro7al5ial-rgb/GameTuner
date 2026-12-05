using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace GameTuner.Core.Cpu;

/// <summary>
/// Reads per-process GPU 3D engine usage from the Windows "GPU Engine" performance counters
/// (the same numbers Task Manager shows). Read-only: it never opens or touches any game process,
/// so it is 100% anti-cheat safe.
/// </summary>
public sealed partial class GpuEngineMonitor : IDisposable
{
    private const uint PDH_FMT_DOUBLE = 0x00000200;
    private const uint PDH_FMT_NOCAP100 = 0x00008000;
    private const uint PDH_MORE_DATA = 0x800007D2;

    [StructLayout(LayoutKind.Explicit)]
    private struct PdhFmtCounterValueItem
    {
        [FieldOffset(0)] public IntPtr Name;
        [FieldOffset(8)] public uint CStatus;
        [FieldOffset(16)] public double DoubleValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr buffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);

    [GeneratedRegex(@"pid_(\d+)_", RegexOptions.IgnoreCase)]
    private static partial Regex PidRegex();

    private IntPtr _query;
    private IntPtr _counter;
    private bool _primed;
    private readonly object _lock = new();

    public bool Available { get; private set; }

    public GpuEngineMonitor()
    {
        try
        {
            if (PdhOpenQuery(null, IntPtr.Zero, out _query) != 0) return;
            if (PdhAddEnglishCounter(_query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _counter) != 0)
            {
                PdhCloseQuery(_query);
                _query = IntPtr.Zero;
                return;
            }
            Available = true;
        }
        catch { Available = false; }
    }

    /// <summary>
    /// Returns GPU 3D engine usage (0-100) per process id. The first call only primes the counter
    /// and returns an empty map (utilization needs two samples).
    /// </summary>
    public Dictionary<int, double> Sample3DUsageByPid()
    {
        var result = new Dictionary<int, double>();
        lock (_lock)
        {
            if (!Available || _query == IntPtr.Zero) return result;
            if (PdhCollectQueryData(_query) != 0) return result;
            if (!_primed) { _primed = true; return result; }

            uint size = 0;
            uint rc = PdhGetFormattedCounterArray(_counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, out _, IntPtr.Zero);
            if (rc != PDH_MORE_DATA || size == 0) return result;

            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                rc = PdhGetFormattedCounterArray(_counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, out uint count, buf);
                if (rc != 0) return result;

                int itemSize = Marshal.SizeOf<PdhFmtCounterValueItem>();
                for (int i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<PdhFmtCounterValueItem>(buf + i * itemSize);
                    if (item.CStatus != 0) continue;
                    string? name = Marshal.PtrToStringUni(item.Name);
                    if (name == null || !name.EndsWith("engtype_3D", StringComparison.OrdinalIgnoreCase)) continue;

                    var m = PidRegex().Match(name);
                    if (!m.Success || !int.TryParse(m.Groups[1].Value, out int pid)) continue;
                    result[pid] = result.GetValueOrDefault(pid) + Math.Max(0, item.DoubleValue);
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        foreach (var pid in result.Keys.ToList())
            result[pid] = Math.Clamp(result[pid], 0, 100);
        return result;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_query != IntPtr.Zero) PdhCloseQuery(_query);
            _query = IntPtr.Zero;
            Available = false;
        }
    }
}
