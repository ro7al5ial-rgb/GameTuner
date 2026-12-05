using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GameTuner.Core.Hardware;

/// <summary>Approximate GPU/CPU performance table plus fuzzy name matching.</summary>
public sealed class HardwareDatabase
{
    public sealed record GpuEntry(string Name, string Vendor, string Series, double Index);
    public sealed record CpuEntry(string Name, double Index);

    private readonly List<(string Norm, GpuEntry Entry)> _gpus;
    private readonly List<(Regex Rx, CpuEntry Entry)> _cpus;

    private HardwareDatabase(List<GpuEntry> gpus, List<CpuEntry> cpus)
    {
        _gpus = gpus.Select(g => (NormalizeGpu(g.Name), g))
                    .OrderByDescending(t => t.Item1.Length)
                    .ToList();
        _cpus = cpus.OrderByDescending(c => c.Name.Length)
                    .Select(c => (new Regex(@"(?<![0-9])" + Regex.Escape(c.Name.ToUpperInvariant()) + @"(?![0-9])"), c))
                    .ToList();
    }

    public static HardwareDatabase Load()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("GameTuner.Core.Data.hardware.json")
                      ?? throw new InvalidOperationException("hardware.json resource missing");
        using var doc = JsonDocument.Parse(s);
        var gpus = doc.RootElement.GetProperty("gpus").EnumerateArray()
            .Select(e => new GpuEntry(e.GetProperty("n").GetString()!, e.GetProperty("v").GetString()!,
                                      e.GetProperty("s").GetString()!, e.GetProperty("i").GetDouble()))
            .ToList();
        var cpus = doc.RootElement.GetProperty("cpus").EnumerateArray()
            .Select(e => new CpuEntry(e.GetProperty("n").GetString()!, e.GetProperty("i").GetDouble()))
            .ToList();
        return new HardwareDatabase(gpus, cpus);
    }

    private static readonly string[] NoiseWords =
        ["NVIDIA", "GEFORCE", "AMD", "RADEON", "INTEL", "ARC", "GRAPHICS", "SERIES", "VIDEO", "CARD"];

    public static string NormalizeGpu(string s)
    {
        s = s.ToUpperInvariant();
        s = Regex.Replace(s, @"\((TM|R)\)|™|®", " ");
        foreach (var w in NoiseWords) s = Regex.Replace(s, $@"\b{w}\b", " ");
        // split letter/digit boundaries so "GTX1060" == "GTX 1060" and "6800XT" == "6800 XT"
        s = Regex.Replace(s, @"(?<=[A-Z])(?=\d)|(?<=\d)(?=[A-Z])", " ");
        s = Regex.Replace(s, @"[^A-Z0-9]+", " ").Trim();
        return s;
    }

    /// <summary>All GPUs mentioned in a free text (e.g. a Steam requirements line), longest names first.</summary>
    public List<GpuEntry> MatchGpus(string? text)
    {
        var found = new List<GpuEntry>();
        if (string.IsNullOrWhiteSpace(text)) return found;
        var norm = " " + NormalizeGpu(text) + " ";
        foreach (var (n, e) in _gpus)
        {
            var rx = new Regex(@"(?<![A-Z0-9])" + Regex.Escape(n) + @"(?![A-Z0-9])");
            Match m;
            while ((m = rx.Match(norm)).Success)
            {
                found.Add(e);
                norm = norm[..m.Index] + new string(' ', m.Length) + norm[(m.Index + m.Length)..];
            }
        }
        return found;
    }

    public GpuEntry? MatchGpu(string name) => MatchGpus(name).FirstOrDefault();

    public CpuEntry? MatchCpu(string name)
    {
        var up = name.ToUpperInvariant();
        foreach (var (rx, e) in _cpus)
            if (rx.IsMatch(up)) return e;
        return null;
    }

    public static GpuFeatures FeaturesFor(string vendor, string series) => (vendor, series) switch
    {
        ("NVIDIA", "RTX50") => new("RTX 50", "DLSS", "DLAA", "DLSS MFG", 4, true, true, false),
        ("NVIDIA", "RTX40") => new("RTX 40", "DLSS", "DLAA", "DLSS FG", 2, true, true, false),
        ("NVIDIA", "RTX30") => new("RTX 30", "DLSS", "DLAA", "FSR FG", 2, false, true, false),
        ("NVIDIA", "RTX20") => new("RTX 20", "DLSS", "DLAA", "FSR FG", 2, false, true, false),
        ("NVIDIA", _) => new("GTX", "FSR 3", "Native AA", "FSR FG", 2, false, true, false),
        ("AMD", "RX9000") => new("RX 9000", "FSR 4", "Native AA", "FSR FG", 2, false, false, true),
        ("AMD", _) => new(series, "FSR 3", "Native AA", "FSR FG", 2, false, false, true),
        (_, "iGPU") => new("iGPU", "FSR 3", "Native AA", "FSR FG", 2, false, false, vendor == "AMD"),
        ("Intel", _) => new("Arc", "XeSS", "Native AA", "XeSS FG", 2, true, false, false),
        _ => new("?", "FSR 3", "Native AA", "FSR FG", 2, false, false, false),
    };
}
