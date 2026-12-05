namespace GameTuner.Core;

/// <summary>
/// Appends errors to %LocalAppData%\GameTuner\errors.log. Used where an error is deliberately not shown
/// to the user (e.g. a damaged state file is replaced by defaults) so the cause can still be found later.
/// </summary>
public static class ErrorLog
{
    public static readonly string Path =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameTuner", "errors.log");

    private static readonly object Gate = new();

    /// <summary>Never throws: logging must not change what the caller does.</summary>
    public static void Write(Exception ex, string? context = null)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                var info = new FileInfo(Path);
                if (info.Exists && info.Length > 1_000_000) info.Delete(); // keep the log small
                var head = context is null ? "" : context + ": ";
                File.AppendAllText(Path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {head}{ex}\r\n\r\n");
            }
        }
        catch { /* logging must never fail the app */ }
    }
}
