using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;

namespace GameTuner.Core.Settings;

/// <summary>One raw key/value read from a game's settings (file or registry). Read-only.</summary>
public enum EntryKind { Plain, Struct, Tuple }

/// <param name="Parent">For Struct/Tuple entries: the INI key whose value holds them.</param>
/// <param name="RawName">For registry entries: the exact value name (Unity adds a hash suffix).</param>
public sealed record SettingEntry(string Source, string Section, string Key, string Value,
                                  EntryKind Kind = EntryKind.Plain, string? Parent = null, string? RawName = null);

public static class ConfigReaders
{
    // Unreal struct values: (A=1,B="x",C=(D=2))
    private static readonly Regex NestedKv = new(@"(?<![\w.])(\w+)=(""[^""]*""|[^,()""]+)", RegexOptions.Compiled);
    // Tuple lists: (("Adv_MotionBlur", 0),("VSync", 1))
    private static readonly Regex TupleKv = new(@"\(\s*""([^""]+)""\s*,\s*(-?[\d.]+)\s*\)", RegexOptions.Compiled);
    private static readonly Regex Ident = new(@"^[A-Za-z_][\w.\-:]*$", RegexOptions.Compiled);
    private static readonly Regex UnityHash = new(@"_h\d+$", RegexOptions.Compiled);

    public static List<SettingEntry> ReadFile(string path, Func<string, bool>? sectionFilter = null)
    {
        try
        {
            return Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".json" => ReadJson(path),
                ".xml" => ReadXml(path),
                _ => ReadKeyValueText(path, sectionFilter),
            };
        }
        catch { return []; }
    }

    /// <summary>Reads a file even while the game holds it open.</summary>
    public static string ReadAllTextShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return sr.ReadToEnd();
    }

    /// <summary>INI / CFG / TXT: "key=value", "key value", or "SET key "value"".</summary>
    public static List<SettingEntry> ReadKeyValueText(string path, Func<string, bool>? sectionFilter = null)
    {
        var list = new List<SettingEntry>();
        var section = "";
        foreach (var raw in ReadAllTextShared(path).Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is ';' or '#' || line.StartsWith("//")) continue;
            if (line[0] == '[' && line.EndsWith(']')) { section = line[1..^1]; continue; }
            if (sectionFilter is not null && !sectionFilter(section)) continue;
            if (line.StartsWith("SET ", StringComparison.OrdinalIgnoreCase)) line = line[4..].TrimStart();

            string key, value;
            int eq = line.IndexOf('=');
            if (eq > 0)
            {
                key = line[..eq].Trim();
                value = line[(eq + 1)..].Trim();
            }
            else
            {
                int sp = line.IndexOfAny([' ', '\t']);
                if (sp <= 0) continue;
                key = line[..sp];
                value = line[(sp + 1)..].Trim();
            }
            key = key.TrimStart('+', '-', '.', '!').Trim('"');
            if (!Ident.IsMatch(key) || value.Length > 4000) continue;
            Add(list, path, section, key, value.Trim('"'));
        }
        return list;
    }

    private static void Add(List<SettingEntry> list, string src, string section, string key, string value, string? rawName = null)
    {
        list.Add(new(src, section, key, value, RawName: rawName));
        if (value.Length > 2 && value.Contains('('))
        {
            foreach (Match m in NestedKv.Matches(value))
                list.Add(new(src, section, key + "." + m.Groups[1].Value, m.Groups[2].Value.Trim('"'), EntryKind.Struct, key));
            foreach (Match m in TupleKv.Matches(value))
                list.Add(new(src, section, key + "." + m.Groups[1].Value, m.Groups[2].Value, EntryKind.Tuple, key));
        }
    }

    // ---------- JSON ----------
    private static List<SettingEntry> ReadJson(string path)
    {
        var list = new List<SettingEntry>();
        using var doc = JsonDocument.Parse(ReadAllTextShared(path),
            new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        WalkJson(doc.RootElement, "", list, path, 0);
        return list;
    }

    private static void WalkJson(JsonElement e, string prefix, List<SettingEntry> list, string src, int depth)
    {
        if (depth > 12 || list.Count > 20000) return;
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                // {"name": "MotionBlur", "value": "Off"} pattern (e.g. Cyberpunk UserSettings.json)
                var name = Prop(e, "name") ?? Prop(e, "key") ?? Prop(e, "id");
                if (name is { ValueKind: JsonValueKind.String } && Prop(e, "value") is { } v &&
                    v.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                {
                    list.Add(new(src, prefix, name.Value.GetString()!, Scalar(v)));
                    return;
                }
                foreach (var p in e.EnumerateObject())
                    WalkJson(p.Value, Join(prefix, p.Name), list, src, depth + 1);
                break;
            case JsonValueKind.Array:
                int i = 0;
                foreach (var x in e.EnumerateArray())
                {
                    WalkJson(x, x.ValueKind == JsonValueKind.Object ? prefix : Join(prefix, i.ToString()), list, src, depth + 1);
                    i++;
                }
                break;
            default:
                if (prefix.Length > 0)
                {
                    int dot = prefix.LastIndexOf('.');
                    list.Add(new(src, dot > 0 ? prefix[..dot] : "", dot > 0 ? prefix[(dot + 1)..] : prefix, Scalar(e)));
                }
                break;
        }
    }

    private static JsonElement? Prop(JsonElement e, string name)
    {
        foreach (var p in e.EnumerateObject())
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return null;
    }

    private static string Scalar(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString() ?? "",
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Null => "",
        _ => e.GetRawText(),
    };

    private static string Join(string a, string b) => a.Length == 0 ? b : a + "." + b;

    // ---------- XML ----------
    private static List<SettingEntry> ReadXml(string path)
    {
        var list = new List<SettingEntry>();
        var doc = XDocument.Parse(ReadAllTextShared(path));
        foreach (var el in doc.Descendants())
        {
            string? Attr(string n) => el.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals(n, StringComparison.OrdinalIgnoreCase))?.Value;
            var name = Attr("name") ?? Attr("key") ?? Attr("id");
            var val = Attr("value") ?? Attr("val");
            var section = el.Parent?.Name.LocalName ?? "";
            if (name is not null && val is not null) { list.Add(new(path, section, name, val)); continue; }
            foreach (var a in el.Attributes())
                list.Add(new(path, el.Name.LocalName, a.Name.LocalName, a.Value));
            if (!el.HasElements && !string.IsNullOrWhiteSpace(el.Value))
                list.Add(new(path, section, el.Name.LocalName, el.Value.Trim()));
        }
        return list;
    }

    // ---------- Unity PlayerPrefs (registry) ----------
    public static List<SettingEntry> ReadUnityRegistry(string company, string product)
    {
        var list = new List<SettingEntry>();
        var sub = $@"Software\{company}\{product}";
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(sub);
            if (k is null) return list;
            var src = @"HKCU\" + sub;
            foreach (var raw in k.GetValueNames())
            {
                var key = UnityHash.Replace(raw, "");
                if (key.StartsWith("unity.", StringComparison.OrdinalIgnoreCase)) continue;
                object? v = k.GetValue(raw);
                string val = k.GetValueKind(raw) switch
                {
                    RegistryValueKind.DWord => ((int)v!).ToString(),
                    RegistryValueKind.QWord => QwordToString((long)v!),
                    RegistryValueKind.Binary => Utf8z((byte[])v!),
                    _ => v?.ToString() ?? "",
                };
                Add(list, src, "", key, val, raw);
            }
        }
        catch { }
        return list;
    }

    private static string QwordToString(long bits)
    {
        var d = BitConverter.Int64BitsToDouble(bits);
        return double.IsFinite(d) && Math.Abs(d) < 1e7 && (d == 0 || Math.Abs(d) > 1e-6)
            ? d.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : bits.ToString();
    }

    private static string Utf8z(byte[] b)
    {
        int len = Array.IndexOf(b, (byte)0);
        var s = Encoding.UTF8.GetString(b, 0, len < 0 ? b.Length : len);
        return s.All(c => !char.IsControl(c)) ? s : "";
    }
}
