using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using GameTuner.Core.Settings;

namespace GameTuner.App;

/// <summary>
/// Day / night mode. Day is the "Serene Mist" palette written in App.xaml. Night keeps the same sky blue, lavender and
/// mint, but on a deep indigo ground with light ink. The choice is saved next to the language and applied at startup
/// (before the window is built), so switching restarts the app just like switching language does.
/// </summary>
internal static class Theme
{
    private static readonly string FilePath = Path.Combine(ConfigLocator.LocalAppData, "GameTuner", "theme.txt");

    public static bool Dark { get; private set; } = Load();

    /// <summary>The user's own choice if they ever pressed the day / night button, otherwise whatever Windows apps use.</summary>
    private static bool Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var saved = File.ReadAllText(FilePath).Trim();
                if (saved == "dark") return true;
                if (saved == "light") return false;
            }
        }
        catch { /* fall back to Windows */ }
        return WindowsUsesDark();
    }

    /// <summary>Settings › Personalisation › Colours › "Choose your default app mode" (AppsUseLightTheme = 0 means dark).</summary>
    private static bool WindowsUsesDark()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }

    public static void Save(bool dark)
    {
        Dark = dark;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, dark ? "dark" : "light");
        }
        catch { /* not worth bothering the user over */ }
    }

    // status colours used from code (tier badges, checks, FPS warnings): deeper on the light ground, softer on the dark one
    public static string Good => Dark ? "#7FE0B8" : "#2A9670";
    public static string Caution => Dark ? "#EBCB6E" : "#A97F0A";
    public static string Warn => Dark ? "#FFB07A" : "#D06A22";
    public static string Danger => Dark ? "#FF8F86" : "#D0453C";
    public static string Unknown => Dark ? "#9AA0C4" : "#7A7FA3";
    public static string Line => Dark ? "#2EB9D8FF" : "#2E4A4E7A";
    public static Color CardShadow => Dark ? Color.FromRgb(0x05, 0x06, 0x12) : Color.FromRgb(0x4A, 0x4E, 0x7A);
    public static double CardShadowOpacity => Dark ? 0.45 : 0.18;

    /// <summary>Puts the night colours into the app's resources. Call once at startup, before any window is created.</summary>
    public static void Apply(ResourceDictionary r)
    {
        if (!Dark) return;

        Solid(r, "Bg", "#1C1E36");
        Solid(r, "Card", "#17FFFFFF");
        Solid(r, "CardHover", "#24FFFFFF");
        Solid(r, "Line", Line);
        Solid(r, "Ink", "#E9ECFA");
        Solid(r, "Muted", "#D2D7F2");
        Solid(r, "Accent", "#9DB2FF");
        Solid(r, "AccentDark", "#7C8CF5");
        Solid(r, "AccentHover", "#B9C8FF");
        Solid(r, "Selected", "#40B9D8FF");
        Solid(r, "Danger", Danger);
        Solid(r, "DangerDark", "#C24A42");
        Solid(r, "Warn", Warn);
        Solid(r, "Caution", Caution);
        Solid(r, "Good", Good);
        Solid(r, "Chip", "#1AFFFFFF");
        Solid(r, "ChipHover", "#2BFFFFFF");
        Solid(r, "Thumb", "#40FFFFFF");
        Solid(r, "ThumbHover", "#66FFFFFF");
        Solid(r, "Glass", "#1AFFFFFF");
        Solid(r, "GlassLine", "#33FFFFFF");
        Solid(r, "TooltipBg", "#2A2D4C");
        Solid(r, "BoxEdge", "#80D8C5FF");
        Solid(r, "DangerEdge", "#55FF8F86");
        Solid(r, "Overlay", "#F21C1E36");

        Linear(r, "PrimaryEdge", "#99D8C5FF", "#1A9DB2FF");

        // the same three hues as the day glows, a little deeper so they show on the dark ground
        Radial(r, "GlowBlue", "#665B8FE8");
        Radial(r, "GlowMint", "#405FD0A8");
        Radial(r, "GlowLavender", "#598C6CF0");

        r["SoftTextShadow"] = new DropShadowEffect
        {
            Color = Color.FromRgb(0x0B, 0x0C, 0x1A), BlurRadius = 6, ShadowDepth = 1, Direction = 270, Opacity = 0.6,
            RenderingBias = RenderingBias.Quality,
        };
    }

    private static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static void Solid(ResourceDictionary r, string key, string hex)
    {
        if (r[key] is SolidColorBrush b && !b.IsFrozen) b.Color = C(hex);
        else r[key] = new SolidColorBrush(C(hex));
    }

    private static void Linear(ResourceDictionary r, string key, string from, string to)
    {
        var old = r[key] as LinearGradientBrush;
        r[key] = new LinearGradientBrush(C(from), C(to), 90)
        {
            StartPoint = old?.StartPoint ?? new Point(0, 0),
            EndPoint = old?.EndPoint ?? new Point(0, 1),
        };
    }

    private static void Radial(ResourceDictionary r, string key, string hex)
    {
        var c = C(hex);
        r[key] = new RadialGradientBrush(c, Color.FromArgb(0, c.R, c.G, c.B));
    }
}
