using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace GameTuner.App;

/// <summary>
/// The "glass" look: a Windows 11 acrylic backdrop behind the main window, and a soft fade/slide when the page changes.
/// On Windows 10 (or if DWM refuses) the window simply keeps its solid background.
/// </summary>
internal static class GlassChrome
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMSBT_TRANSIENTWINDOW = 3; // acrylic
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWA_TEXT_COLOR = 36;

    private static int Rgb(byte r, byte g, byte b) => r | (g << 8) | (b << 16); // COLORREF is 0x00BBGGRR

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins { public int Left, Right, Top, Bottom; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);

    public static void TryApplyBackdrop(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            int dark = Theme.Dark ? 1 : 0; // title bar follows day / night mode
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            // Windows 11: paint the title bar and window edge in the app's own colours instead of system grey
            int caption = Theme.Dark ? Rgb(0x1C, 0x1E, 0x36) : Rgb(0xE6, 0xE9, 0xF0);
            int text = Theme.Dark ? Rgb(0xE9, 0xEC, 0xFA) : Rgb(0x3B, 0x3F, 0x66);
            int border = Theme.Dark ? Rgb(0x3A, 0x3F, 0x70) : Rgb(0xC9, 0xCF, 0xF0);
            DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
            DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref text, sizeof(int));
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));

            // system backdrops arrived in Windows 11 22H2 (build 22621)
            if (Environment.OSVersion.Version.Build < 22621) return;
            if (RenderCapability.Tier >> 16 < 2) return; // software rendering cannot show it

            var source = HwndSource.FromHwnd(hwnd);
            if (source?.CompositionTarget is null) return;

            int type = DWMSBT_TRANSIENTWINDOW;
            if (DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref type, sizeof(int)) != 0) return;

            var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);
            source.CompositionTarget.BackgroundColor = Colors.Transparent;

            // a tint of the ground colour over the blurred desktop keeps text easy to read
            window.Background = new SolidColorBrush(Theme.Dark ? Color.FromArgb(0xC0, 0x1C, 0x1E, 0x36) : Color.FromArgb(0xB0, 0xE6, 0xE9, 0xF0));
        }
        catch
        {
            // purely cosmetic: keep the solid background
        }
    }

    public static void AnimatePageIn(TabControl tabs)
    {
        if (!SystemParameters.ClientAreaAnimation) return; // the user turned animations off in Windows
        if (tabs.Template?.FindName("PART_SelectedContentHost", tabs) is not FrameworkElement host) return;

        var shift = new TranslateTransform(0, 14);
        host.RenderTransform = shift;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var time = TimeSpan.FromMilliseconds(320);
        host.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, time) { EasingFunction = ease });
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, time) { EasingFunction = ease });
    }
}
