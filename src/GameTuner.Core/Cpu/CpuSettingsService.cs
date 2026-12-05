using System.Text.Json;
using System.Text.Json.Serialization;

namespace GameTuner.Core.Cpu;

public sealed class CpuSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _path;

    public CpuSettingsService(string dataDir)
    {
        _path = Path.Combine(dataDir, "cpu-settings.json");
    }

    public CpuSettings Load()
    {
        try
        {
            if (File.Exists(_path))
                return JsonSerializer.Deserialize<CpuSettings>(File.ReadAllText(_path), JsonOptions) ?? new CpuSettings();
        }
        catch { }
        return new CpuSettings();
    }

    public void Save(CpuSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(settings, JsonOptions));
        }
        catch { }
    }
}
