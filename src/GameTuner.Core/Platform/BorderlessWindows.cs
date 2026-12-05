using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace GameTuner.Core.Platform;

/// <summary>An open top-level window that could be made borderless.</summary>
public sealed record OpenWindow(IntPtr Handle, string Title, string ProcessName, int ProcessId, bool IsBorderless);

/// <summary>A game the user wants made borderless every time its window shows up.</summary>
public sealed class BorderlessFavorite
{
    public string ProcessName { get; set; } = "";
    public string Title { get; set; } = "";
}

/// <summary>
/// Turns a windowed game into a "full screen" window with no title bar or frame that covers its monitor
/// (like exclusive full screen, but Alt+Tab is instant and overlays keep working). Only the window style and
/// position are changed through the normal Windows API: nothing touches the game's files or memory, and the
/// original style is kept so the window can be put back exactly as it was.
/// Favorites and the auto-apply switch are stored in &lt;DataDir&gt;\borderless.json.
/// </summary>
public sealed class BorderlessWindows
{
    private sealed class Store
    {
        public bool AutoApply { get; set; } = true;
        public List<BorderlessFavorite> Favorites { get; set; } = [];
    }

    private sealed record Saved(long Style, long ExStyle, RECT Rect);

    private readonly string _storePath;
    private readonly object _lock = new();
    private readonly Dictionary<IntPtr, Saved> _saved = [];      // windows we changed -> how they looked before
    private readonly HashSet<IntPtr> _userRestored = [];          // restored by hand: auto-apply leaves them alone
    private Store _store;

    public BorderlessWindows(string dataDir)
    {
        _storePath = Path.Combine(dataDir, "borderless.json");
        _store = Load();
    }

    public bool AutoApply
    {
        get => _store.AutoApply;
        set { _store.AutoApply = value; Save(); }
    }

    public IReadOnlyList<BorderlessFavorite> Favorites { get { lock (_lock) return _store.Favorites.ToList(); } }

    public bool IsFavorite(string processName) =>
        Favorites.Any(f => f.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase));

    public void AddFavorite(string processName, string title)
    {
        lock (_lock)
        {
            if (_store.Favorites.Any(f => f.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase))) return;
            _store.Favorites.Add(new BorderlessFavorite { ProcessName = processName, Title = title });
        }
        Save();
    }

    public void RemoveFavorite(string processName)
    {
        lock (_lock) _store.Favorites.RemoveAll(f => f.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase));
        Save();
    }

    /// <summary>Visible top-level application windows, without this app's own windows.</summary>
    public List<OpenWindow> List()
    {
        var own = Environment.ProcessId;
        var result = new List<OpenWindow>();
        var names = new Dictionary<int, string>();
        EnumWindows((h, _) =>
        {
            if (!IsCandidate(h, out var title)) return true;
            GetWindowThreadProcessId(h, out var pid);
            if (pid == own) return true;
            if (!names.TryGetValue((int)pid, out var name))
            {
                try { using var p = Process.GetProcessById((int)pid); name = p.ProcessName; } catch { name = ""; }
                names[(int)pid] = name;
            }
            if (name.Length == 0 || Ignored.Contains(name)) return true;
            result.Add(new OpenWindow(h, title, name, (int)pid, LooksBorderless(h)));
            return true;
        }, IntPtr.Zero);
        return result;
    }

    /// <summary>Removes the frame and stretches the window over the monitor it is on. Returns an error text or null.</summary>
    public string? MakeBorderless(IntPtr h)
    {
        if (!IsWindow(h)) return L.T("النافذة لم تعد موجودة", "The window no longer exists");
        if (IsIconic(h)) ShowWindow(h, SW_RESTORE);

        var style = GetWindowLongPtr(h, GWL_STYLE).ToInt64();
        var ex = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
        GetWindowRect(h, out var rect);
        lock (_lock)
        {
            if (!_saved.ContainsKey(h)) _saved[h] = new Saved(style, ex, rect);
            _userRestored.Remove(h);
        }

        var newStyle = style & ~(WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU);
        if ((style & WS_MAXIMIZE) != 0) { ShowWindow(h, SW_RESTORE); newStyle &= ~WS_MAXIMIZE; }
        var newEx = ex & ~(WS_EX_DLGMODALFRAME | WS_EX_CLIENTEDGE | WS_EX_STATICEDGE | WS_EX_WINDOWEDGE);

        Marshal.SetLastPInvokeError(0);
        SetWindowLongPtr(h, GWL_STYLE, new IntPtr(newStyle));
        if (Marshal.GetLastPInvokeError() == ERROR_ACCESS_DENIED) return AccessDenied;
        SetWindowLongPtr(h, GWL_EXSTYLE, new IntPtr(newEx));

        var m = MonitorBounds(h);
        if (!SetWindowPos(h, HWND_TOP, m.Left, m.Top, m.Right - m.Left, m.Bottom - m.Top, SWP_FRAMECHANGED | SWP_SHOWWINDOW | SWP_NOOWNERZORDER))
            return Marshal.GetLastPInvokeError() == ERROR_ACCESS_DENIED ? AccessDenied : L.T("رفض Windows تغيير حجم النافذة", "Windows refused to resize the window");
        SetForegroundWindow(h);
        return null;
    }

    /// <summary>Puts the window back the way it was before <see cref="MakeBorderless"/>.</summary>
    public string? Restore(IntPtr h)
    {
        if (!IsWindow(h)) return L.T("النافذة لم تعد موجودة", "The window no longer exists");
        Saved? s;
        lock (_lock) { _saved.Remove(h, out s); _userRestored.Add(h); }
        if (s is null)
        {
            // changed before the app started (or by another tool): give it a normal frame back at 80% of the screen
            var style = GetWindowLongPtr(h, GWL_STYLE).ToInt64() | WS_OVERLAPPEDWINDOW;
            var m = MonitorBounds(h);
            int w = (m.Right - m.Left) * 4 / 5, hh = (m.Bottom - m.Top) * 4 / 5;
            int x = m.Left + (m.Right - m.Left - w) / 2, y = m.Top + (m.Bottom - m.Top - hh) / 2;
            s = new Saved(style, GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64(), new RECT { Left = x, Top = y, Right = x + w, Bottom = y + hh });
        }
        Marshal.SetLastPInvokeError(0);
        SetWindowLongPtr(h, GWL_STYLE, new IntPtr(s.Style));
        if (Marshal.GetLastPInvokeError() == ERROR_ACCESS_DENIED) return AccessDenied;
        SetWindowLongPtr(h, GWL_EXSTYLE, new IntPtr(s.ExStyle));
        var r = s.Rect;
        SetWindowPos(h, IntPtr.Zero, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, SWP_FRAMECHANGED | SWP_SHOWWINDOW | SWP_NOZORDER | SWP_NOOWNERZORDER);
        return null;
    }

    /// <summary>
    /// Auto-apply pass: makes the main window of every running favorite borderless (again, if the game put its
    /// frame back). Returns the names of the games changed in this pass.
    /// </summary>
    public List<string> ApplyFavorites()
    {
        var changed = new List<string>();
        if (!AutoApply) return changed;
        var favs = Favorites;
        if (favs.Count == 0) return changed;

        foreach (var group in List().Where(w => favs.Any(f => f.ProcessName.Equals(w.ProcessName, StringComparison.OrdinalIgnoreCase)))
                                    .GroupBy(w => w.ProcessId))
        {
            // the biggest window of the process is the game (launchers and splash screens are smaller)
            var main = group.OrderByDescending(w => Area(w.Handle)).First();
            bool skip;
            lock (_lock) skip = _userRestored.Contains(main.Handle);
            if (skip || main.IsBorderless) continue;
            if (Area(main.Handle) < 300 * 200) continue; // still loading / splash
            if (MakeBorderless(main.Handle) is null) changed.Add(main.Title.Length > 0 ? main.Title : main.ProcessName);
        }

        lock (_lock)
        {
            foreach (var h in _saved.Keys.Where(h => !IsWindow(h)).ToList()) _saved.Remove(h);
            _userRestored.RemoveWhere(h => !IsWindow(h));
        }
        return changed;
    }

    // ---------------------------------------------------------------- helpers

    private static string AccessDenied => L.T(
        "اللعبة تعمل بصلاحيات المسؤول، شغّل البرنامج كمسؤول ثم حاول مرة أخرى",
        "The game runs as administrator. Run this app as administrator and try again");

    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "ApplicationFrameHost", "TextInputHost", "SystemSettings", "ShellExperienceHost",
        "StartMenuExperienceHost", "SearchHost", "LockApp", "Taskmgr", "GameTunerApp", "GameTuner",
    };

    private static bool IsCandidate(IntPtr h, out string title)
    {
        title = "";
        if (!IsWindowVisible(h) || GetWindow(h, GW_OWNER) != IntPtr.Zero) return false;
        var ex = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
        if ((ex & WS_EX_TOOLWINDOW) != 0) return false;
        if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return false;
        var len = GetWindowTextLength(h);
        if (len <= 0) return false;
        var sb = new StringBuilder(len + 1);
        GetWindowText(h, sb, sb.Capacity);
        title = sb.ToString();
        return title.Length > 0;
    }

    private static bool LooksBorderless(IntPtr h)
    {
        var style = GetWindowLongPtr(h, GWL_STYLE).ToInt64();
        if ((style & (WS_CAPTION | WS_THICKFRAME)) != 0) return false;
        GetWindowRect(h, out var r);
        var m = MonitorBounds(h);
        return r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom;
    }

    private static long Area(IntPtr h) => GetWindowRect(h, out var r) ? (long)(r.Right - r.Left) * (r.Bottom - r.Top) : 0;

    private static RECT MonitorBounds(IntPtr h)
    {
        var mon = MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(mon, ref mi);
        return mi.rcMonitor;
    }

    private Store Load()
    {
        try { if (File.Exists(_storePath)) return JsonSerializer.Deserialize<Store>(File.ReadAllText(_storePath)) ?? new(); }
        catch { }
        return new();
    }

    private void Save()
    {
        try
        {
            string json;
            lock (_lock) json = JsonSerializer.Serialize(_store, new JsonSerializerOptions { WriteIndented = true });
            Directory.CreateDirectory(Path.GetDirectoryName(_storePath)!);
            AtomicFile.WriteAllText(_storePath, json);
        }
        catch { /* not critical */ }
    }

    // ---------------------------------------------------------------- Win32

    private const int GWL_STYLE = -16, GWL_EXSTYLE = -20, GW_OWNER = 4, SW_RESTORE = 9, ERROR_ACCESS_DENIED = 5;
    private const int DWMWA_CLOAKED = 14;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const long WS_CAPTION = 0x00C00000, WS_THICKFRAME = 0x00040000, WS_MINIMIZEBOX = 0x00020000,
        WS_MAXIMIZEBOX = 0x00010000, WS_SYSMENU = 0x00080000, WS_MAXIMIZE = 0x01000000,
        WS_OVERLAPPEDWINDOW = 0x00CF0000;
    private const long WS_EX_DLGMODALFRAME = 0x1, WS_EX_CLIENTEDGE = 0x200, WS_EX_STATICEDGE = 0x20000,
        WS_EX_WINDOWEDGE = 0x100, WS_EX_TOOLWINDOW = 0x80;
    private const uint SWP_NOZORDER = 0x4, SWP_FRAMECHANGED = 0x20, SWP_SHOWWINDOW = 0x40, SWP_NOOWNERZORDER = 0x200;
    private static readonly IntPtr HWND_TOP = IntPtr.Zero;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; }

    private delegate bool EnumWindowsProc(IntPtr h, IntPtr l);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr l);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, int cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder s, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)] private static extern IntPtr SetWindowLongPtr(IntPtr h, int i, IntPtr v);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr m, ref MONITORINFO mi);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
}
