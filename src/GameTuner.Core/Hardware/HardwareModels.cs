namespace GameTuner.Core.Hardware;

public sealed record GpuFeatures(
    string Generation,
    string Upscaler,          // "DLSS", "FSR 4", "FSR 3", "XeSS"
    string NativeAa,          // "DLAA" or "Native AA"
    string FrameGenName,      // "DLSS MFG", "DLSS FG", "FSR FG", "XeSS FG"
    int MaxFrameGen,          // highest supported multiplier (2..4)
    bool HardwareFrameGen,    // vendor FG tied to hardware (DLSS FG / MFG)
    bool Reflex,
    bool AntiLag);

public sealed record GpuInfo(
    string Name,
    string Vendor,
    long VramBytes,
    string? Driver,
    double PerfIndex,
    bool PerfIndexKnown,
    bool Laptop,
    GpuFeatures Features);

public sealed record CpuInfo(string Name, int Cores, int Threads, int MaxClockMhz, double PerfIndex, bool PerfIndexKnown);

public sealed record DisplayInfo(int Width, int Height, int RefreshHz);

public sealed record WindowsGamingInfo(bool? GameMode, bool? HardwareGpuScheduling);

public sealed record HardwareInfo(
    GpuInfo Gpu,
    CpuInfo Cpu,
    long RamBytes,
    int? RamSpeedMhz,
    DisplayInfo Display,
    WindowsGamingInfo Windows,
    double OverallScore,
    string GpuClass,
    string CpuClass,
    List<string> Bottlenecks);
