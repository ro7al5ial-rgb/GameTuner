using GameTuner.Core.Games;

namespace GameTuner.Core.Tests;

public class VdfTests
{
    [Fact]
    public void Parses_steam_library_folders()
    {
        const string text = """
            "libraryfolders"
            {
                "0"
                {
                    "path"		"C:\\Program Files (x86)\\Steam"
                    "apps"
                    {
                        "570"		"12345"
                    }
                }
                "1"
                {
                    "path"		"D:\\SteamLibrary"
                }
            }
            """;

        var root = Vdf.Parse(text);
        var lib = root.Node("libraryfolders");

        Assert.NotNull(lib);
        Assert.Equal(@"C:\Program Files (x86)\Steam", lib!.Node("0")!.Str("path"));
        Assert.Equal("12345", lib.Node("0")!.Node("apps")!.Str("570"));
        Assert.Equal(@"D:\SteamLibrary", lib.Node("1")!.Str("PATH")); // keys are case-insensitive
    }
}
