using System;
using System.Diagnostics;
using GameTuner.Core;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows;
using WinForms = System.Windows.Forms;

namespace GameTuner.App;

public partial class App : Application
{
    private WinForms.NotifyIcon? _tray;
    private MainWindow? _window;
    private Mutex? _single;
    public bool Exiting { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // An unexpected error on someone else's PC (odd hardware, missing driver, locked file...) must not close the
        // whole app: log it, tell the user once, and keep running.
        DispatcherUnhandledException += (_, ev) => { ev.Handled = true; ReportError(ev.Exception, show: true); };
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, ev) => { ev.SetObserved(); ReportError(ev.Exception, show: false); };
        AppDomain.CurrentDomain.UnhandledException += (_, ev) => { if (ev.ExceptionObject is Exception ex) ReportError(ex, show: false); };

        _single = new Mutex(true, "GameTuner.App.SingleInstance", out bool first);
        if (!first) { Shutdown(); return; }

        Theme.Apply(Resources); // night colours go in before any window reads them
        _window = new MainWindow();
        _tray = new WinForms.NotifyIcon
        {
            Icon = MakeIcon(),
            Text = "GamePulse",
            Visible = true,
            ContextMenuStrip = new WinForms.ContextMenuStrip { RightToLeft = L.En ? WinForms.RightToLeft.No : WinForms.RightToLeft.Yes },
        };
        _tray.ContextMenuStrip.Items.Add(L.T("فتح GamePulse", "Open GamePulse"), null, (_, _) => ShowWindow());
        _tray.ContextMenuStrip.Items.Add(L.T("⚡ تحسين الرام الآن", "⚡ Optimize RAM now"), null, async (_, _) => { if (_window != null) await _window.RunRamOptimizationWithUiAsync(L.T("شريط المهام", "Tray")); });
        _tray.ContextMenuStrip.Items.Add(L.T("📌 النافذة المصغّرة", "📌 Floating Widget"), null, (_, _) => _window?.ToggleMiniWidget());
        _tray.ContextMenuStrip.Items.Add(L.T("فحص الألعاب الآن", "Scan games now"), null, async (_, _) => { ShowWindow(); await _window.ScanAsync(); });
        _tray.ContextMenuStrip.Items.Add(new WinForms.ToolStripSeparator());
        _tray.ContextMenuStrip.Items.Add(L.T("خروج", "Exit"), null, (_, _) => ExitApp());
        _tray.DoubleClick += (_, _) => ShowWindow();

        bool startHidden = Array.Exists(e.Args, a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
        if (!startHidden) ShowWindow();
    }

    private static string ErrorLogPath => ErrorLog.Path;

    private bool _errorShown;

    /// <summary>Writes the error to errors.log (no personal data beyond what Windows puts in the stack trace) and shows one message.</summary>
    private void ReportError(Exception ex, bool show)
    {
        ErrorLog.Write(ex);

        if (!show || _errorShown) return;
        _errorShown = true;
        try
        {
            MessageBox.Show(
                L.T($"حدث خطأ غير متوقع، لكن البرنامج ما زال يعمل. إذا كانت العملية الأخيرة تعديلاً يمكنك استعادة النسخة الاحتياطية من صفحة اللعبة.\n\n{ex.Message}\n\nالتفاصيل محفوظة في:\n{ErrorLogPath}",
                    $"An unexpected error happened, but the app is still running. If the last action was a change, you can restore the backup from the game's page.\n\n{ex.Message}\n\nDetails were saved to:\n{ErrorLogPath}"),
                "GameTuner", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch { }
    }

    public void ShowWindow()
    {
        if (_window is null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    public void NotifyHidden()
    {
        if (_window?.NotificationsEnabled == false) return;
        _tray?.ShowBalloonTip(2500, "GameTuner", L.T("يعمل البرنامج في الخلفية بجانب الساعة. اضغط على الأيقونة لفتحه.", "The app keeps running next to the clock. Click the icon to open it."), WinForms.ToolTipIcon.None);
    }

    /// <summary>A pop-up next to the clock. <paramref name="important"/> ones (the player must act) show even with notifications off.</summary>
    public void Notify(string title, string text, bool important = false)
    {
        if (!important && _window?.NotificationsEnabled == false) return;
        _tray?.ShowBalloonTip(4000, title, text, WinForms.ToolTipIcon.None);
    }

    /// <summary>Saves the new language and restarts the app so every screen is rebuilt in it.</summary>
    public void SwitchLanguage(bool english)
    {
        L.Set(english);
        Restart();
    }

    /// <summary>Saves day / night mode and restarts the app so every screen is rebuilt in the new colours.</summary>
    public void SwitchTheme(bool dark)
    {
        Theme.Save(dark);
        Restart();
    }

    private void Restart()
    {
        Exiting = true;
        if (_tray is not null) { _tray.Visible = false; _tray.Dispose(); }
        _window?.Close();
        _single?.ReleaseMutex();
        _single?.Dispose();
        _single = null;
        if (Environment.ProcessPath is { } exe) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false });
        Shutdown();
    }

    public void ExitApp()
    {
        Exiting = true;
        if (_tray is not null) { _tray.Visible = false; _tray.Dispose(); }
        _window?.Close();
        Shutdown();
    }

    /// <summary>Tray icon: the app icon (Assets/app.ico) at the tray's size; falls back to a drawn one if the resource can't be read.</summary>
    private static Icon MakeIcon()
    {
        try
        {
            var res = GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
            if (res is not null)
                using (res.Stream)
                    return new Icon(res.Stream, WinForms.SystemInformation.SmallIconSize);
        }
        catch
        {
            // fall through to the drawn icon
        }

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var bg = new SolidBrush(Color.FromArgb(44, 196, 154));
            using var path = new GraphicsPath();
            path.AddArc(0, 0, 12, 12, 180, 90); path.AddArc(20, 0, 12, 12, 270, 90);
            path.AddArc(20, 20, 12, 12, 0, 90); path.AddArc(0, 20, 12, 12, 90, 90);
            path.CloseFigure();
            g.FillPath(bg, path);
            using var pen = new Pen(Color.White, 2.4f);
            using var knob = new SolidBrush(Color.White);
            foreach (var (y, x) in new[] { (9, 20), (16, 11), (23, 18) })
            {
                g.DrawLine(pen, 7, y, 25, y);
                g.FillEllipse(knob, x - 3.5f, y - 3.5f, 7, 7);
            }
        }
        return Icon.FromHandle(bmp.GetHicon());
    }
}
