using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using GameTuner.Core;
using GameTuner.Core.Memory;
using Microsoft.Win32;

namespace GameTuner.App;

/// <summary>
/// Full RamGuard engine integrated seamlessly into GamePulse:
/// Live telemetry, dual circular gauges, 2-minute live chart, leak detection,
/// safe RAM &amp; browser optimization, Auto Game Mode synced with GameTuner's scanned games,
/// Process Inspector, Startup Manager, SMBIOS Hardware &amp; OS breakdown, Global Hotkey, and MiniWidget.
/// </summary>
public partial class MainWindow
{
    private const int RamHotkeyId = 9001;
    private const int MaxChartPoints = 60;

    private readonly RamAnalyzerService _ramAnalyzer = new();
    private readonly RamOptimizerService _ramOptimizer;
    private readonly MemorySettingsService _ramSettingsSvc;
    private readonly DispatcherTimer _ramTimer = new();
    private readonly Queue<double> _ramChartHistory = new();

    private MemorySettings _ramSettings = new();
    private SystemMemorySnapshot _lastRamSnapshot = new();
    private RamHardwareInfo _ramHardware = new();
    private List<ProcessMemoryItem> _allRamProcesses = [];
    private ProcessMemoryItem? _selectedRamProcess;
    private ProcessDetailInfo? _selectedRamDetail;
    private MiniWidgetWindow? _miniWidget;
    private HwndSource? _hotkeySource;

    private bool _ramBusy;
    private bool _ramUiReady;
    private DateTime _lastAutoRamOpt = DateTime.MinValue;
    private string? _detectedRunningGame;
    private string? _detectedRunningGameExe;

    // Deep synergy: process names discovered by GameTuner's scanner (Steam/Epic/Xbox/GOG/Manual) -> Game Title
    private Dictionary<string, string> _discoveredGameExes = new(StringComparer.OrdinalIgnoreCase);

    private void InitMemoryEngine()
    {
        _ramSettings = _ramSettingsSvc.Load();

        // Populate RAM UI controls from saved settings
        RamGroupByNameCheck.IsChecked = _ramSettings.GroupByName;
        RamAutoOptimizeCheck.IsChecked = _ramSettings.AutoOptimizeEnabled;
        RamThresholdSlider.Value = Math.Clamp(_ramSettings.AutoOptimizeThresholdPercent, 70, 95);
        RamThresholdLabel.Text = L.T($"نسبة التحسين التلقائي: {_ramSettings.AutoOptimizeThresholdPercent}%",
                                     $"Auto-optimize threshold: {_ramSettings.AutoOptimizeThresholdPercent}%");
        RamAutoOptimizeCheck.Content = L.T($"تحسين تلقائي آمن عند {_ramSettings.AutoOptimizeThresholdPercent}%",
                                           $"Auto-optimize at {_ramSettings.AutoOptimizeThresholdPercent}%");
        RamAutoGameDetectCheck.IsChecked = _ramSettings.AutoGameDetectionEnabled;
        RamGlobalHotkeyCheck.IsChecked = _ramSettings.GlobalHotkeyEnabled;
        RamGameModeToggle.IsChecked = _ramSettings.GameModeEnabled;

        foreach (ComboBoxItem item in RamCooldownCombo.Items)
        {
            if (int.TryParse(item.Tag?.ToString(), out int mins) && mins == _ramSettings.AutoOptimizeCooldownMinutes)
            {
                RamCooldownCombo.SelectedItem = item;
                break;
            }
        }
        if (RamCooldownCombo.SelectedIndex < 0) RamCooldownCombo.SelectedIndex = 1;

        if (RamOptimizerService.IsRunningAsAdministrator())
        {
            RamElevateBtn.Visibility = Visibility.Collapsed;
        }

        RefreshRamWhitelistUi();
        RefreshRamTrackedGamesUi();
        RefreshRamHistoryUi();
        LoadRamHardwareAsync();
        RefreshStartupApps();

        // Start 2-second live memory telemetry timer
        _ramTimer.Interval = TimeSpan.FromSeconds(2);
        _ramTimer.Tick += async (_, _) => await RefreshRamDataAsync();
        _ramTimer.Start();

        _ramUiReady = true;

        if (_ramSettings.ShowMiniWidget)
            EnsureMiniWidget(show: true);

        _ = RefreshRamDataAsync();
    }

    private void RegisterRamHotkey()
    {
        var helper = new WindowInteropHelper(this);
        if (helper.Handle == IntPtr.Zero) return;
        _hotkeySource ??= HwndSource.FromHwnd(helper.Handle);
        if (_hotkeySource != null)
        {
            _hotkeySource.RemoveHook(RamHotkeyWndProc);
            _hotkeySource.AddHook(RamHotkeyWndProc);
        }
        UpdateRamHotkeyRegistration();
    }

    private void UpdateRamHotkeyRegistration()
    {
        var helper = new WindowInteropHelper(this);
        if (helper.Handle == IntPtr.Zero) return;
        MemoryNative.UnregisterHotKey(helper.Handle, RamHotkeyId);
        if (_ramSettings.GlobalHotkeyEnabled)
        {
            MemoryNative.RegisterHotKey(
                helper.Handle,
                RamHotkeyId,
                MemoryNative.MOD_CONTROL | MemoryNative.MOD_SHIFT | MemoryNative.MOD_NOREPEAT,
                MemoryNative.VK_R);
        }
    }

    private IntPtr RamHotkeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == MemoryNative.WM_HOTKEY && wParam.ToInt32() == RamHotkeyId)
        {
            handled = true;
            _ = RunRamOptimizationWithUiAsync(L.T("اختصار Ctrl+Shift+R", "Hotkey Ctrl+Shift+R"));
        }
        return IntPtr.Zero;
    }

    private void DisposeMemoryEngine()
    {
        _ramTimer.Stop();
        var helper = new WindowInteropHelper(this);
        if (helper.Handle != IntPtr.Zero)
            MemoryNative.UnregisterHotKey(helper.Handle, RamHotkeyId);
        _miniWidget?.Close();
        _miniWidget = null;
    }

    /// <summary>
    /// Deep Synergy: Syncs all games discovered by GameTuner's Scanner into RamGuard's Auto Game Mode detector!
    /// </summary>
    private void SyncDiscoveredGamesToMemoryEngine()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_svc.Last?.Games is { } games)
        {
            foreach (var g in games)
            {
                if (string.IsNullOrWhiteSpace(g.InstallPath) || !Directory.Exists(g.InstallPath)) continue;
                try
                {
                    // Pick likely game exe names (top-level + Binaries\Win64)
                    foreach (var exe in Directory.EnumerateFiles(g.InstallPath, "*.exe", SearchOption.TopDirectoryOnly))
                    {
                        var name = Path.GetFileNameWithoutExtension(exe);
                        if (!IsLauncherHelperExe(name))
                            map.TryAdd(name, g.Name);
                    }
                    var win64 = Path.Combine(g.InstallPath, "Binaries", "Win64");
                    if (Directory.Exists(win64))
                    {
                        foreach (var exe in Directory.EnumerateFiles(win64, "*.exe", SearchOption.TopDirectoryOnly))
                        {
                            var name = Path.GetFileNameWithoutExtension(exe);
                            if (!IsLauncherHelperExe(name))
                                map.TryAdd(name, g.Name);
                        }
                    }
                }
                catch { }
            }
        }
        _discoveredGameExes = map;
        RamSyncedGamesCount.Text = L.T(
            $"متزامن تلقائياً مع {map.Count} ملف تشغيل من مكتبة ألعابك المكتشفة + {RamAnalyzerService.BuiltInGameProcesses.Count} لعبة شهيرة.",
            $"Automatically synced with {map.Count} executables from your scanned games + {RamAnalyzerService.BuiltInGameProcesses.Count} popular titles.");
    }

    private static bool IsLauncherHelperExe(string name) =>
        name.Contains("unins", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("crash", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("redist", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("setup", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("updater", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("vc_redist", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("dxsetup", StringComparison.OrdinalIgnoreCase);

    // ---------- Live Refresh Loop ----------

    private async Task RefreshRamDataAsync()
    {
        if (_ramBusy) return;

        try
        {
            bool groupByName = _ramSettings.GroupByName;
            var whitelist = _ramSettings.WhitelistedProcesses.ToList();

            var (snapshot, processes, insight) = await Task.Run(() =>
            {
                var snap = _ramAnalyzer.GetSystemMemorySnapshot();
                var procs = _ramAnalyzer.GetTopProcesses(snap, groupByName, whitelist);
                var grouped = groupByName ? procs : _ramAnalyzer.GetTopProcesses(snap, true, whitelist);
                var diag = _ramAnalyzer.BuildDiagnosticInsight(snap, grouped);
                return (snap, procs, diag);
            });

            _lastRamSnapshot = snapshot;
            _allRamProcesses = processes;

            // Update chart history
            _ramChartHistory.Enqueue(snapshot.UsagePercent);
            while (_ramChartHistory.Count > MaxChartPoints) _ramChartHistory.Dequeue();

            // Update UI gauges & cards
            UpdateRamDashboardUi(snapshot, insight);
            ApplyRamProcessFilter();
            RedrawRamLiveChart();

            // Sample live CPU telemetry & ProBalance hog detector
            await SampleCpuTickAsync(_detectedRunningGameExe);
            _miniWidget?.UpdateStats(snapshot, _lastCpuSnapshot.TotalUsagePercent, _ramSettings.GameModeEnabled, _cpuShield?.GetStatus().GameShieldActive == true);

            // Auto Game Detection (synced with GameTuner library!)
            await CheckAutoGameModeAsync(processes);

            // Auto-Optimize check (skipped during Game Mode to prevent stutters!)
            if (_ramSettings.AutoOptimizeEnabled &&
                !_ramSettings.GameModeEnabled &&
                snapshot.UsagePercent >= _ramSettings.AutoOptimizeThresholdPercent &&
                (DateTime.Now - _lastAutoRamOpt).TotalMinutes >= _ramSettings.AutoOptimizeCooldownMinutes)
            {
                _lastAutoRamOpt = DateTime.Now;
                await RunRamOptimizationWithUiAsync(L.T("تحسين تلقائي", "Auto-optimize"));
            }
        }
        catch { }
    }

    private async Task CheckAutoGameModeAsync(List<ProcessMemoryItem> processes)
    {
        if (!_ramSettings.AutoGameDetectionEnabled) return;

        var runningGame = RamAnalyzerService.DetectRunningGame(processes, _ramSettings.TrackedGames, _discoveredGameExes);
        string? runningExe = null;
        if (runningGame != null)
        {
            var matchedProc = processes.FirstOrDefault(p =>
                _discoveredGameExes.ContainsKey(p.ProcessName) ||
                RamAnalyzerService.BuiltInGameProcesses.Contains(p.ProcessName) ||
                _ramSettings.TrackedGames.Contains(p.ProcessName, StringComparer.OrdinalIgnoreCase));
            runningExe = matchedProc?.ProcessName;
        }

        if (runningGame != null && _detectedRunningGame == null)
        {
            _detectedRunningGame = runningGame;
            _detectedRunningGameExe = runningExe;

            // Activate CPU Shield (EcoQoS background calm + E-Cores + Auto Power Plan + safe optional pinning)
            await ActivateCpuShieldForRunningGameAsync(runningGame, runningExe);

            if (!_ramSettings.GameModeEnabled)
            {
                _ramSettings.GameModeEnabled = true;
                _ramSettings.GameModeAutoActivated = true;
                _ramUiReady = false;
                RamGameModeToggle.IsChecked = true;
                _ramUiReady = true;
                _ramSettingsSvc.Save(_ramSettings);

                UpdateHomeGameModeBadge();
                // Pre-game one-time RAM trim!
                await RunRamOptimizationCoreAsync(L.T($"بدء لعبة: {runningGame}", $"Game launch: {runningGame}"));
                string msg = L.T(
                    $"🎮 تم رصد «{runningGame}»: تم تحسين الرام وتفعيل درع المعالج (تهدئة الخلفية وخطة الأداء) تلقائياً.",
                    $"🎮 Detected \"{runningGame}\": RAM boosted and CPU Shield activated (background calmed &amp; power plan boosted).");
                ShowRamResultBanner(msg);
                (Application.Current as App)?.Notify("GamePulse", msg);
            }
        }
        else if (runningGame == null && _detectedRunningGame != null)
        {
            _detectedRunningGame = null;
            _detectedRunningGameExe = null;

            // Restore background apps & original Windows power plan!
            await DeactivateCpuShieldAfterGameAsync();

            if (_ramSettings.GameModeAutoActivated)
            {
                _ramSettings.GameModeEnabled = false;
                _ramSettings.GameModeAutoActivated = false;
                _ramUiReady = false;
                RamGameModeToggle.IsChecked = false;
                _ramUiReady = true;
                _ramSettingsSvc.Save(_ramSettings);
            }
            UpdateHomeGameModeBadge();
        }
    }

    private void UpdateHomeGameModeBadge()
    {
        if (_detectedRunningGame != null)
        {
            HomeGameModeText.Text = L.T($"🎮 يلعب الآن: {_detectedRunningGame} (درع السلاسة مفعّل)", $"🎮 Playing: {_detectedRunningGame} (Zero-Stutter On)");
            HomeGameModeText.Foreground = (Brush)FindResource("Accent");
        }
        else if (_ramSettings.GameModeEnabled)
        {
            HomeGameModeText.Text = L.T("🎮 وضع الألعاب مفعّل يدوياً", "🎮 Game Mode Active (Manual)");
            HomeGameModeText.Foreground = (Brush)FindResource("Accent");
        }
        else
        {
            HomeGameModeText.Text = L.T("🎮 وضع الألعاب التلقائي جاهز", "🎮 Auto Game Mode Ready");
            HomeGameModeText.Foreground = (Brush)FindResource("Good");
        }
    }

    private void UpdateRamDashboardUi(SystemMemorySnapshot snap, string insight)
    {
        double pct = snap.UsagePercent;
        string statusHex = pct >= 85 ? Theme.Danger : pct >= 65 ? Theme.Caution : Theme.Good;
        var statusBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(statusHex));
        string statusLabel = pct >= 85 ? L.T("مرتفع", "High") : pct >= 65 ? L.T("متوسط", "Moderate") : L.T("ممتاز", "Great");

        // Header pill
        HeaderRamPill.Text = $"RAM {pct:F0}%";
        HeaderRamPill.Foreground = statusBrush;

        // Home Hero Gauge + KPI Cards
        HomeRamPct.Text = $"{pct:F0}%";
        HomeRamStatus.Text = statusLabel;
        HomeRamStatus.Foreground = statusBrush;
        HomeRamGaugeArc.Stroke = statusBrush;
        HomeRamGaugeArc.Data = BuildArcGeometry(53, 53, 44, pct);
        string availStr = ProcessMemoryItem.FormatBytes(snap.AvailableBytes);
        string savedStr = ProcessMemoryItem.FormatBytes((ulong)Math.Max(0, _ramSettings.TotalFreedTodayBytes));
        KpiRamAvail.Text = availStr;
        KpiRamSaved.Text = L.T($"الموفّر اليوم: {savedStr}", $"Saved today: {savedStr}");
        HomeRamDetail.Text = L.T(
            $"المتاح للعب: {availStr} من {ProcessMemoryItem.FormatBytes(snap.TotalBytes)} · الموفّر اليوم: {savedStr}",
            $"Available: {availStr} / {ProcessMemoryItem.FormatBytes(snap.TotalBytes)} · Saved today: {savedStr}");

        // Live RAM Alert on Home when usage is high or leak detected
        var leaking = _allRamProcesses.FirstOrDefault(p => p.IsPotentialLeak);
        if (leaking != null)
        {
            _activeHomeHog = null;
            HomeRamAlertText.Text = L.T(
                $"رُصد نمو مستمر في الرام لتطبيق «{leaking.DisplayName}» ({leaking.LeakWarningText}).",
                $"Continuous RAM growth detected in \"{leaking.DisplayName}\" ({leaking.LeakWarningText}).");
            HomeAlertActionBtn.Content = L.T("⚡ تحسين الرام الآن", "⚡ Optimize RAM");
            HomeRamAlertCard.Visibility = Visibility.Visible;
        }
        else if (pct >= 85)
        {
            _activeHomeHog = null;
            HomeRamAlertText.Text = L.T(
                $"استهلاك الرام مرتفع ({pct:F0}%). اضغط لتحرير الذاكرة بأمان قبل تشغيل ألعابك.",
                $"RAM usage is high ({pct:F0}%). Click to safely free memory before gaming.");
            HomeAlertActionBtn.Content = L.T("⚡ تحسين الرام الآن", "⚡ Optimize RAM");
            HomeRamAlertCard.Visibility = Visibility.Visible;
        }
        else if (_activeHomeHog == null)
        {
            HomeRamAlertCard.Visibility = Visibility.Collapsed;
        }

        // RAM Tab Gauge & Stats
        RamUsagePct.Text = $"{pct:F0}%";
        RamUsageStatus.Text = statusLabel;
        RamUsageStatus.Foreground = statusBrush;
        RamGaugeArc.Stroke = statusBrush;
        RamGaugeArc.Data = BuildArcGeometry(63, 63, 53.5, pct);

        RamUsedText.Text = ProcessMemoryItem.FormatBytes(snap.UsedBytes);
        RamAvailText.Text = ProcessMemoryItem.FormatBytes(snap.AvailableBytes);
        RamTotalText.Text = ProcessMemoryItem.FormatBytes(snap.TotalBytes);
        RamSavedTodayText.Text = ProcessMemoryItem.FormatBytes((ulong)Math.Max(0, _ramSettings.TotalFreedTodayBytes));
        RamProcessCountText.Text = L.T($"{snap.ProcessCount} عملية", $"{snap.ProcessCount} processes");
        RamInsightText.Text = insight;

        // OS Memory Breakdown
        RamBreakdownCache.Text = ProcessMemoryItem.FormatBytes(snap.CachedBytes);
        RamBreakdownCommit.Text = $"{ProcessMemoryItem.FormatBytes(snap.CommitUsedBytes)} / {ProcessMemoryItem.FormatBytes(snap.CommitLimitBytes)}";
        RamBreakdownKernelPaged.Text = ProcessMemoryItem.FormatBytes(snap.KernelPagedBytes);
        RamBreakdownKernelNonPaged.Text = ProcessMemoryItem.FormatBytes(snap.KernelNonPagedBytes);
        RamBreakdownThreads.Text = snap.ThreadCount.ToString("N0");

        RamLastUpdatedText.Text = L.T($"تحديث الذاكرة: {snap.CapturedAt:HH:mm:ss}", $"RAM updated: {snap.CapturedAt:HH:mm:ss}");
        UpdateHomeGameModeBadge();
    }

    private static Geometry BuildArcGeometry(double cx, double cy, double radius, double percent)
    {
        double clamped = Math.Clamp(percent, 1, 99.9);
        double angleDeg = clamped / 100.0 * 360.0;
        double startRad = -Math.PI / 2.0;
        double endRad = startRad + angleDeg * Math.PI / 180.0;

        var startPt = new Point(cx + radius * Math.Cos(startRad), cy + radius * Math.Sin(startRad));
        var endPt = new Point(cx + radius * Math.Cos(endRad), cy + radius * Math.Sin(endRad));

        var fig = new PathFigure { StartPoint = startPt, IsClosed = false };
        fig.Segments.Add(new ArcSegment
        {
            Point = endPt,
            Size = new Size(radius, radius),
            IsLargeArc = angleDeg > 180.0,
            SweepDirection = SweepDirection.Clockwise
        });
        return new PathGeometry([fig]);
    }

    private void RedrawRamLiveChart()
    {
        double w = RamLiveChartCanvas.ActualWidth;
        double h = RamLiveChartCanvas.ActualHeight;
        if (w <= 4 || h <= 4 || _ramChartHistory.Count < 2) return;

        var pts = _ramChartHistory.ToArray();
        var linePts = new PointCollection();
        var areaPts = new PointCollection { new Point(0, h) };

        double stepX = w / (MaxChartPoints - 1);
        double startX = w - (pts.Length - 1) * stepX;

        for (int i = 0; i < pts.Length; i++)
        {
            double x = startX + i * stepX;
            double y = h - Math.Clamp(pts[i], 0, 100) / 100.0 * (h - 4) - 2;
            linePts.Add(new Point(x, y));
            areaPts.Add(new Point(x, y));
        }
        areaPts.Add(new Point(w, h));

        RamChartLinePolyline.Points = linePts;
        RamChartAreaPolygon.Points = areaPts;

        double threshY = h - Math.Clamp(_ramSettings.AutoOptimizeThresholdPercent, 0, 100) / 100.0 * (h - 4) - 2;
        RamChartThresholdLine.X1 = 0;
        RamChartThresholdLine.X2 = w;
        RamChartThresholdLine.Y1 = threshY;
        RamChartThresholdLine.Y2 = threshY;
    }

    private void RamLiveChart_SizeChanged(object sender, SizeChangedEventArgs e) => RedrawRamLiveChart();

    // ---------- Optimization Actions ----------

    public async Task RunRamOptimizationWithUiAsync(string trigger)
    {
        var res = await RunRamOptimizationCoreAsync(trigger);
        ShowRamResultBanner(res.SummaryMessage);
        SetStatus(res.SummaryMessage);
    }

    private async Task<OptimizationResult> RunRamOptimizationCoreAsync(string trigger)
    {
        if (_ramBusy)
            return new OptimizationResult { SummaryMessage = L.T("عملية تحسين جارية بالفعل...", "Optimization already in progress...") };

        _ramBusy = true;
        RamOptimizeNowBtn.IsEnabled = false;
        try
        {
            var res = await _ramOptimizer.OptimizeAllSafeAsync(
                clearStandbyIfAdmin: true,
                whitelistedProcesses: _ramSettings.WhitelistedProcesses);

            MemorySettingsService.RecordOptimization(_ramSettings, res, trigger);
            _ramSettingsSvc.Save(_ramSettings);
            RefreshRamHistoryUi();
            return res;
        }
        finally
        {
            _ramBusy = false;
            RamOptimizeNowBtn.IsEnabled = true;
            await RefreshRamDataAsync();
        }
    }

    private async void RamOptimizeNow_Click(object sender, RoutedEventArgs e) =>
        await RunRamOptimizationWithUiAsync(L.T("يدوي", "Manual"));

    private async void RamOptimizeBrowsers_Click(object sender, RoutedEventArgs e)
    {
        if (_ramBusy) return;
        _ramBusy = true;
        try
        {
            var res = await _ramOptimizer.OptimizeBrowsersOnlyAsync();
            MemorySettingsService.RecordOptimization(_ramSettings, res, L.T("المتصفحات فقط", "Browsers only"));
            _ramSettingsSvc.Save(_ramSettings);
            RefreshRamHistoryUi();
            ShowRamResultBanner(res.SummaryMessage);
            SetStatus(res.SummaryMessage);
        }
        finally
        {
            _ramBusy = false;
            await RefreshRamDataAsync();
        }
    }

    private void ShowRamResultBanner(string message)
    {
        RamResultBannerText.Text = message;
        RamResultBanner.Visibility = Visibility.Visible;
    }

    private void RamDismissBanner_Click(object sender, RoutedEventArgs e) =>
        RamResultBanner.Visibility = Visibility.Collapsed;

    // ---------- Sub-Tab Navigation ----------

    private void RamSubTab_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ramUiReady) return;
        if (RamSubProcessesRadio.IsChecked == true) ShowRamSubPanel(RamProcessesPanel);
        else if (RamSubCpuRadio.IsChecked == true) { ShowRamSubPanel(RamCpuPanel); _ = SampleCpuTickAsync(_detectedRunningGameExe); }
        else if (RamSubStartupRadio.IsChecked == true) { ShowRamSubPanel(RamStartupPanel); RefreshStartupApps(); }
        else if (RamSubHardwareRadio.IsChecked == true) ShowRamSubPanel(RamHardwarePanel);
        else if (RamSubHistoryRadio.IsChecked == true) { ShowRamSubPanel(RamHistoryPanel); RefreshRamHistoryUi(); }
        else if (RamSubSettingsRadio.IsChecked == true) ShowRamSubPanel(RamSettingsPanel);
    }

    private void ShowRamSubPanel(UIElement active)
    {
        RamProcessesPanel.Visibility = active == RamProcessesPanel ? Visibility.Visible : Visibility.Collapsed;
        RamCpuPanel.Visibility = active == RamCpuPanel ? Visibility.Visible : Visibility.Collapsed;
        RamStartupPanel.Visibility = active == RamStartupPanel ? Visibility.Visible : Visibility.Collapsed;
        RamHardwarePanel.Visibility = active == RamHardwarePanel ? Visibility.Visible : Visibility.Collapsed;
        RamHistoryPanel.Visibility = active == RamHistoryPanel ? Visibility.Visible : Visibility.Collapsed;
        RamSettingsPanel.Visibility = active == RamSettingsPanel ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------- Processes List & Inspector ----------

    private void ApplyRamProcessFilter()
    {
        string q = (RamSearchBox.Text ?? "").Trim();
        IEnumerable<ProcessMemoryItem> filtered = _allRamProcesses;

        if (RamFilterAppsRadio.IsChecked == true)
            filtered = filtered.Where(p => p.Category is ProcessCategory.UserApp or ProcessCategory.Browser);
        else if (RamFilterSystemRadio.IsChecked == true)
            filtered = filtered.Where(p => p.Category == ProcessCategory.ProtectedSystem);

        if (!string.IsNullOrEmpty(q))
            filtered = filtered.Where(p =>
                p.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.ProcessName.Contains(q, StringComparison.OrdinalIgnoreCase));

        RamProcessListBox.ItemsSource = filtered.Take(80).ToList();
    }

    private void RamFilter_Changed(object sender, RoutedEventArgs e) { if (_ramUiReady) ApplyRamProcessFilter(); }
    private void RamSearch_Changed(object sender, TextChangedEventArgs e) { if (_ramUiReady) ApplyRamProcessFilter(); }
    private async void RamRefresh_Click(object sender, RoutedEventArgs e) => await RefreshRamDataAsync();

    private async void RamGroupByName_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ramUiReady) return;
        _ramSettings.GroupByName = RamGroupByNameCheck.IsChecked == true;
        _ramSettingsSvc.Save(_ramSettings);
        await RefreshRamDataAsync();
    }

    private async void RamTrimSingle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ProcessMemoryItem item } || _ramBusy) return;
        _ramBusy = true;
        try
        {
            var res = await _ramOptimizer.OptimizeSingleAppAsync(item);
            MemorySettingsService.RecordOptimization(_ramSettings, res, item.DisplayName);
            _ramSettingsSvc.Save(_ramSettings);
            RefreshRamHistoryUi();
            ShowRamResultBanner(res.SummaryMessage);
            SetStatus(res.SummaryMessage);
        }
        finally
        {
            _ramBusy = false;
            await RefreshRamDataAsync();
        }
    }

    private async void RamCloseSingle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ProcessMemoryItem item }) return;
        var confirm = MessageBox.Show(
            L.T($"هل تريد إرسال طلب إغلاق آمن إلى «{item.DisplayName}»؟", $"Send a graceful close request to \"{item.DisplayName}\"?"),
            "GamePulse", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        bool ok = RamOptimizerService.TryCloseAppGracefully(item);
        SetStatus(ok
            ? L.T($"تم إرسال طلب الإغلاق الآمن إلى «{item.DisplayName}»", $"Sent graceful close request to \"{item.DisplayName}\"")
            : L.T($"تعذّر إغلاق «{item.DisplayName}» تلقائياً", $"Could not close \"{item.DisplayName}\" automatically"));
        await Task.Delay(500);
        await RefreshRamDataAsync();
    }

    private async void RamToggleWhitelist_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ProcessMemoryItem item } || item.IsProtected) return;
        if (_ramSettings.WhitelistedProcesses.Contains(item.ProcessName, StringComparer.OrdinalIgnoreCase))
            _ramSettings.WhitelistedProcesses.RemoveAll(x => x.Equals(item.ProcessName, StringComparison.OrdinalIgnoreCase));
        else
            _ramSettings.WhitelistedProcesses.Add(item.ProcessName);

        _ramSettingsSvc.Save(_ramSettings);
        RefreshRamWhitelistUi();
        await RefreshRamDataAsync();
    }

    private async void RamProcessList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RamProcessListBox.SelectedItem is not ProcessMemoryItem item)
        {
            RamInspectorBar.Visibility = Visibility.Collapsed;
            return;
        }
        _selectedRamProcess = item;
        _selectedRamDetail = await Task.Run(() => RamAnalyzerService.InspectProcess(item));
        RamInspectorTitle.Text = $"{_selectedRamDetail.DisplayName} · PID: {_selectedRamDetail.PrimaryPid} · {_selectedRamDetail.ThreadCount} Threads · {_selectedRamDetail.StartTimeText}";
        RamInspectorPath.Text = _selectedRamDetail.HasExecutablePath
            ? _selectedRamDetail.ExecutablePath
            : L.T("المسار محمي بواسطة النظام", "Path protected by Windows");
        RamInspectorBar.Visibility = Visibility.Visible;
    }

    private void RamOpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedRamDetail?.HasExecutablePath == true && File.Exists(_selectedRamDetail.ExecutablePath))
            Process.Start("explorer.exe", $"/select,\"{_selectedRamDetail.ExecutablePath}\"");
    }

    private void RamCloseInspector_Click(object sender, RoutedEventArgs e)
    {
        RamProcessListBox.SelectedItem = null;
        RamInspectorBar.Visibility = Visibility.Collapsed;
    }

    // ---------- Hardware, Startup, History, Settings ----------

    private async void LoadRamHardwareAsync()
    {
        _ramHardware = await Task.Run(HardwareMemoryService.ReadHardwareInfo);
        RamHwTypeText.Text = _ramHardware.MemoryType;
        RamHwSpeedText.Text = _ramHardware.SpeedMHz > 0 ? $"{_ramHardware.SpeedMHz} MHz" : "--";
        RamHwSlotsText.Text = _ramHardware.TotalSlots > 0 ? $"{_ramHardware.UsedSlots} / {_ramHardware.TotalSlots}" : "--";
        RamHwSticksList.ItemsSource = _ramHardware.Sticks;

        if (_ramHardware.SpeedMHz > 0)
            HomeRamHwBadge.Text = $"{_ramHardware.MemoryType} · {_ramHardware.SpeedMHz} MHz ({_ramHardware.UsedSlots}/{_ramHardware.TotalSlots})";
    }

    private void RefreshStartupApps() => RamStartupListBox.ItemsSource = StartupManagerService.GetStartupApps();
    private void RamRefreshStartup_Click(object sender, RoutedEventArgs e) => RefreshStartupApps();

    private void RamToggleStartup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: StartupAppItem item }) return;
        if (StartupManagerService.ToggleStartupApp(item))
        {
            RefreshStartupApps();
            SetStatus(item.IsEnabled
                ? L.T($"تم تفعيل «{item.Name}» مع بدء التشغيل", $"Enabled \"{item.Name}\" at startup")
                : L.T($"تم تعطيل «{item.Name}» من بدء التشغيل بأمان", $"Safely disabled \"{item.Name}\" from startup"));
        }
    }

    private void RefreshRamHistoryUi()
    {
        RamHistoryListBox.ItemsSource = null;
        RamHistoryListBox.ItemsSource = _ramSettings.History;
        RamHistorySummary.Text = L.T(
            $"ملخص اليوم: {_ramSettings.TotalOptimizationsToday} عملية · الموفّر: {ProcessMemoryItem.FormatBytes((ulong)Math.Max(0, _ramSettings.TotalFreedTodayBytes))}",
            $"Today: {_ramSettings.TotalOptimizationsToday} optimizations · Saved: {ProcessMemoryItem.FormatBytes((ulong)Math.Max(0, _ramSettings.TotalFreedTodayBytes))}");
    }

    private void RamClearHistory_Click(object sender, RoutedEventArgs e)
    {
        _ramSettings.History.Clear();
        _ramSettingsSvc.Save(_ramSettings);
        RefreshRamHistoryUi();
    }

    private void RamExportReport_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Filter = "HTML Report (*.html)|*.html",
            FileName = $"GamePulse-RAM-Report-{DateTime.Now:yyyyMMdd-HHmm}.html"
        };
        if (dlg.ShowDialog() != true) return;
        MemoryReportService.ExportHtmlReport(dlg.FileName, _lastRamSnapshot, _ramHardware, _allRamProcesses, _ramSettings);
        Process.Start(new ProcessStartInfo(dlg.FileName) { UseShellExecute = true });
        SetStatus(L.T("تم تصدير تقرير الرام وفتحه", "RAM report exported and opened"));
    }

    private async void RamGameMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ramUiReady) return;
        bool on = RamGameModeToggle.IsChecked == true;
        _ramSettings.GameModeEnabled = on;
        _ramSettings.GameModeAutoActivated = false;
        _ramSettingsSvc.Save(_ramSettings);
        UpdateHomeGameModeBadge();
        if (on)
            await RunRamOptimizationWithUiAsync(L.T("وضع الألعاب", "Game Mode"));
    }

    private void RamAutoOptimize_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ramUiReady) return;
        _ramSettings.AutoOptimizeEnabled = RamAutoOptimizeCheck.IsChecked == true;
        _ramSettingsSvc.Save(_ramSettings);
    }

    private void RamThreshold_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ramUiReady) return;
        int val = (int)RamThresholdSlider.Value;
        _ramSettings.AutoOptimizeThresholdPercent = val;
        RamThresholdLabel.Text = L.T($"نسبة التحسين التلقائي: {val}%", $"Auto-optimize threshold: {val}%");
        RamAutoOptimizeCheck.Content = L.T($"تحسين تلقائي آمن عند {val}%", $"Auto-optimize at {val}%");
        _ramSettingsSvc.Save(_ramSettings);
        RedrawRamLiveChart();
    }

    private void RamCooldown_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ramUiReady || RamCooldownCombo.SelectedItem is not ComboBoxItem item) return;
        if (int.TryParse(item.Tag?.ToString(), out int mins))
        {
            _ramSettings.AutoOptimizeCooldownMinutes = mins;
            _ramSettingsSvc.Save(_ramSettings);
        }
    }

    private void RamSettingCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ramUiReady) return;
        _ramSettings.AutoGameDetectionEnabled = RamAutoGameDetectCheck.IsChecked == true;
        _ramSettingsSvc.Save(_ramSettings);
    }

    private void RamHotkeyCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ramUiReady) return;
        _ramSettings.GlobalHotkeyEnabled = RamGlobalHotkeyCheck.IsChecked == true;
        _ramSettingsSvc.Save(_ramSettings);
        UpdateRamHotkeyRegistration();
    }

    private void RamElevate_Click(object sender, RoutedEventArgs e)
    {
        if (RamOptimizerService.RestartAsAdministrator())
            (Application.Current as App)?.ExitApp();
    }

    // ---------- Custom Games & Whitelist ----------

    private void RefreshRamTrackedGamesUi()
    {
        RamTrackedGamesList.ItemsSource = null;
        RamTrackedGamesList.ItemsSource = _ramSettings.TrackedGames;
    }

    private void RamAddCustomGame_Click(object sender, RoutedEventArgs e)
    {
        string name = (RamCustomGameInput.Text ?? "").Trim().Replace(".exe", "", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(name)) return;
        if (!_ramSettings.TrackedGames.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            _ramSettings.TrackedGames.Add(name);
            _ramSettingsSvc.Save(_ramSettings);
            RefreshRamTrackedGamesUi();
        }
        RamCustomGameInput.Clear();
    }

    private void RamRemoveCustomGame_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name }) return;
        _ramSettings.TrackedGames.RemoveAll(x => x.Equals(name, StringComparison.OrdinalIgnoreCase));
        _ramSettingsSvc.Save(_ramSettings);
        RefreshRamTrackedGamesUi();
    }

    private void RefreshRamWhitelistUi()
    {
        RamWhitelistList.ItemsSource = null;
        RamWhitelistList.ItemsSource = _ramSettings.WhitelistedProcesses;
    }

    private async void RamAddWhitelist_Click(object sender, RoutedEventArgs e)
    {
        string name = (RamWhitelistInput.Text ?? "").Trim().Replace(".exe", "", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(name)) return;
        if (!_ramSettings.WhitelistedProcesses.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            _ramSettings.WhitelistedProcesses.Add(name);
            _ramSettingsSvc.Save(_ramSettings);
            RefreshRamWhitelistUi();
            await RefreshRamDataAsync();
        }
        RamWhitelistInput.Clear();
    }

    private async void RamRemoveWhitelist_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name }) return;
        _ramSettings.WhitelistedProcesses.RemoveAll(x => x.Equals(name, StringComparison.OrdinalIgnoreCase));
        _ramSettingsSvc.Save(_ramSettings);
        RefreshRamWhitelistUi();
        await RefreshRamDataAsync();
    }

    // ---------- Floating Mini-Widget ----------

    public void ToggleMiniWidget()
    {
        bool show = _miniWidget == null || !_miniWidget.IsVisible;
        EnsureMiniWidget(show);
        _ramSettings.ShowMiniWidget = show;
        _ramSettingsSvc.Save(_ramSettings);
    }

    private void MiniWidget_Click(object sender, RoutedEventArgs e) => ToggleMiniWidget();

    private void EnsureMiniWidget(bool show)
    {
        if (show)
        {
            if (_miniWidget == null)
            {
                _miniWidget = new MiniWidgetWindow();
                _miniWidget.QuickOptimizeRequested += () => _ = RunRamOptimizationWithUiAsync(L.T("المصغّرة", "Mini-Widget"));
                _miniWidget.OpenMainWindowRequested += () => (Application.Current as App)?.ShowWindow();
                _miniWidget.WidgetClosedByUser += () =>
                {
                    _ramSettings.ShowMiniWidget = false;
                    _ramSettingsSvc.Save(_ramSettings);
                };
            }
            _miniWidget.UpdateStats(_lastRamSnapshot, _lastCpuSnapshot.TotalUsagePercent, _ramSettings.GameModeEnabled, _cpuShield?.GetStatus().GameShieldActive == true);
            _miniWidget.Show();
        }
        else
        {
            _miniWidget?.Hide();
        }
    }
}
