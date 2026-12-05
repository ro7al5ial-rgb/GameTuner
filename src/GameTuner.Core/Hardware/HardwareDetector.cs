using System.Management;
using Microsoft.Win32;

namespace GameTuner.Core.Hardware;

public static class HardwareDetector
{
    private sealed record RawGpu(string Name, string? Driver, long WmiRam, int W, int H, int Hz);

    public static HardwareInfo Detect(HardwareDatabase db)
    {
        var raws = Query("SELECT Name, DriverVersion, AdapterRAM, CurrentHorizontalResolution, CurrentVerticalResolution, CurrentRefreshRate FROM Win32_VideoController",
            o => new RawGpu(
                Str(o["Name"]) ?? "Unknown GPU",
                Str(o["DriverVersion"]),
                ToLong(o["AdapterRAM"]),
                (int)ToLong(o["CurrentHorizontalResolution"]),
                (int)ToLong(o["CurrentVerticalResolution"]),
                (int)ToLong(o["CurrentRefreshRate"])));

        var vramByName = ReadRegistryVram();

        var gpus = raws.Select(r => BuildGpu(r, db, vramByName)).ToList();
        // the strongest card is the one games should be tuned for: built-in graphics never win over a dedicated card
        var gpu = gpus.OrderByDescending(g => !IsIntegrated(g.Name, g.VramBytes))
                      .ThenByDescending(g => g.PerfIndex)
                      .ThenByDescending(g => g.VramBytes)
                      .FirstOrDefault();

        var display = raws.Where(r => r.W > 0)
                          .OrderByDescending(r => gpu is not null && r.Name == gpu.Name)
                          .Select(r => new DisplayInfo(r.W, r.H, r.Hz > 1 ? r.Hz : 60))
                          .FirstOrDefault() ?? new DisplayInfo(1920, 1080, 60);

        var gpuInfo = gpu ?? new GpuInfo("Unknown GPU", "?", 0, null, 50, false, false,
                                               HardwareDatabase.FeaturesFor("?", "?"));

        var cpu = Query("SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed FROM Win32_Processor",
            o => (Name: (Str(o["Name"]) ?? "Unknown CPU").Trim(),
                  Cores: (int)ToLong(o["NumberOfCores"]),
                  Threads: (int)ToLong(o["NumberOfLogicalProcessors"]),
                  Clock: (int)ToLong(o["MaxClockSpeed"]))).FirstOrDefault();
        cpu.Name ??= "Unknown CPU";
        var cpuEntry = db.MatchCpu(cpu.Name);
        var cpuIndex = cpuEntry?.Index ?? Math.Clamp(25 + cpu.Cores * 4 + (cpu.Clock - 3000) / 100.0, 15, 80);
        var cpuInfo = new CpuInfo(cpu.Name, cpu.Cores, cpu.Threads, cpu.Clock, cpuIndex, cpuEntry is not null);

        long ram = Query("SELECT TotalPhysicalMemory FROM Win32_ComputerSystem", o => ToLong(o["TotalPhysicalMemory"])).FirstOrDefault();
        int? ramSpeed = Query("SELECT ConfiguredClockSpeed FROM Win32_PhysicalMemory", o => (int)ToLong(o["ConfiguredClockSpeed"]))
                        .DefaultIfEmpty(0).Max() is var sp && sp > 0 ? sp : (int?)null;

        var windows = new WindowsGamingInfo(ReadGameMode(), ReadHags());

        string gpuClass = gpuInfo.PerfIndex switch { >= 150 => "enthusiast", >= 100 => "high", >= 60 => "mid", _ => "entry" };
        string cpuClass = cpuInfo.PerfIndex switch { >= 92 => "enthusiast", >= 78 => "high", >= 60 => "mid", _ => "entry" };

        var bottlenecks = new List<string>();
        int Rank(string c) => c switch { "enthusiast" => 3, "high" => 2, "mid" => 1, _ => 0 };
        if (Rank(cpuClass) < Rank(gpuClass) - 1) bottlenecks.Add("cpu");
        if (Rank(gpuClass) < Rank(cpuClass) - 1) bottlenecks.Add("gpu");
        double ramGb = ram / 1024.0 / 1024 / 1024;
        if (ramGb > 0 && ramGb < 15.5) bottlenecks.Add("ram");
        double vramGb = gpuInfo.VramBytes / 1024.0 / 1024 / 1024;
        if (vramGb > 0 && vramGb < 7.5 && display.Width >= 2560) bottlenecks.Add("vram");

        double overall = gpuInfo.PerfIndex / 162.0 * 75 + cpuInfo.PerfIndex / 100.0 * 25; // RTX 5080 + 9800X3D ≈ 100

        return new HardwareInfo(gpuInfo, cpuInfo, ram, ramSpeed, display, windows, Math.Round(overall, 1),
                                gpuClass, cpuClass, bottlenecks);
    }

    private static GpuInfo BuildGpu(RawGpu r, HardwareDatabase db, Dictionary<string, long> vram)
    {
        var entry = db.MatchGpu(r.Name);
        bool laptop = r.Name.Contains("Laptop", StringComparison.OrdinalIgnoreCase) ||
                      r.Name.Contains("Mobile", StringComparison.OrdinalIgnoreCase);
        string vendor = entry?.Vendor ??
            (r.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ? "NVIDIA" :
             r.Name.Contains("AMD", StringComparison.OrdinalIgnoreCase) || r.Name.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ? "AMD" :
             r.Name.Contains("Intel", StringComparison.OrdinalIgnoreCase) ? "Intel" : "?");
        long bytes = vram.TryGetValue(r.Name, out var v) && v > 0 ? v : r.WmiRam;
        double index = entry is not null ? entry.Index * (laptop ? 0.7 : 1.0) : EstimateIndex(r.Name, bytes);
        var features = HardwareDatabase.FeaturesFor(vendor, entry?.Series ?? "?");
        return new GpuInfo(r.Name, vendor, bytes, r.Driver, index, entry is not null, laptop, features);
    }

    /// <summary>Graphics built into the processor (shares the system memory).</summary>
    public static bool IsIntegrated(string name, long vramBytes) =>
        System.Text.RegularExpressions.Regex.IsMatch(name,
            @"\b\d{3}M\b|Radeon\(TM\) Graphics|^AMD Radeon Graphics$|Vega \d+ Graphics|\bUHD\b|\bIris\b|\bHD Graphics\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase) ||
        (vramBytes > 0 && vramBytes < 1L << 30 && !name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));

    /// <summary>A rough index for a card missing from the list: built-in graphics low, dedicated cards by their memory.</summary>
    public static double EstimateIndex(string name, long vramBytes)
    {
        if (IsIntegrated(name, vramBytes)) return 6;
        double gb = vramBytes / 1024.0 / 1024 / 1024;
        double index = Math.Clamp(10 + gb * 6, 20, 70);
        return name.Contains("Laptop", StringComparison.OrdinalIgnoreCase) ? index * 0.7 : index;
    }

    /// <summary>WMI AdapterRAM caps at 4 GB, so read the real size from the display class registry keys.</summary>
    private static Dictionary<string, long> ReadRegistryVram()
    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls is null) return result;
            foreach (var sub in cls.GetSubKeyNames().Where(n => n.All(char.IsDigit)))
            {
                try
                {
                    using var k = cls.OpenSubKey(sub);
                    if (k?.GetValue("DriverDesc") is not string desc) continue;
                    long size = k.GetValue("HardwareInformation.qwMemorySize") switch
                    {
                        long l => l,
                        byte[] b when b.Length >= 8 => BitConverter.ToInt64(b, 0),
                        _ => k.GetValue("HardwareInformation.MemorySize") switch
                        {
                            int i => (uint)i,
                            byte[] b when b.Length >= 4 => BitConverter.ToUInt32(b, 0),
                            _ => 0,
                        },
                    };
                    if (size > 0 && (!result.TryGetValue(desc, out var cur) || size > cur)) result[desc] = size;
                }
                catch { /* access denied on some subkeys */ }
            }
        }
        catch { }
        return result;
    }

    private static bool? ReadGameMode()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\GameBar");
            return k?.GetValue("AutoGameModeEnabled") is int v ? v != 0 : true; // absent = on by default
        }
        catch { return null; }
    }

    private static bool? ReadHags()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers");
            return k?.GetValue("HwSchMode") is int v ? v == 2 : null;
        }
        catch { return null; }
    }

    internal static List<T> Query<T>(string wql, Func<ManagementBaseObject, T> map, string scope = @"root\cimv2")
    {
        var list = new List<T>();
        try
        {
            using var searcher = new ManagementObjectSearcher(scope, wql);
            foreach (var o in searcher.Get())
                using (o) { try { list.Add(map(o)); } catch { } }
        }
        catch { }
        return list;
    }

    internal static string? Str(object? o) => o?.ToString();
    internal static long ToLong(object? o) => o switch
    {
        null => 0,
        uint u => u,
        int i => i,
        ulong ul => (long)ul,
        long l => l,
        ushort us => us,
        _ => long.TryParse(o.ToString(), out var v) ? v : 0,
    };

    /// <summary>Returns "SSD", "HDD", "NVMe" or null for the physical disk behind a drive letter.</summary>
    public static string? DriveMediaType(char driveLetter)
    {
        const string scope = @"root\Microsoft\Windows\Storage";
        var disk = Query($"SELECT DiskNumber FROM MSFT_Partition WHERE DriveLetter = '{char.ToUpperInvariant(driveLetter)}'",
                         o => ToLong(o["DiskNumber"]), scope).Cast<long?>().FirstOrDefault();
        if (disk is null) return null;
        var info = Query($"SELECT MediaType, BusType FROM MSFT_PhysicalDisk WHERE DeviceId = '{disk}'",
                         o => (Media: ToLong(o["MediaType"]), Bus: ToLong(o["BusType"])), scope).FirstOrDefault();
        if (info.Bus == 17) return "NVMe";
        return info.Media switch { 3 => "HDD", 4 => "SSD", _ => null };
    }
}
