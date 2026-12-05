using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GameTuner.Core;
using GameTuner.Core.FpsFixes;
using GameTuner.Core.Scanning;
using GameTuner.Core.Writing;

namespace GameTuner.App;

/// <summary>
/// The "built-in frame cap" part of a game's page: what is known about lifting a cap that lives inside the game's exe.
/// Instant from the bundled list / cache; a live PCGamingWiki check runs in the background (weekly) and GitHub only on request.
/// Games with a ban risk are never looked up.
/// </summary>
public partial class MainWindow
{
    private CancellationTokenSource? _fixCts;
    private FpsFixInfo? _fixInfo;

    private async void ShowFixes(GameRecord g, FpsAnalysis a)
    {
        _fixCts?.Cancel();
        _fixInfo = null;
        FixPanel.Visibility = Visibility.Collapsed;
        if (!g.Installed || g.Excluded || a.Risk == FpsRisk.Danger) return; // online / anti-cheat games: not even looked up

        var cts = _fixCts = new CancellationTokenSource();
        var svc = _svc.FpsFixes;
        bool refresh = svc.NeedsRefresh(g) && _svc.Last?.Online != false;
        RenderFixes(g, a, svc.Known(g), refresh ? FixState.Loading : FixState.Done);
        if (!refresh) return;

        FpsFixInfo? fresh = null;
        try { fresh = await svc.RefreshAsync(g, cts.Token); }
        catch (OperationCanceledException) { return; }
        catch { /* shown as offline */ }
        if (cts.IsCancellationRequested || _current?.Game.Id != g.Id) return; // the player moved to another game
        RenderFixes(g, a, fresh ?? svc.Known(g), fresh is null ? FixState.Offline : FixState.Done);
    }

    private enum FixState { Done, Loading, Offline }

    private void RenderFixes(GameRecord g, FpsAnalysis a, FpsFixInfo? info, FixState state)
    {
        _fixInfo = info;
        bool found = info is { Found: true };
        // a cap in the settings file is already handled by the box above; only add wiki info when it says more
        if (a.IsCapped && !(found && (info!.Hackable || info.NoFix)) && state != FixState.Loading) { FixPanel.Visibility = Visibility.Collapsed; return; }
        FixPanel.Visibility = Visibility.Visible;

        FixNotes.Text = "";
        FixSteps.ItemsSource = null;
        FixAdvice.Text = "";
        var rows = new List<FixRow>();
        var feedback = _svc.FpsFixes.Feedback(g);

        if (!found)
        {
            FixTitle.Text = state == FixState.Loading
                ? L.T("جارٍ البحث عن معلومات حد الإطارات…", "Looking up frame cap info…")
                : L.T("لا توجد معلومات عن حد الإطارات لهذه اللعبة في PCGamingWiki", "PCGamingWiki has no frame cap info for this game");
        }
        else if (info!.Unlocked && !info.Hackable)
        {
            FixTitle.Text = L.T("✔ اللعبة تدعم أكثر من 60 إطاراً بدون أي تعديل", "✔ The game runs above 60 FPS without any change");
            FixNotes.Text = info.Notes ?? "";
        }
        else
        {
            FixTitle.Text = info.Hackable
                ? L.T("🔧 حد الإطارات داخل اللعبة نفسها، ويوجد حل معروف", "🔧 The frame cap is built into the game, and there is a known fix")
                : L.T("حد الإطارات ثابت داخل اللعبة، ولا يوجد حل معروف لرفعه", "The frame cap is built into the game, and there is no known way to lift it");
            FixNotes.Text = info.Notes ?? "";
            FixSteps.ItemsSource = info.Steps;
            rows.AddRange(info.Links.Select(l => FixRow.From(l.Title, l.Url, null, feedback)));
            if (a.Risk != FpsRisk.Caution) FixAdvice.Text = FrameGenAdvice(a.Target, info.Hackable); // orange games already show this tip above
        }

        FixSource.Text = (found ? $"PCGamingWiki: {info!.PageTitle}" : "PCGamingWiki") +
            (found && info!.Source == "bundled" ? L.T(" · من القائمة المحفوظة في البرنامج", " · from the list built into the app")
             : found ? L.T($" · آخر تحديث {info!.FetchedAt.ToLocalTime():yyyy-MM-dd}", $" · updated {info!.FetchedAt.ToLocalTime():yyyy-MM-dd}") : "") +
            state switch
            {
                FixState.Loading => L.T(" · جارٍ التحديث…", " · updating…"),
                FixState.Offline => L.T(" · تعذّر الاتصال، المعروض من آخر مرة", " · could not connect, showing the last known info"),
                _ => "",
            } +
            (found && info!.Notes is not null ? L.T(" · الملاحظات بالإنجليزي من الموقع", " · notes from the site") : "");

        var repos = _svc.FpsFixes.KnownRepos(g);
        if (repos is not null) rows.AddRange(repos.Select(r => FixRow.FromRepo(r, feedback)));
        FixGithubNote.Visibility = repos is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        FixLinks.ItemsSource = rows;

        FixPageBtn.Visibility = found && info!.PageUrl is not null ? Visibility.Visible : Visibility.Collapsed;
        FixRefreshBtn.IsEnabled = state != FixState.Loading;
        FixGithubBtn.IsEnabled = true;
        FixGithubBtn.Content = repos is null ? L.T("ابحث عن أدوات في GitHub", "Search GitHub for tools")
                             : repos.Count == 0 ? L.T("لا توجد أدوات في GitHub", "No tools on GitHub") : L.T("نتائج GitHub معروضة", "GitHub results shown");
        if (repos is not null) FixGithubBtn.IsEnabled = false;
    }

    /// <summary>The safe way out when the cap cannot (or should not) be lifted: frame generation outside the game.</summary>
    private string FrameGenAdvice(int target, bool hackable)
    {
        var gpu = _svc.Last?.Hardware.Gpu;
        var name = gpu?.Name ?? "";
        string tool = gpu?.Vendor switch
        {
            "NVIDIA" when System.Text.RegularExpressions.Regex.IsMatch(name, @"RTX\s*(40|50)\d\d") =>
                L.T("NVIDIA Smooth Motion (من NVIDIA App ← Graphics ← اللعبة)", "NVIDIA Smooth Motion (NVIDIA App → Graphics → the game)"),
            "AMD" => L.T("AMD Fluid Motion Frames (من برنامج AMD Adrenalin)", "AMD Fluid Motion Frames (in AMD Adrenalin)"),
            _ => "Lossless Scaling",
        };
        return hackable
            ? L.T($"💡 بديل بدون أي تعديل: أبقِ اللعبة على 60 وشغّل {tool} لتصل إلى حوالي {Math.Min(target, 120)} إطاراً.",
                  $"💡 No-mod alternative: keep the game at 60 and turn on {tool} to reach about {Math.Min(target, 120)} FPS.")
            : L.T($"💡 الحل الآمن: أبقِ اللعبة على حدّها وشغّل {tool}: يولّد إطارات إضافية خارج اللعبة، فلا تتأثر سرعتها ولا فيزياؤها.",
                  $"💡 Safe option: keep the game at its cap and turn on {tool}: it adds frames outside the game, so its speed and physics stay correct.");
    }

    private async void FixRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        var g = _current.Game;
        var a = _svc.AnalyzeFps(g);
        RenderFixes(g, a, _fixInfo, FixState.Loading);
        var fresh = await _svc.FpsFixes.RefreshAsync(g);
        if (_current?.Game.Id != g.Id) return;
        RenderFixes(g, a, fresh ?? _svc.FpsFixes.Known(g), fresh is null ? FixState.Offline : FixState.Done);
    }

    private async void FixGithub_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        var g = _current.Game;
        FixGithubBtn.IsEnabled = false;
        FixGithubBtn.Content = L.T("جارٍ البحث…", "Searching…");
        string? error = null;
        try { if (await _svc.FpsFixes.SearchGithubAsync(g) is null) error = L.T("تعذّر الاتصال بـ GitHub.", "Could not reach GitHub."); }
        catch (InvalidOperationException ex) { error = ex.Message; }
        if (_current?.Game.Id != g.Id) return;
        RenderFixes(g, _svc.AnalyzeFps(g), _fixInfo, FixState.Done);
        if (error is not null) { FixGithubBtn.IsEnabled = true; FixGithubBtn.Content = L.T("ابحث عن أدوات في GitHub", "Search GitHub for tools"); SetStatus(error); }
    }

    private void FixPage_Click(object sender, RoutedEventArgs e) => OpenUrl(_fixInfo?.PageUrl);

    private void FixLink_Click(object sender, RoutedEventArgs e) => OpenUrl((sender as FrameworkElement)?.Tag as string);

    /// <summary>Opens a web page in the browser. Only http(s): never a file or a program.</summary>
    private static void OpenUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp)) return;
        try { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); } catch { }
    }

    private void FixWorked_Click(object sender, RoutedEventArgs e) => SetFixFeedback(sender, FixResult.Worked);
    private void FixFailed_Click(object sender, RoutedEventArgs e) => SetFixFeedback(sender, FixResult.Failed);
    private void FixTooFast_Click(object sender, RoutedEventArgs e) => SetFixFeedback(sender, FixResult.TooFast);

    /// <summary>Remembers what the player said (a second click on the same answer clears it).</summary>
    private void SetFixFeedback(object sender, FixResult result)
    {
        if (_current is null || (sender as FrameworkElement)?.Tag is not string url) return;
        var g = _current.Game;
        bool same = _svc.FpsFixes.Feedback(g).TryGetValue(url, out var old) && old == result;
        _svc.FpsFixes.SetFeedback(g, url, same ? null : result);
        RenderFixes(g, _svc.AnalyzeFps(g), _fixInfo, FixState.Done);
        if (!same && result == FixResult.TooFast)
            Info(L.T("اللعبة صارت أسرع لأن سرعتها مرتبطة بعدد الإطارات.\n\nارجع للحد الأصلي (احذف الأداة أو أرجع إعدادها)، واستخدم بدلاً منها مضاعفة الإطارات من التعريف: تعطيك إطارات أكثر بدون ما تتغير سرعة اللعبة.",
                     "The game runs faster because its speed is tied to the frame rate.\n\nGo back to the original cap (remove the tool or undo its setting), and use frame generation from the driver instead: more frames without changing the game's speed."), g.Name);
    }
}

/// <summary>One link in the fix list (wiki link or GitHub project) with what the player said about it.</summary>
public sealed class FixRow
{
    public required string Title { get; init; }
    public required string Url { get; init; }
    public string? Detail { get; init; }
    public string Host => Uri.TryCreate(Url, UriKind.Absolute, out var u) ? u.Host.Replace("www.", "") : "";
    public Visibility DetailVisibility => string.IsNullOrWhiteSpace(Detail) ? Visibility.Collapsed : Visibility.Visible;
    public string Feedback { get; init; } = "";
    public Brush FeedbackBrush { get; init; } = Brushes.Gray;

    private static (string, Brush) Said(string url, Dictionary<string, FixResult> fb) =>
        fb.TryGetValue(url, out var r) ? r switch
        {
            FixResult.Worked => (L.T("اشتغل عندك ✔", "Worked for you ✔"), new SolidColorBrush((Color)ColorConverter.ConvertFromString(Theme.Good))),
            FixResult.Failed => (L.T("ما اشتغل عندك", "Did not work for you"), new SolidColorBrush((Color)ColorConverter.ConvertFromString(Theme.Danger))),
            _ => (L.T("سرّع اللعبة: لا تستخدمه", "Sped the game up: avoid it"), new SolidColorBrush((Color)ColorConverter.ConvertFromString(Theme.Warn))),
        } : ("", Brushes.Gray);

    public static FixRow From(string title, string url, string? detail, Dictionary<string, FixResult> fb)
    {
        var (text, brush) = Said(url, fb);
        return new FixRow { Title = title, Url = url, Detail = detail, Feedback = text, FeedbackBrush = brush };
    }

    public static FixRow FromRepo(RepoHit r, Dictionary<string, FixResult> fb) =>
        From("GitHub: " + r.Name, r.Url, $"★ {r.Stars} · {r.Updated:yyyy-MM}" + (string.IsNullOrWhiteSpace(r.Description) ? "" : " · " + r.Description), fb);
}
