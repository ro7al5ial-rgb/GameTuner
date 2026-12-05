using GameTuner.Core.Settings;

namespace GameTuner.Core;

/// <summary>
/// UI language (Arabic / English). Every user-facing string is written as <c>L.T("عربي", "English")</c>
/// so both versions live side by side. The choice is stored in %LocalAppData%\GameTuner\lang.txt.
/// </summary>
public static class L
{
    private static readonly string FilePath = Path.Combine(ConfigLocator.LocalAppData, "GameTuner", "lang.txt");

    /// <summary>True when the interface is in English.</summary>
    public static bool En { get; set; } = Load();

    public static string Code => En ? "en" : "ar";

    /// <summary>Picks the text for the current language.</summary>
    public static string T(string ar, string en) => En ? en : ar;

    /// <summary>List separator ("، " in Arabic, ", " in English).</summary>
    public static string Sep => En ? ", " : "، ";

    public static string Join(IEnumerable<string?> items) => string.Join(Sep, items.Where(x => !string.IsNullOrEmpty(x)));

    public static void Set(bool english)
    {
        En = english;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, Code);
        }
        catch { /* not critical */ }
    }

    private static bool Load()
    {
        try { return File.Exists(FilePath) && File.ReadAllText(FilePath).Trim().Equals("en", StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }
}
