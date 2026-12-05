using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using GameTuner.Core;
using GameTuner.Core.Analysis;
using GameTuner.Core.Games;
using GameTuner.Core.Profile;
using GameTuner.Core.Reporting;
using GameTuner.Core.Safety;
using GameTuner.Core.Scanning;
using GameTuner.Core.Settings;
using GameTuner.Core.Writing;
using GameTuner.Core.Drivers;
using GameTuner.Core.Platform;
using GameTuner.Core.Bethesda;
using Microsoft.Win32;
using SelectionMode = GameTuner.Core.Profile.SelectionMode;

namespace GameTuner.App;

public partial class MainWindow : Window
{
    private readonly AppService _svc = new();
    private readonly DiscoveryStore _discovery;
    private readonly LaunchWatcher _watcher;
    private readonly List<GameRow> _rows = [];
    private ICollectionView? _view;
    private GameRow? _current;
    private bool _loading;
    private bool _hiddenOnce;
    private readonly WindowsChecker _win;
    private readonly NvidiaProfiles _nv;
    private readonly BethesdaFixer _beth;
    private readonly BorderlessWindows _bl;
    private readonly System.Windows.Threading.DispatcherTimer _blTimer;
    private bool _blBusy;
    private readonly System.Windows.Threading.DispatcherTimer _slowTimer;
    private readonly System.Windows.Threading.DispatcherTimer _saveTimer;
    private readonly List<GameRecord> _pendingModeApply = [];
    private bool _onBattery = Power.OnBattery;

    private static readonly (PlayMode Mode, string Name)[] Modes =
    [
        (PlayMode.Balanced, L.T("متوازن", "Balanced")), (PlayMode.Competitive, L.T("تنافسي", "Competitive")), (PlayMode.Cinematic, L.T("سينمائي", "Cinematic")), (PlayMode.Battery, L.T("البطارية", "Battery")),
    ];
    private static string ModeAr(PlayMode m) => Modes.First(x => x.Mode == m).Name;

    private static readonly Dictionary<Tier, (string Name, string Color, string Strategy, int Order)> TierInfo = new()
    {
        [Tier.Light] = (L.T("خفيفة", "Light"), Theme.Good, L.T("الدقة الأصلية وأعلى الإعدادات، دون توليد الإطارات", "Native resolution and top settings, no frame generation"), 0),
        [Tier.Medium] = (L.T("متوسطة", "Medium"), Theme.Caution, L.T("إعدادات عالية مع رفع دقة خفيف عند الحاجة", "High settings with light upscaling when needed"), 1),
        [Tier.Heavy] = (L.T("ثقيلة", "Heavy"), Theme.Warn, L.T("رفع الدقة مع توليد الإطارات", "Upscaling with frame generation"), 2),
        [Tier.VeryHeavy] = (L.T("ثقيلة جداً", "Very heavy"), Theme.Danger, L.T("رفع دقة أقوى وتوليد إطارات أعلى", "Stronger upscaling and higher frame generation"), 3),
        [Tier.Unknown] = (L.T("غير مصنّفة", "Unclassified"), Theme.Unknown, L.T("لا تتوفر بيانات كافية", "Not enough data"), 4),
    };

    public MainWindow()
    {
        InitializeComponent();
        ThemeBtn.Content = Theme.Dark ? L.T("☀ نهاري", "☀ Day") : L.T("☾ ليلي", "☾ Night");
        ThemeBtn.ToolTip = Theme.Dark ? L.T("التبديل إلى الوضع النهاري", "Switch to day mode") : L.T("التبديل إلى الوضع الليلي", "Switch to night mode");
        SourceInitialized += (_, _) => { GlassChrome.TryApplyBackdrop(this); RegisterRamHotkey(); };
        BuildSections();
        _ramOptimizer = new GameTuner.Core.Memory.RamOptimizerService(_ramAnalyzer);
        _ramSettingsSvc = new GameTuner.Core.Memory.MemorySettingsService(_svc.DataDir);
        _discovery = DiscoveryStore.InDataDir(_svc.DataDir);
        _watcher = new LaunchWatcher(_discovery);
        _watcher.Started += g => Dispatcher.BeginInvoke(() => OnDiscoveryStarted(g));
        _watcher.Finished += (g, res, all) => Dispatcher.BeginInvoke(async () => await OnDiscoveryFinished(g, res));
        _svc.Guard.Started += e => Dispatcher.BeginInvoke(() =>
        {
            SetStatus(L.T($"{e.GameName}: أول تشغيل بعد التعديل قيد المراقبة", $"{e.GameName}: first launch after the change is being monitored"));
            if (_current is not null && _current.Game.Id == e.GameId) ShowDetails(_current);
        });
        _svc.Guard.Finished += r => Dispatcher.BeginInvoke(() => OnGuardFinished(r));
        _svc.Guard.Start(); // also picks up applies made from the command line

        _win = new WindowsChecker(_svc.DataDir, () => _svc.Last?.Hardware.Gpu.Name);
        _nv = new NvidiaProfiles(_svc.DataDir);
        _beth = new BethesdaFixer(_svc.DataDir, _svc.Backups);
        _bl = new BorderlessWindows(_svc.DataDir);
        // every 2 seconds: make running favorites borderless (cheap: one EnumWindows pass)
        _blTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _blTimer.Tick += async (_, _) => await BorderlessTickAsync();
        _blTimer.Start();
        _svc.Updated += (u, r) => Dispatcher.BeginInvoke(() => OnGameUpdated(u, r));
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        // every 15 minutes: game updates (Steam build ids / exe fingerprints) and games that were running during a mode switch
        _slowTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(15) };
        _slowTimer.Tick += async (_, _) => await BackgroundChecksAsync();
        _slowTimer.Start();
        // every minute: copy saves of games that just closed, and the scheduled "back up all"
        _saveTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _saveTimer.Tick += async (_, _) => await SaveTimerTickAsync();
        _saveTimer.Start();
        Loaded += async (_, _) => { LoadOptions(); InitCpuEngine(); InitExperienceMode(); InitMemoryEngine(); RenderBorderless(); _ = RenderBethesdaAsync(); await OpenScanAsync(); };
        Closing += OnClosing;
    }

    public bool NotificationsEnabled => _svc.Profile.Notifications;

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (Application.Current is App app && !app.Exiting)
        {
            e.Cancel = true;
            if (!_svc.Profile.CloseToTray) { Dispatcher.BeginInvoke(new Action(app.ExitApp)); return; } // can't close from inside Closing
            Hide(); // closing the window keeps the app in the tray
            if (!_hiddenOnce) { _hiddenOnce = true; app.NotifyHidden(); }
        }
        else { DisposeCpuEngine(); DisposeMemoryEngine(); _watcher.Dispose(); _svc.Guard.Dispose(); _slowTimer.Stop(); _blTimer.Stop(); _saveTimer.Stop(); SystemEvents.PowerModeChanged -= OnPowerModeChanged; }
    }

    // ===================== game updates / power =====================

    private async Task BackgroundChecksAsync()
    {
        if (_svc.Last is null) return;
        try { await Task.Run(() => _svc.CheckUpdates()); } catch { }
        if (_pendingModeApply.Count > 0) await ApplyModeToPendingAsync();
    }

    private void OnGameUpdated(UpdateCheck u, ApplyResult? r)
    {
        var e = u.Event;
        var parts = new List<string> { L.T("تم تحديث اللعبة", "The game was updated") };
        if (e.Lost.Count > 0)
            parts.Add(r is { Success: true } ? L.T($"وحذف التحديث {e.Lost.Count} من إعداداتك، وتمت إعادتها ✔", $"the update wiped {e.Lost.Count} of your settings and they were restored ✔") : L.T($"وحذف التحديث {e.Lost.Count} من إعداداتك. افتح صفحة اللعبة واضغط \"تطبيق\"", $"the update wiped {e.Lost.Count} of your settings. Open its page and press \"Apply\""));
        if (e.NewSettings.Count > 0) parts.Add(L.T("وتتضمن إعدادات جديدة: ", "new settings: ") + string.Join(L.Sep, e.NewSettings.Take(4)));
        if (e.Lost.Count == 0 && e.NewSettings.Count == 0) parts.Add(L.T("وإعداداتك لم تتأثر", "your settings are intact"));
        var text = string.Join(L.Sep, parts) + ".";
        if (e.Lost.Count > 0 || e.NewSettings.Count > 0) (Application.Current as App)?.Notify("GameTuner: " + u.Game.Name, text);
        SetStatus($"{u.Game.Name}: {text}");
        if (_current?.Game.Id == u.Game.Id) ShowDetails(_current);
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.StatusChange) return;
        Dispatcher.BeginInvoke(async () =>
        {
            bool now = Power.OnBattery;
            if (now == _onBattery) return;
            _onBattery = now;
            if (!_svc.Profile.AutoBatteryMode || _svc.Last is null) return;
            _pendingModeApply.Clear();
            var (done, running) = await Task.Run(() => _svc.ApplyManaged());
            _pendingModeApply.AddRange(running);
            int changed = done.Count(r => r.Success && r.Applied > 0);
            var text = (now ? L.T("تم فصل الشاحن: تفعيل وضع البطارية", "Unplugged: Battery mode on") : L.T("تم توصيل الشاحن: إعادة الألعاب إلى وضعها", "Plugged in: games back to their mode")) +
                       L.T($" ({changed} لعبة تم تغييرها)", $" ({changed} game(s) changed)") + (running.Count > 0 ? L.T($"، و{running.Count} قيد التشغيل حالياً وسيتم تغييرها بعد إغلاقها", $", and {running.Count} running now will change after they close") : "");
            (Application.Current as App)?.Notify("GameTuner", text);
            SetStatus(text);
            if (_current is not null) ShowDetails(_current);
        });
    }

    private async Task ApplyModeToPendingAsync()
    {
        var ready = _pendingModeApply.Where(g => !GameProcess.IsRunning(g)).ToList();
        foreach (var g in ready)
        {
            _pendingModeApply.Remove(g);
            await Task.Run(() => _svc.Apply(g));
        }
    }

    private static IEnumerable<RadioButton> Radios(Panel p) => p.Children.OfType<RadioButton>();
    private static int TagOf(RadioButton r) => int.Parse((string)r.Tag, CultureInfo.InvariantCulture);
    private static void CheckTag(Panel p, int tag) { foreach (var r in Radios(p)) r.IsChecked = TagOf(r) == tag; }
    private static int CheckedTag(Panel p, int fallback) => Radios(p).FirstOrDefault(r => r.IsChecked == true) is { } r ? TagOf(r) : fallback;

    private void GameMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || _current is null || sender is not RadioButton rb) return;
        var g = _current.Game;
        int tag = TagOf(rb);
        PlayMode? m = tag < 0 ? null : Modes[tag].Mode;
        if (_svc.Profile.GameModes.TryGetValue(g.Id, out var was) ? was == m : m is null) return;
        _svc.SetMode(g, m);
        SetStatus(L.T($"{g.Name}: الوضع {ModeAr(_svc.Profile.ModeOf(g.Id))}. راجع التعديلات المقترحة ثم اضغط \"تطبيق\".", $"{g.Name}: {ModeAr(_svc.Profile.ModeOf(g.Id))} mode. Review the suggested changes and press \"Apply\"."));
        ShowDetails(_current);
    }

    private void DefaultMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton rb) return;
        _svc.Profile.DefaultMode = Modes[TagOf(rb)].Mode;
        _svc.SaveProfile();
        SetStatus(L.T($"الوضع الافتراضي: {ModeAr(_svc.Profile.DefaultMode)}. يُطبَّق عند الضغط على \"تطبيق على المحددة\".", $"Default mode: {ModeAr(_svc.Profile.DefaultMode)}. It takes effect when you press \"Apply to selected\"."));
        if (_current is not null) ShowDetails(_current);
    }

    // ===================== NVIDIA driver profile =====================

    private void ShowDriver(GameRecord g)
    {
        bool nvidia = NvidiaProfiles.IsNvidia(_svc.Last?.Hardware.Gpu.Name);
        if (!nvidia || !g.Installed || g.Excluded) { DriverBox.Visibility = Visibility.Collapsed; return; }
        DriverBox.Visibility = Visibility.Visible;
        var v = _nv.Read(g);
        bool ok = v.Supported;
        DrvApply.IsEnabled = ok;
        DrvUndo.Visibility = v.Managed ? Visibility.Visible : Visibility.Collapsed;
        if (!ok) { DrvSub.Text = L.T("تعذّر الوصول إلى إعدادات برنامج التشغيل: ", "Could not reach the driver settings: ") + v.Error; DrvGlobal.Visibility = Visibility.Collapsed; return; }

        DrvSub.Text = (v.ProfileName is null
            ? L.T($"لا يوجد ملف تعريف للعبة في برنامج التشغيل، وسيتم إنشاء ملف لـ {string.Join(L.Sep, v.Exes)}.", $"The game has no driver profile, so one will be created for {string.Join(L.Sep, v.Exes)}.")
            : L.T("ملف التعريف: ", "Profile: ") + v.ProfileName + (v.Predefined ? L.T(" (ملف تعريف NVIDIA للعبة).", " (NVIDIA's profile for the game).") : ".")) +
            L.T(" يسري التغيير من التشغيل القادم للعبة، ولا يمسّ ملفاتها.", " Changes take effect on the next launch and do not touch the game files.");
        _loading = true;
        CheckTag(DrvVSyncPanel, (int)v.Current.VSync);
        _loading = false;
        DrvFps.Text = v.Current.FpsLimit.ToString(CultureInfo.InvariantCulture);
        DrvLowLat.IsChecked = v.Current.LowLatency;
        DrvDlss.IsChecked = v.Current.DlssLatest;
        var tags = new Dictionary<string, string> { ["fps"] = L.T("حد الإطارات", "frame rate cap"), ["lowlat"] = L.T("زمن الاستجابة المنخفض", "low latency"), ["vsync"] = "V-Sync", ["dlss"] = L.T("نموذج DLSS", "DLSS model") };
        var global = (v.FromGlobal ?? []).Select(t => tags[t]).ToList();
        DrvGlobal.Visibility = global.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        DrvGlobal.Text = L.T($"مأخوذ من إعداداتك العامة في NVIDIA: {string.Join(L.Sep, global)}. أي تغيير هنا يسري على هذه اللعبة فقط.", $"Inherited from your global NVIDIA settings: {string.Join(L.Sep, global)}. Changing it here affects this game only.");
    }

    private void DriverApply_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        var g = _current.Game;
        if (!int.TryParse(DrvFps.Text.Trim(), out var fps) || fps < 0 || fps > 1000 || (fps > 0 && fps < 20))
        { Info(L.T("حد الإطارات: أدخل 0 (بدون حد) أو رقماً بين 20 و 1000.", "Frame rate cap: enter 0 (no cap) or a number from 20 to 1000."), g.Name); return; }
        var c = new DriverChoice(fps, DrvLowLat.IsChecked == true, (VSyncChoice)CheckedTag(DrvVSyncPanel, 0), DrvDlss.IsChecked == true);

        var warn = "";
        if (fps > 0 && _svc.AnalyzeFps(g) is { IsCapped: true } a)
            warn = L.T($"\n\n⚠ تحتوي اللعبة نفسها على حد للإطارات ({a.LowestCap}). سيُطبَّق الحد الأقل بينهما، لذا يُفضّل عدم تعيين حدّين مختلفين.", $"\n\n⚠ The game itself has a frame rate cap ({a.LowestCap}). The lower of the two wins, so avoid setting two different caps.");
        if (!Confirm(L.T($"سيتم تعديل ملف تعريف برنامج التشغيل لـ {g.Name}.\nسيتم حفظ نسخة من جميع إعدادات برنامج التشغيل مسبقاً، ويمكنك استعادتها عبر زر \"استعادة الإعدادات السابقة\".{warn}\n\nهل تريد المتابعة؟", $"The driver profile for {g.Name} will be changed.\nA copy of all driver settings is saved first, and you can undo it with \"Restore previous settings\".{warn}\n\nContinue?"))) return;
        try
        {
            var msg = _nv.Apply(g, c);
            _svc.History.Add(g.Id, HistoryKind.Driver, HistoryActor.Player, msg,
                             [$"FPS {c.FpsLimit}, Low Latency {c.LowLatency}, V-Sync {c.VSync}, DLSS latest {c.DlssLatest}"]);
            Info(msg, g.Name);
            SetStatus($"{g.Name}: {msg}");
        }
        catch (Exception ex) { Info("✕ " + ex.Message, g.Name); }
        ShowDetails(_current);
    }

    private void DriverUndo_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        var g = _current.Game;
        if (!Confirm(L.T($"ستتم استعادة ملف تعريف برنامج التشغيل لـ {g.Name} إلى ما كان عليه قبل البرنامج. هل تريد المتابعة؟", $"The driver profile for {g.Name} will be restored to how it was before the app. Continue?"))) return;
        try { var m = _nv.Undo(g); _svc.History.Add(g.Id, HistoryKind.Driver, HistoryActor.Player, m); Info(m, g.Name); }
        catch (Exception ex) { Info("✕ " + ex.Message, g.Name); }
        ShowDetails(_current);
    }

    // ===================== Windows check =====================

    private void RenderWindows()
    {
        List<WinCheck> checks;
        try { checks = _win.Run(); }
        catch (Exception ex) { SetStatus(L.T("فشل فحص إعدادات Windows: ", "Windows check failed: ") + ex.Message); return; }
        WinList.ItemsSource = checks.Select(c => new WinRow(c)).ToList();
        _lastWin = checks;
        _ = RenderSuggestionsAsync(); // Windows issues are part of the suggestions
    }

    private void WinCheck_Click(object sender, RoutedEventArgs e) { RenderWindows(); SetStatus(L.T("تم فحص إعدادات Windows", "Windows settings checked")); }

    private void WinFix_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is string id) FixWindows(id);
    }

    private void FixWindows(string id)
    {
        var c = _win.Run().FirstOrDefault(x => x.Id == id);
        if (c is null) return;
        var extra = (c.NeedsAdmin ? L.T("\nسيطلب Windows صلاحيات المسؤول.", "\nWindows will ask for administrator permission.") : "") + (c.NeedsRestart ? L.T("\nيسري التغيير بعد إعادة تشغيل الجهاز.", "\nTakes effect after a restart.") : "");
        if (!Confirm(L.T($"{c.Title}: من \"{c.Current}\" إلى \"{c.Recommended}\".{extra}\nسيتم حفظ الوضع الحالي ويمكنك استعادته.\n\nهل تريد المتابعة؟", $"{c.Title}: from \"{c.Current}\" to \"{c.Recommended}\".{extra}\nThe current state is saved and can be undone.\n\nContinue?"))) return;
        try { var msg = _win.Fix(id); SetStatus($"{c.Title}: {msg}"); if (c.NeedsRestart) Info(msg, c.Title); }
        catch (Exception ex) { Info("✕ " + ex.Message, c.Title); }
        RenderWindows();
    }

    private void WinUndo_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not string id) return;
        if (!Confirm(L.T("ستتم استعادة هذا الإعداد إلى ما كان عليه قبل الإصلاح. هل تريد المتابعة؟", "This setting will be restored to how it was before the fix. Continue?"))) return;
        try { SetStatus(_win.Undo(id)); }
        catch (Exception ex) { Info("✕ " + ex.Message, "Windows"); }
        RenderWindows();
    }

    // ===================== Bethesda games =====================

    private async Task RenderBethesdaAsync()
    {
        List<BethGame> games;
        try { games = await Task.Run(() => _beth.Find()); }
        catch (Exception ex) { SetStatus(L.T("فشل البحث عن ألعاب بيثسدا: ", "Bethesda search failed: ") + ex.Message); return; }
        var rows = await Task.Run(() => games.Select(g => new BethRow(g, _beth)).ToList());
        BethList.ItemsSource = rows;
        BethEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void BethFind_Click(object sender, RoutedEventArgs e)
    {
        await RenderBethesdaAsync();
        SetStatus(L.T($"ألعاب بيثسدا: تم العثور على {(BethList.ItemsSource as List<BethRow>)?.Count ?? 0}", $"Bethesda games: {(BethList.ItemsSource as List<BethRow>)?.Count ?? 0} found"));
    }

    private async void BethAdd_Click(object sender, RoutedEventArgs e)
    {
        var names = string.Join(";", BethesdaFixer.Catalog.Select(d => d.Exe));
        var dlg = new OpenFileDialog { Filter = L.T("ملف اللعبة", "Game file") + $" ({names})|{names}", Title = L.T("اختر ملف exe الخاص باللعبة", "Pick the game's exe file") };
        if (dlg.ShowDialog(this) != true) return;
        var def = _beth.AddManual(dlg.FileName);
        if (def is null) { Info(L.T("هذه ليست من الألعاب المدعومة: ", "This is not one of the supported games: ") + string.Join(", ", BethesdaFixer.Catalog.Select(d => d.Name)), "GameTuner"); return; }
        await RenderBethesdaAsync();
        SetStatus(L.T($"تمت إضافة {def.Name}", $"{def.Name} added"));
    }

    private async void BethApply_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not BethRow r) return;
        var ids = r.Fixes.Where(f => f.IsChecked).Select(f => f.Fix.Id).ToList();
        if (ids.Count == 0) { Info(L.T("اختر إصلاحاً واحداً على الأقل.", "Pick at least one fix."), r.Name); return; }
        try
        {
            var report = await Task.Run(() => _beth.Apply(r.Game, ids, r.UseLoader));
            Info(string.Join(Environment.NewLine, report), r.Name);
            SetStatus(L.T($"{r.Name}: تم الإصلاح ✔", $"{r.Name}: fixed ✔"));
        }
        catch (Exception ex) { Info("✕ " + ex.Message, r.Name); }
        await RenderBethesdaAsync();
    }

    private void BethPlay_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not BethRow r) return;
        try { Process.Start(new ProcessStartInfo(_beth.ShortcutPath(r.Game)) { UseShellExecute = true }); }
        catch (Exception ex) { Info("✕ " + ex.Message, r.Name); }
    }

    private async void BethRestore_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not BethRow r) return;
        if (!Confirm(L.T($"ستعود إعدادات {r.Name} إلى ما كانت عليه قبل أول إصلاح، وتُحذف الأيقونة. هل تريد المتابعة؟", $"{r.Name}'s settings will go back to how they were before the first fix, and the icon is removed. Continue?"))) return;
        try { SetStatus($"{r.Name}: " + await Task.Run(() => _beth.Restore(r.Game))); }
        catch (Exception ex) { Info("✕ " + ex.Message, r.Name); }
        await RenderBethesdaAsync();
    }

    // ===================== crash guard =====================

    private void OnGuardFinished(GuardResult r)
    {
        var app = Application.Current as App;
        var title = "GameTuner: " + r.Entry.GameName;
        switch (r.Outcome)
        {
            case GuardOutcome.Confirmed:
                SetStatus(L.T($"{r.Entry.GameName}: عملت اللعبة دون مشاكل بعد التعديل ✔", $"{r.Entry.GameName}: ran without problems after the change ✔"));
                break;
            case GuardOutcome.RolledBack:
                var text = L.T($"{r.Reason}، لذا تمت استعادة الإعدادات السابقة للتعديل ({r.Entry.Changes.Count} تعديل).", $"{r.Reason}, so the settings from before the change were restored ({r.Entry.Changes.Count} change(s)).");
                if (r.NewlyBlocked.Count > 0) text += L.T(" تكرّر ذلك مرتين، لذا لن يُطبَّق هذا التعديل على اللعبة مجدداً.", " This happened twice, so this change will not be applied to the game again.");
                app?.Notify(title, text);
                SetStatus($"{r.Entry.GameName}: {text}");
                break;
            case GuardOutcome.RollbackFailed:
                app?.Notify(title, important: true, text: r.Reason + L.T(". يُرجى استعادة الإعدادات الأصلية من صفحة اللعبة.", ". Please restore the original settings from the game page."));
                SetStatus($"{r.Entry.GameName}: {r.Reason}");
                break;
        }
        if (_current is not null && _current.Game.Id == r.Entry.GameId) ShowDetails(_current);
    }

    // ===================== scan =====================

    public async Task ScanAsync()
    {
        ScanBtn.IsEnabled = false;
        SetStatus(L.T("جارٍ الفحص... (قراءة فقط)", "Scanning... (read-only)"));
        try
        {
            await _svc.ScanAsync(true, m => Dispatcher.Invoke(() => SetStatus(m.Trim())));
            ShowScanResults();
            SetStatus(L.T("اكتمل الفحص", "Scan complete"));
            await BackgroundChecksAsync(); // game updates since last time
        }
        catch (Exception ex)
        {
            SetStatus(L.T("فشل الفحص: ", "Scan failed: ") + ex.Message);
        }
        finally { ScanBtn.IsEnabled = true; }
    }

    /// <summary>On open: scan, or (when the player turned that off) show the last scan's saved results.</summary>
    private async Task OpenScanAsync()
    {
        if (_svc.Profile.ScanOnOpen || !_svc.LoadLastScan()) { await ScanAsync(); return; }
        ShowScanResults();
        SetStatus(L.T($"هذه نتائج آخر فحص ({_svc.Last!.ScannedAt:yyyy-MM-dd HH:mm}). اضغط «فحص» لتحديثها.", $"These are the last scan's results ({_svc.Last!.ScannedAt:yyyy-MM-dd HH:mm}). Press Scan to refresh them."));
        try { await BackgroundChecksAsync(); } catch { }
    }

    private void ShowScanResults()
    {
        RenderHome();
        RenderGames();
        RenderRules();
        var r = _svc.Last!;
        int inst = r.Games.Count(g => !g.Excluded), steam = r.Games.Count(g => g.Platform == "Steam" && !g.Excluded);
        HeaderSub.Text = L.T($"آخر فحص: {r.ScannedAt:yyyy-MM-dd HH:mm} · {inst} لعبة مثبّتة ({steam} من Steam) · {r.OtherGames.Count} محذوفة يُستفاد منها في التعلّم", $"Last scan: {r.ScannedAt:yyyy-MM-dd HH:mm} · {inst} installed games ({steam} from Steam) · {r.OtherGames.Count} uninstalled used for learning");
        _watcher.SetGames(_svc.AllGames); // waits quietly for games whose settings we could not find
        RenderWindows();
    }

    private async void Scan_Click(object sender, RoutedEventArgs e) => await ScanAsync();

    private void Lang_Click(object sender, RoutedEventArgs e) => (Application.Current as App)?.SwitchLanguage(!L.En);
    private void Theme_Click(object sender, RoutedEventArgs e) => (Application.Current as App)?.SwitchTheme(!Theme.Dark);

    private void Report_Click(object sender, RoutedEventArgs e)
    {
        if (_svc.Last is null) return;
        var path = _svc.WriteReport();
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    // ===================== home =====================

    private void RenderHome()
    {
        var r = _svc.Last!;
        var h = r.Hardware;
        double Gb(long b) => b / 1024.0 / 1024 / 1024;
        ScoreText.Text = h.OverallScore.ToString("0", CultureInfo.InvariantCulture);
        HardwareList.ItemsSource = new List<KeyValuePair<string, string>>
        {
            new(L.T("بطاقة الرسوميات", "Graphics card"), $"{h.Gpu.Name} · {Gb(h.Gpu.VramBytes):0} GB"),
            new(L.T("المعالج", "CPU"), h.Cpu.Name),
            new(L.T("الذاكرة العشوائية", "RAM"), Ltr($"{Gb(h.RamBytes):0} GB" + (h.RamSpeedMhz is int s ? $" @ {s} MT/s" : ""))),
            new(L.T("الشاشة", "Display"), Ltr($"{h.Display.Width}×{h.Display.Height} @ {h.Display.RefreshHz}Hz")),
            new(L.T("التقنيات المدعومة", "Supports"), Ltr($"{h.Gpu.Features.Upscaler}, {h.Gpu.Features.NativeAa}, {h.Gpu.Features.FrameGenName} x{h.Gpu.Features.MaxFrameGen}")),
            new(L.T("عنق الزجاجة", "Bottleneck"), h.Bottlenecks.Count == 0 ? L.T("لا يوجد، الجهاز متوازن", "None, the PC is balanced") : string.Join(L.Sep, h.Bottlenecks)),
        };

        var p = r.Profile;
        PersonaSub.Text = L.T($"بناءً على تحليل إعدادات {p.GamesAnalyzed} لعبة", $"Based on the settings of {p.GamesAnalyzed} games");
        var lines = new List<string>();
        var dislikes = p.Features.Where(f => f.Verdict == Verdict.Dislike && f.Feature <= Feature.Sharpening)
                                 .OrderByDescending(f => f.Confidence).Select(f => HtmlReport.FeatureAr[f.Feature]).ToList();
        if (dislikes.Count > 0) lines.Add("✕  " + L.T("تفضّل إيقاف: ", "You turn off: ") + string.Join(L.Sep, dislikes));
        if (p.AverageQuality is double q)
            lines.Add("★  " + (q >= 0.9 ? L.T("تفضّل الإعدادات القصوى", "You prefer maximum settings") : q >= 0.65 ? L.T("تفضّل الإعدادات العالية", "You prefer high settings") : L.T("توازن بين الجودة والأداء", "You balance quality and performance")));
        if (p.Top(p.Upscalers) is { } up) lines.Add("⤢  " + L.T("تستخدم ", "You use ") + up + (p.Top(p.UpscalerModes) is { } m ? L.T(" غالباً بوضع ", ", mostly on ") + m : ""));
        if (p.Get(Feature.FrameGeneration) is { OnCount: > 0 } fg) lines.Add("⧉  " + L.T($"تفعّل توليد الإطارات في {fg.OnCount} ألعاب", $"You turn on frame generation in {fg.OnCount} games"));
        if (p.Get(Feature.Reflex) is { Verdict: Verdict.Like }) lines.Add("⚡  " + L.T("تفعّل Reflex", "You turn on Reflex"));
        if (p.Get(Feature.MotionBlur) is { Verdict: Verdict.Mixed } mb)
            lines.Add("~  " + L.T($"ضبابية الحركة: معطّلة في {mb.OffCount} من {mb.OffCount + mb.OnCount} ألعاب (متفاوت)", $"Motion blur: off in {mb.OffCount} of {mb.OffCount + mb.OnCount} games (mixed)"));
        PersonaList.ItemsSource = lines;

        TierCounts.ItemsSource = r.Games.Where(g => !g.Excluded && g.Tier is not null)
            .GroupBy(g => g.Tier!.Tier).OrderBy(g => TierInfo[g.Key].Order)
            .Select(g => new
            {
                Name = TierInfo[g.Key].Name,
                Strategy = TierInfo[g.Key].Strategy,
                Brush = Brush(TierInfo[g.Key].Color),
                Count = g.Count(),
            }).ToList();
    }

    // ===================== games =====================

    private void RenderGames()
    {
        var keepId = _current?.Game.Id;
        _rows.Clear();
        foreach (var g in _svc.AllGames)
        {
            var tier = g.Excluded ? Tier.Unknown : g.Tier?.Tier ?? Tier.Unknown;
            var row = new GameRow(g, _svc.Profile.IsSelected(g.Id))
            {
                TierBrush = Brush(TierInfo[tier].Color),
                Group = GroupOf(g, tier).Name,
                GroupOrder = GroupOf(g, tier).Order,
                Sub = Describe(g),
                Fps = g.Tier is { Tier: not Tier.Unknown } t ? (t.EstimatedNativeFps > 300 ? "+300 FPS" : $"~{t.EstimatedNativeFps:0} FPS") : "",
            };
            row.SelectedChanged += OnRowSelectedChanged;
            _rows.Add(row);
        }
        _loading = true;
        ModeAll.IsChecked = _svc.Profile.Mode == SelectionMode.All;
        ModeSelected.IsChecked = _svc.Profile.Mode != SelectionMode.All;
        (_svc.Profile.GroupBy switch { GamesGrouping.Platform => GroupPlatform, GamesGrouping.Genre => GroupGenre, GamesGrouping.Name => GroupName, _ => GroupTier }).IsChecked = true;
        _loading = false;

        _view = CollectionViewSource.GetDefaultView(_rows.OrderBy(r => r.GroupOrder).ThenBy(r => r.Name).ToList());
        _view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(GameRow.Group)));
        _view.Filter = FilterRow;
        GamesList.ItemsSource = _view;

        if (keepId is not null && _rows.FirstOrDefault(r => r.Game.Id == keepId) is { } keep) GamesList.SelectedItem = keep;
        SyncDiscoveredGamesToMemoryEngine();
        int installedCount = _rows.Count(r => r.Game.Installed);
        int managedCount = _rows.Count(r => r.Game.Installed && r.Selected);
        KpiGamesCount.Text = L.T($"{installedCount} لعبة", $"{installedCount} games");
        KpiGamesManaged.Text = L.T($"يُدير البرنامج {managedCount} منها", $"{managedCount} managed by app");
    }

    // Steam gives most games several genres and nearly all of them "Action", so each game goes under its
    // most specific one: the first of these it has. Labels that aren't a kind of game come last.
    private static readonly (string Steam, string Ar, string En)[] Genres =
    [
        ("Racing", "سباقات", "Racing"),
        ("Sports", "رياضة", "Sports"),
        ("Strategy", "استراتيجية", "Strategy"),
        ("Simulation", "محاكاة", "Simulation"),
        ("RPG", "تقمّص أدوار (RPG)", "RPG"),
        ("Massively Multiplayer", "أونلاين جماعية", "Massively multiplayer"),
        ("Adventure", "مغامرة", "Adventure"),
        ("Casual", "خفيفة / كاجوال", "Casual"),
        ("Action", "أكشن", "Action"),
        ("Indie", "مستقلة (إندي)", "Indie"),
        ("Free To Play", "مجانية", "Free to play"),
        ("Early Access", "وصول مبكر", "Early access"),
    ];

    private static readonly string[] PlatformOrder = ["Steam", "Xbox", "Epic", "GOG", "Battle.net", "EA", "Ubisoft"];

    private (string Name, int Order) GroupOf(GameRecord g, Tier tier)
    {
        if (!g.Installed) return (L.T("غير مثبّتة (للتعلّم فقط)", "Not installed (learning only)"), int.MaxValue);
        switch (_svc.Profile.GroupBy)
        {
            case GamesGrouping.Platform:
                var pi = Array.IndexOf(PlatformOrder, g.Platform);
                return (PlatformAr(g.Platform), pi < 0 ? 100 : pi);
            case GamesGrouping.Genre:
                var have = g.Store?.Genres ?? [];
                for (var i = 0; i < Genres.Length; i++)
                    if (have.Contains(Genres[i].Steam, StringComparer.OrdinalIgnoreCase)) return (L.T(Genres[i].Ar, Genres[i].En), i);
                return have.Count > 0 ? (have[0], 50) : (L.T("فئة غير معروفة", "Unknown genre"), 100);
            case GamesGrouping.Name:
                // One heading per first letter (A, B, C…); names starting with a digit or symbol go under "#" first.
                var first = g.Name.TrimStart().FirstOrDefault();
                return char.IsLetter(first) ? (char.ToUpperInvariant(first).ToString(), 1 + char.ToUpperInvariant(first)) : ("#", 0);
            default:
                return g.Excluded ? (L.T("مستثناة", "Excluded"), 9) : (TierInfo[tier].Name, TierInfo[tier].Order);
        }
    }

    private void GroupBy_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || _svc.Last is null || sender is not RadioButton { Tag: string tag }) return;
        _svc.Profile.GroupBy = Enum.Parse<GamesGrouping>(tag);
        _svc.SaveProfile();
        RenderGames();
    }

    private static string Describe(GameRecord g)
    {
        var parts = new List<string>();
        parts.Add(PlatformAr(g.Platform));
        if (g.Engine?.Engine is GameEngine.Unreal) parts.Add("Unreal");
        if (g.Engine?.Engine is GameEngine.Unity) parts.Add("Unity");
        if (g.Manual) parts.Add(L.T("مضافة يدوياً", "Added by hand"));
        if (g.Excluded) parts.Add(g.ExcludeReason ?? L.T("مستثناة", "Excluded"));
        else if (g.Engine?.AntiCheat is { } ac) parts.Add(L.T($"مكافحة غش ({ac})", $"Anti-cheat ({ac})"));
        else if (g.Settings?.HasSignals != true) parts.Add(L.T("لم يتم العثور على ملف الإعدادات", "Settings file not found"));
        else if (g.Tier?.Plan is { } p && g.Tier.Tier != Tier.Unknown) parts.Add(PlanShort(p));
        return string.Join(" · ", parts);
    }

    // ===================== hand-added games =====================

    private async void AddGame_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = L.T("ملف تشغيل اللعبة", "Game program") + " (*.exe)|*.exe",
            Title = L.T("اختر ملف exe الخاص باللعبة", "Pick the game's exe file"),
        };
        if (dlg.ShowDialog(this) != true) return;

        var root = AddExe(dlg.FileName, null, alertIfKnown: true);
        if (root is not null) await RescanAndShowAsync([root]);
    }

    /// <summary>
    /// Asks for the name and saves the exe as a hand-added game. Returns the game's root folder when it was
    /// added (a rescan makes it show up), or null when it was already listed or the player cancelled.
    /// </summary>
    private string? AddExe(string exe, string? suggestedName, bool alertIfKnown)
    {
        InstalledGame ig; GameRecord? existing;
        try { (ig, existing) = _svc.PreviewManualGame(exe); }
        catch (Exception ex) { Info("✕ " + ex.Message, "GameTuner"); return null; }

        if (existing is not null && !existing.Manual)
        {
            var msg = L.T($"هذه اللعبة موجودة في القائمة بالفعل باسم \"{existing.Name}\".", $"This game is already in the list as \"{existing.Name}\".");
            if (alertIfKnown) Info(msg, "GameTuner"); else SetStatus(msg);
            ShowGame(existing.Id);
            return null;
        }

        var name = PromptText(L.T("إضافة لعبة", "Add a game"),
            L.T($"ملف التشغيل:\n{exe}\n\nاسم اللعبة (يُستخدم للبحث عن متطلباتها في متجر Steam):", $"Program:\n{exe}\n\nGame name (used to look up its requirements on the Steam store):"),
            string.IsNullOrWhiteSpace(suggestedName) ? ig.Name : suggestedName);
        if (string.IsNullOrWhiteSpace(name)) return null;

        try { _svc.AddManualGame(exe, name); }
        catch (Exception ex) { Info("✕ " + ex.Message, "GameTuner"); return null; }
        return Path.GetFullPath(ig.Root).TrimEnd('\\');
    }

    /// <summary>One rescan for everything just added, then shows the last one.</summary>
    private async Task RescanAndShowAsync(List<string> roots)
    {
        await ScanAsync();
        var added = roots.Select(root => _svc.Last?.Games.FirstOrDefault(g => g.InstallPath is { } p &&
                              Path.GetFullPath(p).TrimEnd('\\').Equals(root, StringComparison.OrdinalIgnoreCase)))
                         .OfType<GameRecord>().ToList();
        if (added.Count == 0) return;
        var last = added[^1];
        ShowGame(last.Id);
        if (added.Count > 1)
            SetStatus(L.T($"تمت إضافة {added.Count} ألعاب ✔", $"{added.Count} games added ✔"));
        else
            SetStatus(last.Settings?.HasSignals == true
                ? L.T($"تمت إضافة {last.Name} ✔", $"{last.Name} added ✔")
                : L.T($"تمت إضافة {last.Name}، لكن لم يُعثر على ملف إعداداتها بعد. استخدم \"اكتشاف ملف الإعدادات الآن\".", $"{last.Name} added, but its settings file was not found yet. Use \"Find the settings file now\"."));
    }

    /// <summary>Switches to the Games tab and selects the game.</summary>
    private void ShowGame(string id)
    {
        Tabs.SelectedItem = GamesTab;
        SelectGame(id);
    }

    // ===================== drag & drop =====================

    private bool _dropBusy;

    private static string[]? DroppedPaths(DragEventArgs e) =>
        e.Data.GetDataPresent(DataFormats.FileDrop) ? e.Data.GetData(DataFormats.FileDrop) as string[] : null;

    // While something is dragged over the window, DragOver fires many times a second. When it stops
    // (dragged out, Esc pressed, or the drop cancelled), nothing else reliably tells us, so the overlay
    // hides itself shortly after the last DragOver.
    private System.Windows.Threading.DispatcherTimer? _dropHideTimer;

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        var ok = !_dropBusy && DroppedPaths(e) is { Length: > 0 };
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        DropOverlay.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true; // text boxes would otherwise refuse file drops over them
        if (ok) HideDropOverlaySoon();
    }

    private void Window_DragLeave(object sender, DragEventArgs e) => HideDropOverlaySoon(150);

    /// <summary>Hides the overlay unless another DragOver arrives first (which restarts the countdown).</summary>
    private void HideDropOverlaySoon(int ms = 400)
    {
        _dropHideTimer ??= new System.Windows.Threading.DispatcherTimer();
        _dropHideTimer.Stop();
        _dropHideTimer.Interval = TimeSpan.FromMilliseconds(ms);
        _dropHideTimer.Tick -= DropHideTimer_Tick;
        _dropHideTimer.Tick += DropHideTimer_Tick;
        _dropHideTimer.Start();
    }

    /// <summary>Mouse events don't fire during a drag, so any mouse move means no drag is in progress.</summary>
    private void Window_MouseMoveNoDrag(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (DropOverlay.Visibility == Visibility.Visible) DropOverlay.Visibility = Visibility.Collapsed;
    }

    private void DropHideTimer_Tick(object? sender, EventArgs e)
    {
        _dropHideTimer?.Stop();
        DropOverlay.Visibility = Visibility.Collapsed;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        e.Handled = true;
        if (_dropBusy || DroppedPaths(e) is not { Length: > 0 } paths) return;
        if (_svc.Last is null)
        {
            Info(L.T("انتظر حتى ينتهي الفحص، ثم اسحب اللعبة مرة أخرى.", "Wait for the scan to finish, then drag the game again."), "GameTuner");
            return;
        }

        _dropBusy = true;
        try
        {
            Activate(); // the drop leaves Explorer in front; dialogs below need this window active
            var known = _svc.AllGames.ToList();
            var roots = new List<string>();
            var problems = new List<string>();
            foreach (var path in paths)
            {
                SetStatus(L.T($"جارٍ البحث عن اللعبة في {Path.GetFileName(path.TrimEnd('\\'))}...", $"Looking for the game in {Path.GetFileName(path.TrimEnd('\\'))}..."));
                var r = await Task.Run(() => DropResolver.Resolve(path, known));
                string? exe = null;
                switch (r.Kind)
                {
                    case DropKind.Known:
                        ShowGame(r.GameId!);
                        SetStatus(L.T("هذه اللعبة موجودة في القائمة بالفعل", "This game is already in the list"));
                        continue;
                    case DropKind.Fail:
                        problems.Add($"• {Path.GetFileName(path.TrimEnd('\\'))}: {r.Message}");
                        continue;
                    case DropKind.Choose:
                        exe = PickExe(r);
                        break;
                    case DropKind.Exe:
                        exe = r.Exe;
                        break;
                }
                if (exe is not null && AddExe(exe, r.Name, alertIfKnown: false) is { } root) roots.Add(root);
            }
            if (problems.Count > 0) Info(string.Join("\n\n", problems), "GameTuner");
            if (roots.Count > 0) await RescanAndShowAsync(roots);
            else if (problems.Count > 0) SetStatus(L.T("لم تُضف أي لعبة", "No game was added"));
        }
        finally { _dropBusy = false; }
    }

    /// <summary>The player picks the game's exe when a folder holds several that look alike.</summary>
    private string? PickExe(DropResult r)
    {
        var folder = r.Folder ?? Path.GetDirectoryName(r.Candidates.FirstOrDefault() ?? "") ?? "";
        string Label(string f)
        {
            var rel = folder.Length > 0 && f.StartsWith(folder, StringComparison.OrdinalIgnoreCase) ? f[folder.Length..].TrimStart('\\') : f;
            try { return $"{rel}    ({new FileInfo(f).Length / (1024.0 * 1024.0):0.#} MB)"; } catch { return rel; }
        }

        var list = new ListBox { Height = 240, MinWidth = 520, Margin = new Thickness(0, 10, 0, 14), FlowDirection = FlowDirection.LeftToRight };
        foreach (var c in r.Candidates) list.Items.Add(new ListBoxItem { Content = Label(c), Tag = c, ToolTip = c });
        list.SelectedIndex = 0;

        string? picked = null;
        var ok = new Button { Content = L.T("إضافة", "Add"), IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var browse = new Button { Content = L.T("اختيار ملف آخر...", "Pick another file..."), Style = (Style)FindResource("Ghost"), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = L.T("إلغاء", "Cancel"), IsCancel = true, Style = (Style)FindResource("Ghost") };
        var w = new Window
        {
            Title = L.T("أي ملف هو اللعبة؟", "Which file is the game?"), Owner = this, SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, FlowDirection = FlowDirection,
            Background = Background, FontFamily = FontFamily, FontSize = FontSize, ShowInTaskbar = false,
        };
        void Accept() { if (list.SelectedItem is ListBoxItem { Tag: string f }) { picked = f; w.DialogResult = true; } }
        ok.Click += (_, _) => Accept();
        list.MouseDoubleClick += (_, _) => Accept();
        browse.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog
            {
                Filter = L.T("ملف تشغيل اللعبة", "Game program") + " (*.exe)|*.exe",
                Title = L.T("اختر ملف exe الخاص باللعبة", "Pick the game's exe file"),
                InitialDirectory = Directory.Exists(folder) ? folder : "",
            };
            if (dlg.ShowDialog(w) == true) { picked = dlg.FileName; w.DialogResult = true; }
        };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(browse);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, MaxWidth = 560,
            Text = L.T($"وجدت أكثر من ملف تشغيل في:\n{folder}\n\nاختر ملف اللعبة نفسها (الأرجح في الأعلى):",
                       $"More than one program was found in:\n{folder}\n\nPick the game itself (likeliest first):"),
        });
        panel.Children.Add(list);
        panel.Children.Add(buttons);
        w.Content = panel;
        w.Loaded += (_, _) => list.Focus();
        return w.ShowDialog() == true ? picked : null;
    }

    private async void RemoveManual_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        var g = _current.Game;
        if (!Ask(L.T($"إزالة {g.Name} من الألعاب المضافة يدوياً؟ لن تُحذف اللعبة أو إعداداتها.", $"Remove {g.Name} from the hand-added games? The game and its settings are not deleted."),
                 g.Name, MessageBoxImage.Question)) return;
        _svc.RemoveManualGame(g);
        _current = null;
        NoGame.Visibility = Visibility.Visible;
        Details.Visibility = Visibility.Collapsed;
        await ScanAsync();
        SetStatus(L.T($"تمت إزالة {g.Name} من الألعاب المضافة يدوياً", $"{g.Name} removed from hand-added games"));
    }

    private void SelectGame(string id)
    {
        if (_rows.FirstOrDefault(r => r.Game.Id == id) is not { } row) return;
        GamesList.SelectedItem = row;
        GamesList.ScrollIntoView(row);
    }

    /// <summary>A small text prompt (WPF has none built in).</summary>
    private string? PromptText(string title, string message, string initial)
    {
        var box = new TextBox { Text = initial, Margin = new Thickness(0, 10, 0, 14), MinWidth = 380 };
        var ok = new Button { Content = L.T("إضافة", "Add"), IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = L.T("إلغاء", "Cancel"), IsCancel = true, Style = (Style)FindResource("Ghost") };
        var w = new Window
        {
            Title = title, Owner = this, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FlowDirection = FlowDirection,
            Background = Background, FontFamily = FontFamily, FontSize = FontSize, ShowInTaskbar = false,
        };
        ok.Click += (_, _) => w.DialogResult = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 520 });
        panel.Children.Add(box);
        panel.Children.Add(buttons);
        w.Content = panel;
        w.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return w.ShowDialog() == true ? box.Text.Trim() : null;
    }

    private static string PlatformAr(string p) => p switch
    {
        "Steam" => "Steam",
        "Xbox" => "Xbox / Game Pass",
        "Battle.net" => "Battle.net",
        "Epic" => "Epic",
        "EA" => "EA",
        "Ubisoft" => "Ubisoft",
        "GOG" => "GOG",
        _ => L.T("بدون منصة", "No platform"),
    };

    private static string PlanShort(Plan p) =>
        (p.Mode is "DLAA" or "Native AA" ? p.Mode : $"{p.Upscaler} {p.Mode}") + (p.FrameGen > 1 ? $" + FG ×{p.FrameGen}" : "");

    private bool FilterRow(object o)
    {
        var r = (GameRow)o;
        if (OnlySelected.IsChecked == true && !r.Selected) return false;
        if (!r.Game.Installed && ShowUninstalled.IsChecked != true) return false;
        var q = SearchBox.Text.Trim();
        return q.Length == 0 || r.Name.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private void Search_Changed(object sender, TextChangedEventArgs e) => _view?.Refresh();
    private void Filter_Click(object sender, RoutedEventArgs e) => _view?.Refresh();

    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || _svc.Last is null) return;
        _svc.Profile.Mode = ModeAll.IsChecked == true ? SelectionMode.All : SelectionMode.Selected;
        _svc.SaveProfile();
        foreach (var r in _rows) r.SetSelectedSilently(_svc.Profile.IsSelected(r.Game.Id));
        SetStatus(_svc.Profile.Mode == SelectionMode.All ? L.T("يُدير البرنامج جميع الألعاب (باستثناء التي تُلغي تحديدها)", "The app manages all games (except those you uncheck)") : L.T("يُدير البرنامج الألعاب المحددة فقط", "The app manages selected games only"));
    }

    private void OnRowSelectedChanged(GameRow row)
    {
        var p = _svc.Profile;
        var id = row.Game.Id;
        p.Selected.RemoveAll(x => x == id);
        p.Excluded.RemoveAll(x => x == id);
        if (row.Selected) { if (p.Mode == SelectionMode.Selected) p.Selected.Add(id); }
        else if (p.Mode == SelectionMode.All) p.Excluded.Add(id);
        _svc.SaveProfile();
        SetStatus(row.Selected ? L.T($"يُدير البرنامج {row.Name}", $"The app now manages {row.Name}") : L.T($"لم يعد البرنامج يُدير {row.Name}", $"The app no longer manages {row.Name}"));
        if (_current == row) ShowDetails(row);
    }

    private void Game_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (GamesList.SelectedItem is GameRow row) ShowDetails(row);
    }

    private void ShowDetails(GameRow row)
    {
        _current = row;
        var g = row.Game;
        NoGame.Visibility = Visibility.Collapsed;
        Details.Visibility = Visibility.Visible;
        DName.Text = g.Name;
        DSub.Text = string.Join(" · ", new[]
        {
            PlatformAr(g.Platform) + (g.Installed ? "" : L.T(" · غير مثبّتة", " · not installed")),
            g.Engine?.Engine switch { GameEngine.Unreal => "Unreal Engine", GameEngine.Unity => "Unity", _ => null },
            g.Store?.ReleaseYear?.ToString(),
            g.DriveType,
            g.Manual ? L.T("مضافة يدوياً", "added by hand") : null,
            row.Selected ? L.T("يُديرها البرنامج", "managed by the app") : L.T("لا يُديرها البرنامج", "not managed"),
        }.Where(x => x is not null));
        DRemoveManual.Visibility = g.Manual ? Visibility.Visible : Visibility.Collapsed;

        if (g.Tier is { Tier: not Tier.Unknown } t)
        {
            DFps.Text = L.T($"الفئة: {TierInfo[t.Tier].Name} · بدون رفع الدقة حوالي {t.EstimatedNativeFps:0} FPS (تقديري)", $"Tier: {TierInfo[t.Tier].Name} · about {t.EstimatedNativeFps:0} FPS without upscaling (estimate)");
            DPlan.Text = HtmlReport.PlanText(t.Plan);
            DReasons.Text = string.Join("\n", t.Reasons);
            DPlan.Visibility = Visibility.Visible;
        }
        else
        {
            DFps.Text = !g.Installed ? L.T("اللعبة غير مثبّتة. يقتصر البرنامج على التعلّم من إعداداتها دون تعديلها", "The game is not installed. The app only learns from its settings and does not change them")
                      : L.T("لا تتوفر بيانات كافية لتصنيفها، وسيتم تصنيفها بعد قياس الإطارات", "Not enough data to classify it; it will be classified after measuring frame rate");
            DPlan.Visibility = Visibility.Collapsed;
            DReasons.Text = "";
        }

        ShowFps(g);
        ShowDriver(g);
        ShowGameCpuSection(g);

        var (plan, state) = _svc.Plan(g);

        // quick mode
        _loading = true;
        var def = _svc.Profile.DefaultMode;
        DModeDefault.Content = L.T($"الافتراضي ({ModeAr(def)})", $"Default ({ModeAr(def)})");
        CheckTag(DModePanel, _svc.Profile.GameModes.TryGetValue(g.Id, out var gm) ? Array.FindIndex(Modes, x => x.Mode == gm) : -1);
        DModePanel.IsEnabled = g.Installed && !g.Excluded;
        _loading = false;
        var active = _svc.ModeFor(g);
        DModeNote.Text = active == PlayMode.Battery && _svc.Profile.AutoBatteryMode && Power.OnBattery ? L.T("🔋 يعمل الجهاز على البطارية: وضع البطارية مفعّل", "🔋 Running on battery: Battery mode is on") : "";

        // last game update
        if (state.Updates.FirstOrDefault() is { } up)
        {
            DUpdate.Visibility = Visibility.Visible;
            DUpdate.Text = L.T($"آخر تحديث للعبة: {up.At:yyyy-MM-dd HH:mm}", $"Last game update: {up.At:yyyy-MM-dd HH:mm}") +
                           (up.Lost.Count > 0 ? L.T($" · حذف {up.Lost.Count} من إعداداتك", $" · wiped {up.Lost.Count} of your settings") : L.T(" · لم تتأثر إعداداتك", " · your settings were not affected")) +
                           (up.NewSettings.Count > 0 ? L.T(" · إعدادات جديدة: ", " · new settings: ") + string.Join(L.Sep, up.NewSettings.Take(4)) : "");
        }
        else DUpdate.Visibility = Visibility.Collapsed;
        DBlock.Visibility = plan.CanApply ? Visibility.Collapsed : Visibility.Visible;
        DBlock.Text = plan.BlockReason ?? "";
        DChanges.ItemsSource = plan.Changes.Select(c => new { c.Reason, Detail = $"{Path.GetFileName(c.File)}  {Applier.Describe(c)}" }).ToList();
        DNoChanges.Visibility = plan.CanApply && plan.Changes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DNotes.ItemsSource = plan.Warnings.Concat(plan.Notes).ToList();
        DApply.IsEnabled = plan.CanApply && plan.Changes.Count > 0;
        DLock.IsChecked = _svc.Profile.LockEngineIni.Contains(g.Id);
        DLock.Visibility = g.Engine?.Engine == GameEngine.Unreal && plan.CanApply ? Visibility.Visible : Visibility.Collapsed;

        DOverrides.ItemsSource = state.Overrides.Select(o => o.Detail).ToList();
        DNoOverrides.Visibility = state.Overrides.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DClearOverrides.Visibility = state.Overrides.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var pending = _svc.Guard.Pending().FirstOrDefault(p => p.GameId == g.Id);
        DGuardPending.Visibility = pending is null ? Visibility.Collapsed : Visibility.Visible;
        DGuardPending.Text = pending is null ? "" : pending.FirstSeen is null
            ? L.T($"🛡 بانتظار أول تشغيل بعد التعديل ({pending.Changes.Count} تعديل): إذا تعطّلت اللعبة أو أُغلقت سريعاً، ستتم استعادة الإعدادات تلقائياً.", $"🛡 Waiting for the first launch after the change ({pending.Changes.Count} change(s)): if the game crashes or closes quickly, the settings are restored automatically.")
            : L.T("🛡 اللعبة قيد التشغيل الآن وتحت المراقبة.", "🛡 The game is running now and being monitored.");
        DBlocked.ItemsSource = state.Blocked.Select(b => $"{b.Detail}  ({b.At:yyyy-MM-dd})").ToList();
        DBlockedBox.Visibility = state.Blocked.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var backups = _svc.Backups.List(g.Id);
        DBackups.ItemsSource = backups.Select(b => new BackupRow(b)).ToList();
        DNoBackups.Visibility = backups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DBackups.Visibility = backups.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        DRestoreSel.Visibility = DBackups.Visibility;
        DRestoreOriginal.Visibility = backups.Any(b => b.IsOriginal) ? Visibility.Visible : Visibility.Collapsed;

        DFiles.Text = string.Join("\n", g.ConfigFiles);
        ShowDiscovery(g);
        ShowExtras(g);
    }

    // ===================== settings discovery =====================

    private void ShowDiscovery(GameRecord g)
    {
        var found = _discovery.Get(g.Id);
        var cur = _watcher.Current;
        bool watchingThis = cur?.Game.Id == g.Id;
        bool missing = g.Settings?.HasSignals != true;
        // shown for every installed game: the name search can pick the wrong file, and watching the game fixes that
        DDiscover.Visibility = g.Installed && !g.Excluded ? Visibility.Visible : Visibility.Collapsed;
        DDiscoverBtn.Visibility = !watchingThis && found is null ? Visibility.Visible : Visibility.Collapsed;
        DDiscoverBtn.IsEnabled = true; // starting here replaces a watch on a game that isn't running
        DDiscoverDone.Visibility = watchingThis ? Visibility.Visible : Visibility.Collapsed;
        DDiscoverForget.Visibility = found is not null && !watchingThis ? Visibility.Visible : Visibility.Collapsed;

        DDiscoverText.Text = watchingThis
            ? L.T("المراقبة جارية دون التأثير على اللعبة. شغّل اللعبة، وغيّر أي إعداد (مثل الدقة) واحفظه، ثم أغلق اللعبة. سيبحث البرنامج عن الملف بعد إغلاقها، أو اضغط \"انتهيت\".", "Watching without affecting the game. Launch it, change any setting (such as resolution) and save, then close the game. The app searches for the file after it closes, or press \"Done\".")
            : found is not null
                ? L.T($"اكتشف البرنامج هذا الملف أثناء اللعب ({found.FoundAt:yyyy-MM-dd HH:mm}).", $"The app found this file while you played ({found.FoundAt:yyyy-MM-dd HH:mm}).")
                : cur is not null
                    ? L.T($"البرنامج ينتظر تشغيل {cur.Game.Name}. لاكتشاف إعدادات هذه اللعبة بدلاً منها، اضغط \"اكتشاف ملف الإعدادات الآن\".", $"The app is waiting for {cur.Game.Name}. To find this game's settings instead, press \"Find the settings file now\".")
                    : !missing
                        ? L.T("إذا كانت الإعدادات المعروضة غير صحيحة، اضغط \"اكتشاف ملف الإعدادات الآن\" ثم شغّل اللعبة وغيّر أي إعداد واحفظه وأغلقها، وسيعتمد البرنامج الملف الصحيح.", "If the settings shown are wrong, press \"Find the settings file now\", then launch the game, change any setting, save and close it, and the app will use the right file.")
                        : L.T("لم يتم العثور على ملف إعداداتها. عند تشغيلها، سيراقب البرنامج بهدوء دون التأثير على اللعبة. غيّر أي إعداد واحفظه ثم أغلق اللعبة، وسيكتشف البرنامج ملفها تلقائياً.", "Its settings file was not found. When you launch it, the app watches quietly without affecting the game. Change any setting, save it and close the game, and the file is found automatically.");
    }

    private void Discover_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        if (!_watcher.StartManual(_current.Game))
            Info(L.T($"{_watcher.Current?.Game.Name} تعمل الآن ويراقبها البرنامج. أغلقها أولاً ثم أعد المحاولة.", $"{_watcher.Current?.Game.Name} is running and being watched. Close it first, then try again."), L.T("اكتشاف", "Discovery"));
    }

    private void DiscoverDone_Click(object sender, RoutedEventArgs e)
    {
        SetStatus(L.T("جارٍ البحث عن ملف الإعدادات...", "Searching for the settings file..."));
        _watcher.FinishNow();
    }

    private async void DiscoverForget_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        if (!Confirm(L.T("سيتجاهل البرنامج الملف المكتشف ويعود لمراقبة اللعبة في المرة القادمة. هل تريد المتابعة؟", "The app will forget the found file and watch the game again next time. Continue?"))) return;
        _discovery.Forget(_current.Game.Id);
        await ScanAsync();
    }

    private void OnDiscoveryStarted(GameRecord g)
    {
        (Application.Current as App)?.Notify("GameTuner: " + g.Name,
            L.T("غيّر أي إعداد داخل اللعبة واحفظه، وبعد إغلاقها سيتعرّف البرنامج على ملف إعداداتها.", "Change any setting in the game and save it; after you close it the app will know its settings file."));
        SetStatus(L.T($"جارٍ مراقبة {g.Name} لتحديد ملف إعداداتها (دون التأثير على اللعبة)", $"Watching {g.Name} to find its settings file (without affecting the game)"));
        if (_current is not null) ShowDiscovery(_current.Game);
    }

    private async Task OnDiscoveryFinished(GameRecord g, DiscoveredConfig? res)
    {
        var app = Application.Current as App;
        if (res is null)
        {
            app?.Notify("GameTuner: " + g.Name, L.T("لم يتم العثور على ملف الإعدادات. في المرة القادمة، غيّر أحد الإعدادات واحفظه قبل إغلاق اللعبة.", "The settings file was not found. Next time, change a setting and save it before closing the game."));
            SetStatus(L.T($"{g.Name}: لم يتم العثور على ملف إعدادات", $"{g.Name}: no settings file found"));
            if (_current is not null) ShowDiscovery(_current.Game);
            return;
        }
        app?.Notify("GameTuner: " + g.Name, L.T("تم العثور على ملف إعداداتها ✔ أصبح بإمكان البرنامج قراءتها وضبطها.", "Its settings file was found ✔ The app can now read and tune it."));
        await ScanAsync();
        SetStatus($"{g.Name}: " + L.T("تم العثور على ملف الإعدادات", "settings file found") + $" ({string.Join(L.Sep, res.Files.Concat(res.RegistryKeys).Select(Path.GetFileName))})");
    }

    // ===================== frame cap =====================

    private void ShowFps(GameRecord g)
    {
        if (!g.Installed || g.Excluded) { FpsBox.Visibility = Visibility.Collapsed; return; }
        FpsBox.Visibility = Visibility.Visible;
        var a = _svc.AnalyzeFps(g);
        var color = a.Risk switch { FpsRisk.Danger => Theme.Danger, FpsRisk.Caution => Theme.Warn, _ => Theme.Line };
        FpsBox.BorderBrush = Brush(color);
        FpsWarnings.Foreground = Brush(a.Risk == FpsRisk.Danger ? Theme.Danger : Theme.Warn);
        var warn = a.Warnings.Select(w => "⚠ " + w.Replace("**", "")).ToList();
        if (a.Risk == FpsRisk.Caution)
            warn.Add(L.T($"البديل الآمن: أبقِ اللعبة على 60 إطاراً، واستخدم Lossless Scaling أو توليد الإطارات بمعدّل ×2 أو ×3 للوصول إلى {a.Target} دون تعديل اللعبة.", $"Safer alternative: keep the game at 60 and use Lossless Scaling or frame generation at ×2 or ×3 to reach {a.Target} without touching the game."));
        FpsWarnings.ItemsSource = warn;

        if (a.IsCapped)
        {
            FpsTitle.Text = L.T($"الإطارات محدودة عند {a.LowestCap}", $"Frame rate is capped at {a.LowestCap}");
            FpsDetail.Text = string.Join("\n", a.Caps.Select(c => $"{c.Key}={c.OldValue}  ({Path.GetFileName(c.File)})"));
            FpsUnlockBtn.Content = L.T($"رفع حد الإطارات إلى {a.Target}", $"Unlock frame rate to {a.Target}");
            FpsUnlockBtn.Style = (Style)FindResource(a.Risk == FpsRisk.Danger ? "DangerBtn" : typeof(Button));
            FpsUnlockBtn.Visibility = Visibility.Visible;
        }
        else
        {
            FpsTitle.Text = a.BlockReason is null ? L.T("الإطارات: لا يوجد حد في ملفات الإعدادات", "Frame rate: no cap found in the settings files") : L.T("الإطارات: ", "Frame rate: ") + a.BlockReason;
            FpsDetail.Text = (a.VSyncOn ? L.T($"V-Sync مفعّل، لذا تتوقف الإطارات عند {_svc.Last!.Hardware.Display.RefreshHz}. ", $"V-Sync is on, so the frame rate stops at {_svc.Last!.Hardware.Display.RefreshHz}. ") : "") +
                             L.T("إذا كان الحد داخل ملف اللعبة نفسه، تجد الحل المعروف له تحت.", "If the cap is inside the game's exe, the known fix for it is shown below.");
            FpsUnlockBtn.Visibility = Visibility.Collapsed;
        }
        ShowManualFps(a);
        ShowFixes(g, a);
    }

    /// <summary>Orange games: let the player pick the value / switch off V-Sync themselves. Red (ban risk) never gets this.</summary>
    private void ShowManualFps(FpsAnalysis a)
    {
        FpsManual.Visibility = Visibility.Collapsed;
        if (a.Risk != FpsRisk.Caution) return;
        if (!a.CanManual)
        {
            if (a.BlockReason is null)
                FpsDetail.Text += L.T("\nلم يتم العثور على إعداد للإطارات في ملفاتها: الحد غالباً داخل ملف اللعبة نفسه (exe)، ولا يعدّله البرنامج.", "\nNo frame rate setting was found in its files: the cap is probably inside the game executable, which the app does not modify.");
            return;
        }
        FpsUnlockBtn.Visibility = Visibility.Collapsed; // the manual box replaces the one-click button here
        FpsManual.Visibility = Visibility.Visible;
        FpsManualCapRow.Visibility = a.IsCapped ? Visibility.Visible : Visibility.Collapsed;
        FpsManualValue.Text = a.Target.ToString();
        FpsManualVSync.Visibility = a.VSyncLines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        FpsManualVSync.IsChecked = !a.IsCapped && a.VSyncLines.Count > 0;
        if (!a.IsCapped)
            FpsManualVSync.Content = L.T("إيقاف V-Sync (المسؤول عن تقييد الإطارات بمعدّل تحديث الشاشة). لا يوجد حد للإطارات في اللعبة، لذا ستصبح الإطارات غير محدودة", "Turn off V-Sync (it caps the frame rate to the refresh rate). The game has no frame cap, so the frame rate becomes fully unlocked");
        else
            FpsManualVSync.Content = L.T("إيقاف V-Sync أيضاً (المسؤول عن تقييد الإطارات بمعدّل تحديث الشاشة)", "Also turn off V-Sync (it caps the frame rate to the refresh rate)");
    }

    private void ManualFps_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        var g = _current.Game;
        var a = _svc.AnalyzeFps(g);
        if (!a.CanManual) return;

        int? target = null;
        if (a.IsCapped)
        {
            if (!int.TryParse(FpsManualValue.Text.Trim(), out var t) || t < 20 || t > 1000)
            { Info(L.T("أدخل عدد إطارات بين 20 و 1000.", "Enter a frame rate between 20 and 1000."), g.Name); return; }
            target = t;
        }
        bool vsyncOff = FpsManualVSync.Visibility == Visibility.Visible && FpsManualVSync.IsChecked == true;
        if (target is null && !vsyncOff) { Info(L.T("لم تحدد أي تعديل.", "You did not choose anything to change."), g.Name); return; }

        var what = new List<string>();
        if (target is int tv) what.Add(L.T($"الإطارات من {a.LowestCap} إلى {tv}", $"frame rate from {a.LowestCap} to {tv}"));
        if (vsyncOff) what.Add(L.T("إيقاف V-Sync", "turn off V-Sync") + (a.IsCapped ? "" : L.T(" (تصبح الإطارات غير محدودة)", " (frame rate fully unlocked)")));
        var warnings = string.Join("\n", a.Warnings.Select(w => "• " + w.Replace("**", "")));
        if (!Ask(L.T($"تعديل على مسؤوليتك\n\n{g.Name}: {string.Join("، و", what)}.\n\n{warnings}\n\nلا يوجد خطر حظر، لكن قد تحدث مشاكل في اللعبة أثناء اللعب. في حال حدوث ذلك، استعد الإعدادات الأصلية عبر زر \"استعادة الإعدادات الأصلية\".\n\nهل تريد المتابعة؟",
                      $"Change at your own risk\n\n{g.Name}: {string.Join(" and ", what)}.\n\n{warnings}\n\nThere is no ban risk, but the game may misbehave while playing. If it does, use \"Restore original settings\".\n\nContinue?"),
                 L.T("تعديل على مسؤوليتك", "At your own risk"), MessageBoxImage.Warning)) return;

        var res = _svc.UnlockFps(g, target, vsyncOff);
        Info(res.Success ? $"✔ {res.Message}{GuardHint(res)}" : $"✕ {res.Message}", g.Name);
        SetStatus($"{g.Name}: {res.Message}");
        ShowDetails(_current);
    }

    private void UnlockFps_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        var g = _current.Game;
        var a = _svc.AnalyzeFps(g);
        if (!a.IsCapped) return;
        var warnings = string.Join("\n", a.Warnings.Select(w => "• " + w.Replace("**", "")));
        string summary = L.T($"{g.Name}: الإطارات من {a.LowestCap} إلى {a.Target}.", $"{g.Name}: frame rate from {a.LowestCap} to {a.Target}.");

        switch (a.Risk)
        {
            case FpsRisk.Safe:
                if (!Confirm(summary + L.T("\n\nسيتم إنشاء نسخة احتياطية مسبقاً، ويمكنك الرجوع إليها في أي وقت.\n\nهل تريد المتابعة؟", "\n\nA backup is made first, and you can return to it at any time.\n\nContinue?"))) return;
                break;

            case FpsRisk.Caution:
                if (!Ask(L.T($"⚠ تحذير\n\n{warnings}\n\nقد يؤدي رفع حد الإطارات في هذه اللعبة إلى تعطّلها أو حدوث مشاكل أثناء اللعب.\n\nهل تريد المتابعة؟", $"⚠ Warning\n\n{warnings}\n\nUnlocking the frame rate in this game may break it or cause gameplay problems.\n\nDo you want to continue?"),
                         L.T("تحذير: قد يؤثر على اللعبة", "Warning: may break the game"), MessageBoxImage.Warning)) return;
                if (!Ask(L.T($"تأكيد نهائي\n\n{summary}\n\nفي حال حدوث مشاكل، استعد الإعدادات الأصلية عبر زر \"استعادة الإعدادات الأصلية\".\n\nهل أنت متأكد؟", $"Final confirmation\n\n{summary}\n\nIf problems occur, use \"Restore original settings\".\n\nAre you sure?"),
                         L.T("تأكيد نهائي", "Final confirmation"), MessageBoxImage.Warning)) return;
                break;

            case FpsRisk.Danger:
                if (!Ask(L.T($"⛔ خطر حظر الحساب\n\n{warnings}\n\nقد يُعدّ أي تعديل على ملفات هذه اللعبة غشاً، وقد يُحظر حسابك بشكل نهائي. سيعدّل البرنامج إعداد القائمة فقط، إلا أن الخطر يبقى قائماً.\n\nهل تريد المتابعة رغم الخطر؟", $"⛔ Account ban risk\n\n{warnings}\n\nAny change to this game's files may be treated as cheating, and your account may be banned permanently. The app only changes the menu setting, but the risk is real.\n\nContinue despite the risk?"),
                         L.T("خطر حظر الحساب", "Account ban risk"), MessageBoxImage.Stop)) return;
                if (!Ask(L.T($"⛔ تأكيد نهائي\n\nأنت تتحمّل خطر حظر حسابك في {g.Name}.\nتستعيد النسخة الاحتياطية الملف، لكنها لا تستعيد الحساب في حال حظره.\n\nهل أنت متأكد تماماً؟", $"⛔ Final confirmation\n\nYou accept the risk of your {g.Name} account being banned.\nThe backup restores the file, but not the account if it gets banned.\n\nAre you completely sure?"),
                         L.T("تأكيد نهائي: خطر الحظر", "Final confirmation: ban risk"), MessageBoxImage.Stop)) return;
                break;
        }

        var res = _svc.UnlockFps(g);
        Info(res.Success ? $"✔ {res.Message}\n" + L.T($"أصبح حد الإطارات {a.Target}.", $"Frame rate now goes up to {a.Target}.") + GuardHint(res) : $"✕ {res.Message}", g.Name);
        SetStatus($"{g.Name}: {res.Message}");
        ShowDetails(_current);
    }

    private static string GuardHint(ApplyResult res) => res.Applied > 0
        ? L.T("\n\nسيكون أول تشغيل للعبة تحت المراقبة: إذا تعطّلت أو أُغلقت سريعاً، ستتم استعادة الإعدادات تلقائياً.", "\n\nThe next launch is monitored: if the game crashes or closes quickly, the settings are restored automatically.")
        : "";

    private static MessageBoxOptions BoxOptions => L.En ? MessageBoxOptions.None : MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign;

    private static bool Ask(string text, string title, MessageBoxImage icon) =>
        MessageBox.Show(text, title, MessageBoxButton.YesNo, icon, MessageBoxResult.No, BoxOptions) == MessageBoxResult.Yes;

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        var g = _current.Game;
        var (plan, _) = _svc.Plan(g);
        if (!Confirm(L.T($"سيتم تطبيق {plan.Changes.Count} تعديل على {g.Name}.\nسيتم إنشاء نسخة احتياطية مسبقاً، ويمكنك الرجوع إليها في أي وقت.\n\nهل تريد المتابعة؟", $"{plan.Changes.Count} change(s) will be applied to {g.Name}.\nA backup is made first, and you can return to it at any time.\n\nContinue?"))) return;
        var res = _svc.Apply(g, DLock.Visibility == Visibility.Visible ? DLock.IsChecked == true : null);
        Info(res.Success ? $"✔ {res.Message}{GuardHint(res)}" : $"✕ {res.Message}", g.Name);
        SetStatus($"{g.Name}: {res.Message}");
        ShowDetails(_current);
    }

    private void ApplyAll_Click(object sender, RoutedEventArgs e)
    {
        var targets = _rows.Where(r => r.Selected).Select(r => r.Game).ToList();
        if (targets.Count == 0) { Info(L.T("لا توجد ألعاب محددة. حدّد الألعاب التي تريد أن يُديرها البرنامج.", "No games are selected. Check the games you want the app to manage."), L.T("تطبيق", "Apply")); return; }
        var plans = targets.Select(g => (g, _svc.Plan(g).Plan)).Where(x => x.Plan.CanApply && x.Plan.Changes.Count > 0).ToList();
        if (plans.Count == 0) { Info(L.T("جميع الألعاب المحددة مضبوطة وفق قواعدك ✔", "All selected games already match your rules ✔"), L.T("تطبيق", "Apply")); return; }
        int total = plans.Sum(p => p.Plan.Changes.Count);
        if (!Confirm(L.T($"سيتم تطبيق التعديلات على {plans.Count} لعبة ({total} تعديل).\nسيتم إنشاء نسخة احتياطية لكل لعبة مسبقاً.\n\nهل تريد المتابعة؟", $"Changes will be applied to {plans.Count} game(s) ({total} change(s)).\nEach game is backed up first.\n\nContinue?"))) return;
        var lines = new List<string>();
        foreach (var (g, _) in plans)
        {
            var res = _svc.Apply(g);
            lines.Add($"{(res.Success ? "✔" : "✕")} {g.Name}: {res.Message}");
        }
        Info(string.Join("\n", lines), L.T("النتيجة", "Result"));
        if (_current is not null) ShowDetails(_current);
        int ok = lines.Count(l => l.StartsWith("✔"));
        SetStatus(L.T($"تم التطبيق على {ok} من {lines.Count} لعبة", $"Applied to {ok} of {lines.Count} games"));
    }

    private void RestoreOriginal_Click(object sender, RoutedEventArgs e) => DoRestore(BackupManager.OriginalId, L.T("الإعدادات الأصلية", "the original settings"));

    private void RestoreSelected_Click(object sender, RoutedEventArgs e)
    {
        if (DBackups.SelectedItem is BackupRow b) DoRestore(b.Info.Id, b.Title);
        else Info(L.T("يُرجى اختيار نسخة من القائمة أولاً.", "Please select a backup from the list first."), L.T("استعادة", "Restore"));
    }

    private void DoRestore(string id, string label)
    {
        if (_current is null) return;
        var g = _current.Game;
        if (!Confirm(L.T($"ستتم استعادة {g.Name} إلى: {label}.\nسيتم حفظ الوضع الحالي مسبقاً لتتمكن من التراجع.\n\nهل تريد المتابعة؟", $"{g.Name} will be restored to: {label}.\nThe current state is saved first so you can undo.\n\nContinue?"))) return;
        try
        {
            _svc.Restore(g, id);
            Info(L.T("✔ تمت الاستعادة", "✔ Restored"), g.Name);
            SetStatus(L.T($"{g.Name}: تمت الاستعادة إلى {label}", $"{g.Name}: restored to {label}"));
        }
        catch (Exception ex) { Info("✕ " + ex.Message, g.Name); }
        ShowDetails(_current);
    }

    private void ClearOverrides_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        if (!Confirm(L.T("سيعود البرنامج للتحكم في هذه الإعدادات وفق قواعدك. هل تريد المتابعة؟", "The app will manage these settings by your rules again. Continue?"))) return;
        _svc.States.ClearOverrides(_current.Game.Id);
        ShowDetails(_current);
    }

    private void Unblock_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        var g = _current.Game;
        if (!Ask(L.T("تسبّبت هذه التعديلات في تعطّل تشغيل اللعبة مرتين سابقاً.\n\nفي حال إعادة تطبيقها، سيكون أول تشغيل تحت المراقبة كالمعتاد، وإذا تعطّلت اللعبة مرتين مجدداً فستُحظر مرة أخرى.\n\nهل تريد تجربتها مرة أخرى؟", "These changes broke the game twice before.\n\nIf you apply them again, the first launch is monitored as usual, and if the game breaks twice more they are blocked again.\n\nTry them again?"),
                 g.Name, MessageBoxImage.Warning)) return;
        _svc.States.Unblock(g.Id);
        SetStatus(L.T($"{g.Name}: أُلغي حظر التعديلات، ويمكنك تطبيقها لتجربتها", $"{g.Name}: blocked changes are allowed again; apply them to try"));
        ShowDetails(_current);
    }

    // ===================== rules =====================

    private void RenderRules()
    {
        var learned = _svc.Last?.Profile;
        RulesList.ItemsSource = UserProfile.EnforceableFeatures.Select(f =>
        {
            var lp = learned?.Get(f);
            string text = lp is null || lp.OffCount + lp.OnCount == 0
                ? L.T("لم يتم العثور عليه في ألعابك", "Not found in your games")
                : lp.Verdict switch
                {
                    Verdict.Dislike => L.T($"مُستنتج: تُوقفه ({lp.OffCount} من {lp.OffCount + lp.OnCount} ألعاب، الثقة {lp.Confidence:P0})", $"Learned: you turn it off ({lp.OffCount} of {lp.OffCount + lp.OnCount} games, {lp.Confidence:P0} confidence)"),
                    Verdict.Like => L.T($"مُستنتج: تُفعّله ({lp.OnCount} من {lp.OffCount + lp.OnCount} ألعاب)", $"Learned: you turn it on ({lp.OnCount} of {lp.OffCount + lp.OnCount} games)"),
                    _ => L.T($"متفاوت: معطّل في {lp.OffCount} من {lp.OffCount + lp.OnCount} ألعاب", $"Mixed: off in {lp.OffCount} of {lp.OffCount + lp.OnCount} games"),
                };
            int choice = _svc.Profile.Rules.TryGetValue(f, out var t) ? (t == Toggle.Off ? 1 : t == Toggle.On ? 2 : 0) : 0;
            var row = new RuleRow(f, HtmlReport.FeatureAr[f], text, choice);
            row.Changed += OnRuleChanged;
            return row;
        }).ToList();
    }

    private void OnRuleChanged(RuleRow r)
    {
        if (r.Choice == 0) _svc.Profile.Rules.Remove(r.Feature);
        else _svc.Profile.Rules[r.Feature] = r.Choice == 1 ? Toggle.Off : Toggle.On;
        _svc.SaveProfile();
        SetStatus($"{r.Name}: {(r.Choice switch { 1 => L.T("معطّل دائماً", "always off"), 2 => L.T("مفعّل دائماً", "always on"), _ => L.T("تلقائي", "auto") })}");
        if (_current is not null) ShowDetails(_current);
    }

    private void LoadOptions()
    {
        var p = _svc.Profile;
        OptLearned.IsChecked = p.UseLearned;
        OptMaxQuality.IsChecked = p.MaxQualityOnLightGames;
        OptEngine.IsChecked = p.UseEngineIniOverrides;
        OptAntiCheat.IsChecked = p.SkipAntiCheatGames;
        OptReapply.IsChecked = p.ReapplyAfterUpdate;
        OptBattery.IsChecked = p.AutoBatteryMode;
        OptAutoGpu.IsChecked = p.AutoGpu;
        OptAutoSaves.IsChecked = p.AutoSaveBackup;
        _loading = true;
        CheckTag(OptDefaultModePanel, Array.FindIndex(Modes, m => m.Mode == p.DefaultMode));
        SetStartup.IsChecked = StartupEntry.IsEnabled;
        SetScanOnOpen.IsChecked = p.ScanOnOpen;
        SetNotify.IsChecked = p.Notifications;
        (p.CloseToTray ? SetCloseTray : SetCloseExit).IsChecked = true;
        _loading = false;
    }

    // ===================== app settings tab =====================

    private void SetStartup_Click(object sender, RoutedEventArgs e)
    {
        var on = SetStartup.IsChecked == true;
        try
        {
            StartupEntry.Set(on, Environment.ProcessPath ?? throw new InvalidOperationException("no exe path"));
            SetStatus(on ? L.T("سيعمل البرنامج مع بداية الويندوز (مخفياً بجانب الساعة)", "The app will start with Windows (hidden next to the clock)")
                         : L.T("لن يعمل البرنامج مع بداية الويندوز", "The app will no longer start with Windows"));
        }
        catch (Exception ex)
        {
            SetStartup.IsChecked = StartupEntry.IsEnabled;
            SetStatus(L.T("تعذّر تغيير التشغيل مع الويندوز: ", "Couldn't change starting with Windows: ") + ex.Message);
        }
    }

    private void SetOption_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var p = _svc.Profile;
        p.ScanOnOpen = SetScanOnOpen.IsChecked == true;
        p.Notifications = SetNotify.IsChecked == true;
        p.CloseToTray = SetCloseExit.IsChecked != true;
        _svc.SaveProfile();
        SetStatus(L.T("تم حفظ الإعدادات", "Settings saved"));
    }

    private void Option_Click(object sender, RoutedEventArgs e)
    {
        var p = _svc.Profile;
        if (sender == OptAntiCheat && OptAntiCheat.IsChecked != true &&
            !Confirm(L.T("قد يؤدي تعديل ملفات الألعاب التي تحتوي على أنظمة مكافحة الغش إلى مشاكل أو حظر الحساب. هل أنت متأكد من إلغاء الاستثناء؟", "Changing files of games with anti-cheat may cause problems or a ban. Are you sure you want to remove the exclusion?")))
        {
            OptAntiCheat.IsChecked = true;
            return;
        }
        p.UseLearned = OptLearned.IsChecked == true;
        p.MaxQualityOnLightGames = OptMaxQuality.IsChecked == true;
        p.UseEngineIniOverrides = OptEngine.IsChecked == true;
        p.SkipAntiCheatGames = OptAntiCheat.IsChecked == true;
        p.ReapplyAfterUpdate = OptReapply.IsChecked == true;
        p.AutoBatteryMode = OptBattery.IsChecked == true;
        p.AutoGpu = OptAutoGpu.IsChecked == true;
        p.AutoSaveBackup = OptAutoSaves.IsChecked == true;
        _svc.SaveProfile();
        SetStatus(L.T("تم حفظ الخيارات", "Options saved"));
        if (_current is not null) ShowDetails(_current);
    }

    // ===================== helpers =====================

    // ===================== borderless =====================

    private void RenderBorderless()
    {
        BlAuto.IsChecked = _bl.AutoApply;
        var favs = _bl.Favorites;
        BlFavs.ItemsSource = favs;
        BlNoFav.Visibility = favs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        List<BlRow> rows;
        try { rows = _bl.List().Select(w => new BlRow(w, _bl.IsFavorite(w.ProcessName))).ToList(); }
        catch { rows = []; }
        BlWindows.ItemsSource = rows;
        BlEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task BorderlessTickAsync()
    {
        if (_blBusy || !_bl.AutoApply || _bl.Favorites.Count == 0) return;
        _blBusy = true;
        try
        {
            var changed = await Task.Run(() => _bl.ApplyFavorites());
            if (changed.Count > 0)
            {
                SetStatus(L.T("تم تحويل إلى ملء شاشة بلا حدود: ", "Made borderless: ") + L.Join(changed));
                if (IsVisible) RenderBorderless();
            }
        }
        catch { }
        finally { _blBusy = false; }
    }

    private void BlRefresh_Click(object sender, RoutedEventArgs e) => RenderBorderless();

    private void BlApply_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not BlRow r) return;
        var err = _bl.MakeBorderless(r.Window.Handle);
        SetStatus(err ?? L.T($"{r.Title}: ملء شاشة بلا حدود ✔", $"{r.Title}: borderless ✔"));
        RenderBorderless();
    }

    private void BlRestore_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not BlRow r) return;
        var err = _bl.Restore(r.Window.Handle);
        SetStatus(err ?? L.T($"{r.Title}: أُعيدت النافذة كما كانت", $"{r.Title}: window restored"));
        RenderBorderless();
    }

    private void BlFav_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not BlRow r) return;
        _bl.AddFavorite(r.Window.ProcessName, r.Title);
        SetStatus(L.T($"أُضيفت {r.Title} إلى المفضلة", $"{r.Title} added to favorites"));
        RenderBorderless();
    }

    private void BlUnfav_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not string name) return;
        _bl.RemoveFavorite(name);
        RenderBorderless();
    }

    private void BlAuto_Click(object sender, RoutedEventArgs e) => _bl.AutoApply = BlAuto.IsChecked == true;

    private void SetStatus(string s) => Status.Text = s;

    /// <summary>Wraps text in a left-to-right isolate so "32 GB @ 6400" is not reordered inside RTL.</summary>
    private static string Ltr(string s) => "\u2066" + s + "\u2069";

    private static SolidColorBrush Brush(string hex) => new((Color)ColorConverter.ConvertFromString(hex));

    private static bool Confirm(string text) =>
        MessageBox.Show(text, "GameTuner", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No, BoxOptions) == MessageBoxResult.Yes;

    private static void Info(string text, string title) =>
        MessageBox.Show(text, title, MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.OK, BoxOptions);
}

// ===================== row view-models =====================

public sealed class BethFixRow(BethFix f, bool applied)
{
    public BethFix Fix => f;
    public string Title => f.Title;
    public string Why => f.Why;
    public bool IsChecked { get; set; } = true;
    public string State => applied ? L.T("✔ مطبّق", "✔ applied") : "";
}

public sealed class BethRow
{
    public BethRow(BethGame g, BethesdaFixer fixer)
    {
        Game = g;
        Fixes = g.Def.Fixes.Select(f => new BethFixRow(f, fixer.IsApplied(g, f))).ToList();
        PlayVis = File.Exists(fixer.ShortcutPath(g)) ? Visibility.Visible : Visibility.Collapsed;
        RestoreVis = fixer.HasBackup(g) ? Visibility.Visible : Visibility.Collapsed;
    }

    public BethGame Game { get; }
    public List<BethFixRow> Fixes { get; }
    public string Name => Game.Def.Name;
    public string Where => "⁦" + Game.GameDir + "⁩";
    public string Warning => Game.HasSettings ? "" : L.T("لم أجد ملفات إعدادات اللعبة في مجلد My Games. شغّل اللعبة مرة واحدة حتى القائمة الرئيسية ثم ارجع هنا.", "The game's settings files are not in My Games yet. Start the game once (to the main menu), then come back here.");
    public Visibility WarningVis => Game.HasSettings ? Visibility.Collapsed : Visibility.Visible;
    public bool UseLoader { get; set; } = true;
    public string LoaderText => L.T($"التشغيل عبر {Path.GetFileName(Game.LoaderPath)} (لدعم المودات)", $"Start through {Path.GetFileName(Game.LoaderPath)} (for mods)");
    public Visibility LoaderVis => Game.LoaderPath is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility PlayVis { get; }
    public Visibility RestoreVis { get; }
}

public sealed class BlRow(OpenWindow w, bool favorite)
{
    public OpenWindow Window => w;
    public string Title => w.Title;
    public string Sub => "⁦" + w.ProcessName + ".exe⁩" + (w.IsBorderless ? L.T(" · بلا حدود", " · borderless") : "") + (favorite ? L.T(" · في المفضلة", " · in favorites") : "");
    public Visibility OnVis => w.IsBorderless ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OffVis => w.IsBorderless ? Visibility.Collapsed : Visibility.Visible;
    public Visibility FavVis => favorite ? Visibility.Collapsed : Visibility.Visible;
}

public sealed class WinRow(WinCheck c)
{
    public string Id => c.Id;
    public string Title => c.Title;
    public string Detail => L.T($"الحالي: {c.Current}   ·   المقترح: {c.Recommended}", $"Current: {c.Current}   ·   Suggested: {c.Recommended}");
    public string Why => c.Why;
    public string Flags => string.Join(" · ", new[] { c.NeedsAdmin ? L.T("يتطلب صلاحيات المسؤول", "Needs administrator rights") : null, c.NeedsRestart ? L.T("يسري بعد إعادة التشغيل", "Takes effect after restart") : null }.Where(x => x is not null));
    public Visibility FlagsVis => c.CanFix && (c.NeedsAdmin || c.NeedsRestart) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FixVis => c.CanFix ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UndoVis => c.CanUndo ? Visibility.Visible : Visibility.Collapsed;
    public Brush StatusBrush => new SolidColorBrush((Color)ColorConverter.ConvertFromString(c.Status switch
    {
        CheckStatus.Good => Theme.Good, CheckStatus.Issue => Theme.Warn, _ => Theme.Unknown,
    }));
}

public sealed class GameRow(GameRecord game, bool selected) : INotifyPropertyChanged
{
    private bool _selected = selected;
    public GameRecord Game { get; } = game;
    public string Name => Game.Name;
    public required string Group { get; init; }
    public int GroupOrder { get; init; }
    public required string Sub { get; init; }
    public required string Fps { get; init; }
    public required Brush TierBrush { get; init; }
    public bool CanSelect => !Game.Excluded && Game.Installed;

    public event Action<GameRow>? SelectedChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    public bool Selected
    {
        get => _selected;
        set { if (_selected == value) return; _selected = value; Notify(); SelectedChanged?.Invoke(this); }
    }

    public void SetSelectedSilently(bool v) { _selected = v; Notify(nameof(Selected)); }

    private void Notify([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

public sealed class RuleRow(Feature feature, string name, string learned, int choice) : INotifyPropertyChanged
{
    private int _choice = choice;
    public Feature Feature { get; } = feature;
    public string Name { get; } = name;
    public string Learned { get; } = learned;
    public event Action<RuleRow>? Changed;
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Group => "rule_" + Feature;
    public bool IsAuto { get => Choice == 0; set { if (value) Choice = 0; } }
    public bool IsOff { get => Choice == 1; set { if (value) Choice = 1; } }
    public bool IsOn { get => Choice == 2; set { if (value) Choice = 2; } }

    public int Choice
    {
        get => _choice;
        set
        {
            if (_choice == value) return;
            _choice = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Choice)));
            Changed?.Invoke(this);
        }
    }
}

public sealed class BackupRow(BackupInfo info)
{
    public BackupInfo Info { get; } = info;
    public string Title => Info.IsOriginal ? L.T("الأصلية (قبل أول تعديل)", "Original (before the first change)") : Info.Created.ToString("yyyy-MM-dd  HH:mm:ss");
    public string Reason => Info.Reason + " · " + L.T($"{Info.Files.Count(f => f.Existed)} ملفات", $"{Info.Files.Count(f => f.Existed)} files");
}
