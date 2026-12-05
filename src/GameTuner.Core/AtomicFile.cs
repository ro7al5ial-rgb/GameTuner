using System.Text;

namespace GameTuner.Core;

/// <summary>
/// Writes files through a temp file in the same folder and then swaps it in, so a crash or power cut
/// leaves either the old file or the new one, never a half-written one.
/// </summary>
public static class AtomicFile
{
    /// <summary>Same output as <see cref="File.WriteAllText(string, string?)"/> (UTF-8, no BOM).</summary>
    public static void WriteAllText(string path, string text) => WriteAllBytes(path, new UTF8Encoding(false).GetBytes(text));

    /// <summary>Same output as <see cref="File.WriteAllText(string, string?, Encoding)"/> (preamble included).</summary>
    public static void WriteAllText(string path, string text, Encoding encoding) =>
        WriteAllBytes(path, [.. encoding.GetPreamble(), .. encoding.GetBytes(text)]);

    public static void WriteAllBytes(string path, byte[] bytes) =>
        Replace(path, tmp => File.WriteAllBytes(tmp, bytes));

    /// <summary>Same result as <see cref="File.Copy(string, string, bool)"/> with overwrite.</summary>
    public static void Copy(string source, string destination) =>
        Replace(destination, tmp => File.Copy(source, tmp, overwrite: true));

    /// <summary>Writes the rest of a stream to the file.</summary>
    public static void WriteFrom(string path, Stream source) =>
        Replace(path, tmp => { using var dst = File.Create(tmp); source.CopyTo(dst); });

    private static void Replace(string path, Action<string> writeTemp)
    {
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            writeTemp(tmp);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* the original error matters more */ }
            throw;
        }
    }
}
