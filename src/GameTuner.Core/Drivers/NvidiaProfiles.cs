using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GameTuner.Core.Scanning;

namespace GameTuner.Core.Drivers;

public enum VSyncChoice { App, Off, On }

/// <summary>What the player wants in the driver profile of one game. FpsLimit 0 = no driver limit.</summary>
public sealed record DriverChoice(int FpsLimit, bool LowLatency, VSyncChoice VSync, bool DlssLatest);

/// <summary>FromGlobal: which of "fps", "lowlat", "vsync", "dlss" come from the player's global NVIDIA settings, not this game's profile.</summary>
public sealed record DriverView(
    bool Supported, string? Error, string? ProfileName, bool Predefined, List<string> Exes, DriverChoice Current, bool Managed,
    List<string>? FromGlobal = null);

/// <summary>What GameTuner changed in one game's driver profile, so it can be undone exactly.</summary>
public sealed class NvGameState
{
    public required string Profile { get; set; }
    public bool CreatedProfile { get; set; }
    public List<string> Exes { get; set; } = [];
    /// <summary>Setting id (hex) → the player's own value before us, or null if there was none (predefined/global).</summary>
    public Dictionary<string, uint?> Old { get; set; } = [];
}

/// <summary>
/// Per-game NVIDIA driver profiles through NVAPI's DRS (the same database the NVIDIA app / Control Panel use).
/// Nothing touches the game itself: the driver applies these on the next launch.
/// The whole driver profile database is saved to a file before every change, and each value we set is remembered
/// with what was there before, so "undo" puts back exactly the player's own settings.
/// IDs: NVIDIA/nvapi (nvapi_interface.h, NvApiDriverSettings.h).
/// </summary>
public sealed class NvidiaProfiles(string dataDir)
{
    // ---- setting ids and values (NvApiDriverSettings.h) ----
    public const uint FrlFps = 0x10835002;            // Frame Rate Limiter, 0 = off, max 0x3ff
    public const uint PreRenderLimit = 0x007BA09E;    // Max pre-rendered frames, 0 = app, 1 = Low Latency On
    public const uint VSyncMode = 0x00A879CF;
    public const uint VSyncPassive = 0x60925292, VSyncForceOff = 0x08416747, VSyncForceOn = 0x47814940;
    public const uint DlssSrOverride = 0x10E41E01;    // 1 = on
    public const uint DlssSrPreset = 0x10E41DF3;      // 0x00ffffff = latest
    public const uint PresetLatest = 0x00ffffff;

    private static readonly uint[] Managed = [FrlFps, PreRenderLimit, VSyncMode, DlssSrOverride, DlssSrPreset];

    // ---- status codes ----
    private const int Ok = 0, SettingNotFound = -160, ProfileNotFound = -163, ExecutableNotFound = -166,
                      IncompatibleStructVersion = -9, InvalidUserPrivilege = -137;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private string StatePath => Path.Combine(dataDir, "nvidia-profiles.json");
    private string BackupDir => Path.Combine(dataDir, "Backups", "_nvidia");

    public static bool IsNvidia(string? gpuName) => gpuName?.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) == true;

    // ===================== public API =====================

    public DriverView Read(GameRecord g)
    {
        var exes = MainExes(g);
        var empty = new DriverChoice(0, false, VSyncChoice.App, false);
        if (exes.Count == 0) return new(false, L.T("لم يتم العثور على ملف exe للعبة", "Could not find the game's exe file"), null, false, exes, empty, false);
        try
        {
            using var s = Session.Open();
            var (profile, _) = FindProfile(s, exes);
            var managed = LoadState().ContainsKey(g.Id);
            if (profile == IntPtr.Zero) return new(true, null, null, false, exes, empty, managed);
            var (name, predefined) = s.ProfileInfo(profile);
            var global = new List<string>();
            uint? Get(uint id, string tag)
            {
                var v = s.GetDword(profile, id, ownOnly: false);
                if (v is not null && s.GetDword(profile, id, ownOnly: true) is null && !s.IsPredefinedHere(profile, id)) global.Add(tag);
                return v;
            }
            var cur = new DriverChoice(
                (int)(Get(FrlFps, "fps") ?? 0),
                Get(PreRenderLimit, "lowlat") == 1,
                Get(VSyncMode, "vsync") switch { VSyncForceOff => VSyncChoice.Off, VSyncForceOn => VSyncChoice.On, _ => VSyncChoice.App },
                Get(DlssSrOverride, "dlss") == 1 && s.GetDword(profile, DlssSrPreset, ownOnly: false) == PresetLatest);
            return new(true, null, name, predefined, exes, cur, managed, global);
        }
        catch (Exception ex) { return new(false, ex.Message, null, false, exes, empty, false); }
    }

    public string Apply(GameRecord g, DriverChoice c)
    {
        var exes = MainExes(g);
        if (exes.Count == 0) throw new InvalidOperationException(L.T("لم يتم العثور على ملف exe للعبة", "Could not find the game's exe file"));
        var target = new Dictionary<uint, uint?>
        {
            [FrlFps] = c.FpsLimit > 0 ? (uint)Math.Clamp(c.FpsLimit, 20, 0x3ff) : null,
            [PreRenderLimit] = c.LowLatency ? 1u : null,
            [VSyncMode] = c.VSync switch { VSyncChoice.Off => VSyncForceOff, VSyncChoice.On => VSyncForceOn, _ => null },
            [DlssSrOverride] = c.DlssLatest ? 1u : null,
            [DlssSrPreset] = c.DlssLatest ? PresetLatest : null,
        };

        using var s = Session.Open();
        Backup(s);
        var states = LoadState();
        states.TryGetValue(g.Id, out var st);

        var (profile, _) = FindProfile(s, exes);
        bool wantsAny = target.Values.Any(v => v is not null);
        if (profile == IntPtr.Zero)
        {
            if (!wantsAny) return L.T("لا توجد تغييرات", "Nothing to change");
            var name = $"GameTuner - {g.Name}";
            profile = s.FindProfileByName(name);
            bool created = profile == IntPtr.Zero;
            if (created) profile = s.CreateProfile(name);
            foreach (var exe in exes) s.CreateApplication(profile, exe);
            st = new NvGameState { Profile = name, CreatedProfile = created, Exes = exes };
        }
        st ??= new NvGameState { Profile = s.ProfileInfo(profile).Name, Exes = exes };

        int changed = 0;
        foreach (var (id, want) in target)
        {
            var key = id.ToString("X8");
            if (want is uint v)
            {
                if (!st.Old.ContainsKey(key)) st.Old[key] = s.GetDword(profile, id, ownOnly: true);
                if (s.GetDword(profile, id, ownOnly: false) != v) { s.SetDword(profile, id, v); changed++; }
            }
            else if (st.Old.Remove(key, out var old))
            {
                if (old is uint o) s.SetDword(profile, id, o); else s.DeleteSetting(profile, id);
                changed++;
            }
        }

        if (st.Old.Count == 0 && st.CreatedProfile) { s.DeleteProfile(profile); states.Remove(g.Id); }
        else if (st.Old.Count == 0) states.Remove(g.Id);
        else states[g.Id] = st;
        s.Save();
        SaveState(states);
        return changed == 0 ? L.T("لا توجد تغييرات", "Nothing to change") : L.T($"تم التطبيق ✔ ({changed} إعداد في ملف تعريف برنامج التشغيل \"{st.Profile}\"). يسري التغيير من التشغيل القادم للعبة.", $"Done ✔ ({changed} setting(s) in driver profile \"{st.Profile}\"). Takes effect the next time the game starts.");
    }

    /// <summary>Puts back exactly what the player had before GameTuner touched this game's driver profile.</summary>
    public string Undo(GameRecord g)
    {
        var states = LoadState();
        if (!states.TryGetValue(g.Id, out var st)) return L.T("لم يُجرِ البرنامج أي تغيير على ملف تعريف برنامج التشغيل لهذه اللعبة", "The app has not changed this game's driver profile");
        using var s = Session.Open();
        Backup(s);
        var profile = s.FindProfileByName(st.Profile);
        if (profile != IntPtr.Zero)
        {
            if (st.CreatedProfile) s.DeleteProfile(profile);
            else
                foreach (var (key, old) in st.Old)
                {
                    var id = Convert.ToUInt32(key, 16);
                    if (old is uint o) s.SetDword(profile, id, o); else s.DeleteSetting(profile, id);
                }
            s.Save();
        }
        states.Remove(g.Id);
        SaveState(states);
        return L.T("تمت استعادة ملف تعريف برنامج التشغيل ✔", "Driver profile restored ✔");
    }

    public bool IsManaged(string gameId) => LoadState().ContainsKey(gameId);

    // ===================== helpers =====================

    /// <summary>The exe files the driver should match: Unreal *-Shipping.exe if there is one, else the biggest exe.</summary>
    public static List<string> MainExes(GameRecord g)
    {
        var dir = g.Steam?.InstallPath ?? g.InstallPath;
        if (dir is null || !Directory.Exists(dir)) return [];
        var skip = new Regex(@"crash|redist|^vc_|setup|^unins|subprocess|webengine|^dotnet|launcher|helper|report|install|update", RegexOptions.IgnoreCase);
        try
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4, IgnoreInaccessible = true };
            var files = Directory.EnumerateFiles(dir, "*.exe", opts).Select(f => new FileInfo(f))
                                 .Where(f => !skip.IsMatch(Path.GetFileNameWithoutExtension(f.Name))).ToList();
            var shipping = files.Where(f => f.Name.EndsWith("-Shipping.exe", StringComparison.OrdinalIgnoreCase)).Select(f => f.Name).Distinct().ToList();
            if (shipping.Count > 0) return shipping;
            return files.OrderByDescending(f => f.Length).Take(1).Select(f => f.Name).ToList();
        }
        catch { return []; }
    }

    private static (IntPtr Profile, string? Exe) FindProfile(Session s, List<string> exes)
    {
        foreach (var exe in exes)
            if (s.FindApplication(exe) is var p && p != IntPtr.Zero) return (p, exe);
        return (IntPtr.Zero, null);
    }

    private void Backup(Session s)
    {
        Directory.CreateDirectory(BackupDir);
        s.SaveToFile(Path.Combine(BackupDir, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".nip"));
        foreach (var old in Directory.GetFiles(BackupDir, "*.nip").OrderDescending().Skip(10))
            try { File.Delete(old); } catch { }
    }

    private Dictionary<string, NvGameState> LoadState()
    {
        try { if (File.Exists(StatePath)) return JsonSerializer.Deserialize<Dictionary<string, NvGameState>>(File.ReadAllText(StatePath)) ?? []; }
        catch { }
        return [];
    }

    private void SaveState(Dictionary<string, NvGameState> s)
    {
        Directory.CreateDirectory(dataDir);
        AtomicFile.WriteAllText(StatePath, JsonSerializer.Serialize(s, Json));
    }

    // ===================== NVAPI =====================

    /// <summary>One DRS session: create → load → (work) → destroy.</summary>
    private sealed class Session : IDisposable
    {
        // struct layouts (nvapi.h): NvAPI_UnicodeString = NvU16[2048]; NVAPI_BINARY_DATA_MAX = 4096
        private const int Ustr = 4096;
        private const int SettingSize = 4 + Ustr + 4 * 5 + 4100 + 4100;      // NVDRS_SETTING_V1
        private const int ProfileSize = 4 + Ustr + 4 * 4;                    // NVDRS_PROFILE_V1
        private const int SettingCurrentValue = 4 + Ustr + 4 * 5 + 4100;
        private static readonly (int Size, int Ver)[] AppVersions = [(4 + 4 + Ustr * 3, 1), (4 + 4 + Ustr * 4, 2), (4 + 4 + Ustr * 4 + 4 + Ustr, 3)];
        private static int _appVer = 0;

        private readonly IntPtr _h;

        private Session(IntPtr h) => _h = h;

        public static Session Open()
        {
            Api.Init();
            Check(Api.CreateSession(out var h), "CreateSession");
            var s = new Session(h);
            try { Check(Api.LoadSettings(h), "LoadSettings"); }
            catch { s.Dispose(); throw; }
            return s;
        }

        public IntPtr FindApplication(string exe)
        {
            for (int i = _appVer; i < AppVersions.Length; i++)
            {
                var app = Versioned(AppVersions[i]);
                int st = Api.FindApplicationByName(_h, U(exe), out var p, app);
                if (st == IncompatibleStructVersion) continue;
                _appVer = i;
                if (st is ExecutableNotFound or ProfileNotFound) return IntPtr.Zero;
                Check(st, "FindApplicationByName");
                return p;
            }
            throw new InvalidOperationException(L.T("إصدار برنامج التشغيل لا يدعم هذه الطريقة", "This driver version does not support this method"));
        }

        public IntPtr FindProfileByName(string name)
        {
            int st = Api.FindProfileByName(_h, U(name), out var p);
            if (st == ProfileNotFound) return IntPtr.Zero;
            Check(st, "FindProfileByName");
            return p;
        }

        public IntPtr CreateProfile(string name)
        {
            var b = Versioned((ProfileSize, 1));
            WriteU(b, 4, name);
            Check(Api.CreateProfile(_h, b, out var p), "CreateProfile");
            return p;
        }

        public void DeleteProfile(IntPtr p) => Check(Api.DeleteProfile(_h, p), "DeleteProfile");

        public void CreateApplication(IntPtr profile, string exe)
        {
            for (int i = _appVer; i < AppVersions.Length; i++)
            {
                var app = Versioned(AppVersions[i]);
                WriteU(app, 8, exe);                // appName
                WriteU(app, 8 + Ustr, exe);         // userFriendlyName
                int st = Api.CreateApplication(_h, profile, app);
                if (st == IncompatibleStructVersion) continue;
                _appVer = i;
                Check(st, "CreateApplication");
                return;
            }
            throw new InvalidOperationException(L.T("إصدار برنامج التشغيل لا يدعم هذه الطريقة", "This driver version does not support this method"));
        }

        public (string Name, bool Predefined) ProfileInfo(IntPtr p)
        {
            var b = Versioned((ProfileSize, 1));
            Check(Api.GetProfileInfo(_h, p, b), "GetProfileInfo");
            return (ReadU(b, 4), BitConverter.ToUInt32(b, 4 + Ustr + 4) != 0);
        }

        /// <summary>The value in effect for this profile. ownOnly: only a value the player set in this profile themselves.</summary>
        public uint? GetDword(IntPtr p, uint id, bool ownOnly)
        {
            var b = Versioned((SettingSize, 1));
            int st = Api.GetSetting(_h, p, id, b);
            if (st == SettingNotFound) return null;
            Check(st, "GetSetting");
            uint location = BitConverter.ToUInt32(b, 4 + Ustr + 8);
            bool predefined = BitConverter.ToUInt32(b, 4 + Ustr + 12) != 0;
            if (ownOnly && (location != 0 || predefined)) return null;
            return BitConverter.ToUInt32(b, SettingCurrentValue);
        }

        /// <summary>True if the value comes from NVIDIA's own profile for this game (not the player, not global).</summary>
        public bool IsPredefinedHere(IntPtr p, uint id)
        {
            var b = Versioned((SettingSize, 1));
            if (Api.GetSetting(_h, p, id, b) != Ok) return false;
            return BitConverter.ToUInt32(b, 4 + Ustr + 8) == 0 && BitConverter.ToUInt32(b, 4 + Ustr + 12) != 0;
        }

        public void SetDword(IntPtr p, uint id, uint value)
        {
            var b = Versioned((SettingSize, 1));
            BitConverter.TryWriteBytes(b.AsSpan(4 + Ustr), id);
            BitConverter.TryWriteBytes(b.AsSpan(4 + Ustr + 4), 0u);           // NVDRS_DWORD_TYPE
            BitConverter.TryWriteBytes(b.AsSpan(SettingCurrentValue), value);
            Check(Api.SetSetting(_h, p, b), "SetSetting");
        }

        public void DeleteSetting(IntPtr p, uint id)
        {
            int st = Api.DeleteProfileSetting(_h, p, id);
            if (st != SettingNotFound) Check(st, "DeleteProfileSetting");
        }

        public void Save() => Check(Api.SaveSettings(_h), "SaveSettings");

        public void SaveToFile(string path) => Check(Api.SaveSettingsToFile(_h, U(path)), "SaveSettingsToFile");

        public void Dispose() => Api.DestroySession(_h);

        private static byte[] Versioned((int Size, int Ver) v)
        {
            var b = new byte[v.Size];
            BitConverter.TryWriteBytes(b, (uint)(v.Size | (v.Ver << 16)));
            return b;
        }

        private static byte[] U(string s) { var b = new byte[Ustr]; WriteU(b, 0, s); return b; }

        private static void WriteU(byte[] b, int offset, string s)
        {
            var bytes = Encoding.Unicode.GetBytes(s.Length > 2047 ? s[..2047] : s);
            bytes.CopyTo(b, offset);
        }

        private static string ReadU(byte[] b, int offset)
        {
            var s = Encoding.Unicode.GetString(b, offset, Ustr);
            int z = s.IndexOf('\0');
            return z >= 0 ? s[..z] : s;
        }

        private static void Check(int status, string what)
        {
            if (status == Ok) return;
            if (status == InvalidUserPrivilege) throw new UnauthorizedAccessException(L.T("يتطلب تعديل ملف تعريف برنامج التشغيل صلاحيات المسؤول", "Changing the driver profile requires administrator rights"));
            throw new InvalidOperationException($"NVAPI {what}: {Api.Message(status)} ({status})");
        }
    }

    /// <summary>nvapi64.dll entry points, looked up by id through nvapi_QueryInterface.</summary>
    private static class Api
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr QueryInterfaceFn(uint id);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NoArgFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int OutHandleFn(out IntPtr h);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int HandleFn(IntPtr h);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int HandleBufFn(IntPtr h, byte[] buf);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FindAppFn(IntPtr h, byte[] name, out IntPtr profile, byte[] app);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FindProfileFn(IntPtr h, byte[] name, out IntPtr profile);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CreateProfileFn(IntPtr h, byte[] profile, out IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int TwoHandleFn(IntPtr h, IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int TwoHandleBufFn(IntPtr h, IntPtr p, byte[] buf);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetSettingFn(IntPtr h, IntPtr p, uint id, byte[] buf);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int DeleteSettingFn(IntPtr h, IntPtr p, uint id);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ErrorMessageFn(int status, byte[] buf64);

        private static readonly object Lock = new();
        private static QueryInterfaceFn? _qi;
        private static bool _initialized;

        private static T Fn<T>(uint id) where T : Delegate
        {
            var ptr = _qi!(id);
            if (ptr == IntPtr.Zero) throw new InvalidOperationException($"NVAPI function 0x{id:X8} not available");
            return Marshal.GetDelegateForFunctionPointer<T>(ptr);
        }

        public static void Init()
        {
            lock (Lock)
            {
                if (_initialized) return;
                if (!NativeLibrary.TryLoad("nvapi64.dll", out var lib))
                    throw new InvalidOperationException(L.T("لم يتم العثور على برنامج تشغيل NVIDIA (nvapi64.dll)", "NVIDIA driver not found (nvapi64.dll)"));
                _qi = Marshal.GetDelegateForFunctionPointer<QueryInterfaceFn>(NativeLibrary.GetExport(lib, "nvapi_QueryInterface"));
                int st = Fn<NoArgFn>(0x0150E828)();
                if (st != Ok) throw new InvalidOperationException($"NVAPI Initialize failed ({st})");
                _initialized = true;
            }
        }

        public static int CreateSession(out IntPtr h) => Fn<OutHandleFn>(0x0694D52E)(out h);
        public static int DestroySession(IntPtr h) => Fn<HandleFn>(0xDAD9CFF8)(h);
        public static int LoadSettings(IntPtr h) => Fn<HandleFn>(0x375DBD6B)(h);
        public static int SaveSettings(IntPtr h) => Fn<HandleFn>(0xFCBC7E14)(h);
        public static int SaveSettingsToFile(IntPtr h, byte[] file) => Fn<HandleBufFn>(0x2BE25DF8)(h, file);
        public static int FindApplicationByName(IntPtr h, byte[] name, out IntPtr p, byte[] app) => Fn<FindAppFn>(0xEEE566B2)(h, name, out p, app);
        public static int FindProfileByName(IntPtr h, byte[] name, out IntPtr p) => Fn<FindProfileFn>(0x7E4A9A0B)(h, name, out p);
        public static int CreateProfile(IntPtr h, byte[] profile, out IntPtr p) => Fn<CreateProfileFn>(0xCC176068)(h, profile, out p);
        public static int DeleteProfile(IntPtr h, IntPtr p) => Fn<TwoHandleFn>(0x17093206)(h, p);
        public static int CreateApplication(IntPtr h, IntPtr p, byte[] app) => Fn<TwoHandleBufFn>(0x4347A9DE)(h, p, app);
        public static int GetProfileInfo(IntPtr h, IntPtr p, byte[] info) => Fn<TwoHandleBufFn>(0x61CD6FD6)(h, p, info);
        public static int GetSetting(IntPtr h, IntPtr p, uint id, byte[] buf) => Fn<GetSettingFn>(0x73BF8338)(h, p, id, buf);
        public static int SetSetting(IntPtr h, IntPtr p, byte[] buf) => Fn<TwoHandleBufFn>(0x577DD202)(h, p, buf);
        public static int DeleteProfileSetting(IntPtr h, IntPtr p, uint id) => Fn<DeleteSettingFn>(0xE4A26362)(h, p, id);

        public static string Message(int status)
        {
            try
            {
                var b = new byte[64];
                if (Fn<ErrorMessageFn>(0x6C2D048C)(status, b) == Ok) return Encoding.ASCII.GetString(b).TrimEnd('\0');
            }
            catch { }
            return "error";
        }
    }
}
