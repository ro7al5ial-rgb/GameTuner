using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using GameTuner.Core;
using GameTuner.Core.Ai;
using GameTuner.Core.Platform;
using GameTuner.Core.Safety;
using GameTuner.Core.Scanning;
using GameTuner.Core.Writing;

namespace GameTuner.App;

/// <summary>The graphics card, save backups, change history and AI mapping cards on a game's page.</summary>
public partial class MainWindow
{
    private void ShowExtras(GameRecord g)
    {
        ShowGpu(g);
        ShowSaves(g);
        ShowHistory(g);
        ShowAi(g);
    }

    // ===================== graphics card =====================

    private GpuChoice _gpuPick;

    private void ShowGpu(GameRecord g)
    {
        var adapters = GpuPreferences.Adapters();
        var usable = adapters.Where(a => a.Preference > 0).ToList();
        if (!g.Installed || g.Excluded || usable.Count < 2) { GpuBox.Visibility = Visibility.Collapsed; return; }
        GpuBox.Visibility = Visibility.Visible;

        var st = _svc.Gpu.Status(g);
        var strongest = st.Strongest;
        _gpuPick = st.State?.Choice ?? (st.CurrentPreference switch { 1 => GpuChoice.PowerSaving, 2 => GpuChoice.HighPerformance, _ => GpuChoice.Auto });

        GpuSub.Text = L.T($"اختر الكرت الذي تعمل عليه اللعبة. الافتراضي: يختار البرنامج أقوى كرت ({strongest?.Name}). يسري التغيير من التشغيل القادم، ولا يمسّ ملفات اللعبة.",
                          $"Pick the card the game runs on. By default the app picks the strongest one ({strongest?.Name}). It takes effect on the next launch and does not touch the game files.");

        GpuChoices.Children.Clear();
        void Add(string text, GpuChoice c, string tip)
        {
            var rb = new RadioButton { Content = text, GroupName = "GpuPick", Style = (Style)FindResource("Seg"), IsChecked = c == _gpuPick, ToolTip = tip, Margin = new Thickness(0, 0, 0, 6) };
            rb.Checked += (_, _) => _gpuPick = c;
            GpuChoices.Children.Add(rb);
        }
        Add(L.T("⭐ تلقائي: أقوى كرت", "⭐ Automatic: strongest card"), GpuChoice.Auto, strongest?.Name ?? "");
        foreach (var a in usable.OrderByDescending(a => a.PerfIndex))
            Add($"{a.Name} ({a.VramGb} GB)", GpuPreferences.ChoiceFor(a),
                a.Preference == 2 ? L.T("الكرت عالي الأداء في Windows", "Windows' high-performance card") : L.T("الكرت الموفّر للطاقة في Windows", "Windows' power-saving card"));
        Add(L.T("حسب Windows", "Let Windows decide"), GpuChoice.Windows, L.T("بدون إعداد خاص لهذه اللعبة", "No setting for this game"));

        var now = st.Mixed ? L.T("مختلف بين ملفات التشغيل", "differs between the game's exes")
                : st.CurrentPreference is int p ? adapters.FirstOrDefault(a => a.Preference == p)?.Name ?? "?"
                : L.T("لم يُحدد (Windows يقرر)", "not set (Windows decides)");
        GpuNote.Text = L.T("الآن: ", "Now: ") + now +
                       (adapters.Count > usable.Count ? L.T(" · بعض الكروت لا يتيح Windows اختيارها لكل لعبة", " · Windows can't pick some cards per game") : "");
        GpuUndo.Visibility = st.State is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void GpuApply_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        var g = _current.Game;
        try
        {
            var msg = _svc.SetGpu(g, _gpuPick);
            SetStatus($"{g.Name}: {msg}");
            Info("✔ " + msg + (GameProcess.IsRunning(g) ? L.T("\n\nاللعبة تعمل الآن: أعد تشغيلها ليسري التغيير.", "\n\nThe game is running now: restart it for the change to apply.") : ""), g.Name);
        }
        catch (Exception ex) { Info("✕ " + ex.Message, g.Name); }
        ShowDetails(_current);
    }

    private void GpuUndo_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        var g = _current.Game;
        try { var msg = _svc.UndoGpu(g); SetStatus($"{g.Name}: {msg}"); }
        catch (Exception ex) { Info("✕ " + ex.Message, g.Name); }
        ShowDetails(_current);
    }

    // ===================== save games =====================

    private SaveLocation? _saveLoc;

    private void ShowSaves(GameRecord g)
    {
        if (!g.Installed) { SavesBox.Visibility = Visibility.Collapsed; return; }
        SavesBox.Visibility = Visibility.Visible;
        _loading = true;
        SavesAuto.IsChecked = _svc.Profile.AutoSaveBackup;
        _loading = false;

        try { _saveLoc = _svc.LocateSaves(g); }
        catch (Exception ex) { ErrorLog.Write(ex, "Locate saves"); _saveLoc = null; }
        var loc = _saveLoc;
        SavesSub.Text = loc is null || (!loc.Found && loc.Roots.Count == 0)
            ? L.T("لا يُعرف مكان ملفات الحفظ لهذه اللعبة (أو تحفظ في السحابة فقط).", "Where this game keeps its saves is not known (or it saves to the cloud only).")
            : !loc.Found
                ? L.T("تم العثور على مجلد الحفظ لكنه فارغ أو لا يمكن قراءته: ", "The save folder was found but it is empty or can't be read: ") + loc.Roots.FirstOrDefault()
                : L.T($"{loc.Files.Count} ملف ({AppService.SizeText(loc.Bytes)}) في: ", $"{loc.Files.Count} file(s) ({AppService.SizeText(loc.Bytes)}) in: ") +
                  string.Join(L.Sep, loc.Roots.Take(2).Concat(loc.RegistryKeys.Select(k => @"HKCU\" + k)));
        SavesBackupBtn.IsEnabled = loc?.Found == true;
        SavesOpenBtn.Visibility = loc?.Roots.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var copies = _svc.Saves.List(g.Id);
        SavesList.ItemsSource = copies.Select(b => new SaveRow(b)).ToList();
        SavesList.Visibility = copies.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SavesActions.Visibility = SavesList.Visibility;
        SavesOpenCopies.Visibility = SavesList.Visibility;
        SavesEmpty.Visibility = copies.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        SavesRestoreBtn.IsEnabled = SavesDeleteBtn.IsEnabled = false;
    }

    private void SavesList_Changed(object sender, SelectionChangedEventArgs e) =>
        SavesRestoreBtn.IsEnabled = SavesDeleteBtn.IsEnabled = SavesList.SelectedItem is SaveRow;

    private void SavesBackup_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        var g = _current.Game;
        try
        {
            var b = _svc.BackupSaves(g);
            var msg = b is null ? L.T("لا توجد ملفات حفظ لنسخها", "There are no save files to copy")
                                : L.T($"✔ تم نسخ الحفظ ({b.Files.Count} ملف، {AppService.SizeText(b.TotalBytes)})", $"✔ Saves backed up ({b.Files.Count} file(s), {AppService.SizeText(b.TotalBytes)})");
            SetStatus($"{g.Name}: {msg}");
            if (GameProcess.IsRunning(g))
                Info(msg + L.T("\n\nملاحظة: اللعبة تعمل الآن، والأفضل نسخ الحفظ بعد إغلاقها.", "\n\nNote: the game is running; copies are safest after you close it."), g.Name);
        }
        catch (Exception ex) { Info("✕ " + ex.Message, g.Name); }
        ShowDetails(_current);
    }

    private void SavesRestore_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null || SavesList.SelectedItem is not SaveRow row) return;
        var g = _current.Game;
        if (!Confirm(L.T($"سيرجع حفظ {g.Name} إلى نسخة {row.Title}.\nيُنسخ حفظك الحالي أولاً، فتقدر ترجع له من نفس القائمة.\n\nهل تريد المتابعة؟",
                         $"{g.Name}'s saves will go back to the {row.Title} copy.\nYour current saves are copied first, so you can come back to them from the same list.\n\nContinue?"))) return;
        try
        {
            _svc.RestoreSaves(g, row.Info.Id);
            Info(L.T("✔ رجع الحفظ", "✔ Saves restored"), g.Name);
            SetStatus(L.T($"{g.Name}: رجع الحفظ إلى {row.Title}", $"{g.Name}: saves restored to {row.Title}"));
        }
        catch (Exception ex) { Info("✕ " + ex.Message, g.Name); }
        ShowDetails(_current);
    }

    private void SavesDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null || SavesList.SelectedItem is not SaveRow row) return;
        if (!Confirm(L.T($"ستُحذف نسخة الحفظ {row.Title} نهائياً. هل تريد المتابعة؟", $"The {row.Title} save copy will be deleted for good. Continue?"))) return;
        try { _svc.Saves.Delete(_current.Game.Id, row.Info.Id); }
        catch (Exception ex) { Info("✕ " + ex.Message, _current.Game.Name); }
        ShowDetails(_current);
    }

    private void SavesOpen_Click(object sender, RoutedEventArgs e)
    {
        if (_saveLoc?.Roots.FirstOrDefault(Directory.Exists) is { } dir) OpenFolder(dir);
    }

    private void SavesOpenCopies_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        var dir = _svc.Saves.GameDir(_current.Game.Id);
        if (Directory.Exists(dir)) OpenFolder(dir);
    }

    private void SavesAuto_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _svc.Profile.AutoSaveBackup = SavesAuto.IsChecked == true;
        _svc.SaveProfile();
        OptAutoSaves.IsChecked = _svc.Profile.AutoSaveBackup;
        SetStatus(_svc.Profile.AutoSaveBackup ? L.T("النسخ التلقائي للحفظ مفعّل", "Automatic save backups are on") : L.T("النسخ التلقائي للحفظ متوقف", "Automatic save backups are off"));
    }

    private static void OpenFolder(string dir)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true }); } catch { }
    }

    // ===================== history =====================

    private void ShowHistory(GameRecord g)
    {
        var list = _svc.History.List(g.Id);
        HistList.ItemsSource = list.Select(h => new HistRow(h)).ToList();
        HistList.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        HistEmpty.Visibility = list.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        HistRestore.IsEnabled = false;
        HistRestore.Visibility = list.Any(h => h.BackupId is not null) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HistList_Changed(object sender, SelectionChangedEventArgs e)
    {
        var id = (HistList.SelectedItem as HistRow)?.Event.BackupId;
        HistRestore.IsEnabled = id is not null && _current is not null && _svc.Backups.List(_current.Game.Id).Any(b => b.Id == id);
    }

    private void HistRestore_Click(object sender, RoutedEventArgs e)
    {
        if (HistList.SelectedItem is HistRow { Event.BackupId: { } id } row)
            DoRestore(id, L.T($"ما قبل \"{row.Event.Title}\" ({row.Event.At:yyyy-MM-dd HH:mm})", $"before \"{row.Event.Title}\" ({row.Event.At:yyyy-MM-dd HH:mm})"));
    }

    // ===================== AI mapping =====================

    private List<AiRow> _aiRows = [];

    private void ShowAi(GameRecord g)
    {
        bool writable = g.Installed && !g.Excluded && g.ConfigFiles.Any(f => File.Exists(f) && Path.GetExtension(f).ToLowerInvariant() is not (".json" or ".xml"));
        if (!writable) { AiBox.Visibility = Visibility.Collapsed; return; }
        AiBox.Visibility = Visibility.Visible;

        int unknown = AiMapper.UnknownLines(g).Count;
        bool hasKey = _svc.Ai.HasKey;
        var map = _svc.Ai.Get(g.Id);
        AiSub.Text = L.T($"في ملفات هذه اللعبة {unknown} إعداد لا يعرفه البرنامج. يقرأ الذكاء الاصطناعي (Claude) أسماءها ويقترح أيّها ضبابية الحركة أو V-Sync وغيرها. لا يُرسل شيء إلا عند ضغطك الزر، ولا يُطبّق أي ربط إلا بعد موافقتك. لا تُرسل المسارات أو الأسماء أو المعرّفات.",
                         $"This game's files have {unknown} setting(s) the app doesn't know. The AI (Claude) reads their names and suggests which ones are motion blur, V-Sync and so on. Nothing is sent until you press the button, and no link is used until you approve it. Paths, names and ids are never sent.");
        AiKeyPanel.Visibility = hasKey ? Visibility.Collapsed : Visibility.Visible;
        AiForgetKeyBtn.Visibility = hasKey ? Visibility.Visible : Visibility.Collapsed;
        AiMapBtn.IsEnabled = hasKey && unknown > 0;
        AiPreviewBtn.IsEnabled = unknown > 0;

        _aiRows = map?.Items.Select((it, i) => new AiRow(it, i)).ToList() ?? [];
        AiItems.ItemsSource = _aiRows;
        AiItems.Visibility = _aiRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AiActions.Visibility = map is not null ? Visibility.Visible : Visibility.Collapsed;
        if (map is { Items.Count: 0 })
            AiSub.Text += L.T("\n\nآخر طلب: لم يجد الذكاء الاصطناعي إعدادات مؤكدة يمكن ربطها.", "\n\nLast request: the AI found no settings it could link with confidence.");
    }

    private void AiSaveKey_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _svc.Ai.SaveKey(AiKeyBox.Password);
            AiKeyBox.Clear();
            SetStatus(L.T("تم حفظ المفتاح مشفّراً لهذا المستخدم في Windows", "Key saved, encrypted for this Windows user"));
        }
        catch (Exception ex) { Info("✕ " + ex.Message, L.T("مفتاح API", "API key")); }
        if (_current is not null) ShowDetails(_current);
    }

    private void AiForgetKey_Click(object sender, RoutedEventArgs e)
    {
        if (!Confirm(L.T("سيُحذف مفتاح API المحفوظ. هل تريد المتابعة؟", "The saved API key will be removed. Continue?"))) return;
        _svc.Ai.ForgetKey();
        if (_current is not null) ShowDetails(_current);
    }

    private void AiPreview_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        var g = _current.Game;
        var text = AiMapper.Preview(g, AiMapper.UnknownLines(g));
        var box = new TextBox
        {
            Text = text, IsReadOnly = true, FontFamily = new System.Windows.Media.FontFamily("Consolas"), FontSize = 12,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            FlowDirection = FlowDirection.LeftToRight, AcceptsReturn = true, VerticalContentAlignment = VerticalAlignment.Top,
        };
        new Window
        {
            Title = L.T("ما سيُرسل إلى Claude", "What will be sent to Claude"), Owner = this, Width = 760, Height = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = (System.Windows.Media.Brush)FindResource("Bg"),
            Content = new Border { Padding = new Thickness(12), Child = box },
        }.ShowDialog();
    }

    private async void AiMap_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        var row = _current;
        var g = row.Game;
        int n = AiMapper.UnknownLines(g).Count;
        if (!Confirm(L.T($"سيُرسل {n} سطر إعدادات من {g.Name} (الأسماء والقيم فقط) إلى خدمة Anthropic لاقتراح الربط، ويُحتسب الطلب على حساب مفتاحك.\n\nهل تريد المتابعة؟",
                         $"{n} settings line(s) from {g.Name} (names and values only) will be sent to Anthropic's API to suggest links, billed to your key's account.\n\nContinue?"))) return;
        AiMapBtn.IsEnabled = false;
        SetStatus(L.T($"{g.Name}: يقرأ الذكاء الاصطناعي الإعدادات...", $"{g.Name}: the AI is reading the settings..."));
        try
        {
            var m = await _svc.MapWithAiAsync(g);
            SetStatus(L.T($"{g.Name}: اقترح الذكاء الاصطناعي {m.Items.Count} ربط. راجعها ووافق على ما يناسبك.", $"{g.Name}: the AI proposed {m.Items.Count} link(s). Review and approve the ones you want."));
        }
        catch (Exception ex) { Info("✕ " + ex.Message, g.Name); SetStatus(""); }
        if (_current == row) ShowDetails(row);
    }

    private void AiApprove_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        var g = _current.Game;
        var yes = _aiRows.Where(r => r.Approved).Select(r => r.Index).ToList();
        var no = _aiRows.Where(r => !r.Approved).Select(r => r.Index).ToList();
        try
        {
            if (yes.Count > 0) _svc.ApproveAi(g, true, yes);
            if (no.Count > 0) _svc.Ai.SetApproved(g.Id, false, no);
            SetStatus(L.T($"{g.Name}: {yes.Count} ربط مفعّل. ستظهر تعديلاتها في \"التعديلات المقترحة\".", $"{g.Name}: {yes.Count} link(s) on. Their changes show up under \"Suggested changes\"."));
        }
        catch (Exception ex) { Info("✕ " + ex.Message, g.Name); }
        ShowDetails(_current);
    }

    private void AiForget_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        if (!Confirm(L.T("سيُحذف الربط المقترح لهذه اللعبة. لا يغيّر هذا أي إعداد طُبّق سابقاً. هل تريد المتابعة؟", "The proposed links for this game will be deleted. Settings already applied stay as they are. Continue?"))) return;
        _svc.Ai.Forget(_current.Game.Id);
        ShowDetails(_current);
    }
}

public sealed class SaveRow(SaveBackupInfo info)
{
    public SaveBackupInfo Info { get; } = info;
    public string Title => Info.Created.ToString("yyyy-MM-dd HH:mm");
    public string Detail => $"{Info.Reason} · {L.T($"{Info.Files.Count} ملف", $"{Info.Files.Count} file(s)")}, {AppService.SizeText(Info.TotalBytes)}" +
                            (Info.Auto ? "" : L.T(" · لا تُحذف تلقائياً", " · never removed automatically"));
}

public sealed class HistRow(HistoryEvent e)
{
    public HistoryEvent Event { get; } = e;
    public string Head => $"{Event.At:yyyy-MM-dd HH:mm} · {HistoryStore.ActorText(Event.Actor)} · {HistoryStore.KindText(Event.Kind)}";
    public string Title => Event.Title;
    public string Details => string.Join("\n", Event.Details.Take(8)) + (Event.Details.Count > 8 ? $"\n… +{Event.Details.Count - 8}" : "");
    public Visibility DetailsVisibility => Event.Details.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
}

public sealed class AiRow(AiMappingItem item, int index) : INotifyPropertyChanged
{
    public int Index { get; } = index;
    public bool Approved { get => item.Approved; set { item.Approved = value; PropertyChanged?.Invoke(this, new(nameof(Approved))); } }
    public string Title => $"{GameTuner.Core.Reporting.HtmlReport.FeatureAr[item.Feature]} ← {item.Key}" +
                           (item.Confidence == "high" ? "" : L.T($" (ثقة {(item.Confidence == "low" ? "منخفضة" : "متوسطة")})", $" ({item.Confidence} confidence)"));
    public string Detail => $"{Path.GetFileName(item.File)} [{item.Section}] {item.Key} = {item.Current}   on: {item.OnValue} / off: {item.OffValue}" +
                            (string.IsNullOrWhiteSpace(item.Note) ? "" : $"\n{item.Note}");
    public event PropertyChangedEventHandler? PropertyChanged;
}
