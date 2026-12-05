using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace GameTuner.Core.Platform;

public enum CheckStatus { Good, Issue, Info }

public sealed record WinCheck(
    string Id, string Title, CheckStatus Status, string Current, string Recommended, string Why,
    bool CanFix, bool NeedsAdmin, bool NeedsRestart, bool CanUndo);

/// <summary>One value as it was before a fix, so the fix can be undone.</summary>
public sealed class WinBackupValue
{
    public required string Hive { get; init; }      // "HKCU" | "HKLM" | "power" | "display"
    public required string Key { get; init; }
    public required string Name { get; init; }
    public string? Value { get; init; }             // null = did not exist
    public RegistryValueKind Kind { get; init; }
}

/// <summary>
/// Checks the Windows settings that affect games (DESIGN.md 3.14). Read-only until the player presses fix.
/// Every fix saves the old values first (windows-backup.json) and can be undone. HKLM changes go through
/// reg.exe with a UAC prompt, so the player sees and approves them.
/// </summary>
public sealed class WindowsChecker(string dataDir, Func<string?>? gpuName = null)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private string BackupPath => Path.Combine(dataDir, "windows-backup.json");

    private const string GraphicsKey = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers";
    private const string GameBarKey = @"Software\Microsoft\GameBar";
    private const string DxKey = @"Software\Microsoft\DirectX\UserGpuPreferences";
    private const string DxValue = "DirectXUserGlobalSettings";
    private const string GameConfigKey = @"System\GameConfigStore";
    private const string CaptureKey = @"Software\Microsoft\Windows\CurrentVersion\GameDVR";

    public List<WinCheck> Run()
    {
        var undo = LoadBackups();
        bool U(string id) => undo.ContainsKey(id);
        var list = new List<WinCheck>();

        // 1. Hardware-accelerated GPU scheduling: needed for DLSS Frame Generation
        var hags = ReadDword(Registry.LocalMachine, GraphicsKey, "HwSchMode");
        bool nvidiaFg = (gpuName?.Invoke() ?? GpuName()) is { } gn && Regex.IsMatch(gn, @"RTX\s*[45]\d{2,3}", RegexOptions.IgnoreCase);
        list.Add(new("hags", L.T("جدولة وحدة معالجة الرسومات (HAGS)", "Hardware-accelerated GPU scheduling (HAGS)"),
            hags == 2 ? CheckStatus.Good : hags == 1 ? CheckStatus.Issue : CheckStatus.Info,
            hags switch { 2 => L.T("مفعّلة", "On"), 1 => L.T("معطّلة", "Off"), _ => L.T("الإعداد الافتراضي", "Default") }, L.T("مفعّلة", "On"),
            L.T("تخفّف العبء على المعالج وتقلّل زمن الاستجابة", "Reduces CPU load and latency") + (nvidiaFg ? L.T("، كما أنها مطلوبة لتشغيل DLSS Frame Generation على بطاقتك", ", and your GPU requires it for DLSS Frame Generation") : "") + ".",
            CanFix: hags != 2, NeedsAdmin: true, NeedsRestart: true, CanUndo: U("hags")));

        // 2. Game Mode
        var gm = ReadDword(Registry.CurrentUser, GameBarKey, "AutoGameModeEnabled");
        list.Add(new("gamemode", L.T("وضع الألعاب (Game Mode)", "Game Mode"),
            gm == 0 ? CheckStatus.Issue : CheckStatus.Good, gm == 0 ? L.T("معطّل", "Off") : L.T("مفعّل", "On"), L.T("مفعّل", "On"),
            L.T("يمنح اللعبة أولوية في الموارد ويؤجّل تحديثات Windows أثناء اللعب.", "Gives the game priority and pauses Windows Update while you play."),
            CanFix: gm == 0, NeedsAdmin: false, NeedsRestart: false, CanUndo: U("gamemode")));

        // 3 + 4. Optimizations for windowed games / VRR for older games (one string value)
        var dx = DxSettings();
        dx.TryGetValue("SwapEffectUpgradeEnable", out var swap);
        list.Add(new("windowed", L.T("تحسينات الألعاب في وضع النافذة", "Optimizations for windowed games"),
            swap == "1" ? CheckStatus.Good : swap == "0" ? CheckStatus.Issue : CheckStatus.Info,
            swap switch { "1" => L.T("مفعّلة", "On"), "0" => L.T("معطّلة", "Off"), _ => L.T("الإعداد الافتراضي", "Default") }, L.T("مفعّلة", "On"),
            L.T("تقلّل زمن الاستجابة في الألعاب التي تعمل بنافذة أو بدون حواف، وتتيح لها استخدام Auto HDR و VRR.", "Lowers latency for windowed and borderless games and lets them use Auto HDR and VRR."),
            CanFix: swap != "1", NeedsAdmin: false, NeedsRestart: false, CanUndo: U("windowed")));
        dx.TryGetValue("VRROptimizeEnable", out var vrr);
        list.Add(new("vrr", L.T("معدّل التحديث المتغيّر (VRR) للألعاب القديمة", "Variable refresh rate (VRR) for older games"),
            vrr == "1" ? CheckStatus.Good : CheckStatus.Info,
            vrr switch { "1" => L.T("مفعّل", "On"), "0" => L.T("معطّل", "Off"), _ => L.T("الإعداد الافتراضي", "Default") }, L.T("مفعّل (إذا كانت الشاشة تدعم G-Sync/FreeSync)", "On (if your display supports G-Sync/FreeSync)"),
            L.T("يتيح لألعاب DirectX 11 القديمة الاستفادة من معدّل التحديث المتغيّر للشاشة.", "Lets older DirectX 11 games benefit from your display's variable refresh rate."),
            CanFix: vrr != "1", NeedsAdmin: false, NeedsRestart: false, CanUndo: U("vrr")));

        // 5. Background recording (Xbox Game Bar captures)
        var dvr = ReadDword(Registry.CurrentUser, GameConfigKey, "GameDVR_Enabled");
        var cap = ReadDword(Registry.CurrentUser, CaptureKey, "AppCaptureEnabled");
        bool recording = dvr == 1 && cap != 0;
        list.Add(new("gamedvr", L.T("التسجيل في الخلفية (Game Bar)", "Background recording (Game Bar)"),
            recording ? CheckStatus.Issue : CheckStatus.Good, recording ? L.T("مفعّل", "On") : L.T("معطّل", "Off"), L.T("معطّل (ما لم تستخدمه لتسجيل المقاطع)", "Off (unless you use it for clips)"),
            L.T("يسجّل الدقائق الأخيرة من اللعب بشكل مستمر، مما يستهلك جزءاً من أداء بطاقة الرسوميات.", "Constantly records the last few minutes of gameplay, which costs GPU performance."),
            CanFix: recording, NeedsAdmin: false, NeedsRestart: false, CanUndo: U("gamedvr")));

        // 6. Power plan
        var (active, aliases, planName) = PowerSchemes();
        string? alias = active is null ? null : aliases.GetValueOrDefault(active);
        list.Add(new("power", L.T("خطة الطاقة", "Power plan"),
            alias == "SCHEME_MAX" ? CheckStatus.Issue : alias is null ? CheckStatus.Info : CheckStatus.Good,
            alias switch { "SCHEME_MAX" => L.T("توفير الطاقة", "Power saver"), "SCHEME_MIN" => L.T("أداء عالٍ", "High performance"), "SCHEME_BALANCED" => L.T("متوازنة", "Balanced"), _ => planName is null ? L.T("خطة مخصّصة", "Custom plan") : L.T($"خطة مخصّصة ({planName})", $"Custom plan ({planName})") },
            L.T("متوازنة أو أداء عالٍ", "Balanced or High performance"),
            L.T("تخفّض خطة توفير الطاقة سرعة المعالج وبطاقة الرسوميات", "The Power saver plan slows down the CPU and GPU") + (Power.HasBattery ? L.T(". على الحاسوب المحمول، يتولى وضع البطارية في البرنامج توفير الطاقة.", ". On a laptop, the app's Battery mode takes care of saving power.") : "."),
            CanFix: alias == "SCHEME_MAX", NeedsAdmin: false, NeedsRestart: false, CanUndo: U("power")));

        // 7. Refresh rate of the main display
        if (Display.Current() is { } d)
        {
            int max = Display.MaxRefresh(d.Width, d.Height);
            list.Add(new("refresh", L.T("معدّل تحديث الشاشة", "Display refresh rate"),
                d.Hz >= max ? CheckStatus.Good : CheckStatus.Issue, $"{d.Hz}Hz", $"{max}Hz",
                L.T("تعمل الشاشة بمعدّل تحديث أقل من الحد الأقصى المدعوم، لذا تكون الحركة أقل سلاسة حتى مع ارتفاع عدد الإطارات.", "The display runs below its maximum refresh rate, so motion is less smooth even at high frame rates."),
                CanFix: d.Hz < max, NeedsAdmin: false, NeedsRestart: false, CanUndo: U("refresh")));
        }

        // 8. VBS / Memory Integrity (HVCI) — transparent CPU impact diagnostic
        const string HvciKey = @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity";
        var hvci = ReadDword(Registry.LocalMachine, HvciKey, "Enabled");
        bool hvciOn = hvci == 1;
        list.Add(new("hvci", L.T("عزل النواة / سلامة الذاكرة (VBS / HVCI)", "Core Isolation / Memory Integrity (VBS / HVCI)"),
            hvciOn ? CheckStatus.Info : CheckStatus.Good,
            hvciOn ? L.T("مفعّلة (حماية أعلى، أداء معالج أقل 5–15%)", "On (higher security, ~5–15% CPU cost)") : L.T("معطّلة (أعلى أداء للمعالج)", "Off (maximum CPU gaming performance)"),
            L.T("حسب تفضيلك بين الأمان وأداء الألعاب", "Your choice: security vs. raw CPU FPS"),
            L.T("تحمي النواة من التعريفات الضارة، لكنها قد تقلّل أداء المعالج و 1% Lows بنسبة 5%–15% في الألعاب التنافسية. زر «إصلاح» يفتح صفحة أمان ويندوز لتقرر بنفسك.",
                "Protects kernel drivers, but can cost 5%–15% CPU FPS and 1% lows in competitive games. Pressing Fix opens Windows Security Core Isolation so you can decide."),
            CanFix: hvciOn, NeedsAdmin: false, NeedsRestart: true, CanUndo: false));
        return list;
    }

    // ===================== fix / undo =====================

    public string Fix(string id)
    {
        var undo = LoadBackups();
        switch (id)
        {
            case "hags":
                Remember(undo, id, [SnapshotValue("HKLM", GraphicsKey, "HwSchMode")]);
                RegElevated($@"add ""HKLM\{GraphicsKey}"" /v HwSchMode /t REG_DWORD /d 2 /f");
                SaveBackups(undo);
                return L.T("تم التطبيق. يلزم إعادة تشغيل الجهاز لتفعيل التغيير.", "Done. Restart your PC for the change to take effect.");
            case "gamemode":
                Remember(undo, id, [SnapshotValue("HKCU", GameBarKey, "AutoGameModeEnabled")]);
                SetUser(GameBarKey, "AutoGameModeEnabled", 1);
                break;
            case "windowed":
            case "vrr":
                Remember(undo, id, [SnapshotValue("HKCU", DxKey, DxValue)]);
                var dx = DxSettings();
                dx[id == "windowed" ? "SwapEffectUpgradeEnable" : "VRROptimizeEnable"] = "1";
                using (var k = Registry.CurrentUser.CreateSubKey(DxKey, true))
                    k.SetValue(DxValue, string.Concat(dx.Select(kv => $"{kv.Key}={kv.Value};")), RegistryValueKind.String);
                break;
            case "gamedvr":
                Remember(undo, id, [SnapshotValue("HKCU", GameConfigKey, "GameDVR_Enabled"), SnapshotValue("HKCU", CaptureKey, "AppCaptureEnabled")]);
                SetUser(GameConfigKey, "GameDVR_Enabled", 0);
                SetUser(CaptureKey, "AppCaptureEnabled", 0);
                break;
            case "power":
                var (active, _, _) = PowerSchemes();
                Remember(undo, id, [new WinBackupValue { Hive = "power", Key = "", Name = "scheme", Value = active }]);
                RunTool("powercfg", "/setactive SCHEME_BALANCED");
                break;
            case "refresh":
                var d = Display.Current() ?? throw new InvalidOperationException(L.T("تعذّرت قراءة إعدادات الشاشة", "Could not read the display settings"));
                Remember(undo, id, [new WinBackupValue { Hive = "display", Key = "", Name = "hz", Value = d.Hz.ToString() }]);
                Display.SetRefresh(Display.MaxRefresh(d.Width, d.Height));
                break;
            case "hvci":
                Process.Start(new ProcessStartInfo("windowsdefender://coreisolation") { UseShellExecute = true });
                return L.T("تم فتح صفحة «عزل النواة» في أمان ويندوز لتختار الإعداد الذي يناسبك.", "Opened Windows Security Core Isolation so you can toggle it yourself.");
            default: throw new ArgumentException(id);
        }
        SaveBackups(undo);
        return L.T("تم التطبيق ✔", "Done ✔");
    }

    public string Undo(string id)
    {
        var undo = LoadBackups();
        if (!undo.TryGetValue(id, out var values)) throw new InvalidOperationException(L.T("لا توجد نسخة سابقة لهذا الإعداد", "There is no saved previous value for this setting"));
        foreach (var v in values)
        {
            switch (v.Hive)
            {
                case "HKCU":
                    using (var k = Registry.CurrentUser.CreateSubKey(v.Key, true))
                    {
                        if (v.Value is null) k.DeleteValue(v.Name, false);
                        else if (v.Kind == RegistryValueKind.DWord) k.SetValue(v.Name, int.Parse(v.Value), RegistryValueKind.DWord);
                        else k.SetValue(v.Name, v.Value, v.Kind);
                    }
                    break;
                case "HKLM":
                    RegElevated(v.Value is null
                        ? $@"delete ""HKLM\{v.Key}"" /v {v.Name} /f"
                        : $@"add ""HKLM\{v.Key}"" /v {v.Name} /t REG_DWORD /d {v.Value} /f");
                    break;
                case "power":
                    if (v.Value is not null) RunTool("powercfg", $"/setactive {v.Value}");
                    break;
                case "display":
                    if (int.TryParse(v.Value, out var hz)) Display.SetRefresh(hz);
                    break;
            }
        }
        undo.Remove(id);
        SaveBackups(undo);
        return id == "hags" ? L.T("تمت الاستعادة. يلزم إعادة تشغيل الجهاز.", "Restored. Restart your PC to finish.") : L.T("تمت الاستعادة ✔", "Restored ✔");
    }

    // ===================== helpers =====================

    private static string? GpuName()
    {
        try
        {
            using var q = new System.Management.ManagementObjectSearcher("SELECT Name FROM Win32_VideoController");
            foreach (var o in q.Get()) using (o) if (o["Name"]?.ToString() is { } n && !n.Contains("Basic", StringComparison.OrdinalIgnoreCase)) return n;
        }
        catch { }
        return null;
    }

    private static int? ReadDword(RegistryKey root, string key, string name)
    {
        try { using var k = root.OpenSubKey(key); return k?.GetValue(name) is int i ? i : null; }
        catch { return null; }
    }

    private static void SetUser(string key, string name, int value)
    {
        using var k = Registry.CurrentUser.CreateSubKey(key, true);
        k.SetValue(name, value, RegistryValueKind.DWord);
    }

    private static Dictionary<string, string> DxSettings()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(DxKey);
            if (k?.GetValue(DxValue) is string s)
                foreach (var part in s.Split(';', StringSplitOptions.RemoveEmptyEntries))
                    if (part.Split('=', 2) is [var a, var b]) d[a.Trim()] = b.Trim();
        }
        catch { }
        return d;
    }

    private static WinBackupValue SnapshotValue(string hive, string key, string name)
    {
        var root = hive == "HKLM" ? Registry.LocalMachine : Registry.CurrentUser;
        using var k = root.OpenSubKey(key);
        var v = k?.GetValue(name);
        return new WinBackupValue
        {
            Hive = hive, Key = key, Name = name, Value = v?.ToString(),
            Kind = v is null ? RegistryValueKind.DWord : k!.GetValueKind(name),
        };
    }

    /// <summary>Keeps the value from before the first fix, so undo always goes back to what the player had.</summary>
    private static void Remember(Dictionary<string, List<WinBackupValue>> undo, string id, List<WinBackupValue> values) =>
        undo.TryAdd(id, values);

    private Dictionary<string, List<WinBackupValue>> LoadBackups()
    {
        try
        {
            if (File.Exists(BackupPath))
                return JsonSerializer.Deserialize<Dictionary<string, List<WinBackupValue>>>(File.ReadAllText(BackupPath)) ?? [];
        }
        catch { }
        return [];
    }

    private void SaveBackups(Dictionary<string, List<WinBackupValue>> undo)
    {
        Directory.CreateDirectory(dataDir);
        AtomicFile.WriteAllText(BackupPath, JsonSerializer.Serialize(undo, Json));
    }

    /// <summary>reg.exe as administrator: Windows shows its own UAC prompt, the player decides.</summary>
    private static void RegElevated(string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("reg.exe", args) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden })!;
            p.WaitForExit();
            if (p.ExitCode != 0) throw new InvalidOperationException(L.T("تعذّر تعديل الإعداد", "Could not change the setting"));
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException(L.T("لم تتم الموافقة على صلاحيات المسؤول، لذا لم يتم أي تغيير", "Administrator permission was declined, so nothing was changed"));
        }
    }

    private static string RunTool(string exe, string args)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
        })!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException(L.T($"فشل تنفيذ {exe}", $"{exe} failed"));
        return output;
    }

    /// <summary>Active scheme GUID and the GUID → alias map (works on any Windows language).</summary>
    private static (string? Active, Dictionary<string, string> Aliases, string? Name) PowerSchemes()
    {
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? active = null, name = null;
        try
        {
            var guid = new Regex(@"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", RegexOptions.IgnoreCase);
            var cur = RunTool("powercfg", "/getactivescheme");
            active = guid.Match(cur).Value is { Length: > 0 } a ? a : null;
            name = Regex.Match(cur, @"\((.+)\)") is { Success: true } n ? n.Groups[1].Value.Trim() : null;
            foreach (var line in RunTool("powercfg", "/aliases").Split('\n'))
                if (guid.Match(line) is { Success: true } m && line[(m.Index + m.Length)..].Trim() is { } alias &&
                    alias is "SCHEME_MAX" or "SCHEME_MIN" or "SCHEME_BALANCED")
                    aliases[m.Value] = alias;
        }
        catch { }
        return (active, aliases, name);
    }
}

/// <summary>The main display's mode, through the classic display settings API.</summary>
public static class Display
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields;
        public int dmPositionX, dmPositionY;
        public int dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    private const int EnumCurrentSettings = -1;
    private const int DmDisplayFrequency = 0x400000;
    private const int CdsUpdateRegistry = 0x1, CdsTest = 0x2;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string? device, int mode, ref DEVMODE dm);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string? device, ref DEVMODE dm, IntPtr hwnd, int flags, IntPtr param);

    private static DEVMODE New() => new() { dmSize = (short)Marshal.SizeOf<DEVMODE>() };

    public static (int Width, int Height, int Hz, int Bpp)? Current()
    {
        var dm = New();
        return EnumDisplaySettings(null, EnumCurrentSettings, ref dm)
            ? (dm.dmPelsWidth, dm.dmPelsHeight, dm.dmDisplayFrequency, dm.dmBitsPerPel) : null;
    }

    /// <summary>Highest refresh rate the main display offers at this resolution.</summary>
    public static int MaxRefresh(int width, int height)
    {
        int max = 0;
        var dm = New();
        for (int i = 0; EnumDisplaySettings(null, i, ref dm); i++)
            if (dm.dmPelsWidth == width && dm.dmPelsHeight == height && dm.dmDisplayFrequency > max) max = dm.dmDisplayFrequency;
        return max;
    }

    public static void SetRefresh(int hz)
    {
        var dm = New();
        if (!EnumDisplaySettings(null, EnumCurrentSettings, ref dm)) throw new InvalidOperationException(L.T("تعذّرت قراءة إعدادات الشاشة", "Could not read the display settings"));
        dm.dmDisplayFrequency = hz;
        dm.dmFields = DmDisplayFrequency;
        if (ChangeDisplaySettingsEx(null, ref dm, IntPtr.Zero, CdsTest, IntPtr.Zero) != 0)
            throw new InvalidOperationException(L.T($"الشاشة لا تدعم {hz}Hz", $"The display does not accept {hz}Hz"));
        if (ChangeDisplaySettingsEx(null, ref dm, IntPtr.Zero, CdsUpdateRegistry, IntPtr.Zero) != 0)
            throw new InvalidOperationException(L.T("تعذّر تغيير معدّل التحديث", "Could not change the refresh rate"));
    }
}
