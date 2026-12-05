using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GameTuner.Core;
using GameTuner.Core.Cpu;
using GameTuner.Core.Memory;
using GameTuner.Core.Scanning;

namespace GameTuner.App;

/// <summary>
/// Live CPU monitor, topology visualizer, ProBalance background hog calmer,
/// automatic Gaming CPU Shield (EcoQoS + E-Core offload + Auto Power Plan),
/// and per-game CPU Set pinning (Advanced mode, anti-cheat safe).
/// </summary>
public partial class MainWindow
{
    private readonly CpuMonitorService _cpuMonitor = new();
    private CpuTopologyInfo _cpuTopology = new();
    private CpuShieldService _cpuShield = null!;
    private CpuSettingsService _cpuSettingsSvc = null!;
    private CpuSettings _cpuSettings = new();
    private CpuSnapshot _lastCpuSnapshot = new();
    private bool _cpuUiReady;
    private CpuProcessItem? _activeHomeHog;
    private ShaderQuietService? _shaderQuiet;
    private DateTime? _shaderLiveStarted;
    private DateTime _shaderDoneHideAt;

    private void InitCpuEngine()
    {
        _cpuTopology = CpuTopologyService.Detect();
        _cpuShield = new CpuShieldService(_cpuTopology);
        _cpuSettingsSvc = new CpuSettingsService(_svc.DataDir);
        _cpuSettings = _cpuSettingsSvc.Load();
        _shaderQuiet = new ShaderQuietService(_svc.DataDir);
        if (_shaderQuiet.RecoverAfterCrash())
            SetStatus(L.T("↩ تمت إعادة التيربو بعد إغلاق غير طبيعي للبرنامج.", "↩ CPU turbo restored after an unexpected shutdown."));

        // Populate topology UI
        CpuTopoSummary.Text = _cpuTopology.SummaryText;
        CpuCoreMapList.ItemsSource = _cpuTopology.Cores;
        KpiCpuArch.Text = _cpuTopology.Architecture switch
        {
            CpuArchitectureKind.IntelHybrid => L.T($"{_cpuTopology.PerformanceLogicalCount}P + {_cpuTopology.EfficiencyLogicalCount}E خيط", $"{_cpuTopology.PerformanceLogicalCount}P + {_cpuTopology.EfficiencyLogicalCount}E threads"),
            CpuArchitectureKind.AmdMultiCcd => L.T($"{_cpuTopology.TotalPhysicalCores}C / {_cpuTopology.CcdCount} CCDs", $"{_cpuTopology.TotalPhysicalCores}C / {_cpuTopology.CcdCount} CCDs"),
            _ => L.T($"{_cpuTopology.TotalPhysicalCores} نواة / {_cpuTopology.TotalLogicalCores} خيط", $"{_cpuTopology.TotalPhysicalCores}C / {_cpuTopology.TotalLogicalCores}T")
        };

        // Populate CPU Shield settings controls
        _cpuUiReady = false;
        HomeCpuShieldCheck.IsChecked = _cpuSettings.CpuShieldEnabled;
        CpuShieldEnabledCheck.IsChecked = _cpuSettings.CpuShieldEnabled;
        CpuThrottleBgCheck.IsChecked = _cpuSettings.ThrottleBackgroundOnGame;
        CpuECoreOffloadCheck.IsChecked = _cpuSettings.OffloadBackgroundToECores;
        CpuECoreOffloadCheck.IsEnabled = _cpuTopology.HasHybridCores;
        CpuAutoPowerCheck.IsChecked = _cpuSettings.AutoPowerPlanOnGame;
        CpuProBalanceCheck.IsChecked = _cpuSettings.AutoProBalanceEnabled;
        CpuShaderQuietCheck.IsChecked = _cpuSettings.ShaderQuietEnabled;
        HomeShaderQuietCheck.IsChecked = _cpuSettings.ShaderQuietEnabled;
        SyncShaderLevelUi();
        CpuShaderQuietAnyAppCheck.IsChecked = _cpuSettings.ShaderQuietAnyApp;
        CpuShaderQuietAnyAppCheck.IsEnabled = _cpuSettings.ShaderQuietEnabled;
        CpuHogThresholdSlider.Value = Math.Clamp(_cpuSettings.CpuHogThresholdPercent, 10, 50);
        CpuHogThresholdLabel.Text = L.T($"حد تنبيه سارق المعالج: {_cpuSettings.CpuHogThresholdPercent}%", $"CPU hog threshold: {_cpuSettings.CpuHogThresholdPercent}%");
        RefreshCpuExcludedUi();
        UpdateCpuShieldBadges();
        UpdateShaderQuietUi(_shaderQuiet.GetStatus());
        _cpuUiReady = true;
    }

    private void DisposeCpuEngine()
    {
        _cpuShield?.RestoreAllOnExit();
        _shaderQuiet?.Dispose();
    }

    private async Task SampleCpuTickAsync(string? runningGameProcessName)
    {
        if (_cpuShield == null) return;

        try
        {
            var calmedPids = _cpuShield.GetCalmedPidsSnapshot();
            var excluded = _cpuSettings.ExcludedProcesses.ToList();
            int threshold = _cpuSettings.CpuHogThresholdPercent;

            var snap = await Task.Run(() =>
                _cpuMonitor.CaptureSnapshot(threshold, calmedPids, excluded, runningGameProcessName));

            _lastCpuSnapshot = snap;

            // Auto ProBalance: calm persistent runaway background CPU hog automatically
            if (_cpuSettings.CpuShieldEnabled && _cpuSettings.AutoProBalanceEnabled && snap.TopHog != null)
            {
                int calmed = await _cpuShield.CalmProcessItemAsync(snap.TopHog, _cpuSettings);
                if (calmed > 0)
                {
                    snap.TopHog.IsCalmedByShield = true;
                    SetStatus(L.T(
                        $"🧠 درع المعالج هدّأ «{snap.TopHog.DisplayName}» تلقائياً ({snap.TopHog.FormattedCpu}) لمنع التقطيع",
                        $"🧠 CPU Shield automatically calmed \"{snap.TopHog.DisplayName}\" ({snap.TopHog.FormattedCpu}) to prevent stutter"));
                }
            }

            await TickShaderQuietAsync(snap);
            UpdateCpuDashboardUi(snap);
        }
        catch { }
    }

    // ---------- Quiet Shader Build (turbo off while shaders compile) ----------

    private bool IsKnownGameProcess(string name) =>
        _discoveredGameExes.ContainsKey(name) ||
        RamAnalyzerService.BuiltInGameProcesses.Contains(name) ||
        _ramSettings.TrackedGames.Contains(name, StringComparer.OrdinalIgnoreCase) ||
        string.Equals(name, _detectedRunningGameExe, StringComparison.OrdinalIgnoreCase);

    private async Task TickShaderQuietAsync(CpuSnapshot snap)
    {
        if (_shaderQuiet == null) return;
        var known = new HashSet<string>(
            snap.TopProcesses.Select(p => p.ProcessName).Where(IsKnownGameProcess),
            StringComparer.OrdinalIgnoreCase);
        var settings = _cpuSettings;

        var res = await Task.Run(() => _shaderQuiet.Tick(snap, settings, known.Contains));

        string? name = res.ProcessName == null ? null : RamAnalyzerService.GetFriendlyName(res.ProcessName);
        if (res.Transition == ShaderPhaseTransition.Entered)
        {
            _shaderLiveStarted = res.Status.ActiveSince ?? DateTime.Now;
            (Application.Current as App)?.Notify("GamePulse", L.T(
                $"🔇 «{name}» يبني الشيدرز: أطفأت التيربو مؤقتاً.", $"🔇 \"{name}\" is compiling shaders: turbo paused."));
        }
        else if (res.Transition != ShaderPhaseTransition.None)
        {
            var took = _shaderLiveStarted is { } t ? DateTime.Now - t : TimeSpan.Zero;
            _shaderLiveStarted = null;
            _shaderDoneHideAt = DateTime.Now.AddSeconds(10);
            HomeShaderLiveTitle.Text = L.T($"✅ انتهى بناء الشيدرز في «{name}» ورجع التيربو", $"✅ Shader build finished in \"{name}\" — turbo restored");
            HomeShaderLiveDetail.Text = res.Transition == ShaderPhaseTransition.ExitedGameplay
                ? L.T("بدأ اللعب الفعلي، فرجّعت المعالج لكامل قوته.", "Gameplay started, so the CPU is back to full power.")
                : L.T("هدأ ضغط المعالج، فرجّعت التيربو.", "CPU load settled, so turbo is back on.");
            HomeShaderLiveTimer.Text = FormatElapsed(took);
            HomeShaderLiveDot.Visibility = Visibility.Collapsed;
            (Application.Current as App)?.Notify("GamePulse", L.T(
                $"✅ انتهى بناء الشيدرز ({FormatElapsed(took)}): رجع التيربو.", $"✅ Shader build done ({FormatElapsed(took)}): turbo restored."));
        }

        switch (res.Transition)
        {
            case ShaderPhaseTransition.Entered:
                SetStatus(L.T($"🔇 «{name}» يبني الشيدرز: أطفأت التيربو مؤقتاً عشان الحرارة والمراوح تهدأ.",
                              $"🔇 \"{name}\" is compiling shaders: turbo paused so heat and fans stay down."));
                break;
            case ShaderPhaseTransition.ExitedGameplay:
                SetStatus(L.T($"🎮 «{name}» بدأ اللعب: رجع التيربو بكامل قوته.",
                              $"🎮 \"{name}\" started rendering: full turbo is back."));
                break;
            case ShaderPhaseTransition.ExitedCalm:
            case ShaderPhaseTransition.ExitedProcessGone:
                SetStatus(L.T("⚡ انتهى بناء الشيدرز: رجع التيربو.", "⚡ Shader build finished: turbo restored."));
                break;
        }
        UpdateShaderQuietUi(res.Status);
    }

    private void UpdateShaderQuietUi(ShaderQuietStatus st)
    {
        CpuShaderQuietStatus.Text = st.Summary;
        CpuShaderQuietStatus.Foreground = (Brush)FindResource(st.Active ? "Good" : "Muted");

        string name = st.ProcessName == null ? "" : RamAnalyzerService.GetFriendlyName(st.ProcessName);
        (HomeShaderQuietText.Text, string brush) =
            !st.Enabled ? (L.T("🔇 هدوء الشيدرز متوقف", "🔇 Quiet shaders off"), "Muted")
            : !st.GpuCountersAvailable ? (L.T("🔇 هدوء الشيدرز غير متاح", "🔇 Quiet shaders unavailable"), "Muted")
            : st.Active ? (L.T($"🔇 يبني الشيدرز ({name}): التيربو مطفأ", $"🔇 Compiling shaders ({name}): turbo paused"), "Good")
            : (L.T("🔇 هدوء الشيدرز جاهز", "🔇 Quiet shaders ready"), "Accent");
        HomeShaderQuietText.Foreground = (Brush)FindResource(brush);
        HomeShaderQuietText.ToolTip = st.Summary;

        // Live card on Home: visible while compiling, then a short "done" note for 10 s.
        if (st.Active)
        {
            HomeShaderLiveDot.Visibility = Visibility.Visible;
            HomeShaderLiveTitle.Text = L.T($"🔇 وضع هدوء الشيدرز فعّال الآن — «{name}» يبني الشيدرز", $"🔇 Quiet shader mode is ON — \"{name}\" is compiling shaders");
            HomeShaderLiveDetail.Text = L.T(
                $"التيربو مطفأ مؤقتاً  •  المعالج للعبة {st.CpuPercent:F0}%  •  كرت الشاشة {st.GpuPercent:F0}%  •  يرجع التيربو تلقائياً أول ما يبدأ اللعب",
                $"Turbo paused  •  game CPU {st.CpuPercent:F0}%  •  GPU {st.GpuPercent:F0}%  •  turbo returns automatically when gameplay starts");
            HomeShaderLiveTimer.Text = FormatElapsed(st.Elapsed);
            HomeShaderLiveCard.BorderBrush = (Brush)FindResource("Good");
            HomeShaderLiveCard.Visibility = Visibility.Visible;
        }
        else if (DateTime.Now >= _shaderDoneHideAt)
        {
            HomeShaderLiveCard.Visibility = Visibility.Collapsed;
        }

        _miniWidget?.SetShaderQuiet(st.Active, st.Active ? HomeShaderLiveTitle.Text : null);
    }

    private static string FormatElapsed(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    private void SyncShaderLevelUi()
    {
        int cur = _cpuSettings.ShaderQuietMaxProcessorPercent;
        var radios = HomeShaderLevelPanel.Children.OfType<RadioButton>().ToList();
        // pick the level closest to the saved value
        var best = radios.OrderBy(r => Math.Abs(int.Parse(r.Tag.ToString()!) - cur)).FirstOrDefault();
        foreach (var r in radios) r.IsChecked = r == best;
        HomeShaderLevelPanel.IsEnabled = _cpuSettings.ShaderQuietEnabled;
    }

    private void ShaderLevel_Checked(object sender, RoutedEventArgs e)
    {
        if (!_cpuUiReady || sender is not RadioButton { Tag: var tag } || !int.TryParse(tag?.ToString(), out int val)) return;
        _cpuSettings.ShaderQuietMaxProcessorPercent = val;
        _cpuSettingsSvc.Save(_cpuSettings);
        // already compiling? apply the new level right away
        _shaderQuiet?.ApplyLevelNow(val);
        SetStatus(L.T($"🔇 شدة هدوء الشيدرز: {val}% من سرعة المعالج الأساسية", $"🔇 Quiet level: {val}% of base CPU speed"));
    }

    private void HomeShaderQuiet_Changed(object sender, RoutedEventArgs e)
    {
        if (!_cpuUiReady) return;
        _cpuUiReady = false;
        CpuShaderQuietCheck.IsChecked = HomeShaderQuietCheck.IsChecked == true;
        _cpuUiReady = true;
        CpuSettings_Changed(sender, e);
    }

    private void UpdateCpuDashboardUi(CpuSnapshot snap)
    {
        double pct = snap.TotalUsagePercent;
        string cpuHex = pct >= 85 ? Theme.Danger : pct >= 60 ? Theme.Caution : Theme.Good;
        var cpuBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(cpuHex));
        string cpuLabel = pct >= 85 ? L.T("مضغوط", "Heavy") : pct >= 60 ? L.T("نشط", "Busy") : L.T("هادئ", "Calm");

        // Header Pill
        HeaderCpuPill.Text = $"CPU {pct:F0}%";
        HeaderCpuPill.Foreground = cpuBrush;

        // Home Hero CPU Ring
        HomeCpuPct.Text = $"{pct:F0}%";
        HomeCpuStatus.Text = cpuLabel;
        HomeCpuStatus.Foreground = cpuBrush;
        HomeCpuGaugeArc.Stroke = cpuBrush;
        HomeCpuGaugeArc.Data = BuildArcGeometry(53, 53, 44, pct);

        // KPI Card
        KpiCpuLoad.Text = $"{pct:F0}%";
        KpiCpuLoad.Foreground = cpuBrush;

        // CPU Process List
        CpuProcessListBox.ItemsSource = snap.TopProcesses;
        UpdateCpuShieldBadges();

        // Update Home Alert if no RAM alert is currently showing and a CPU hog exists
        _activeHomeHog = snap.TopHog is { IsCalmedByShield: false } ? snap.TopHog : null;
        if (_activeHomeHog != null && HomeRamAlertCard.Visibility != Visibility.Visible)
        {
            HomeRamAlertText.Text = L.T(
                $"كاشف المعالج: «{_activeHomeHog.DisplayName}» يستهلك {_activeHomeHog.FormattedCpu} من المعالج بالخلفية.",
                $"CPU Hog detected: \"{_activeHomeHog.DisplayName}\" is using {_activeHomeHog.FormattedCpu} CPU in the background.");
            HomeAlertActionBtn.Content = L.T("🍃 تهدئة الآن", "🍃 Calm Now");
            HomeRamAlertCard.Visibility = Visibility.Visible;
        }
    }

    private void UpdateCpuShieldBadges()
    {
        if (_cpuShield == null) return;
        var st = _cpuShield.GetStatus();
        CpuShieldStatusText.Text = st.Summary;
        CpuPowerPlanText.Text = L.T($"خطة الطاقة: {st.ActivePowerPlanName}", $"Power plan: {st.ActivePowerPlanName}");
        KpiPowerPlan.Text = st.ActivePowerPlanName;

        if (!_cpuSettings.CpuShieldEnabled)
        {
            HomeCpuShieldText.Text = L.T("🧠 درع المعالج متوقف", "🧠 CPU Shield Off");
            HomeCpuShieldText.Foreground = (Brush)FindResource("Muted");
            KpiShieldSub.Text = L.T("درع المعالج متوقف", "CPU Shield paused");
        }
        else if (st.GameShieldActive)
        {
            HomeCpuShieldText.Text = L.T($"🛡 درع المعالج نشط ({st.CalmedProcessCount})", $"🛡 CPU Shield Active ({st.CalmedProcessCount})");
            HomeCpuShieldText.Foreground = (Brush)FindResource("Good");
            KpiShieldSub.Text = L.T($"نشط لـ {st.ActiveGameName}", $"Active for {st.ActiveGameName}");
        }
        else if (st.CalmedProcessCount > 0)
        {
            HomeCpuShieldText.Text = L.T($"🍃 تم تهدئة {st.CalmedProcessCount} بالخلفية", $"🍃 {st.CalmedProcessCount} calmed");
            HomeCpuShieldText.Foreground = (Brush)FindResource("Good");
            KpiShieldSub.Text = L.T($"{st.CalmedProcessCount} عملية مهدّأة", $"{st.CalmedProcessCount} processes calmed");
        }
        else
        {
            HomeCpuShieldText.Text = L.T("🧠 درع المعالج جاهز", "🧠 CPU Shield Ready");
            HomeCpuShieldText.Foreground = (Brush)FindResource("Accent");
            KpiShieldSub.Text = L.T("تهدئة تلقائية وقت اللعب", "Auto-shield on game launch");
        }
    }

    // ---------- Game Lifecycle Integration ----------

    private async Task ActivateCpuShieldForRunningGameAsync(string gameTitle, string? gameProcessName)
    {
        if (_cpuShield == null || !_cpuSettings.CpuShieldEnabled) return;

        // Check GameTuner's scanned games to see if this game has Anti-Cheat and if user set a per-game CPU pin
        var matched = _svc.Last?.Games.FirstOrDefault(g =>
            g.Name.Equals(gameTitle, StringComparison.OrdinalIgnoreCase));
        bool hasAntiCheat = matched?.Engine?.AntiCheat is not null;
        var pinMode = matched != null && _cpuSettings.PerGameAffinity.TryGetValue(matched.Id, out var m)
            ? m
            : GameCpuAffinityMode.Auto;

        var st = await _cpuShield.ActivateForGameAsync(gameTitle, gameProcessName, hasAntiCheat, pinMode, _cpuSettings);
        UpdateCpuShieldBadges();
        SetStatus(st.Summary);
    }

    private async Task DeactivateCpuShieldAfterGameAsync()
    {
        if (_cpuShield == null) return;
        await _cpuShield.DeactivateAfterGameAsync();
        UpdateCpuShieldBadges();
    }

    // ---------- Manual Actions & Home Alert ----------

    private async void CpuCalmBackground_Click(object sender, RoutedEventArgs e)
    {
        if (_cpuShield == null) return;
        int count = await _cpuShield.CalmBackgroundNowAsync(_cpuSettings, _detectedRunningGameExe);
        UpdateCpuShieldBadges();
        string msg = count > 0
            ? L.T($"🍃 تم تهدئة {count} عملية بالخلفية (EcoQoS) لإخلاء المعالج للألعاب.", $"🍃 Calmed {count} background process(es) with EcoQoS to free CPU for gaming.")
            : L.T("برامج الخلفية هادئة بالفعل ✔", "Background apps are already calm ✔");
        ShowRamResultBanner(msg);
        SetStatus(msg);
    }

    private async void CpuRestoreAll_Click(object sender, RoutedEventArgs e)
    {
        if (_cpuShield == null) return;
        int count = await Task.Run(() => _cpuShield.RestoreAllCalmedProcesses());
        UpdateCpuShieldBadges();
        SetStatus(L.T($"↩ تمت استعادة {count} عملية إلى وضعها الطبيعي.", $"↩ Restored {count} process(es) to normal."));
    }

    private async void CpuCalmSingle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CpuProcessItem item } || _cpuShield == null) return;
        int count = await _cpuShield.CalmProcessItemAsync(item, _cpuSettings);
        if (count > 0)
        {
            SetStatus(L.T($"🍃 تم تهدئة «{item.DisplayName}» بوضع الكفاءة (EcoQoS).", $"🍃 Calmed \"{item.DisplayName}\" with Efficiency Mode (EcoQoS)."));
            await SampleCpuTickAsync(_detectedRunningGameExe);
        }
    }

    private async void CpuRestoreSingle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CpuProcessItem item } || _cpuShield == null) return;
        await _cpuShield.RestoreProcessItemAsync(item);
        SetStatus(L.T($"↩ تمت استعادة «{item.DisplayName}» للوضع الطبيعي.", $"↩ Restored \"{item.DisplayName}\" to normal."));
        await SampleCpuTickAsync(_detectedRunningGameExe);
    }

    private async void HomeAlertAction_Click(object sender, RoutedEventArgs e)
    {
        if (_activeHomeHog != null)
        {
            await _cpuShield.CalmProcessItemAsync(_activeHomeHog, _cpuSettings);
            HomeRamAlertCard.Visibility = Visibility.Collapsed;
            SetStatus(L.T($"🍃 تم تهدئة «{_activeHomeHog.DisplayName}» بنجاح.", $"🍃 Calmed \"{_activeHomeHog.DisplayName}\" successfully."));
            _activeHomeHog = null;
            await SampleCpuTickAsync(_detectedRunningGameExe);
        }
        else
        {
            await RunRamOptimizationWithUiAsync(L.T("تنبيه الرئيسية", "Home alert"));
        }
    }

    // ---------- Settings Handlers ----------

    private void CpuMasterToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_cpuUiReady) return;
        bool on = HomeCpuShieldCheck.IsChecked == true;
        _cpuSettings.CpuShieldEnabled = on;
        _cpuUiReady = false;
        CpuShieldEnabledCheck.IsChecked = on;
        _cpuUiReady = true;
        _cpuSettingsSvc.Save(_cpuSettings);
        UpdateCpuShieldBadges();
    }

    private void CpuSettings_Changed(object sender, RoutedEventArgs e)
    {
        if (!_cpuUiReady) return;
        _cpuSettings.CpuShieldEnabled = CpuShieldEnabledCheck.IsChecked == true;
        _cpuSettings.ThrottleBackgroundOnGame = CpuThrottleBgCheck.IsChecked == true;
        _cpuSettings.OffloadBackgroundToECores = CpuECoreOffloadCheck.IsChecked == true;
        _cpuSettings.AutoPowerPlanOnGame = CpuAutoPowerCheck.IsChecked == true;
        _cpuSettings.AutoProBalanceEnabled = CpuProBalanceCheck.IsChecked == true;
        _cpuSettings.ShaderQuietEnabled = CpuShaderQuietCheck.IsChecked == true;
        _cpuSettings.ShaderQuietAnyApp = CpuShaderQuietAnyAppCheck.IsChecked == true;
        CpuShaderQuietAnyAppCheck.IsEnabled = _cpuSettings.ShaderQuietEnabled;
        if (_cpuSettings.ShaderQuietEnabled) _shaderQuiet?.Enable(); else _shaderQuiet?.Disable();
        _cpuUiReady = false;
        HomeShaderQuietCheck.IsChecked = _cpuSettings.ShaderQuietEnabled;
        HomeShaderLevelPanel.IsEnabled = _cpuSettings.ShaderQuietEnabled;
        _cpuUiReady = true;
        if (_shaderQuiet != null) UpdateShaderQuietUi(_shaderQuiet.GetStatus());
        _cpuUiReady = false;
        HomeCpuShieldCheck.IsChecked = _cpuSettings.CpuShieldEnabled;
        _cpuUiReady = true;
        _cpuSettingsSvc.Save(_cpuSettings);
        UpdateCpuShieldBadges();
    }

    private void CpuHogSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_cpuUiReady) return;
        int val = (int)CpuHogThresholdSlider.Value;
        _cpuSettings.CpuHogThresholdPercent = val;
        CpuHogThresholdLabel.Text = L.T($"حد تنبيه سارق المعالج: {val}%", $"CPU hog threshold: {val}%");
        _cpuSettingsSvc.Save(_cpuSettings);
    }

    private void RefreshCpuExcludedUi()
    {
        CpuExcludedList.ItemsSource = null;
        CpuExcludedList.ItemsSource = _cpuSettings.ExcludedProcesses;
    }

    private void CpuAddExclude_Click(object sender, RoutedEventArgs e)
    {
        string name = (CpuExcludeInput.Text ?? "").Trim().Replace(".exe", "", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(name)) return;
        if (!_cpuSettings.ExcludedProcesses.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            _cpuSettings.ExcludedProcesses.Add(name);
            _cpuSettingsSvc.Save(_cpuSettings);
            RefreshCpuExcludedUi();
        }
        CpuExcludeInput.Clear();
    }

    private void CpuRemoveExclude_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name }) return;
        _cpuSettings.ExcludedProcesses.RemoveAll(x => x.Equals(name, StringComparison.OrdinalIgnoreCase));
        _cpuSettingsSvc.Save(_cpuSettings);
        RefreshCpuExcludedUi();
    }

    // ---------- Per-Game CPU Pinning Section (Advanced Mode, Anti-Cheat Safe) ----------

    private void ShowGameCpuSection(GameRecord g)
    {
        if (_cpuTopology == null || _cpuSettings == null) return;

        bool hasAntiCheat = g.Engine?.AntiCheat is not null;
        CpuGameAntiCheatWarn.Visibility = hasAntiCheat ? Visibility.Visible : Visibility.Collapsed;
        CpuGameModePanel.IsEnabled = !hasAntiCheat;
        CpuGamePinPRadio.IsEnabled = !hasAntiCheat && _cpuTopology.HasHybridCores;
        CpuGamePinCcdRadio.IsEnabled = !hasAntiCheat && _cpuTopology.HasMultipleCcds;

        CpuGameSub.Text = hasAntiCheat
            ? L.T($"مكافحة غش ({g.Engine!.AntiCheat}) — محمية تلقائياً.", $"Anti-cheat ({g.Engine!.AntiCheat}) — protected automatically.")
            : L.T($"بنية معالجك: {_cpuTopology.SummaryText}. اختر كيف يوزّع ويندوز أنوية المعالج لهذه اللعبة عند تشغيلها:",
                  $"Your CPU: {_cpuTopology.SummaryText}. Choose how CPU cores are assigned when this game launches:");

        var cur = _cpuSettings.PerGameAffinity.TryGetValue(g.Id, out var mode) ? mode : GameCpuAffinityMode.Auto;
        _cpuUiReady = false;
        foreach (RadioButton rb in CpuGameModePanel.Children.OfType<RadioButton>())
            if (int.TryParse(rb.Tag?.ToString(), out int tag))
                rb.IsChecked = tag == (int)cur;
        _cpuUiReady = true;
    }

    private void GameCpuPin_Checked(object sender, RoutedEventArgs e)
    {
        if (!_cpuUiReady || _current is null || sender is not RadioButton rb || !int.TryParse(rb.Tag?.ToString(), out int val)) return;
        var g = _current.Game;
        if (g.Engine?.AntiCheat is not null) return;

        var mode = (GameCpuAffinityMode)val;
        if (mode == GameCpuAffinityMode.Auto)
            _cpuSettings.PerGameAffinity.Remove(g.Id);
        else
            _cpuSettings.PerGameAffinity[g.Id] = mode;

        _cpuSettingsSvc.Save(_cpuSettings);
        SetStatus(L.T($"تم حفظ تفضيل أنوية المعالج للعبة {g.Name}", $"Saved CPU core preference for {g.Name}"));
    }
}
