using System.Text;

namespace GameTuner.Core.Games;

/// <summary>Minimal parser for Valve KeyValues (.vdf / .acf) text files.</summary>
public sealed class VdfNode
{
    public string? Value { get; init; }
    public Dictionary<string, VdfNode> Children { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? Str(string key) => Children.TryGetValue(key, out var n) ? n.Value : null;
    public VdfNode? Node(string key) => Children.TryGetValue(key, out var n) ? n : null;
}

public static class Vdf
{
    private readonly record struct Token(string Text, bool Quoted);

    public static VdfNode Parse(string text)
    {
        int pos = 0;
        var root = new VdfNode();
        ParseBlock(text, ref pos, root, topLevel: true);
        return root;
    }

    private static void ParseBlock(string s, ref int pos, VdfNode node, bool topLevel)
    {
        while (true)
        {
            var key = Next(s, ref pos);
            if (key is null) return;
            if (!key.Value.Quoted && key.Value.Text == "}")
            {
                if (topLevel) continue;
                return;
            }
            var next = Next(s, ref pos);
            if (next is null) return;
            if (!next.Value.Quoted && next.Value.Text == "{")
            {
                var child = new VdfNode();
                ParseBlock(s, ref pos, child, false);
                node.Children[key.Value.Text] = child;
            }
            else
            {
                node.Children[key.Value.Text] = new VdfNode { Value = next.Value.Text };
            }
        }
    }

    private static Token? Next(string s, ref int pos)
    {
        while (pos < s.Length)
        {
            char c = s[pos];
            if (char.IsWhiteSpace(c)) { pos++; continue; }
            if (c == '/' && pos + 1 < s.Length && s[pos + 1] == '/')
            {
                while (pos < s.Length && s[pos] != '\n') pos++;
                continue;
            }
            if (c is '{' or '}') { pos++; return new Token(c.ToString(), false); }
            if (c == '"')
            {
                pos++;
                var sb = new StringBuilder();
                while (pos < s.Length && s[pos] != '"')
                {
                    if (s[pos] == '\\' && pos + 1 < s.Length)
                    {
                        pos++;
                        sb.Append(s[pos] switch { 'n' => '\n', 't' => '\t', _ => s[pos] });
                    }
                    else sb.Append(s[pos]);
                    pos++;
                }
                pos++; // closing quote
                return new Token(sb.ToString(), true);
            }
            int start = pos;
            while (pos < s.Length && !char.IsWhiteSpace(s[pos]) && s[pos] is not ('{' or '}' or '"')) pos++;
            return new Token(s[start..pos], false);
        }
        return null;
    }
}
