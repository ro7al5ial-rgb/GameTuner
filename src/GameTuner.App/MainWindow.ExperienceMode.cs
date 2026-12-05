using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using GameTuner.Core;
using GameTuner.Core.Memory;
using GameTuner.Core.Profile;

namespace GameTuner.App;

/// <summary>
/// Manages instant Basic / Advanced experience mode switching, the System &amp; Display sub-hub,
/// Home Quick Play Mode sync, and the signature one-click "Boost &amp; Tune" action.
/// </summary>
public partial class MainWindow
{
    private static readonly HashSet<string> BasicGameSections = new(StringComparer.OrdinalIgnoreCase)
    {
        "changes", "tier", "fps", "saves"
    };

    private bool _expInitializing;

    private void InitExperienceMode()
    {
        _expInitializing = true;
        bool adv = _svc.Profile.AdvancedMode;
        ModeBasicRadio.IsChecked = !adv;
        ModeAdvRadio.IsChecked = adv;
        _expInitializing = false;
        ApplyExperienceMode(adv, save: false);
    }

    private void ExperienceMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_expInitializing || !IsLoaded) return;
        bool adv = ModeAdvRadio.IsChecked == true;
        ApplyExperienceMode(adv, save: true);
    }

    private void SwitchToAdvanced_Click(object sender, RoutedEventArgs e)
    {
        ModeAdvRadio.IsChecked = true;
    }

    private void ApplyExperienceMode(bool advanced, bool save)
    {
        if (save)
        {
            _svc.Profile.AdvancedMode = advanced;
            _svc.SaveProfile();
        }

        // Top-level tabs: 4 clean tabs in Basic, 6 full tabs in Advanced
        TabSystem.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        SavesTab.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;

        // If user was on a hidden Advanced tab when switching to Basic, move cleanly to Home
        if (!advanced && (Tabs.SelectedItem == TabSystem || Tabs.SelectedItem == SavesTab))
            Tabs.SelectedItem = TabHome;

        // Header report button (Advanced)
        ReportBtn.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;

        // Performance tab: Basic shows clean 2-pill toggle (RAM Processes + CPU Shield); Advanced unlocks all 6!
        RamSubTabsBar.Visibility = Visibility.Visible;
        RamSubStartupRadio.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        RamSubHardwareRadio.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        RamSubHistoryRadio.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        RamSubSettingsRadio.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        CpuAdvancedSettingsCard.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        CpuSettingsCol.Width = advanced ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        if (!advanced && RamSubProcessesRadio.IsChecked != true && RamSubCpuRadio.IsChecked != true)
        {
            RamSubProcessesRadio.IsChecked = true;
            ShowRamSubPanel(RamProcessesPanel);
        }

        // Settings tab cards
        AdvancedOptionsCard.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        DecisionPriorityCard.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        BasicWinCheckCard.Visibility = advanced ? Visibility.Collapsed : Visibility.Visible;

        // Game details sections
        BasicGameHint.Visibility = advanced ? Visibility.Collapsed : Visibility.Visible;
        SectionsResetBtn.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        ApplyExperienceModeToSections(advanced);

        // Sync Home Quick Play Mode pill
        SyncHomeQuickMode();

        SetStatus(advanced
            ? L.T("تم تفعيل الوضع المتقدم — جميع أدوات المحترفين متاحة الآن", "Advanced mode active — all power tools unlocked")
            : L.T("تم تفعيل الوضع البسيط — واجهة سريعة ومرتبة لأهم الميزات", "Basic mode active — clean, focused experience"));
    }

    private void ApplyExperienceModeToSections(bool advanced)
    {
        foreach (var (key, sec) in _sections)
        {
            bool allowedInBasic = BasicGameSections.Contains(key);
            if (!advanced && !allowedInBasic)
            {
                sec.Card.Visibility = Visibility.Collapsed;
            }
            else
            {
                // Restore normal content-driven visibility binding
                var content = sec.Body.Child as FrameworkElement;
                if (content != null)
                {
                    sec.Card.SetBinding(VisibilityProperty, new System.Windows.Data.Binding(nameof(Visibility)) { Source = content });
                }
            }
        }
    }

    // ---------- System & Display Hub sub-tabs ----------

    private void SysSubTab_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        SysWinPanel.Visibility = SysWinRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SysBlPanel.Visibility = SysBlRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SysBethPanel.Visibility = SysBethRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        if (SysBlRadio.IsChecked == true) RenderBorderless();
    }

    // ---------- Home Quick Play Mode ----------

    private void SyncHomeQuickMode()
    {
        if (HomeQuickModePanel == null) return;
        _loading = true;
        try
        {
            int cur = (int)_svc.Profile.DefaultMode;
            foreach (RadioButton rb in HomeQuickModePanel.Children.OfType<RadioButton>())
                if (int.TryParse(rb.Tag?.ToString(), out int m))
                    rb.IsChecked = m == cur;
        }
        finally { _loading = false; }
    }

    private void HomeQuickMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton rb || !int.TryParse(rb.Tag?.ToString(), out int m)) return;
        _svc.Profile.DefaultMode = (PlayMode)m;
        _svc.SaveProfile();

        // Sync Settings DefaultMode panel as well
        _loading = true;
        try
        {
            foreach (RadioButton drb in OptDefaultModePanel.Children.OfType<RadioButton>())
                if (int.TryParse(drb.Tag?.ToString(), out int dm))
                    drb.IsChecked = dm == m;
        }
        finally { _loading = false; }

        if (_current is not null) ShowDetails(_current);
        SetStatus(L.T($"تم ضبط وضع اللعب على: {ModeAr(_svc.Profile.DefaultMode)}", $"Play mode set to: {ModeAr(_svc.Profile.DefaultMode)}"));
    }

    // ---------- Signature One-Click "Boost & Tune" ----------

    private async void BoostAndTune_Click(object sender, RoutedEventArgs e)
    {
        BoostAndTuneBtn.IsEnabled = false;
        var origText = BoostAndTuneBtn.Content;
        BoostAndTuneBtn.Content = L.T("⏳ جارٍ تجهيز جهازك...", "⏳ Boosting & tuning...");

        try
        {
            // 1. Safe RAM Optimization
            var ramRes = await RunRamOptimizationCoreAsync(L.T("تجهيز للعب", "Boost & Tune"));

            // 2. Calm background CPU apps (EcoQoS + E-Cores)
            int cpuCalmed = _cpuShield != null
                ? await _cpuShield.CalmBackgroundNowAsync(_cpuSettings, _detectedRunningGameExe)
                : 0;
            UpdateCpuShieldBadges();

            // 3. Apply game rules to managed games (if scan completed)
            int tunedGames = 0;
            int runningSkipped = 0;
            if (_svc.Last is not null)
            {
                var (done, running) = await Task.Run(() => _svc.ApplyManaged());
                tunedGames = done.Count(r => r.Success && r.Applied > 0);
                runningSkipped = running.Count;
                if (_current is not null) ShowDetails(_current);
            }

            string freedStr = ramRes.FreedBytes > 1024 * 1024
                ? ProcessMemoryItem.FormatBytes((ulong)ramRes.FreedBytes)
                : L.T("محسّنة مسبقاً", "already optimal");

            string summary = L.T(
                $"جاهز للعب! ⚡ الرام: {freedStr} · 🍃 تهدئة {cpuCalmed} برنامج للـ CPU · 🎮 ضبط {tunedGames} لعبة" + (runningSkipped > 0 ? $" ({runningSkipped} شغالة)" : ""),
                $"Ready to play! ⚡ RAM: {freedStr} · 🍃 {cpuCalmed} CPU background calmed · 🎮 {tunedGames} game(s) tuned" + (runningSkipped > 0 ? $" ({runningSkipped} running)" : ""));

            ShowRamResultBanner(summary);
            SetStatus(summary);
            (Application.Current as App)?.Notify("GamePulse", summary);
        }
        finally
        {
            BoostAndTuneBtn.Content = origText;
            BoostAndTuneBtn.IsEnabled = true;
        }
    }
}
