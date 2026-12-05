using System.Runtime.InteropServices;

namespace GameTuner.Core.Cpu;

/// <summary>
/// Reads the real CPU core topology using Windows GetSystemCpuSetInformation API:
/// detects Intel Hybrid P-Cores vs E-Cores (via EfficiencyClass) and AMD Multi-CCD (via LastLevelCacheIndex).
/// </summary>
public static class CpuTopologyService
{
    public static CpuTopologyInfo Detect()
    {
        try
        {
            CpuNative.GetSystemCpuSetInformation(IntPtr.Zero, 0, out uint len, IntPtr.Zero, 0);
            if (len == 0 || len > 1024 * 1024)
                return Fallback();

            IntPtr buf = Marshal.AllocHGlobal((int)len);
            try
            {
                if (!CpuNative.GetSystemCpuSetInformation(buf, len, out uint actualLen, IntPtr.Zero, 0))
                    return Fallback();

                var raw = new List<(uint Id, byte Logical, byte Core, byte Llc, byte EffClass)>();
                int offset = 0;
                while (offset + 32 <= actualLen)
                {
                    uint size = (uint)Marshal.ReadInt32(buf, offset);
                    int type = Marshal.ReadInt32(buf, offset + 4);
                    if (size < 24 || offset + size > actualLen) break;

                    // Type 0 == CpuSetInformation
                    if (type == 0)
                    {
                        uint id = (uint)Marshal.ReadInt32(buf, offset + 8);
                        // Offset 12: Group (ushort), 14: LogicalProcessorIndex (byte), 15: CoreIndex (byte),
                        // 16: LastLevelCacheIndex (byte), 17: NumaNodeIndex (byte), 18: EfficiencyClass (byte)
                        byte logical = Marshal.ReadByte(buf, offset + 14);
                        byte core = Marshal.ReadByte(buf, offset + 15);
                        byte llc = Marshal.ReadByte(buf, offset + 16);
                        byte effClass = Marshal.ReadByte(buf, offset + 18);
                        raw.Add((id, logical, core, llc, effClass));
                    }

                    offset += (int)size;
                }

                if (raw.Count == 0) return Fallback();

                byte maxEff = raw.Max(r => r.EffClass);
                byte minEff = raw.Min(r => r.EffClass);
                bool isHybrid = maxEff > minEff;

                var distinctLlc = raw.Select(r => r.Llc).Distinct().OrderBy(x => x).ToList();
                byte primaryLlc = distinctLlc.FirstOrDefault();

                var arch = isHybrid
                    ? CpuArchitectureKind.IntelHybrid
                    : distinctLlc.Count > 1
                        ? CpuArchitectureKind.AmdMultiCcd
                        : CpuArchitectureKind.Standard;

                var cores = new List<CpuCoreUnit>(raw.Count);
                var pIds = new List<uint>();
                var eIds = new List<uint>();
                var ccd0Ids = new List<uint>();

                foreach (var r in raw.OrderBy(x => x.Logical))
                {
                    bool isP = !isHybrid || r.EffClass == maxEff;
                    bool isPrimaryCcd = r.Llc == primaryLlc;
                    if (isP) pIds.Add(r.Id); else eIds.Add(r.Id);
                    if (isPrimaryCcd) ccd0Ids.Add(r.Id);

                    cores.Add(new CpuCoreUnit
                    {
                        CpuSetId = r.Id,
                        LogicalIndex = r.Logical,
                        CoreIndex = r.Core,
                        LastLevelCacheIndex = r.Llc,
                        EfficiencyClass = r.EffClass,
                        IsPerformanceCore = isP,
                        IsPrimaryCcd = isPrimaryCcd
                    });
                }

                int physicalCores = raw.Select(r => r.Core).Distinct().Count();

                return new CpuTopologyInfo
                {
                    Architecture = arch,
                    TotalLogicalCores = raw.Count,
                    TotalPhysicalCores = physicalCores > 0 ? physicalCores : raw.Count,
                    PerformanceLogicalCount = pIds.Count,
                    EfficiencyLogicalCount = eIds.Count,
                    CcdCount = distinctLlc.Count,
                    PerformanceCpuSetIds = pIds,
                    EfficiencyCpuSetIds = eIds,
                    PrimaryCcdCpuSetIds = ccd0Ids,
                    Cores = cores
                };
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        catch
        {
            return Fallback();
        }
    }

    private static CpuTopologyInfo Fallback()
    {
        int count = Math.Max(1, Environment.ProcessorCount);
        return new CpuTopologyInfo
        {
            Architecture = CpuArchitectureKind.Standard,
            TotalLogicalCores = count,
            TotalPhysicalCores = count,
            PerformanceLogicalCount = count,
            CcdCount = 1
        };
    }
}
