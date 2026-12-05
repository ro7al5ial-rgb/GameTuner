using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using GameTuner.Core.Safety;
using GameTuner.Core.Scanning;

namespace GameTuner.Core.Tests;

public class LudusaviImportTests
{
    private static string Sha1(string text) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>
    /// A backup as Ludusavi writes it on another PC (user "OldUser"): a full backup in a ZIP, then a differential
    /// backup in a folder that changes slot1, deletes slot2 and has an unchanged config (inherited).
    /// </summary>
    private static string MakeBackup(TempDir dir)
    {
        var game = Directory.CreateDirectory(dir.File("ludusavi/Celeste")).FullName;
        const string p1 = "C:/Users/OldUser/AppData/Local/Celeste/Saves/slot1.celeste";
        const string p2 = "C:/Users/OldUser/AppData/Local/Celeste/Saves/slot2.celeste";
        const string p3 = "C:/Users/OldUser/AppData/Local/Celeste/settings.celeste";

        using (var zip = ZipFile.Open(Path.Combine(game, "backup-20240101T100000Z.zip"), ZipArchiveMode.Create))
        {
            void Add(string path, string text) { using var w = new StreamWriter(zip.CreateEntry(path).Open()); w.Write(text); }
            Add("drive-C/Users/OldUser/AppData/Local/Celeste/Saves/slot1.celeste", "slot1 v1");
            Add("drive-C/Users/OldUser/AppData/Local/Celeste/Saves/slot2.celeste", "slot2 v1");
            Add("drive-C/Users/OldUser/AppData/Local/Celeste/settings.celeste", "settings");
        }
        var diffFile = Path.Combine(game, "backup-20240102T100000Z-diff", "drive-C", "Users", "OldUser", "AppData", "Local", "Celeste", "Saves", "slot1.celeste");
        Directory.CreateDirectory(Path.GetDirectoryName(diffFile)!);
        File.WriteAllText(diffFile, "slot1 v2");

        // serde_yaml style: list dashes at the parent's indent, quoted keys with a colon, ~ for deleted files
        File.WriteAllText(Path.Combine(game, "mapping.yaml"), $"""
            ---
            name: Celeste
            drives:
              drive-C: "C:"
            backups:
            - name: backup-20240101T100000Z.zip
              when: "2024-01-01T10:00:00.123456Z"
              os: windows
              comment: before the last level
              files:
                "{p1}":
                  hash: {Sha1("slot1 v1")}
                  size: 8
                "{p2}":
                  hash: {Sha1("slot2 v1")}
                  size: 8
                "{p3}":
                  hash: {Sha1("settings")}
                  size: 8
              registry:
                hash: ~
              children:
              - name: backup-20240102T100000Z-diff
                when: "2024-01-02T10:00:00Z"
                os: windows
                files:
                  "{p1}":
                    hash: {Sha1("slot1 v2")}
                    size: 8
                  "{p2}": ~
                registry: ~
            """);
        return dir.File("ludusavi");
    }

    [Fact]
    public void Reads_full_and_differential_backups()
    {
        using var dir = new TempDir();
        var games = LudusaviImport.Read(MakeBackup(dir));
        var g = Assert.Single(games);
        Assert.Equal("Celeste", g.Name);
        Assert.Equal(2, g.Points.Count);

        var full = g.Points[0];
        Assert.False(full.Differential);
        Assert.Equal(new DateTime(2024, 1, 1, 10, 0, 0, DateTimeKind.Utc), full.When.AddTicks(-(full.When.Ticks % TimeSpan.TicksPerSecond)));
        Assert.Equal("before the last level", full.Comment);
        Assert.Equal(3, full.Files.Count);

        var diff = g.Points[1];
        Assert.True(diff.Differential);
        Assert.Equal(2, diff.Files.Count); // slot2 deleted, settings inherited from the full backup
        Assert.Equal("backup-20240102T100000Z-diff", diff.Files.Single(f => f.Key.EndsWith("slot1.celeste")).Value.Container);
        Assert.Equal("backup-20240101T100000Z.zip", diff.Files.Single(f => f.Key.EndsWith("settings.celeste")).Value.Container);
    }

    [Fact]
    public void Import_checks_files_and_restores_onto_this_pcs_user_folder()
    {
        using var dir = new TempDir();
        var root = MakeBackup(dir);
        var store = new SaveBackups(dir.File("copies"), zip: true);
        var game = new GameRecord { Name = "Celeste", Platform = "Other", LocalId = "saves:celeste", Installed = false };
        var lg = LudusaviImport.Read(root).Single();

        using (var reader = new LudusaviImport.Reader(lg))
            foreach (var p in lg.Points)
                Assert.NotNull(store.Import(game.Id, lg.Name, p.When.ToLocalTime(), "imported",
                    p.Files.Select(f => (f.Key.Replace('/', '\\'), (Func<Stream>)(() => reader.Open(f.Key, f.Value.Container)), (string?)f.Value.Sha1))));

        Assert.Equal(2, store.List(game.Id).Count);
        Assert.Equal(@"C:\Users\OldUser", LudusaviImport.OtherUserFolder([lg]));

        // importing again adds nothing
        using (var reader = new LudusaviImport.Reader(lg))
            Assert.Null(store.Import(game.Id, lg.Name, lg.Points[1].When.ToLocalTime(), "again",
                lg.Points[1].Files.Select(f => (f.Key.Replace('/', '\\'), (Func<Stream>)(() => reader.Open(f.Key, f.Value.Container)), (string?)f.Value.Sha1))));

        // restore the newest (differential) copy onto "this PC", redirected from the old user folder
        var here = dir.File("NewUser");
        var newest = store.List(game.Id).First();
        store.Restore(game, newest.Id, SaveLocation.None, [new SaveRedirect { From = @"C:\Users\OldUser", To = here }]);
        Assert.Equal("slot1 v2", File.ReadAllText(Path.Combine(here, @"AppData\Local\Celeste\Saves\slot1.celeste")));
        Assert.Equal("settings", File.ReadAllText(Path.Combine(here, @"AppData\Local\Celeste\settings.celeste")));
        Assert.False(File.Exists(Path.Combine(here, @"AppData\Local\Celeste\Saves\slot2.celeste")));
    }

    [Fact]
    public void A_damaged_file_refuses_that_copy()
    {
        using var dir = new TempDir();
        var root = MakeBackup(dir);
        File.WriteAllText(Path.Combine(root, "Celeste", "backup-20240102T100000Z-diff", "drive-C", "Users", "OldUser", "AppData", "Local", "Celeste", "Saves", "slot1.celeste"), "tampered");
        var lg = LudusaviImport.Read(root).Single();
        var store = new SaveBackups(dir.File("copies"));
        using var reader = new LudusaviImport.Reader(lg);
        var diff = lg.Points[1];
        Assert.Throws<InvalidDataException>(() => store.Import("saves:celeste", "Celeste", diff.When, "x",
            diff.Files.Select(f => (f.Key.Replace('/', '\\'), (Func<Stream>)(() => reader.Open(f.Key, f.Value.Container)), (string?)f.Value.Sha1))));
        Assert.Empty(store.List("saves:celeste")); // nothing half-imported
    }

    [Fact]
    public void Simple_format_single_backup_in_the_game_folder()
    {
        using var dir = new TempDir();
        var game = Directory.CreateDirectory(dir.File("lud/Hades")).FullName;
        var f = Path.Combine(game, "drive-D", "Saves", "Hades", "Profile1.sav");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllText(f, "hades");
        File.WriteAllText(Path.Combine(game, "mapping.yaml"), $"""
            name: Hades
            drives:
              drive-D: "D:"
            backups:
              - name: "."
                when: "2023-05-06T07:08:09Z"
                files:
                  D:/Saves/Hades/Profile1.sav:
                    hash: {Sha1("hades")}
                    size: 5
                registry: {"{}"}
                children: []
            """);
        var lg = LudusaviImport.Read(dir.File("lud")).Single();
        var p = Assert.Single(lg.Points);
        using var reader = new LudusaviImport.Reader(lg);
        var key = Assert.Single(p.Files).Key;
        using var s = reader.Open(key, p.Files[key].Container);
        Assert.Equal("hades", new StreamReader(s).ReadToEnd());
        Assert.Null(LudusaviImport.OtherUserFolder([lg]));
    }
}
