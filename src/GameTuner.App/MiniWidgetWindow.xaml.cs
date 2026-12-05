using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using GameTuner.Core.Memory;

namespace GameTuner.App;

public partial class MiniWidgetWindow : Window
{
    public event Action? QuickOptimizeRequested;
    public event Action? OpenMainWindowRequested;
    public event Action? WidgetClosedByUser;

    public MiniWidgetWindow()
    {
        InitializeComponent();
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Right - Width - 18;
        Top = workArea.Bottom - Height - 18;
    }

    public void UpdateStats(SystemMemorySnapshot snapshot, double cpuPercent, bool gameModeActive, bool cpuShieldActive)
    {
        double pct = snapshot.UsagePercent;
        PercentText.Text = $"{pct:F0}%";
        CpuPercentText.Text = $"{cpuPercent:F0}%";
        UsageSubText.Text = $"{ProcessMemoryItem.FormatBytes(snapshot.UsedBytes)} / {ProcessMemoryItem.FormatBytes(snapshot.TotalBytes)}";
        MiniProgressBar.Value = pct;
        GameModeBadge.Visibility = gameModeActive ? Visibility.Visible : Visibility.Collapsed;
        ShieldBadge.Visibility = cpuShieldActive ? Visibility.Visible : Visibility.Collapsed;

        string ramHex = pct >= 85 ? Theme.Danger : pct >= 65 ? Theme.Caution : Theme.Good;
        var ramBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(ramHex));
        StatusDot.Fill = ramBrush;
        MiniProgressBar.Foreground = ramBrush;

        string cpuHex = cpuPercent >= 85 ? Theme.Danger : cpuPercent >= 60 ? Theme.Caution : Theme.Good;
        CpuPercentText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(cpuHex));
    }

    /// <summary>Live "quiet shader build" marker: shown only while turbo is paused for shader compilation.</summary>
    public void SetShaderQuiet(bool active, string? tooltip)
    {
        ShaderQuietBadge.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        ShaderQuietBadge.ToolTip = tooltip;
    }

    private void WidgetBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }

    private void QuickOptimizeBtn_Click(object sender, RoutedEventArgs e) => QuickOptimizeRequested?.Invoke();
    private void OpenMainBtn_Click(object sender, RoutedEventArgs e) => OpenMainWindowRequested?.Invoke();

    private void CloseWidgetBtn_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        WidgetClosedByUser?.Invoke();
    }
}
