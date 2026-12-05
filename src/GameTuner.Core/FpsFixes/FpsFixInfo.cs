namespace GameTuner.Core.FpsFixes;

/// <summary>What PCGamingWiki says about a frame rate: "true", "false", "hackable", "limited", "unknown" (or null).</summary>
public static class FpsStatus
{
    public const string Yes = "true", No = "false", Hackable = "hackable", Limited = "limited";
}

/// <summary>A web page about a fix. The app only opens it in the browser: it never downloads or runs anything.</summary>
public sealed record FixLink(string Title, string Url, string? Detail = null)
{
    public string Host => Uri.TryCreate(Url, UriKind.Absolute, out var u) ? u.Host.Replace("www.", "") : "";
}

/// <summary>Everything known about lifting one game's frame cap (from the bundled list or a live lookup).</summary>
public sealed class FpsFixInfo
{
    public string? PageTitle { get; set; }
    public string? PageUrl { get; set; }
    public int? SteamAppId { get; set; }
    public string? Engine { get; set; }
    public string? Fps60 { get; set; }
    public string? Fps120 { get; set; }
    /// <summary>The wiki's short note about high frame rates (plain text).</summary>
    public string? Notes { get; set; }
    /// <summary>Fix steps from the wiki's fix section (plain text, short).</summary>
    public List<string> Steps { get; set; } = [];
    public List<FixLink> Links { get; set; } = [];
    public DateTime FetchedAt { get; set; }
    /// <summary>False = the wiki has no page for this game.</summary>
    public bool Found { get; set; } = true;
    /// <summary>"bundled" (shipped with the app) or "live" (looked up now).</summary>
    public string Source { get; set; } = "live";

    /// <summary>The cap can be lifted with a known fix.</summary>
    public bool Hackable => Fps120 is FpsStatus.Hackable || Fps60 is FpsStatus.Hackable;
    /// <summary>The wiki says high frame rates are not possible.</summary>
    public bool NoFix => Fps120 is FpsStatus.No or FpsStatus.Limited && !Hackable;
    /// <summary>Already runs above 60 out of the box.</summary>
    public bool Unlocked => Fps120 is FpsStatus.Yes;
}

/// <summary>A GitHub project that looks like a frame rate tool for the game.</summary>
public sealed record RepoHit(string Name, string Url, string? Description, int Stars, DateTime Updated);
