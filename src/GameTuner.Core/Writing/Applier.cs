using System.Diagnostics;
using GameTuner.Core.Games;
using GameTuner.Core.Safety;
using GameTuner.Core.Scanning;
using Microsoft.Win32;

namespace GameTuner.Core.Writing;

public sealed record ApplyResult(GameRecord Game, bool Success, string Message, string? BackupId, int Applied, List<string> Failed);

/// <summary>Applies a plan: check game is closed → backup → write → verify → roll back on any error.</summary>
public static class Applier
{
    public static ApplyResult Apply(GamePlan plan, BackupManager backups, bool lockEngineIni = false, GameStateStore? state = null, CrashGuard? guard = null)
    {
        var g = plan.Game;
        if (!plan.CanApply) return new(g, false, plan.BlockReason!, null, 0, []);

        // changes that broke this game's launch twice are never written again
        int blocked = 0;
        if (state is not null)
        {
            var st = state.Load(g.Id);
            blocked = plan.Changes.RemoveAll(c => st.IsBlocked(CrashGuard.KeyOf(c)));
        }
        if (plan.Changes.Count == 0)
            return new(g, true, blocked > 0 ? L.T("لم يتم تطبيق أي تعديل: تسبّب التعديل في تعطّل اللعبة مرتين وأصبح محظوراً", "Nothing applied: the change broke the game twice and is now blocked") : L.T("جميع الإعدادات مضبوطة، ولا توجد تغييرات", "Everything is already set; nothing to change"), null, 0, []);
        if (GameProcess.IsRunning(g)) return new(g, false, L.T("اللعبة قيد التشغيل، يُرجى إغلاقها أولاً", "The game is running; please close it first"), null, 0, []);

        var backup = backups.Create(g.Id, g.Name, plan.Files.Concat(g.ConfigFiles.Where(File.Exists)), plan.RegistryKeys, L.T("قبل تطبيق القواعد", "Before applying rules"));
        var failed = new List<string>();
        int applied = 0;
        try
        {
            foreach (var group in plan.Changes.Where(c => c.Target != ChangeTarget.Registry).GroupBy(c => c.File, StringComparer.OrdinalIgnoreCase))
            {
                var doc = IniDocument.Load(group.Key);
                var done = new List<SettingChange>();
                foreach (var c in group)
                {
                    bool ok = c.Target switch
                    {
                        ChangeTarget.IniPlain => doc.Set(c.Section, c.Key, c.NewValue, c.AddIfMissing),
                        ChangeTarget.IniStruct => doc.SetStructField(c.Section, c.Key, c.Inner!, c.NewValue),
                        ChangeTarget.IniTuple => doc.SetTupleField(c.Section, c.Key, c.Inner!, c.NewValue),
                        ChangeTarget.IniRemove => doc.Remove(c.Section, c.Key),
                        _ => false,
                    };
                    if (ok) done.Add(c); else failed.Add(Describe(c));
                }
                if (done.Count == 0) continue;
                doc.Save();

                var check = IniDocument.Load(group.Key);
                foreach (var c in done)
                {
                    var v = check.Get(c.Section, c.Key) ?? "";
                    bool good = c.Target switch
                    {
                        ChangeTarget.IniPlain => v == c.NewValue,
                        ChangeTarget.IniRemove => check.Get(c.Section, c.Key) is null,
                        ChangeTarget.IniStruct => v.Contains($"{c.Inner}={c.NewValue}") || v.Contains($"{c.Inner}=\"{c.NewValue}\""),
                        _ => v.Contains($"\"{c.Inner}\"") && v.Contains(c.NewValue),
                    };
                    if (!good) throw new IOException($"Verification failed: {Describe(c)}");
                    applied++;
                }
            }

            foreach (var c in plan.Changes.Where(c => c.Target == ChangeTarget.Registry))
            {
                using var k = Registry.CurrentUser.OpenSubKey(c.File, writable: true);
                if (k is null || k.GetValueKind(c.Key) != RegistryValueKind.DWord) { failed.Add(Describe(c)); continue; }
                k.SetValue(c.Key, int.Parse(c.NewValue), RegistryValueKind.DWord);
                if ((int)k.GetValue(c.Key)! != int.Parse(c.NewValue)) throw new IOException($"Verification failed: {Describe(c)}");
                applied++;
            }
        }
        catch (Exception ex)
        {
            backups.Restore(g.Id, backup.Id);
            return new(g, false, L.T($"حدث خطأ، وتمت استعادة الإعدادات السابقة: {ex.Message}", $"An error occurred and the previous settings were restored: {ex.Message}"), backup.Id, 0, failed);
        }

        var written = plan.Changes.Where(c => !failed.Contains(Describe(c))).ToList();
        state?.RecordApplied(g.Id, written);
        state?.CaptureBaseline(g.Id, g.ConfigFiles);
        if (applied > 0) guard?.Arm(g, backup.Id, written);

        if (lockEngineIni)
            foreach (var f in plan.Files.Where(f => Path.GetFileName(f).Equals("Engine.ini", StringComparison.OrdinalIgnoreCase) && File.Exists(f)))
                File.SetAttributes(f, File.GetAttributes(f) | FileAttributes.ReadOnly);

        var msg = failed.Count == 0 ? L.T($"تم تطبيق {applied} تعديل", $"Applied {applied} change(s)") : L.T($"تم تطبيق {applied} تعديل، وتعذّر تطبيق {failed.Count}", $"Applied {applied} change(s); {failed.Count} failed");
        if (blocked > 0) msg += L.T($"، وتم تجاوز {blocked} تعديل محظور لتسبّبه في تعطّل اللعبة سابقاً", $", and skipped {blocked} blocked change(s) that broke the game before");
        return new(g, true, msg, backup.Id, applied, failed);
    }

    public static string Describe(SettingChange c) =>
        c.Target switch
        {
            ChangeTarget.IniStruct or ChangeTarget.IniTuple => $"{c.Key}.{c.Inner}",
            _ => c.Key,
        } + $": {c.OldValue ?? L.T("(جديد)", "(new)")} → {(c.Target == ChangeTarget.IniRemove ? L.T("(حذف)", "(remove)") : c.NewValue)}";
}

public static class GameProcess
{
    /// <summary>Process names that belong to the game: exes in its folder plus its Unreal shipping exe.</summary>
    public static HashSet<string> ExeNames(GameRecord g)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if ((g.Steam?.InstallPath ?? g.InstallPath) is { } dir && Directory.Exists(dir))
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4, IgnoreInaccessible = true };
            try
            {
                foreach (var exe in Directory.EnumerateFiles(dir, "*.exe", opts))
                {
                    var n = Path.GetFileNameWithoutExtension(exe);
                    if (IsHelperExe(n)) continue;
                    names.Add(n);
                }
            }
            catch { }
        }
        foreach (var p in g.Engine?.UnrealProjects ?? [])
        {
            names.Add(p);
            foreach (var plat in new[] { "Win64", "WinGDK" }) names.Add($"{p}-{plat}-Shipping");
        }
        return names;
    }

    /// <summary>Helpers and installers shared with other programs (they would give a false "game is running").</summary>
    public static bool IsHelperExe(string n) =>
        n.Contains("crash", StringComparison.OrdinalIgnoreCase) || n.Contains("redist", StringComparison.OrdinalIgnoreCase) ||
        n.StartsWith("vc_", StringComparison.OrdinalIgnoreCase) || n.Contains("setup", StringComparison.OrdinalIgnoreCase) ||
        n.StartsWith("unins", StringComparison.OrdinalIgnoreCase) || n.Contains("subprocess", StringComparison.OrdinalIgnoreCase) ||
        n.Contains("webengine", StringComparison.OrdinalIgnoreCase) || n.StartsWith("dotnet", StringComparison.OrdinalIgnoreCase);

    /// <summary>True if any executable from the game's folder (or its Unreal shipping exe) is running.</summary>
    public static bool IsRunning(GameRecord g)
    {
        var names = ExeNames(g);
        if (names.Count == 0) return false;

        foreach (var proc in Process.GetProcesses())
            using (proc)
                if (names.Contains(proc.ProcessName)) return true;
        return false;
    }
}
