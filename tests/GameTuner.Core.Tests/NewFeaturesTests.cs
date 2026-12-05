using GameTuner.Core.Ai;
using GameTuner.Core.Platform;
using GameTuner.Core.Profile;
using GameTuner.Core.Safety;
using GameTuner.Core.Scanning;
using GameTuner.Core.Settings;
using GameTuner.Core.Writing;

namespace GameTuner.Core.Tests;

public class GpuPreferenceValueTests
{
    [Fact]
    public void Setting_the_preference_keeps_the_other_fields_windows_stored()
    {
        var v = GpuPreferences.WithPreference("AppStatus=0;GpuPreference=1;", 2);
        Assert.Equal("AppStatus=0;GpuPreference=2;", v);
        Assert.Equal(2, GpuPreferences.ParsePreference(v));
    }

    [Fact]
    public void Removing_the_preference_drops_only_that_field_or_the_whole_value()
    {
        Assert.Equal("AppStatus=4;", GpuPreferences.WithPreference("AppStatus=4;GpuPreference=2;", null));
        Assert.Null(GpuPreferences.WithPreference("GpuPreference=2;", null));
        Assert.Null(GpuPreferences.ParsePreference("AppStatus=0;"));
        Assert.Equal("GpuPreference=1;", GpuPreferences.WithPreference(null, 1));
    }

    [Fact]
    public void Auto_picks_the_strongest_card_windows_can_select()
    {
        List<GpuAdapter> cards =
        [
            new("AMD Radeon 740M Graphics", 0x1002, 1, 512L << 20, 7, 1),
            new("NVIDIA GeForce RTX 4050 Laptop GPU", 0x10DE, 2, 6L << 30, 34, 2),
            new("Some third card", 0x8086, 3, 16L << 30, 90, 0), // Windows has no per-app value for it
        ];
        Assert.Equal("NVIDIA GeForce RTX 4050 Laptop GPU", GpuPreferences.Strongest(cards)!.Name);
        Assert.Equal(2, GpuPreferences.PreferenceFor(GpuChoice.Auto, cards));
        Assert.Null(GpuPreferences.PreferenceFor(GpuChoice.Windows, cards));
    }
}

public class LudusaviSaveTests
{
    private const string Yaml = """
        Some Game:
          files:
            <winAppData>/SomeGame/settings.ini:
              tags:
                - config
            <winAppData>/SomeGame/Saves:
              tags:
                - save
              when:
                - os: windows
            <home>/Library/SomeGame:
              tags:
                - save
              when:
                - os: mac
          registry:
            HKEY_CURRENT_USER/Software/Studio/SomeGame:
              tags:
                - save
        Saves Only:
          files:
            <winDocuments>/SavesOnly:
              tags:
                - save
        """;

    [Fact]
    public void Save_locations_are_kept_apart_from_settings()
    {
        var list = LudusaviManifest.Parse(new StringReader(Yaml));
        var g = list.Single(e => e.Name == "Some Game");
        Assert.Equal(["<winAppData>/SomeGame/settings.ini"], g.Files);
        Assert.Equal(["<winAppData>/SomeGame/Saves"], g.Saves); // the mac-only path is dropped
        Assert.Equal(["HKEY_CURRENT_USER/Software/Studio/SomeGame"], g.SaveRegistry);
        Assert.Empty(g.Registry);
        Assert.Contains(list, e => e.Name == "Saves Only" && e.Saves.Count == 1);
    }
}

public class SaveBackupsTests
{
    private static GameRecord Game(string install) => new() { Name = "Test Game", Platform = "Other", LocalId = "local:test", InstallPath = install };

    [Fact]
    public void Restore_puts_the_saves_back_and_keeps_the_current_ones_first()
    {
        using var dir = new TempDir();
        var saves = dir.File("saves");
        Directory.CreateDirectory(Path.Combine(saves, "slot1"));
        var a = Path.Combine(saves, "slot1", "save.dat");
        File.WriteAllBytes(a, [1, 2, 3]);
        var loc = new SaveLocation([saves], [a], []);
        var store = new SaveBackups(dir.File("copies"));
        var g = Game(dir.File("install"));

        var first = store.Create(g, loc, "test", auto: false)!;
        File.WriteAllBytes(a, [9, 9]);
        store.Restore(g, first.Id, loc);

        Assert.Equal([1, 2, 3], File.ReadAllBytes(a));
        var copies = store.List(g.Id);
        Assert.Equal(2, copies.Count); // the restored one + "before restoring" with the [9, 9] save
        Assert.Contains(copies, c => c.Id != first.Id && c.Files.Single().Size == 2);
    }

    [Fact]
    public void Automatic_copy_is_skipped_when_nothing_changed()
    {
        using var dir = new TempDir();
        var f = dir.File("save.sav");
        File.WriteAllText(f, "progress");
        var loc = new SaveLocation([dir.Path], [f], []);
        var store = new SaveBackups(dir.File("copies"));
        var g = Game(dir.File("install"));

        Assert.NotNull(store.Create(g, loc, "one", auto: true));
        Assert.Null(store.Create(g, loc, "two", auto: true));
        File.WriteAllText(f, "more progress");
        Assert.NotNull(store.Create(g, loc, "three", auto: true));
        Assert.Equal(2, store.List(g.Id).Count);
    }

    [Fact]
    public void Damaged_copy_is_refused_before_anything_is_touched()
    {
        using var dir = new TempDir();
        var f = dir.File("save.sav");
        File.WriteAllText(f, "good");
        var loc = new SaveLocation([dir.Path], [f], []);
        var store = new SaveBackups(dir.File("copies"));
        var g = Game(dir.File("install"));
        var b = store.Create(g, loc, "x", auto: false)!;
        File.WriteAllText(Path.Combine(store.GameDir(g.Id), b.Id, "files", b.Files[0].Stored), "tampered");
        File.WriteAllText(f, "current");

        Assert.Throws<InvalidDataException>(() => store.Restore(g, b.Id, loc));
        Assert.Equal("current", File.ReadAllText(f));
    }

    [Fact]
    public void Old_automatic_copies_are_pruned_but_hand_made_ones_stay()
    {
        using var dir = new TempDir();
        var f = dir.File("save.sav");
        var loc = new SaveLocation([dir.Path], [f], []);
        var store = new SaveBackups(dir.File("copies"), keep: 2);
        var g = Game(dir.File("install"));
        File.WriteAllText(f, "hand");
        store.Create(g, loc, "hand", auto: false);
        for (int i = 0; i < 4; i++)
        {
            File.WriteAllText(f, "auto" + i);
            Thread.Sleep(5); // distinct ids
            store.Create(g, loc, "auto", auto: true);
        }
        var list = store.List(g.Id);
        Assert.Equal(2, list.Count(b => b.Auto));
        Assert.Single(list, b => !b.Auto);
    }
}

public class HistoryTests
{
    [Fact]
    public void Newest_event_comes_first_and_the_list_is_capped()
    {
        using var dir = new TempDir();
        var h = new HistoryStore(dir.Path);
        for (int i = 0; i < HistoryStore.Max + 5; i++)
            h.Add("steam:1", HistoryKind.Applied, HistoryActor.App, "event " + i, backupId: "b" + i);
        var list = h.List("steam:1");
        Assert.Equal(HistoryStore.Max, list.Count);
        Assert.Equal("event " + (HistoryStore.Max + 4), list[0].Title);
        Assert.Equal("b" + (HistoryStore.Max + 4), list[0].BackupId);
    }
}

public class AiMappingTests
{
    [Fact]
    public void Proposals_for_lines_that_do_not_exist_or_values_that_do_not_match_are_dropped()
    {
        var file = @"C:\x\settings.cfg";
        List<string> files = [file];
        List<SettingEntry> lines = [new(file, "Gfx", "PostFxA", "1")];

        Assert.NotNull(AiMapper.ValidateProposal(0, "Gfx", "PostFxA", "MotionBlur", "1", "0", files, lines));
        Assert.Null(AiMapper.ValidateProposal(0, "Gfx", "Missing", "MotionBlur", "1", "0", files, lines));      // no such line
        Assert.Null(AiMapper.ValidateProposal(0, "Gfx", "PostFxA", "MotionBlur", "2", "3", files, lines));     // current value is neither
        Assert.Null(AiMapper.ValidateProposal(0, "Gfx", "PostFxA", "MotionBlur", "1", "1", files, lines));     // on = off
        Assert.Null(AiMapper.ValidateProposal(0, "Gfx", "PostFxA", "NotAFeature", "1", "0", files, lines));
        Assert.Null(AiMapper.ValidateProposal(3, "Gfx", "PostFxA", "MotionBlur", "1", "0", files, lines));     // bad file id
    }

    [Fact]
    public void Only_an_approved_link_produces_a_change_with_its_exact_values()
    {
        using var dir = new TempDir();
        var cfg = dir.File("settings.ini");
        File.WriteAllText(cfg, "[Gfx]\r\nPostFxA=Yes\r\n");
        var g = new GameRecord { Name = "AI Game", Platform = "Other", LocalId = "local:ai", InstallPath = dir.Path, ConfigFiles = [cfg] };
        var profile = new UserProfile { UseLearned = false };
        profile.Rules.Clear();
        profile.Rules[Feature.MotionBlur] = Toggle.Off;
        var item = new AiMappingItem { File = cfg, Section = "Gfx", Key = "PostFxA", Feature = Feature.MotionBlur, OnValue = "Yes", OffValue = "Nope" };
        var map = new AiMapping { GameId = g.Id, GameName = g.Name, Model = "test", Items = [item] };

        Assert.Empty(ChangePlanner.Plan(g, profile, null, ai: map).Changes); // not approved yet

        item.Approved = true;
        var c = Assert.Single(ChangePlanner.Plan(g, profile, null, ai: map).Changes);
        Assert.Equal("PostFxA", c.Key);
        Assert.Equal("Nope", c.NewValue);
        Assert.Equal(nameof(Feature.MotionBlur), c.SettingId);
    }
}

public class GpuDetectionTests
{
    [Fact]
    public void Laptop_rtx_beats_the_graphics_built_into_the_processor()
    {
        var db = GameTuner.Core.Hardware.HardwareDatabase.Load();
        var rtx = db.MatchGpu("NVIDIA GeForce RTX 4050 Laptop GPU");
        var igpu = db.MatchGpu("AMD Radeon 740M Graphics");
        Assert.NotNull(rtx);
        Assert.NotNull(igpu);
        Assert.True(rtx!.Index * 0.7 > igpu!.Index * 3, $"{rtx.Index} vs {igpu.Index}");
    }

    [Theory]
    [InlineData("AMD Radeon 740M Graphics", 512L << 20, true)]
    [InlineData("AMD Radeon(TM) Graphics", 512L << 20, true)]
    [InlineData("Intel(R) UHD Graphics 620", 128L << 20, true)]
    [InlineData("Intel(R) Iris(R) Xe Graphics", 128L << 20, true)]
    [InlineData("AMD Radeon RX 7600M XT", 8L << 30, false)]
    [InlineData("NVIDIA GeForce RTX 4050 Laptop GPU", 6L << 30, false)]
    public void Built_in_graphics_are_recognized(string name, long vram, bool integrated) =>
        Assert.Equal(integrated, GameTuner.Core.Hardware.HardwareDetector.IsIntegrated(name, vram));

    [Fact]
    public void An_unknown_dedicated_card_is_estimated_above_any_unknown_built_in_one() =>
        Assert.True(GameTuner.Core.Hardware.HardwareDetector.EstimateIndex("Some Future Laptop GPU", 4L << 30) >
                    GameTuner.Core.Hardware.HardwareDetector.EstimateIndex("AMD Radeon 990M Graphics", 512L << 20));
}

public class DuplicateInstallTests
{
    [Fact]
    public void Two_copies_of_one_game_become_one_entry_the_newest_copy()
    {
        using var dir = new TempDir();
        string Copy(string drive, DateTime when)
        {
            var root = Path.Combine(dir.Path, drive, "XboxGames", "INSIDE");
            Directory.CreateDirectory(Path.Combine(root, "Content"));
            var exe = Path.Combine(root, "Content", "INSIDE.exe");
            File.WriteAllText(exe, "x");
            File.SetLastWriteTimeUtc(exe, when);
            return root;
        }
        var oldCopy = Copy("D", new DateTime(2024, 12, 28, 0, 0, 0, DateTimeKind.Utc));
        var newCopy = Copy("C", new DateTime(2025, 11, 26, 0, 0, 0, DateTimeKind.Utc));
        var games = new List<GameRecord>
        {
            new() { Name = "INSIDE", Platform = "Xbox", LocalId = "local:inside", InstallPath = oldCopy },
            new() { Name = "Other", Platform = "Xbox", LocalId = "local:other", InstallPath = dir.Path },
            new() { Name = "INSIDE", Platform = "Xbox", LocalId = "local:inside", InstallPath = newCopy },
        };

        var dropped = Scanner.KeepOneCopyPerId(games);

        Assert.Equal(2, games.Count);
        Assert.Equal(newCopy, games.Single(g => g.Id == "local:inside").InstallPath);
        Assert.Equal(oldCopy, Assert.Single(dropped).Dropped.InstallPath);
    }
}

public class SaveTabEngineTests
{
    private static GameRecord Game(string id = "local:test") => new() { Name = "Test Game", Platform = "Other", LocalId = id, Installed = false };

    [Fact]
    public void Zip_copy_restores_byte_for_byte()
    {
        using var dir = new TempDir();
        var f = dir.File("saves/slot.sav");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        var bytes = Enumerable.Range(0, 50_000).Select(i => (byte)(i % 7)).ToArray();
        File.WriteAllBytes(f, bytes);
        var loc = new SaveLocation([dir.File("saves")], [f], []);
        var store = new SaveBackups(dir.File("copies"), zip: true);
        var g = Game();

        var b = store.Create(g, loc, "zip", auto: false)!;
        Assert.True(b.Zip);
        Assert.True(File.Exists(Path.Combine(store.GameDir(g.Id), b.Id, "files.zip")));
        File.WriteAllText(f, "lost progress");
        store.Restore(g, b.Id, loc);
        Assert.Equal(bytes, File.ReadAllBytes(f));
    }

    [Fact]
    public void Skip_patterns_leave_out_matching_files()
    {
        var s = new SaveSettings { SkipPatterns = ["*.log", "temp?.dat"] };
        Assert.True(s.Skips(@"C:\x\output.LOG"));
        Assert.True(s.Skips(@"C:\x\temp1.dat"));
        Assert.False(s.Skips(@"C:\x\save1.dat"));
    }

    [Fact]
    public void Redirect_restores_to_the_new_place_and_extract_keeps_the_original_untouched()
    {
        using var dir = new TempDir();
        var oldRoot = dir.File("OldUser");
        var f = Path.Combine(oldRoot, "Game", "a.sav");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllText(f, "progress");
        var loc = new SaveLocation([oldRoot], [f], []);
        var store = new SaveBackups(dir.File("copies"));
        var g = Game();
        var b = store.Create(g, loc, "x", auto: false)!;

        var newRoot = dir.File("NewUser");
        store.Restore(g, b.Id, SaveLocation.None, [new SaveRedirect { From = oldRoot, To = newRoot }]);
        Assert.Equal("progress", File.ReadAllText(Path.Combine(newRoot, "Game", "a.sav")));

        File.WriteAllText(f, "changed");
        var outDir = dir.File("extract");
        store.Restore(g, b.Id, loc, intoFolder: outDir);
        Assert.Equal("changed", File.ReadAllText(f)); // the real save is not touched
        Assert.Equal("progress", File.ReadAllText(Path.Combine(outDir, f.Replace(":", "").TrimStart(Path.DirectorySeparatorChar))));
    }

    [Fact]
    public void Moving_the_copies_folder_keeps_every_copy_restorable()
    {
        using var dir = new TempDir();
        var f = dir.File("s.sav");
        File.WriteAllText(f, "v1");
        var loc = new SaveLocation([dir.Path], [f], []);
        var g = Game();
        var b = new SaveBackups(dir.File("old"), zip: true).Create(g, loc, "x", auto: false)!;

        Assert.Equal(1, SaveBackups.MoveAll(dir.File("old"), dir.File("new")));
        Assert.Empty(new SaveBackups(dir.File("old")).List(g.Id));
        var moved = new SaveBackups(dir.File("new"));
        File.WriteAllText(f, "v2");
        moved.Restore(g, b.Id, loc);
        Assert.Equal("v1", File.ReadAllText(f));
    }

    [Fact]
    public void Custom_game_finds_its_folder_with_environment_variables()
    {
        using var dir = new TempDir();
        Directory.CreateDirectory(dir.File("MySaves"));
        File.WriteAllText(dir.File("MySaves/1.sav"), "x");
        File.WriteAllText(dir.File("MySaves/debug.log"), "x");
        Environment.SetEnvironmentVariable("GT_TEST_SAVES", dir.Path);
        var loc = SaveBackups.LocateCustom(new CustomSaveGame { Name = "Mine", Paths = [@"%GT_TEST_SAVES%\MySaves"] }, new SaveSettings());
        Assert.Single(loc.Files); // *.log is skipped by default
        Assert.EndsWith("1.sav", loc.Files[0]);
    }
}
