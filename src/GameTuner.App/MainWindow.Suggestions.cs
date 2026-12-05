using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using GameTuner.Core;
using GameTuner.Core.Analysis;
using GameTuner.Core.Platform;
using GameTuner.Core.Profile;
using GameTuner.Core.Reporting;
using GameTuner.Core.Settings;

namespace GameTuner.App;

/// <summary>Home: "suggestions for you", built from what the scan read. Every button goes through the usual confirmation.</summary>
public partial class MainWindow
{
    private const int SugShown = 5;
    private List<Suggestion> _sugs = [];
    private bool _sugAll;
    private List<WinCheck> _lastWin = [];
    private int _sugRun;

    private async Task RenderSuggestionsAsync()
    {
        if (_svc.Last is null) return;
        int run = ++_sugRun;
        var win = _lastWin;
        List<Suggestion> sugs;
        try { sugs = await Task.Run(() => SuggestionEngine.Build(_svc, win)); }
        catch (Exception ex) { SetStatus(L.T("تعذّر تجهيز الاقتراحات: ", "Couldn't build suggestions: ") + ex.Message); return; }
        if (run != _sugRun) return; // a newer render started meanwhile
        _sugs = sugs;
        ShowSuggestions();
    }

    private void ShowSuggestions()
    {
        int ignored = _svc.Profile.DismissedSuggestions.Count;
        SugCard.Visibility = _sugs.Count > 0 || ignored > 0 ? Visibility.Visible : Visibility.Collapsed;
        SugList.ItemsSource = (_sugAll ? _sugs : _sugs.Take(SugShown)).Select(s => new SugRow(s)).ToList();
        SugSub.Text = _sugs.Count == 0
            ? L.T("كل شي مضبوط حسب قراءات جهازك وألعابك ✔", "Everything looks right for your PC and games ✔")
            : L.T($"{_sugs.Count} اقتراح بناءً على قراءة جهازك وإعدادات ألعابك. ما يتغير شي إلا بموافقتك.", $"{_sugs.Count} suggestion(s) from reading your PC and game settings. Nothing changes without your OK.");
        SugMore.Visibility = _sugs.Count > SugShown ? Visibility.Visible : Visibility.Collapsed;
        SugMore.Content = _sugAll ? L.T("عرض أقل", "Show fewer") : L.T($"عرض الكل ({_sugs.Count})", $"Show all ({_sugs.Count})");
        SugReset.Visibility = ignored > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Back on Home: re-read, so changes made on other tabs (apply, rules, fixes) are reflected.</summary>
    private async void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource == Tabs) GlassChrome.AnimatePageIn(Tabs);
        if (e.OriginalSource == Tabs && Tabs.SelectedIndex == 0 && _svc.Last is not null) await RenderSuggestionsAsync();
        if (e.OriginalSource == Tabs && Tabs.SelectedItem == SavesTab) await OpenSavesTabAsync();
    }

    private void SugMore_Click(object sender, RoutedEventArgs e) { _sugAll = !_sugAll; ShowSuggestions(); }

    private async void SugReset_Click(object sender, RoutedEventArgs e)
    {
        _svc.Profile.DismissedSuggestions.Clear();
        _svc.SaveProfile();
        await RenderSuggestionsAsync();
    }

    private void SugIgnore_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not SugRow r) return;
        _svc.Profile.DismissedSuggestions.Add(r.S.Id);
        _svc.SaveProfile();
        _sugs.Remove(r.S);
        ShowSuggestions();
    }

    private async void SugDo_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not SugRow { S: var s }) return;
        var g = s.GameId is null ? null : _svc.AllGames.FirstOrDefault(x => x.Id == s.GameId);
        switch (s.Action)
        {
            case SuggestionAction.OpenGame when g is not null:
                ShowGame(g.Id);
                return;

            case SuggestionAction.OpenGames:
                Tabs.SelectedItem = GamesTab;
                return;

            case SuggestionAction.ApplyGame when g is not null:
                ShowGame(g.Id);
                Apply_Click(this, e); // shows the changes and asks first
                break;

            case SuggestionAction.UnlockFps when g is not null:
                ShowGame(g.Id);
                UnlockFps_Click(this, e); // its own risk-based confirmations
                break;

            case SuggestionAction.SetMode when g is not null && Enum.TryParse<PlayMode>(s.Arg, out var mode):
                if (!Confirm(L.T($"{g.Name}: تغيير الوضع إلى {ModeAr(mode)}؟\nبعدها تشوف التعديلات في صفحة اللعبة وتضغط «تطبيق» إذا عجبتك.", $"{g.Name}: switch to {ModeAr(mode)} mode?\nYou then see the changes on the game page and press \"Apply\" if you like them."))) return;
                _svc.SetMode(g, mode);
                ShowGame(g.Id);
                SetStatus(L.T($"{g.Name}: الوضع {ModeAr(mode)}. راجع التعديلات ثم اضغط «تطبيق».", $"{g.Name}: {ModeAr(mode)} mode. Review the changes and press \"Apply\"."));
                break;

            case SuggestionAction.FixWindows when s.Arg is not null:
                FixWindows(s.Arg);
                break;

            case SuggestionAction.SetRule when s.Arg?.Split('=') is [var fs, var ts] && Enum.TryParse<Feature>(fs, out var feat) && Enum.TryParse<Toggle>(ts, out var tog):
                var name = HtmlReport.FeatureAr[feat];
                var state = tog == Toggle.Off ? L.T("معطّل دائماً", "always off") : L.T("مفعّل دائماً", "always on");
                if (!Confirm(L.T($"قاعدة جديدة: {name} = {state}.\nتنطبق على الألعاب اللي يديرها البرنامج لما تضغط «تطبيق»، وتقدر تغيّرها من تبويب القواعد.\n\nموافق؟", $"New rule: {name} = {state}.\nIt applies to the games the app manages when you press \"Apply\", and you can change it in the Rules tab.\n\nOK?"))) return;
                _svc.Profile.Rules[feat] = tog;
                _svc.SaveProfile();
                RenderRules();
                if (_current is not null) ShowDetails(_current);
                SetStatus($"{name}: {state}");
                break;

            case SuggestionAction.EnableAutoBattery:
                _svc.Profile.AutoBatteryMode = true;
                _svc.SaveProfile();
                LoadOptions();
                SetStatus(L.T("وضع البطارية التلقائي مفعّل", "Automatic battery mode is on"));
                break;

            default:
                return;
        }
        await RenderSuggestionsAsync();
    }
}

public sealed class SugRow(Suggestion s)
{
    public Suggestion S { get; } = s;
    public string Icon => S.Icon;
    public string Title => S.Title;
    public string Why => S.Why;
    public string ActionLabel => S.ActionLabel ?? "";
    public Visibility ActionVis => S.Action == SuggestionAction.None || S.ActionLabel is null ? Visibility.Collapsed : Visibility.Visible;
}
