using System.Text;

namespace GameTuner.Core.Tests;

public class AtomicFileTests
{
    [Fact]
    public void WriteAllText_matches_File_WriteAllText()
    {
        using var dir = new TempDir();
        const string text = "{ \"name\": \"لعبة\" }";
        File.WriteAllText(dir.File("a.json"), text);
        AtomicFile.WriteAllText(dir.File("b.json"), text);

        Assert.Equal(File.ReadAllBytes(dir.File("a.json")), File.ReadAllBytes(dir.File("b.json")));
    }

    [Fact]
    public void WriteAllText_with_encoding_matches_File_WriteAllText()
    {
        using var dir = new TempDir();
        var enc = new UTF8Encoding(true);
        File.WriteAllText(dir.File("a.ps1"), "Write-Host 'مرحبا'\r\n", enc);
        AtomicFile.WriteAllText(dir.File("b.ps1"), "Write-Host 'مرحبا'\r\n", enc);

        Assert.Equal(File.ReadAllBytes(dir.File("a.ps1")), File.ReadAllBytes(dir.File("b.ps1")));
    }

    [Fact]
    public void Overwrites_and_leaves_no_temp_files()
    {
        using var dir = new TempDir();
        var path = dir.File("state.json");
        AtomicFile.WriteAllText(path, "old");
        AtomicFile.WriteAllText(path, "new");

        Assert.Equal("new", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public void Failed_write_keeps_old_file_and_cleans_temp()
    {
        using var dir = new TempDir();
        var path = dir.File("state.json");
        File.WriteAllText(path, "old");

        Assert.ThrowsAny<IOException>(() => AtomicFile.Copy(dir.File("missing.json"), path));

        Assert.Equal("old", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(dir.Path));
    }
}
