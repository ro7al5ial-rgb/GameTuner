using System.Text;
using GameTuner.Core.Writing;

namespace GameTuner.Core.Tests;

public class IniDocumentTests
{
    [Fact]
    public void Save_without_changes_keeps_bytes_identical()
    {
        using var dir = new TempDir();
        var path = dir.File("Game.ini");
        byte[] original = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("; comment\r\n[Graphics]\r\nMotionBlur=1\r\n\r\n[Audio]\r\nVolume = 0.8\r\n")];
        File.WriteAllBytes(path, original);

        IniDocument.Load(path).Save();

        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void Set_changes_only_the_target_line()
    {
        using var dir = new TempDir();
        var path = dir.File("Game.ini");
        File.WriteAllText(path, "[Graphics]\nMotionBlur=1\nFilmGrain=1\n");

        var doc = IniDocument.Load(path);
        Assert.True(doc.Set("Graphics", "motionblur", "0"));
        doc.Save();

        Assert.Equal("[Graphics]\nMotionBlur=0\nFilmGrain=1\n", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(dir.Path, "*.tmp"));
    }

    [Fact]
    public void Set_does_not_add_missing_keys_unless_asked()
    {
        using var dir = new TempDir();
        var path = dir.File("Game.ini");
        File.WriteAllText(path, "[Graphics]\r\nA=1\r\n");

        var doc = IniDocument.Load(path);
        Assert.False(doc.Set("Graphics", "B", "2"));
        Assert.True(doc.Set("Graphics", "B", "2", addIfMissing: true));
        Assert.True(doc.Set("New", "C", "3", addIfMissing: true));
        doc.Save();

        Assert.Equal("[Graphics]\r\nA=1\r\nB=2\r\n\r\n[New]\r\nC=3\r\n", File.ReadAllText(path));
    }

    [Fact]
    public void Utf16_file_keeps_its_encoding()
    {
        using var dir = new TempDir();
        var path = dir.File("Game.ini");
        var enc = new UnicodeEncoding(false, true);
        File.WriteAllText(path, "[S]\r\nK=1\r\n", enc);

        var doc = IniDocument.Load(path);
        doc.Set("S", "K", "2");
        doc.Save();

        Assert.Equal(enc.GetPreamble().Concat(enc.GetBytes("[S]\r\nK=2\r\n")), File.ReadAllBytes(path));
    }

    [Fact]
    public void Save_keeps_read_only_flag()
    {
        using var dir = new TempDir();
        var path = dir.File("Game.ini");
        File.WriteAllText(path, "[S]\nK=1\n");
        File.SetAttributes(path, FileAttributes.ReadOnly);

        var doc = IniDocument.Load(path);
        doc.Set("S", "K", "2");
        doc.Save();

        Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));
        Assert.Equal("2", IniDocument.Load(path).Get("S", "K"));
    }

    [Fact]
    public void Struct_and_tuple_fields_are_edited_in_place()
    {
        using var dir = new TempDir();
        var path = dir.File("Game.ini");
        File.WriteAllText(path, "[S]\nPost=(Bloom=True,Grain=\"On\",Blur=1)\nList=((\"Shadows\", 3),(\"Fog\", 1))\n");

        var doc = IniDocument.Load(path);
        Assert.True(doc.SetStructField("S", "Post", "Grain", "Off"));
        Assert.True(doc.SetTupleField("S", "List", "Shadows", "1"));
        doc.Save();

        var again = IniDocument.Load(path);
        Assert.Equal("Off", again.GetStructField("S", "Post", "Grain"));
        Assert.Equal("True", again.GetStructField("S", "Post", "Bloom"));
        Assert.Equal("1", again.GetTupleField("S", "List", "Shadows"));
        Assert.Equal("1", again.GetTupleField("S", "List", "Fog"));
    }
}
