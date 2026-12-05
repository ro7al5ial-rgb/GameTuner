using System.Text;
using System.Text.RegularExpressions;

namespace GameTuner.Core.Writing;

/// <summary>
/// Line-preserving INI editor: only the lines we change are touched; encoding, BOM,
/// line endings, comments and ordering stay exactly as the game wrote them.
/// </summary>
public sealed class IniDocument
{
    private readonly List<string> _lines;
    private readonly Encoding _encoding;
    private readonly bool _bom;
    private readonly string _newline;
    private readonly bool _trailingNewline;

    public string Path { get; }

    private IniDocument(string path, List<string> lines, Encoding enc, bool bom, string nl, bool trailing)
    {
        Path = path; _lines = lines; _encoding = enc; _bom = bom; _newline = nl; _trailingNewline = trailing;
    }

    public static IniDocument Load(string path)
    {
        if (!File.Exists(path)) return new IniDocument(path, [], new UTF8Encoding(false), false, "\r\n", true);

        byte[] b;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var ms = new MemoryStream()) { fs.CopyTo(ms); b = ms.ToArray(); }

        Encoding enc; int skip; bool bom;
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) { enc = new UTF8Encoding(false); skip = 3; bom = true; }
        else if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) { enc = new UnicodeEncoding(false, false); skip = 2; bom = true; }
        else if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) { enc = new UnicodeEncoding(true, false); skip = 2; bom = true; }
        else { enc = new UTF8Encoding(false); skip = 0; bom = false; }

        var text = enc.GetString(b, skip, b.Length - skip);
        var nl = text.Contains("\r\n") ? "\r\n" : "\n";
        bool trailing = text.EndsWith('\n');
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (trailing) lines.RemoveAt(lines.Count - 1);
        return new IniDocument(path, lines, enc, bom, nl, trailing);
    }

    public bool Exists => File.Exists(Path);

    /// <summary>Writes atomically (temp file + move) so a crash can never leave a half-written config.</summary>
    public void Save()
    {
        var text = string.Join(_newline, _lines) + (_trailingNewline ? _newline : "");
        var body = _encoding.GetBytes(text);
        var bytes = _bom ? [.. _encoding.GetPreamble().Length > 0 ? _encoding.GetPreamble() : BomFor(_encoding), .. body] : body;

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var tmp = Path + ".gametuner.tmp";
        File.WriteAllBytes(tmp, bytes);
        bool wasReadOnly = File.Exists(Path) && File.GetAttributes(Path).HasFlag(FileAttributes.ReadOnly);
        if (wasReadOnly) File.SetAttributes(Path, File.GetAttributes(Path) & ~FileAttributes.ReadOnly);
        File.Move(tmp, Path, overwrite: true);
        if (wasReadOnly) File.SetAttributes(Path, File.GetAttributes(Path) | FileAttributes.ReadOnly);
    }

    private static byte[] BomFor(Encoding e) => e switch
    {
        UnicodeEncoding u when u.CodePage == 1201 => [0xFE, 0xFF],
        UnicodeEncoding => [0xFF, 0xFE],
        _ => [0xEF, 0xBB, 0xBF],
    };

    private (int Start, int End) FindSection(string section)
    {
        for (int i = 0; i < _lines.Count; i++)
        {
            var t = _lines[i].Trim();
            if (t.StartsWith('[') && t.EndsWith(']') && t[1..^1].Equals(section, StringComparison.OrdinalIgnoreCase))
            {
                int end = i + 1;
                while (end < _lines.Count && !(_lines[end].TrimStart().StartsWith('[') && _lines[end].TrimEnd().EndsWith(']'))) end++;
                return (i, end);
            }
        }
        return (-1, -1);
    }

    private int FindKeyLine(string section, string key)
    {
        var (start, end) = FindSection(section);
        if (start < 0 && section.Length > 0) return -1;
        int from = start < 0 ? 0 : start + 1;
        int to = start < 0 ? _lines.Count : end;
        for (int i = from; i < to; i++)
        {
            var line = _lines[i];
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            if (line[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) return i;
        }
        return -1;
    }

    public string? Get(string section, string key)
    {
        int i = FindKeyLine(section, key);
        return i < 0 ? null : _lines[i][(_lines[i].IndexOf('=') + 1)..].Trim();
    }

    /// <summary>Sets key=value. Adds the key (and section) when missing only if <paramref name="addIfMissing"/>.</summary>
    public bool Set(string section, string key, string value, bool addIfMissing = false)
    {
        int i = FindKeyLine(section, key);
        if (i >= 0)
        {
            var eq = _lines[i].IndexOf('=');
            _lines[i] = _lines[i][..(eq + 1)] + value;
            return true;
        }
        if (!addIfMissing) return false;

        var (start, end) = FindSection(section);
        if (start < 0)
        {
            if (_lines.Count > 0 && _lines[^1].Trim().Length > 0) _lines.Add("");
            _lines.Add($"[{section}]");
            _lines.Add($"{key}={value}");
            return true;
        }
        int insert = end;
        while (insert > start + 1 && _lines[insert - 1].Trim().Length == 0) insert--;
        _lines.Insert(insert, $"{key}={value}");
        return true;
    }

    public bool Remove(string section, string key)
    {
        int i = FindKeyLine(section, key);
        if (i < 0) return false;
        _lines.RemoveAt(i);
        return true;
    }

    public string? GetStructField(string section, string key, string inner)
    {
        var v = Get(section, key);
        if (v is null) return null;
        var m = Regex.Match(v, @"(?<![\w.])" + Regex.Escape(inner) + @"=(""[^""]*""|[^,()""]+)");
        return m.Success ? m.Groups[1].Value.Trim('"') : null;
    }

    public string? GetTupleField(string section, string key, string name)
    {
        var v = Get(section, key);
        if (v is null) return null;
        var m = Regex.Match(v, @"\(\s*""" + Regex.Escape(name) + @"""\s*,\s*(-?[\d.]+)\s*\)");
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>Changes Inner=Value inside a struct value like Key=(A=1,Inner=False,...).</summary>
    public bool SetStructField(string section, string key, string inner, string value)
    {
        int i = FindKeyLine(section, key);
        if (i < 0) return false;
        var rx = new Regex(@"(?<![\w.])(" + Regex.Escape(inner) + @"=)(""[^""]*""|[^,()""]+)");
        var line = _lines[i];
        int eq = line.IndexOf('=');
        var head = line[..(eq + 1)];
        var val = line[(eq + 1)..];
        if (!rx.IsMatch(val)) return false;
        _lines[i] = head + rx.Replace(val, m => m.Groups[1].Value + (m.Groups[2].Value.StartsWith('"') ? $"\"{value}\"" : value), 1);
        return true;
    }

    /// <summary>Changes the number in a tuple list like Key=(("Name", 0),...).</summary>
    public bool SetTupleField(string section, string key, string name, string value)
    {
        int i = FindKeyLine(section, key);
        if (i < 0) return false;
        var rx = new Regex(@"(\(\s*""" + Regex.Escape(name) + @"""\s*,\s*)(-?[\d.]+)(\s*\))");
        if (!rx.IsMatch(_lines[i])) return false;
        _lines[i] = rx.Replace(_lines[i], m => m.Groups[1].Value + value + m.Groups[3].Value, 1);
        return true;
    }
}
