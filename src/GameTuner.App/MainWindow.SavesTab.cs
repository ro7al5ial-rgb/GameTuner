using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using GameTuner.Core;
using GameTuner.Core.Safety;
using GameTuner.Core.Scanning;

namespace GameTuner.App;

/// <summary>The "Save backups" tab: every game with saves, backup all / checked, restore, options, custom games.</summary>
public partial class MainWindow
{
    private List<SvRow> _svRows = [];
    private bool _svLoaded, _svBusy;
    private int _svSort;
    private readonly PlayWatcher _playWatcher = new();

    // ===================== loading =====================

    private async Task OpenSavesTabAsync()
    {
        if (!_svLoaded) await SvSearchAllAsync();
    }

    private async Task SvSearchAllAsync()
    {
        if (_svBusy) return;
        _svBusy = true;
        SvSetBusy(true, L.T("يبحث عن ملفات الحفظ لكل الألعاب...", "Looking for the save files of every game..."));
        try
        {
            var selected = (SvList.SelectedItem as SvRow)?.Entry.Id;
            var list = await Task.Run(() => _svc.FindAllSaves((i, n) => Dispatcher.BeginInvoke(() => SvProgress.Value = n == 0 ? 0 : (double)i / n)));
            _svRows = list.Where(x => x.Location.Found || x.Custom).Select(x => new SvRow(x, _svc)).ToList();
            _svLoaded = true;
            SvRender(selected);
        }
        catch (Exception ex) { Info("✕ " + ex.Message, L.T("نسخ الحفظ", "Save backups")); }
        finally { _svBusy = false; SvSetBusy(false); }
    }

    private void SvSetBusy(bool busy, string text = "")
    {
        SvProgressPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SvProgressText.Text = text;
        if (busy) SvProgress.Value = 0;
        SvBackupAllBtn.IsEnabled = SvBackupSelBtn.IsEnabled = SvRefreshBtn.IsEnabled = !busy;
    }

    private void SvRender(string? selectId = null)
    {
        var q = SvSearch.Text.Trim();
        var rows = _svRows.Where(r => (SvShowIgnored.IsChecked == true || !r.Ignored) &&
                                      (q.Length == 0 || r.Name.Contains(q, StringComparison.OrdinalIgnoreCase)));
        rows = _svSort switch
        {
            1 => rows.OrderByDescending(r => r.Entry.Location.Bytes),
            2 => rows.OrderByDescending(r => r.LastCopy ?? DateTime.MinValue),
            _ => rows.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase),
        };
        var shown = rows.ToList();
        SvList.ItemsSource = shown;
        if (selectId is not null && shown.FirstOrDefault(r => r.Entry.Id == selectId) is { } sel) SvList.SelectedItem = sel;

        long total = _svRows.Where(r => !r.Ignored).Sum(r => r.Entry.Location.Bytes);
        int withCopies = _svRows.Count(r => r.LastCopy is not null);
        SvSummary.Text = L.T($"{_svRows.Count} لعبة فيها حفظ · {AppService.SizeText(total)} · {withCopies} منسوخة",
                             $"{_svRows.Count} games with saves · {AppService.SizeText(total)} · {withCopies} backed up");
    }

    private void SvSearch_Changed(object sender, TextChangedEventArgs e) { if (_svLoaded) SvRender((SvList.SelectedItem as SvRow)?.Entry.Id); }
    private void SvFilter_Click(object sender, RoutedEventArgs e) => SvRender((SvList.SelectedItem as SvRow)?.Entry.Id);
    private void SvSort_Checked(object sender, RoutedEventArgs e)
    {
        _svSort = int.Parse((string)((FrameworkElement)sender).Tag, CultureInfo.InvariantCulture);
        if (_svLoaded) SvRender((SvList.SelectedItem as SvRow)?.Entry.Id);
    }

    private async void SvRefresh_Click(object sender, RoutedEventArgs e) => await SvSearchAllAsync();

    private void SvCheckAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in (SvList.ItemsSource as IEnumerable<SvRow>) ?? []) r.Checked = SvCheckAll.IsChecked == true;
    }

    // ===================== backing up =====================

    private async void SvBackupAll_Click(object sender, RoutedEventArgs e) =>
        await SvBackupManyAsync(_svRows.Where(r => !r.Ignored).ToList(), L.T("نسخ الكل", "Back up all"));

    private async void SvBackupSel_Click(object sender, RoutedEventArgs e)
    {
        var rows = _svRows.Where(r => r.Checked).ToList();
        if (rows.Count == 0) { Info(L.T("حدّد الألعاب اللي تبي تنسخها من القائمة.", "Check the games you want to back up in the list."), L.T("نسخ الحفظ", "Save backups")); return; }
        await SvBackupManyAsync(rows, L.T("نسخ المحدد", "Back up checked"));
    }

    private async Task SvBackupManyAsync(List<SvRow> rows, string reason)
    {
        if (_svBusy || rows.Count == 0) return;
        _svBusy = true;
        SvSetBusy(true, L.T("ينسخ...", "Copying..."));
        try
        {
            var res = await Task.Run(() => _svc.BackupAllSaves(rows.Select(r => r.Entry), reason,
                (i, n, name) => Dispatcher.BeginInvoke(() => { SvProgress.Value = n == 0 ? 1 : (double)i / n; SvProgressText.Text = name; })));
            int made = res.Count(r => r.Copy is not null), same = res.Count(r => r.Copy is null && r.Error is null), failed = res.Count(r => r.Error is not null);
            var msg = L.T($"✔ نُسخت {made} لعبة", $"✔ Backed up {made} game(s)") +
                      (same > 0 ? L.T($"، و{same} ما تغيّر حفظها من آخر نسخة", $", {same} unchanged since the last copy") : "") +
                      (failed > 0 ? L.T($"، وتعذّر نسخ {failed}:\n", $", {failed} failed:\n") + string.Join("\n", res.Where(r => r.Error is not null).Select(r => $"• {r.Game.Name}: {r.Error}")) : "");
            foreach (var r in rows) r.Refresh(_svc);
            SetStatus(msg.Split('\n')[0]);
            Info(msg, L.T("نسخ الحفظ", "Save backups"));
        }
        catch (Exception ex) { Info("✕ " + ex.Message, L.T("نسخ الحفظ", "Save backups")); }
        finally
        {
            _svBusy = false;
            SvSetBusy(false);
            SvRender((SvList.SelectedItem as SvRow)?.Entry.Id);
            SvShowDetails();
        }
    }

    private void SvBackupOne_Click(object sender, RoutedEventArgs e)
    {
        if (SvList.SelectedItem is not SvRow r) return;
        try
        {
            var b = _svc.BackupSavesAt(r.Entry.Game, SvFresh(r), L.T("نسخة يدوية", "Made by hand"), auto: false);
            SetStatus(b is null ? L.T($"{r.Name}: لا توجد ملفات حفظ", $"{r.Name}: no save files")
                                : L.T($"✔ {r.Name}: نُسخ الحفظ ({b.Files.Count} ملف، {AppService.SizeText(b.TotalBytes)})", $"✔ {r.Name}: saves backed up ({b.Files.Count} file(s), {AppService.SizeText(b.TotalBytes)})"));
        }
        catch (Exception ex) { Info("✕ " + ex.Message, r.Name); }
        r.Refresh(_svc);
        SvShowDetails();
    }

    /// <summary>The game's save files as they are right now.</summary>
    private SaveLocation SvFresh(SvRow r)
    {
        try
        {
            var loc = r.Entry.Custom && _svc.SaveSettings.Custom.FirstOrDefault(c => c.Id == r.Entry.Id) is { } c
                ? SaveBackups.LocateCustom(c, _svc.SaveSettings)
                : SaveBackups.Locate(r.Entry.Game, _svc.Manifest, _svc.SaveSettings);
            if (loc.Found || loc.Roots.Count > 0) r.Entry.Location = loc;
        }
        catch (Exception ex) { ErrorLog.Write(ex, "Locate saves"); }
        return r.Entry.Location;
    }

    // ===================== the selected game =====================

    private void SvList_Changed(object sender, SelectionChangedEventArgs e) { SvOptions.Visibility = Visibility.Collapsed; SvShowDetails(); }

    private void SvShowDetails()
    {
        if (SvList.SelectedItem is not SvRow r)
        {
            SvDetails.Visibility = Visibility.Collapsed;
            SvNoGame.Visibility = SvOptions.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            return;
        }
        SvNoGame.Visibility = Visibility.Collapsed;
        SvDetails.Visibility = SvOptions.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        var loc = r.Entry.Location;
        SvName.Text = r.Name;
        SvWhere.Text = (loc.Found ? L.T($"{loc.Files.Count} ملف، {AppService.SizeText(loc.Bytes)}\n", $"{loc.Files.Count} file(s), {AppService.SizeText(loc.Bytes)}\n")
                                  : L.T("لم يتم العثور على ملفات حفظ الآن\n", "No save files found right now\n")) +
                       string.Join("\n", loc.Roots.Take(6).Concat(loc.RegistryKeys.Select(k => @"HKCU\" + k)));
        SvBackupOneBtn.IsEnabled = loc.Found;
        SvOpenSaveBtn.Visibility = loc.Roots.Any(Directory.Exists) ? Visibility.Visible : Visibility.Collapsed;
        SvIgnoreBtn.Content = r.Ignored ? L.T("إلغاء التجاهل", "Stop ignoring") : L.T("تجاهل هذه اللعبة", "Ignore this game");
        SvIgnoreBtn.ToolTip = L.T("اللعبة المتجاهلة ما تُنسخ في \"انسخ الكل\" ولا تلقائياً", "An ignored game is left out of \"Back up all\" and automatic copies");
        SvRemoveCustomBtn.Visibility = r.Entry.Custom ? Visibility.Visible : Visibility.Collapsed;

        var copies = _svc.Saves.List(r.Entry.Id);
        SvCopies.ItemsSource = copies.Select(b => new SaveRow(b)).ToList();
        SvCopies.Visibility = copies.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SvCopyActions.Visibility = SvCopies.Visibility;
        SvOpenCopiesBtn.Visibility = SvCopies.Visibility;
        SvNoCopies.Visibility = copies.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        SvRestoreBtn.IsEnabled = SvRestoreToBtn.IsEnabled = SvDeleteCopyBtn.IsEnabled = false;
    }

    private void SvCopies_Changed(object sender, SelectionChangedEventArgs e) =>
        SvRestoreBtn.IsEnabled = SvRestoreToBtn.IsEnabled = SvDeleteCopyBtn.IsEnabled = SvCopies.SelectedItem is SaveRow;

    private void SvRestore_Click(object sender, RoutedEventArgs e)
    {
        if (SvList.SelectedItem is not SvRow r || SvCopies.SelectedItem is not SaveRow c) return;
        var redirects = _svc.SaveSettings.Redirects.Count > 0
            ? L.T("\nسيتم تطبيق إعادة التوجيه اللي في الخيارات.", "\nThe redirects from the options will be applied.") : "";
        if (!Confirm(L.T($"سيرجع حفظ {r.Name} إلى نسخة {c.Title}.\nيُنسخ حفظك الحالي أولاً، فتقدر ترجع له من نفس القائمة.{redirects}\n\nهل تريد المتابعة؟",
                         $"{r.Name}'s saves will go back to the {c.Title} copy.\nYour current saves are copied first, so you can come back to them from the same list.{redirects}\n\nContinue?"))) return;
        try
        {
            _svc.RestoreSavesAt(r.Entry.Game, SvFresh(r), c.Info.Id);
            Info(L.T("✔ رجع الحفظ", "✔ Saves restored"), r.Name);
        }
        catch (Exception ex) { Info("✕ " + ex.Message, r.Name); }
        r.Refresh(_svc);
        SvShowDetails();
    }

    private void SvRestoreTo_Click(object sender, RoutedEventArgs e)
    {
        if (SvList.SelectedItem is not SvRow r || SvCopies.SelectedItem is not SaveRow c) return;
        var dir = PickFolder(L.T("اختر المجلد اللي تبي تستخرج النسخة فيه", "Pick the folder to extract the copy into"));
        if (dir is null) return;
        try
        {
            _svc.RestoreSavesAt(r.Entry.Game, r.Entry.Location, c.Info.Id, intoFolder: dir);
            Info(L.T($"✔ استُخرجت النسخة إلى:\n{dir}", $"✔ The copy was extracted to:\n{dir}"), r.Name);
            OpenFolder(dir);
        }
        catch (Exception ex) { Info("✕ " + ex.Message, r.Name); }
    }

    private void SvDeleteCopy_Click(object sender, RoutedEventArgs e)
    {
        if (SvList.SelectedItem is not SvRow r || SvCopies.SelectedItem is not SaveRow c) return;
        if (!Confirm(L.T($"ستُحذف نسخة الحفظ {c.Title} نهائياً. هل تريد المتابعة؟", $"The {c.Title} save copy will be deleted for good. Continue?"))) return;
        try { _svc.Saves.Delete(r.Entry.Id, c.Info.Id); } catch (Exception ex) { Info("✕ " + ex.Message, r.Name); }
        r.Refresh(_svc);
        SvShowDetails();
    }

    private void SvPreview_Click(object sender, RoutedEventArgs e)
    {
        if (SvList.SelectedItem is not SvRow r) return;
        var loc = SvFresh(r);
        var lines = loc.Files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                       .Select(f => { long n; try { n = new FileInfo(f).Length; } catch { n = 0; } return $"{AppService.SizeText(n),10}  {f}"; })
                       .Concat(loc.RegistryKeys.Select(k => $"{"registry",10}  HKCU\\{k}"));
        var text = L.T($"{loc.Files.Count} ملف، {AppService.SizeText(loc.Bytes)}", $"{loc.Files.Count} file(s), {AppService.SizeText(loc.Bytes)}") + "\n\n" + string.Join("\n", lines);
        ShowText(L.T($"ملفات حفظ {r.Name}", $"{r.Name} save files"), text);
    }

    private void SvOpenSave_Click(object sender, RoutedEventArgs e)
    {
        if (SvList.SelectedItem is SvRow r && r.Entry.Location.Roots.FirstOrDefault(Directory.Exists) is { } d) OpenFolder(d);
    }

    private void SvOpenCopies_Click(object sender, RoutedEventArgs e)
    {
        if (SvList.SelectedItem is SvRow r && _svc.Saves.GameDir(r.Entry.Id) is var d && Directory.Exists(d)) OpenFolder(d);
    }

    private void SvIgnore_Click(object sender, RoutedEventArgs e)
    {
        if (SvList.SelectedItem is not SvRow r) return;
        var list = _svc.SaveSettings.Ignored;
        if (!list.Remove(r.Entry.Id)) list.Add(r.Entry.Id);
        _svc.SaveSaveSettings();
        r.Refresh(_svc);
        SvRender(r.Entry.Id);
        SvShowDetails();
    }

    private async void SvRemoveCustom_Click(object sender, RoutedEventArgs e)
    {
        if (SvList.SelectedItem is not SvRow r || !r.Entry.Custom) return;
        if (!Confirm(L.T($"ستُحذف {r.Name} من الألعاب المخصصة. نسخها السابقة تبقى في مجلد النسخ. هل تريد المتابعة؟", $"{r.Name} will be removed from the custom games. Its earlier copies stay in the copies folder. Continue?"))) return;
        _svc.SaveSettings.Custom.RemoveAll(c => c.Id == r.Entry.Id);
        _svc.SaveSaveSettings();
        await SvSearchAllAsync();
    }

    // ===================== options =====================

    private void SvOptions_Click(object sender, RoutedEventArgs e)
    {
        bool show = SvOptions.Visibility != Visibility.Visible;
        SvOptions.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) SvLoadOptions();
        SvShowDetails();
    }

    private void SvLoadOptions()
    {
        var s = _svc.SaveSettings;
        SvRootText.Text = (s.Root ?? _svc.DefaultSaveRoot) + L.T($"   ({AppService.SizeText(_svc.Saves.DiskBytes())} مستخدمة)", $"   ({AppService.SizeText(_svc.Saves.DiskBytes())} used)");
        SvKeep.Text = s.Keep.ToString(CultureInfo.InvariantCulture);
        SvZip.IsChecked = s.Zip;
        SvAfterPlay.IsChecked = s.AfterPlay;
        SvBeforeChange.IsChecked = _svc.Profile.AutoSaveBackup;
        CheckTag(SvSchedulePanel, s.ScheduleHours switch { 6 => 1, 12 => 2, 24 => 3, _ => 0 });
        SvSkip.Text = string.Join(", ", s.SkipPatterns);
        SvRedirects.Text = string.Join("\n", s.Redirects.Select(r => $"{r.From} => {r.To}"));
    }

    private async void SvSaveOptions_Click(object sender, RoutedEventArgs e)
    {
        var s = _svc.SaveSettings;
        if (!int.TryParse(SvKeep.Text.Trim(), out var keep) || keep < 1 || keep > 200)
        { Info(L.T("عدد النسخ: أدخل رقماً من 1 إلى 200.", "Copies kept: enter a number from 1 to 200."), L.T("خيارات النسخ", "Backup options")); return; }
        var redirects = new List<SaveRedirect>();
        foreach (var line in SvRedirects.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split("=>", 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
            { Info(L.T($"سطر إعادة التوجيه غير صحيح:\n{line}\n\nاكتبه هكذا: القديم => الجديد", $"This redirect line is not valid:\n{line}\n\nWrite it as: old => new"), L.T("خيارات النسخ", "Backup options")); return; }
            redirects.Add(new SaveRedirect { From = parts[0], To = parts[1] });
        }
        var oldSkip = string.Join(",", s.SkipPatterns);
        s.Keep = keep;
        s.Zip = SvZip.IsChecked == true;
        s.AfterPlay = SvAfterPlay.IsChecked == true;
        s.ScheduleHours = CheckedTag(SvSchedulePanel, 0) switch { 1 => 6, 2 => 12, 3 => 24, _ => 0 };
        s.SkipPatterns = SvSkip.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        s.Redirects = redirects;
        _svc.SaveSaveSettings();
        _svc.Profile.AutoSaveBackup = SvBeforeChange.IsChecked == true;
        _svc.SaveProfile();
        OptAutoSaves.IsChecked = _svc.Profile.AutoSaveBackup;
        SetStatus(L.T("تم حفظ خيارات النسخ", "Backup options saved"));
        if (oldSkip != string.Join(",", s.SkipPatterns)) await SvSearchAllAsync(); // the file list changes
    }

    private void SvChangeRoot_Click(object sender, RoutedEventArgs e)
    {
        var dir = PickFolder(L.T("اختر المجلد اللي تنحفظ فيه نسخ الحفظ", "Pick the folder where save copies are kept"));
        if (dir is not null) SvSetRoot(dir);
    }

    private void SvDefaultRoot_Click(object sender, RoutedEventArgs e) => SvSetRoot(null);

    private void SvSetRoot(string? dir)
    {
        var from = _svc.SaveSettings.Root ?? _svc.DefaultSaveRoot;
        var to = dir ?? _svc.DefaultSaveRoot;
        if (Path.GetFullPath(from).TrimEnd('\\').Equals(Path.GetFullPath(to).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
        bool move = Directory.Exists(from) && Directory.EnumerateFiles(from, "manifest.json", SearchOption.AllDirectories).Any() &&
                    Ask(L.T($"تبي تنقل النسخ الموجودة إلى المجلد الجديد؟\n\n{to}\n\nتُنسخ وتُفحص أولاً، وبعدها تنحذف من المكان القديم. (لا = تبقى النسخ القديمة مكانها)",
                            $"Move the existing copies to the new folder?\n\n{to}\n\nThey are copied and checked first, then removed from the old place. (No = the old copies stay where they are)"),
                        L.T("نقل النسخ", "Move copies"), MessageBoxImage.Question);
        try
        {
            int n = _svc.SetSaveRoot(dir, move);
            SetStatus(move ? L.T($"تم نقل {n} نسخة إلى المجلد الجديد", $"Moved {n} copies to the new folder") : L.T("تم تغيير مجلد النسخ", "The copies folder was changed"));
        }
        catch (Exception ex) { Info("✕ " + ex.Message, L.T("نقل النسخ", "Move copies")); }
        SvLoadOptions();
        foreach (var r in _svRows) r.Refresh(_svc);
        SvRender((SvList.SelectedItem as SvRow)?.Entry.Id);
    }

    private void SvOpenRoot_Click(object sender, RoutedEventArgs e)
    {
        var d = _svc.SaveSettings.Root ?? _svc.DefaultSaveRoot;
        Directory.CreateDirectory(d);
        OpenFolder(d);
    }

    private void SvPickCustom_Click(object sender, RoutedEventArgs e)
    {
        if (PickFolder(L.T("اختر مجلد حفظ اللعبة", "Pick the game's save folder")) is { } d) SvCustomPath.Text = d;
    }

    private async void SvAddCustom_Click(object sender, RoutedEventArgs e)
    {
        var name = SvCustomName.Text.Trim();
        var path = SvCustomPath.Text.Trim().Trim('"');
        if (name.Length == 0 || path.Length == 0) { Info(L.T("اكتب اسم اللعبة ومكان حفظها.", "Type the game's name and its save location."), L.T("لعبة مخصصة", "Custom game")); return; }
        var expanded = Environment.ExpandEnvironmentVariables(path);
        if (!Directory.Exists(expanded) && !File.Exists(expanded) && !expanded.Contains('*'))
        { Info(L.T($"المسار غير موجود:\n{expanded}", $"That path does not exist:\n{expanded}"), L.T("لعبة مخصصة", "Custom game")); return; }
        var list = _svc.SaveSettings.Custom;
        if (list.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } existing)
        { if (!existing.Paths.Contains(path, StringComparer.OrdinalIgnoreCase)) existing.Paths.Add(path); }
        else list.Add(new CustomSaveGame { Name = name, Paths = [path] });
        _svc.SaveSaveSettings();
        SvCustomName.Clear();
        SvCustomPath.Clear();
        await SvSearchAllAsync();
        if (_svRows.FirstOrDefault(r => r.Entry.Custom && r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } row)
        {
            SvSearch.Clear();
            SvRender(row.Entry.Id);
        }
    }

    // ===================== importing Ludusavi backups =====================

    private async void SvImport_Click(object sender, RoutedEventArgs e)
    {
        if (_svBusy) return;
        var dir = PickFolder(L.T("اختر مجلد نسخ Ludusavi (المجلد اللي فيه مجلد لكل لعبة)", "Pick the Ludusavi backup folder (the one with a folder per game)"));
        if (dir is null) return;
        _svBusy = true;
        SvSetBusy(true, L.T("يستورد نسخ Ludusavi...", "Importing Ludusavi backups..."));
        try
        {
            var r = await Task.Run(() => _svc.ImportLudusavi(dir,
                (i, n, name) => Dispatcher.BeginInvoke(() => { SvProgress.Value = n == 0 ? 1 : (double)i / n; SvProgressText.Text = name; })));
            var lines = new List<string>
            {
                L.T($"✔ {r.Games} لعبة، واستُوردت {r.Copies} نسخة", $"✔ {r.Games} game(s), {r.Copies} copies imported"),
            };
            if (r.AlreadyThere > 0) lines.Add(L.T($"{r.AlreadyThere} نسخة موجودة من قبل وتم تجاهلها", $"{r.AlreadyThere} copies were already here and were skipped"));
            if (r.AddedRedirect is { } red)
                lines.Add(L.T($"\nالنسخ من مستخدم ثاني، فتمت إضافة إعادة توجيه عند الاسترجاع:\n{red.From} => {red.To}\n(تقدر تعدّلها من خيارات النسخ)",
                              $"\nThe saves came from another user, so a restore redirect was added:\n{red.From} => {red.To}\n(you can change it in the backup options)"));
            if (r.RegistrySkipped > 0) lines.Add(L.T($"\n{r.RegistrySkipped} نسخة فيها حفظ بالريجستري، وهذا الجزء ما يُستورد (الملفات استوردت عادي)",
                                                     $"\n{r.RegistrySkipped} copies had registry saves; that part is not imported (the files were)"));
            if (r.Problems.Count > 0) lines.Add(L.T("\nمشاكل:\n", "\nProblems:\n") + string.Join("\n", r.Problems.Take(12).Select(p => "• " + p)));
            Info(string.Join("\n", lines), L.T("استيراد Ludusavi", "Ludusavi import"));
            SetStatus(lines[0]);
        }
        catch (Exception ex) { Info("✕ " + ex.Message, L.T("استيراد Ludusavi", "Ludusavi import")); }
        finally { _svBusy = false; SvSetBusy(false); }
        await SvSearchAllAsync();
    }

    // ===================== automatic copies (every minute) =====================

    private bool _saveTickBusy;

    private async Task SaveTimerTickAsync()
    {
        if (_saveTickBusy || _svc.Last is null) return;
        _saveTickBusy = true;
        try
        {
            var s = _svc.SaveSettings;
            if (s.AfterPlay)
            {
                var games = _svc.Last.Games.Where(g => g.Installed && !_svc.IsSaveIgnored(g.Id)).ToList();
                var stopped = await Task.Run(() => _playWatcher.Tick(games));
                foreach (var g in stopped)
                {
                    var copy = await Task.Run(() =>
                    {
                        try { return _svc.BackupSaves(g, L.T("تلقائياً بعد اللعب", "Automatically, after playing"), auto: true); }
                        catch (Exception ex) { ErrorLog.Write(ex, "After-play save copy " + g.Name); return null; }
                    });
                    if (copy is not null)
                    {
                        SetStatus(L.T($"✔ {g.Name}: نُسخ الحفظ بعد اللعب", $"✔ {g.Name}: saves backed up after playing"));
                        (Application.Current as App)?.Notify("GameTuner: " + g.Name, L.T("نُسخ الحفظ بعد ما قفلت اللعبة ✔", "Saves backed up after you closed the game ✔"));
                    }
                }
            }

            if (s.ScheduleHours > 0 && (s.LastScheduled is not { } last || DateTime.Now - last >= TimeSpan.FromHours(s.ScheduleHours)))
            {
                s.LastScheduled = DateTime.Now;
                _svc.SaveSaveSettings();
                var res = await Task.Run(() => _svc.BackupAllSaves(_svc.FindAllSaves(), L.T("النسخ المجدول", "Scheduled copy")));
                int made = res.Count(r => r.Copy is not null);
                if (made > 0)
                {
                    SetStatus(L.T($"✔ النسخ المجدول: نُسخت {made} لعبة", $"✔ Scheduled copy: {made} game(s) backed up"));
                    (Application.Current as App)?.Notify("GameTuner", L.T($"النسخ المجدول: نُسخ حفظ {made} لعبة ✔", $"Scheduled copy: saves of {made} game(s) backed up ✔"));
                }
                if (_svLoaded) { foreach (var r in _svRows) r.Refresh(_svc); SvRender((SvList.SelectedItem as SvRow)?.Entry.Id); }
            }
        }
        catch (Exception ex) { ErrorLog.Write(ex, "Save timer"); }
        finally { _saveTickBusy = false; }
    }

    // ===================== helpers =====================

    private static string? PickFolder(string title)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog { Description = title, UseDescriptionForTitle = true, ShowNewFolderButton = true };
        return dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dlg.SelectedPath : null;
    }

    private void ShowText(string title, string text)
    {
        var box = new TextBox
        {
            Text = text, IsReadOnly = true, FontFamily = new System.Windows.Media.FontFamily("Consolas"), FontSize = 12,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            FlowDirection = FlowDirection.LeftToRight, AcceptsReturn = true, VerticalContentAlignment = VerticalAlignment.Top,
        };
        new Window
        {
            Title = title, Owner = this, Width = 820, Height = 560, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (System.Windows.Media.Brush)FindResource("Bg"), Content = new Border { Padding = new Thickness(12), Child = box },
        }.ShowDialog();
    }
}

public sealed class SvRow : INotifyPropertyChanged
{
    public SvRow(SaveGameEntry entry, AppService svc) { Entry = entry; Refresh(svc); }

    public SaveGameEntry Entry { get; }
    public string Name => Entry.Name;
    public DateTime? LastCopy { get; private set; }
    public int Copies { get; private set; }
    public bool Ignored { get; private set; }

    private bool _checked;
    public bool Checked { get => _checked; set { _checked = value; Changed(nameof(Checked)); } }

    public string Detail
    {
        get
        {
            var kind = Entry.Custom ? L.T("مخصصة", "custom") : Entry.Scanned ? L.T("مثبّتة", "installed") : L.T("غير مثبّتة", "not installed");
            var size = Entry.Location.Found ? AppService.SizeText(Entry.Location.Bytes) : L.T("بدون ملفات", "no files");
            var last = LastCopy is { } d ? L.T($"آخر نسخة {d:yyyy-MM-dd HH:mm} ({Copies})", $"last copy {d:yyyy-MM-dd HH:mm} ({Copies})") : L.T("لم تُنسخ بعد", "not backed up yet");
            return $"{kind} · {size} · {last}" + (Ignored ? L.T(" · متجاهلة", " · ignored") : "");
        }
    }

    public void Refresh(AppService svc)
    {
        var copies = svc.Saves.List(Entry.Id);
        LastCopy = copies.FirstOrDefault()?.Created;
        Copies = copies.Count;
        Ignored = svc.IsSaveIgnored(Entry.Id);
        Changed(nameof(Detail));
    }

    private void Changed(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    public event PropertyChangedEventHandler? PropertyChanged;
}
