using GameTuner.Core.Safety;

namespace GameTuner.Core.Tests;

public class BackupManagerTests
{
    [Fact]
    public void Restore_puts_the_file_back_byte_for_byte()
    {
        using var dir = new TempDir();
        var cfg = dir.File("game/Settings.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(cfg)!);
        File.WriteAllText(cfg, "[G]\r\nBlur=1\r\n");
        var original = File.ReadAllBytes(cfg);
        var mgr = new BackupManager(dir.File("backups"));

        var backup = mgr.Create("steam:1", "Test Game", [cfg], [], "test");
        File.WriteAllText(cfg, "[G]\r\nBlur=0\r\n");
        mgr.Restore("steam:1", backup.Id);

        Assert.Equal(original, File.ReadAllBytes(cfg));
    }

    [Fact]
    public void First_backup_also_keeps_an_original_copy()
    {
        using var dir = new TempDir();
        var cfg = dir.File("Settings.ini");
        File.WriteAllText(cfg, "first");
        var mgr = new BackupManager(dir.File("backups"));

        mgr.Create("g", "G", [cfg], [], "one");
        File.WriteAllText(cfg, "second");
        mgr.Create("g", "G", [cfg], [], "two");
        File.WriteAllText(cfg, "third");
        mgr.Restore("g", BackupManager.OriginalId);

        Assert.Equal("first", File.ReadAllText(cfg));
    }

    [Fact]
    public void Restore_deletes_a_file_that_did_not_exist_at_backup_time()
    {
        using var dir = new TempDir();
        var cfg = dir.File("New.ini");
        var mgr = new BackupManager(dir.File("backups"));

        var backup = mgr.Create("g", "G", [cfg], [], "before create");
        File.WriteAllText(cfg, "made later");
        mgr.Restore("g", backup.Id);

        Assert.False(File.Exists(cfg));
    }

    [Fact]
    public void Restore_keeps_read_only_flag()
    {
        using var dir = new TempDir();
        var cfg = dir.File("Settings.ini");
        File.WriteAllText(cfg, "ro");
        File.SetAttributes(cfg, FileAttributes.ReadOnly);
        var mgr = new BackupManager(dir.File("backups"));

        var backup = mgr.Create("g", "G", [cfg], [], "ro");
        File.SetAttributes(cfg, FileAttributes.Normal);
        File.WriteAllText(cfg, "changed");
        mgr.Restore("g", backup.Id);

        Assert.Equal("ro", File.ReadAllText(cfg));
        Assert.True(File.GetAttributes(cfg).HasFlag(FileAttributes.ReadOnly));
    }

    [Fact]
    public void Corrupted_backup_is_refused()
    {
        using var dir = new TempDir();
        var cfg = dir.File("Settings.ini");
        File.WriteAllText(cfg, "good");
        var mgr = new BackupManager(dir.File("backups"));
        var backup = mgr.Create("g", "G", [cfg], [], "x");

        var stored = Directory.GetFiles(Path.Combine(dir.File("backups"), "g", backup.Id), "*Settings.ini").Single();
        File.WriteAllText(stored, "tampered");

        Assert.Throws<InvalidDataException>(() => mgr.Restore("g", backup.Id));
    }

    [Fact]
    public void Prune_keeps_the_newest_and_the_original()
    {
        using var dir = new TempDir();
        var cfg = dir.File("Settings.ini");
        File.WriteAllText(cfg, "x");
        var mgr = new BackupManager(dir.File("backups"), keep: 2);

        for (int i = 0; i < 4; i++) { mgr.Create("g", "G", [cfg], [], $"#{i}"); Thread.Sleep(5); }

        var list = mgr.List("g");
        Assert.Equal(3, list.Count);
        Assert.Contains(list, b => b.IsOriginal);
        Assert.Equal(["#3", "#2"], list.Where(b => !b.IsOriginal).Select(b => b.Reason));
    }
}
