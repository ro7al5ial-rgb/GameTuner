using System.Runtime.InteropServices;
using System.Text.Json;
using GameTuner.Core.Hardware;
using GameTuner.Core.Scanning;
using Microsoft.Win32;

namespace GameTuner.Core.Platform;

/// <summary>A graphics card as Windows sees it.</summary>
/// <param name="Preference">The Windows "GpuPreference" value that runs a game on this card: 1 = power saving, 2 = high performance,
/// 0 = Windows has no setting that picks this card (a third card).</param>
public sealed record GpuAdapter(string Name, uint VendorId, uint DeviceId, long VramBytes, double PerfIndex, int Preference)
{
    public double VramGb => Math.Round(VramBytes / 1024.0 / 1024 / 1024, 1);
}

/// <summary>What the player picked for a game.</summary>
public enum GpuChoice
{
    /// <summary>GameTuner picks the strongest card (the default).</summary>
    Auto,
    /// <summary>The card Windows uses for "power saving" (usually the one built into the processor).</summary>
    PowerSaving,
    /// <summary>The card Windows uses for "high performance".</summary>
    HighPerformance,
    /// <summary>No per-game setting: Windows decides.</summary>
    Windows,
}

public sealed class GameGpuState
{
    public GpuChoice Choice { get; set; } = GpuChoice.Auto;
    /// <summary>The exes GameTuner wrote a setting for.</summary>
    public List<string> Exes { get; set; } = [];
    /// <summary>exe → its registry value before GameTuner first touched it (null = there was none). Used by "undo".</summary>
    public Dictionary<string, string?> Original { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTime? At { get; set; }
}

public sealed record GpuStatus(List<GpuAdapter> Adapters, GpuAdapter? Strongest, GameGpuState? State, List<string> Exes,
                               int? CurrentPreference, bool Mixed);

/// <summary>
/// Which graphics card each game runs on, through Windows' own per-app setting
/// (Settings → Display → Graphics, stored in HKCU\Software\Microsoft\DirectX\UserGpuPreferences).
/// Only that one value per exe is written; the game's files are never touched, and every change can be undone.
/// </summary>
public sealed class GpuPreferences(string dataDir)
{
    public const string RegKey = @"Software\Microsoft\DirectX\UserGpuPreferences";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
    private string StorePath => Path.Combine(dataDir, "gpu.json");

    // ===================== store =====================

    public Dictionary<string, GameGpuState> Load()
    {
        try
        {
            if (File.Exists(StorePath))
                return JsonSerializer.Deserialize<Dictionary<string, GameGpuState>>(File.ReadAllText(StorePath), Json) ?? [];
        }
        catch (Exception ex) { ErrorLog.Write(ex, "Unreadable gpu.json"); }
        return [];
    }

    private void Save(Dictionary<string, GameGpuState> all)
    {
        Directory.CreateDirectory(dataDir);
        AtomicFile.WriteAllText(StorePath, JsonSerializer.Serialize(all, Json));
    }

    // ===================== reading =====================

    private static List<GpuAdapter>? _cache;

    /// <summary>The PC's graphics cards (cached). Fewer than two = nothing to choose.</summary>
    public static List<GpuAdapter> Adapters(HardwareDatabase? db = null)
    {
        if (_cache is not null) return _cache;
        db ??= HardwareDatabase.Load();
        var list = new List<GpuAdapter>();
        try
        {
            var all = Dxgi.Enumerate();
            var low = Dxgi.ByPreference(1);
            var high = Dxgi.ByPreference(2);
            foreach (var a in all)
            {
                int pref = high is { } h && h.Luid == a.Luid ? 2 : low is { } l && l.Luid == a.Luid ? 1 : 0;
                var entry = db.MatchGpu(a.Name);
                bool laptop = a.Name.Contains("Laptop", StringComparison.OrdinalIgnoreCase);
                // a card we don't know: the bigger its own memory, the stronger it probably is
                double index = entry is not null ? entry.Index * (laptop ? 0.7 : 1.0) : HardwareDetector.EstimateIndex(a.Name, a.Vram);
                list.Add(new GpuAdapter(a.Name, a.VendorId, a.DeviceId, a.Vram, index, pref));
            }
        }
        catch (Exception ex) { ErrorLog.Write(ex, "DXGI adapter list failed"); }
        return _cache = list;
    }

    /// <summary>The card Auto picks: the strongest one Windows lets a game be put on.</summary>
    public static GpuAdapter? Strongest(List<GpuAdapter> adapters) =>
        adapters.Where(a => a.Preference > 0).OrderByDescending(a => a.PerfIndex).ThenByDescending(a => a.VramBytes).FirstOrDefault();

    /// <summary>The Windows value a choice writes (null = remove the setting).</summary>
    public static int? PreferenceFor(GpuChoice c, List<GpuAdapter> adapters) => c switch
    {
        GpuChoice.PowerSaving => 1,
        GpuChoice.HighPerformance => 2,
        GpuChoice.Auto => Strongest(adapters)?.Preference ?? 2,
        _ => null,
    };

    /// <summary>The choice that puts the game on this card.</summary>
    public static GpuChoice ChoiceFor(GpuAdapter a) => a.Preference == 1 ? GpuChoice.PowerSaving : GpuChoice.HighPerformance;

    public GpuStatus Status(GameRecord g)
    {
        var adapters = Adapters();
        var exes = GameExes(g);
        Load().TryGetValue(g.Id, out var st);
        var prefs = exes.Select(e => ParsePreference(ReadValue(e))).Distinct().ToList();
        return new GpuStatus(adapters, Strongest(adapters), st, exes, prefs.Count == 1 ? prefs[0] : null, prefs.Count > 1);
    }

    /// <summary>Exes in the game's folder that may be the game (helpers and installers skipped). Full paths.</summary>
    public static List<string> GameExes(GameRecord g)
    {
        var dir = g.Steam?.InstallPath ?? g.InstallPath;
        if (dir is null || !Directory.Exists(dir)) return [];
        var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4, IgnoreInaccessible = true };
        try
        {
            return Directory.EnumerateFiles(dir, "*.exe", opts)
                .Where(f => !Writing.GameProcess.IsHelperExe(Path.GetFileNameWithoutExtension(f)))
                .OrderByDescending(f => f.Contains("-Shipping", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(f => new FileInfo(f).Length)
                .Take(15).ToList();
        }
        catch { return []; }
    }

    // ===================== writing =====================

    /// <summary>Puts the game on the chosen card. The first time an exe is touched, its old value is kept for "undo".</summary>
    public string Apply(GameRecord g, GpuChoice choice)
    {
        var adapters = Adapters();
        if (adapters.Count(a => a.Preference > 0) < 2 && choice != GpuChoice.Windows)
            throw new InvalidOperationException(L.T("يوجد كرت شاشة واحد فقط في الجهاز، فلا يوجد ما يُختار", "This PC has only one graphics card, so there is nothing to choose"));
        var exes = GameExes(g);
        if (exes.Count == 0) throw new InvalidOperationException(L.T("لم يتم العثور على ملف تشغيل اللعبة (exe)", "The game's executable (exe) was not found"));

        var all = Load();
        var st = all.TryGetValue(g.Id, out var s) ? s : all[g.Id] = new GameGpuState();
        int? pref = PreferenceFor(choice, adapters);
        foreach (var exe in exes)
        {
            if (!st.Original.ContainsKey(exe)) st.Original[exe] = ReadValue(exe);
            WriteValue(exe, WithPreference(ReadValue(exe), pref));
            if (ParsePreference(ReadValue(exe)) != pref) throw new IOException($"Verification failed: {exe}");
        }
        st.Choice = choice;
        st.Exes = st.Exes.Union(exes, StringComparer.OrdinalIgnoreCase).ToList();
        st.At = DateTime.Now;
        Save(all);

        var card = pref is int p ? adapters.FirstOrDefault(a => a.Preference == p)?.Name : null;
        return card is null
            ? L.T("تُرك اختيار كرت الشاشة لـ Windows", "Windows now decides which graphics card to use")
            : L.T($"ستعمل اللعبة على {card} من التشغيل القادم", $"The game will run on {card} from its next launch");
    }

    /// <summary>Puts every exe's value back to how it was before GameTuner.</summary>
    public string Undo(GameRecord g)
    {
        var all = Load();
        if (!all.TryGetValue(g.Id, out var st)) return L.T("لم يغيّر البرنامج كرت الشاشة لهذه اللعبة", "The app has not changed the graphics card for this game");
        foreach (var (exe, old) in st.Original) WriteValue(exe, old);
        all.Remove(g.Id);
        Save(all);
        return L.T("رجع اختيار كرت الشاشة كما كان قبل البرنامج", "The graphics card setting is back to how it was before the app");
    }

    /// <summary>For managed games on Auto: puts the game on the strongest card if it isn't already. Null when nothing was done.</summary>
    public string? EnsureAuto(GameRecord g)
    {
        if (Load().TryGetValue(g.Id, out var st) && st.Choice != GpuChoice.Auto) return null; // the player picked something
        var adapters = Adapters();
        if (adapters.Count(a => a.Preference > 0) < 2) return null;
        var want = PreferenceFor(GpuChoice.Auto, adapters);
        var exes = GameExes(g);
        if (exes.Count == 0 || exes.All(e => ParsePreference(ReadValue(e)) == want)) return null;
        return Apply(g, GpuChoice.Auto);
    }

    // ===================== the registry value =====================

    private static string? ReadValue(string exe)
    {
        using var k = Registry.CurrentUser.OpenSubKey(RegKey);
        return k?.GetValue(exe) as string;
    }

    private static void WriteValue(string exe, string? value)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RegKey, writable: true);
        if (string.IsNullOrEmpty(value)) k.DeleteValue(exe, throwOnMissingValue: false);
        else k.SetValue(exe, value, RegistryValueKind.String);
    }

    /// <summary>"GpuPreference=2;" → 2. Null when the value has no GpuPreference.</summary>
    public static int? ParsePreference(string? value)
    {
        foreach (var part in (value ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2 && kv[0].Trim().Equals("GpuPreference", StringComparison.OrdinalIgnoreCase) && int.TryParse(kv[1], out var n))
                return n == 0 ? null : n;
        }
        return null;
    }

    /// <summary>Sets (or removes, for null) GpuPreference and keeps every other field Windows stored there (AppStatus, AutoHDREnable...).</summary>
    public static string? WithPreference(string? value, int? pref)
    {
        var parts = (value ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !p.Split('=', 2)[0].Trim().Equals("GpuPreference", StringComparison.OrdinalIgnoreCase)).ToList();
        if (pref is int p) parts.Add($"GpuPreference={p}");
        return parts.Count == 0 ? null : string.Join(";", parts) + ";";
    }
}

/// <summary>The few DXGI calls needed to list the cards and ask Windows which one each GPU preference picks.</summary>
internal static unsafe class Dxgi
{
    internal sealed record Adapter(string Name, uint VendorId, uint DeviceId, long Vram, long Luid);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow; public int LuidHigh;
        public uint Flags;
    }

    [DllImport("dxgi.dll")] private static extern int CreateDXGIFactory1(in Guid riid, out nint factory);

    private static readonly Guid IID_Factory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IID_Factory6 = new("c1b6694f-ff09-44a9-b03c-77900a0a1d17");
    private static readonly Guid IID_Adapter1 = new("29038f61-3839-4626-91fd-086879011a05");

    // vtable slots: IUnknown 0-2, IDXGIObject 3-6, IDXGIFactory 7-11, IDXGIFactory1 12-13 (EnumAdapters1 = 12) ...
    // IDXGIFactory6::EnumAdapterByGpuPreference = 29. IDXGIAdapter1::GetDesc1 = 10.
    private static nint Slot(nint obj, int i) => (*(nint**)obj)[i];
    private static void Release(nint obj) { if (obj != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(obj, 2))(obj); }

    private static Adapter? Describe(nint adapter)
    {
        var desc = default(AdapterDesc1);
        var buf = Marshal.AllocHGlobal(Marshal.SizeOf<AdapterDesc1>());
        try
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(adapter, 10))(adapter, buf);
            if (hr < 0) return null;
            desc = Marshal.PtrToStructure<AdapterDesc1>(buf);
        }
        finally { Marshal.FreeHGlobal(buf); }
        if ((desc.Flags & 2) != 0 || desc.VendorId == 0x1414) return null; // software / Microsoft Basic Render Driver
        return new Adapter(desc.Description.Trim(), desc.VendorId, desc.DeviceId, (long)desc.DedicatedVideoMemory,
                           ((long)desc.LuidHigh << 32) | desc.LuidLow);
    }

    internal static List<Adapter> Enumerate()
    {
        var list = new List<Adapter>();
        if (CreateDXGIFactory1(IID_Factory1, out var f) < 0) return list;
        try
        {
            for (uint i = 0; i < 16; i++)
            {
                nint a;
                int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(f, 12))(f, i, &a);
                if (hr < 0) break; // DXGI_ERROR_NOT_FOUND
                try { if (Describe(a) is { } d && list.All(x => x.Luid != d.Luid)) list.Add(d); }
                finally { Release(a); }
            }
        }
        finally { Release(f); }
        return list;
    }

    /// <summary>The first card for DXGI_GPU_PREFERENCE (1 = minimum power, 2 = high performance). Null before Windows 10 1803.</summary>
    internal static Adapter? ByPreference(int preference)
    {
        if (CreateDXGIFactory1(IID_Factory6, out var f) < 0) return null;
        try
        {
            nint a;
            var iid = IID_Adapter1;
            int hr = ((delegate* unmanaged[Stdcall]<nint, uint, int, Guid*, nint*, int>)Slot(f, 29))(f, 0, preference, &iid, &a);
            if (hr < 0) return null;
            try { return Describe(a); } finally { Release(a); }
        }
        finally { Release(f); }
    }
}
