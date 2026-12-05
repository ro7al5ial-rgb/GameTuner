using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;
using GameTuner.Core.Scanning;
using GameTuner.Core.Settings;

namespace GameTuner.Core.Ai;

/// <summary>One setting line Claude linked to a feature in GameTuner's dictionary.</summary>
public sealed class AiMappingItem
{
    public required string File { get; init; }     // full path of the settings file
    public required string Section { get; init; }
    public required string Key { get; init; }
    public required Feature Feature { get; init; }
    public required string OnValue { get; init; }
    public required string OffValue { get; init; }
    /// <summary>The value when the mapping was made (shown to the player).</summary>
    public string? Current { get; init; }
    public string? Note { get; init; }
    /// <summary>"high" / "medium" / "low".</summary>
    public string Confidence { get; init; } = "medium";
    /// <summary>Only approved lines are ever written.</summary>
    public bool Approved { get; set; }

    public Toggle ToggleOf(string value)
    {
        var v = value.Trim().Trim('"');
        if (v.Equals(OnValue, StringComparison.OrdinalIgnoreCase)) return Toggle.On;
        if (v.Equals(OffValue, StringComparison.OrdinalIgnoreCase)) return Toggle.Off;
        return Toggle.Unknown;
    }
}

public sealed class AiMapping
{
    public required string GameId { get; init; }
    public required string GameName { get; init; }
    public DateTime Created { get; init; }
    public required string Model { get; init; }
    public List<AiMappingItem> Items { get; init; } = [];

    public IEnumerable<AiMappingItem> ApprovedItems => Items.Where(i => i.Approved);

    public AiMappingItem? Find(string file, string section, string key) =>
        Items.FirstOrDefault(i => i.Approved && i.File.Equals(file, StringComparison.OrdinalIgnoreCase) &&
                                  i.Section.Equals(section, StringComparison.OrdinalIgnoreCase) &&
                                  i.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// For games GameTuner has no built-in knowledge of: Claude reads the setting names in the game's settings files and
/// says which of them are motion blur, film grain, V-Sync... and which values mean on and off.
/// Nothing runs by itself: the player presses the button (the lines are sent to Anthropic's API only then),
/// sees the proposed links, and approves them. Only approved links are ever used, through the usual backup → write → verify path.
/// </summary>
public sealed class AiMapper(string dataDir)
{
    public const string Model = "claude-opus-5-5";
    private const int MaxLines = 600;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    private string Dir => Path.Combine(dataDir, "ai");
    private string KeyPath => Path.Combine(Dir, "key.bin");
    private string MapPath(string gameId) => Path.Combine(Dir, "maps", Regex.Replace(gameId, @"[^\w\-]+", "_") + ".json");

    // ===================== API key (encrypted for this Windows user) =====================

    public bool HasKey => ReadKey() is not null;

    public void SaveKey(string key)
    {
        key = key.Trim();
        if (!key.StartsWith("sk-ant-", StringComparison.Ordinal))
            throw new ArgumentException(L.T("المفتاح غير صحيح: يبدأ مفتاح Anthropic بـ sk-ant-", "That is not an Anthropic key: they start with sk-ant-"));
        Directory.CreateDirectory(Dir);
        var enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser);
        AtomicFile.WriteAllBytes(KeyPath, enc);
    }

    public void ForgetKey() { try { File.Delete(KeyPath); } catch { } }

    private string? ReadKey()
    {
        try
        {
            if (File.Exists(KeyPath))
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(KeyPath), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) { ErrorLog.Write(ex, "Could not read the saved API key"); }
        return Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") is { Length: > 0 } env ? env : null;
    }

    // ===================== stored mappings =====================

    public AiMapping? Get(string gameId)
    {
        try { var p = MapPath(gameId); if (File.Exists(p)) return JsonSerializer.Deserialize<AiMapping>(File.ReadAllText(p), Json); }
        catch (Exception ex) { ErrorLog.Write(ex, "Unreadable AI mapping for " + gameId); }
        return null;
    }

    /// <summary>The approved links only (what the planner uses). Null when there are none.</summary>
    public AiMapping? Approved(string gameId) => Get(gameId) is { } m && m.ApprovedItems.Any() ? m : null;

    public void Save(AiMapping m)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(MapPath(m.GameId))!);
        AtomicFile.WriteAllText(MapPath(m.GameId), JsonSerializer.Serialize(m, Json));
    }

    public void SetApproved(string gameId, bool approved, IEnumerable<int>? indexes = null)
    {
        var m = Get(gameId) ?? throw new InvalidOperationException(L.T("لا يوجد ربط لهذه اللعبة", "No mapping for this game"));
        var set = indexes?.ToHashSet();
        for (int i = 0; i < m.Items.Count; i++)
            if (set is null || set.Contains(i)) m.Items[i].Approved = approved;
        Save(m);
    }

    public void Forget(string gameId) { try { File.Delete(MapPath(gameId)); } catch { } }

    // ===================== what gets sent =====================

    /// <summary>The setting lines GameTuner does not understand yet, from files it can write (INI-style). Nothing is sent here.</summary>
    public static List<SettingEntry> UnknownLines(GameRecord g)
    {
        var list = new List<SettingEntry>();
        foreach (var f in g.ConfigFiles.Where(File.Exists))
        {
            var ext = Path.GetExtension(f).ToLowerInvariant();
            if (ext is ".json" or ".xml") continue; // read-only formats for now
            if (Path.GetFileName(f).Equals("Engine.ini", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var e in ConfigReaders.ReadFile(f))
            {
                if (e.Kind != EntryKind.Plain) continue;
                if (SettingClassifier.MatchToggle(e.Key, e.Value) is not null || SettingClassifier.IsScalabilityQualityKey(e.Key)) continue;
                if (e.Value.Length > 60 || LooksPrivate(e.Value)) continue;
                list.Add(e);
                if (list.Count >= MaxLines) return list;
            }
        }
        return list;
    }

    /// <summary>Values that may identify the player (paths, user names, emails, account ids) are never sent.</summary>
    private static bool LooksPrivate(string v) =>
        v.Contains('@') || v.Contains(":\\") || v.Contains(":/") || v.StartsWith("\\\\") ||
        v.Contains(Environment.UserName, StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(v, @"\d{9,}|[0-9a-fA-F]{16,}");

    /// <summary>Exactly the text that would be sent (also shown to the player before sending).</summary>
    public static string Preview(GameRecord g, List<SettingEntry> lines)
    {
        var files = lines.Select(l => l.Source).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var sb = new StringBuilder();
        sb.AppendLine($"Game: {g.Name}");
        if (g.Engine?.Engine is { } eng) sb.AppendLine($"Engine: {eng}");
        foreach (var f in files)
        {
            sb.AppendLine();
            sb.AppendLine($"<file id=\"{files.IndexOf(f)}\" name=\"{Path.GetFileName(f)}\">");
            foreach (var l in lines.Where(l => l.Source.Equals(f, StringComparison.OrdinalIgnoreCase)))
                sb.AppendLine($"[{l.Section}] {l.Key} = {l.Value}");
            sb.AppendLine("</file>");
        }
        return sb.ToString();
    }

    // ===================== asking Claude =====================

    private const string Instructions = """
        You help a Windows tool that adjusts PC game settings files. You get the settings lines of one game, grouped by file,
        as "[Section] Key = Value". Find the lines that switch one of these features on or off:

        MotionBlur, FilmGrain, ChromaticAberration, DepthOfField, Vignette, LensFlare, Bloom, Sharpening,
        VSync, RayTracing, FrameGeneration, Reflex (NVIDIA Reflex / AMD Anti-Lag / low latency).

        For each such line give the file id, the section and key exactly as written, the feature, and the exact value text
        that means "on" and the one that means "off", written the way this file writes values (e.g. "True"/"False", "1"/"0", "1.000000"/"0.000000").
        Only include a line when its name clearly refers to the feature and it is a plain on/off switch. Leave out quality
        levels (low/medium/high), sliders, resolutions, key bindings, and anything you are unsure about: a wrong link
        changes the wrong setting in someone's game. If nothing matches, return an empty list.
        Write "note" in one short plain sentence.
        """;

    private static readonly Dictionary<string, JsonElement> Schema = new()
    {
        ["type"] = JsonSerializer.SerializeToElement("object"),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
        ["required"] = JsonSerializer.SerializeToElement(new[] { "mappings" }),
        ["properties"] = JsonSerializer.SerializeToElement(new
        {
            mappings = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    additionalProperties = false,
                    required = new[] { "file_id", "section", "key", "feature", "on_value", "off_value", "confidence", "note" },
                    properties = new Dictionary<string, object>
                    {
                        ["file_id"] = new { type = "integer" },
                        ["section"] = new { type = "string" },
                        ["key"] = new { type = "string" },
                        ["feature"] = new { type = "string", @enum = Enum.GetNames<Feature>() },
                        ["on_value"] = new { type = "string" },
                        ["off_value"] = new { type = "string" },
                        ["confidence"] = new { type = "string", @enum = new[] { "high", "medium", "low" } },
                        ["note"] = new { type = "string" },
                    },
                },
            },
        }),
    };

    private sealed record Raw(
        [property: JsonPropertyName("file_id")] int FileId,
        [property: JsonPropertyName("section")] string Section,
        [property: JsonPropertyName("key")] string Key,
        [property: JsonPropertyName("feature")] string Feature,
        [property: JsonPropertyName("on_value")] string OnValue,
        [property: JsonPropertyName("off_value")] string OffValue,
        [property: JsonPropertyName("confidence")] string Confidence,
        [property: JsonPropertyName("note")] string Note);

    private sealed record RawList([property: JsonPropertyName("mappings")] List<Raw> Mappings);

    /// <summary>Sends the game's unknown setting lines to Claude and stores the proposed links, all unapproved.</summary>
    public async Task<AiMapping> MapAsync(GameRecord g, CancellationToken ct = default)
    {
        var key = ReadKey() ?? throw new InvalidOperationException(L.T("أضف مفتاح Anthropic API أولاً", "Add an Anthropic API key first"));
        var lines = UnknownLines(g);
        if (lines.Count == 0) throw new InvalidOperationException(L.T("لا توجد إعدادات غير معروفة في ملفات هذه اللعبة", "There are no unknown settings in this game's files"));
        var files = lines.Select(l => l.Source).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        AnthropicClient client = new() { ApiKey = key };
        BetaMessage resp;
        try
        {
            resp = await client.Beta.Messages.Create(new MessageCreateParams
            {
                Model = Model,
                MaxTokens = 16000,
                Betas = ["server-side-fallback-2026-07-01"],
                Fallbacks = new Default(), // a declined request is served by a fallback model in the same call
                System = Instructions,
                OutputConfig = new BetaOutputConfig { Format = new BetaJsonOutputFormat { Schema = Schema } },
                Messages = [new BetaUserMessageParam { Content = Preview(g, lines) }],
            }, ct);
        }
        catch (AnthropicUnauthorizedException) { throw new InvalidOperationException(L.T("مفتاح API مرفوض. تأكد منه وأضفه من جديد", "The API key was refused. Check it and add it again")); }
        catch (AnthropicRateLimitException) { throw new InvalidOperationException(L.T("تم تجاوز حد الطلبات، حاول بعد قليل", "Rate limit reached; try again in a moment")); }
        catch (AnthropicApiException ex) { throw new InvalidOperationException(L.T("رفضت خدمة Anthropic الطلب: ", "Anthropic's API refused the request: ") + ex.Message); }

        if (resp.StopReason == "refusal") throw new InvalidOperationException(L.T("لم يُجب النموذج على هذا الطلب", "The model declined this request"));
        if (resp.StopReason == "max_tokens") throw new InvalidOperationException(L.T("الرد طويل جداً، جرّب مرة أخرى", "The answer was cut off; try again"));
        var text = string.Concat(resp.Content.Select(b => b.TryPickText(out var t) ? t.Text : ""));
        var raw = JsonSerializer.Deserialize<RawList>(text) ?? new RawList([]);

        var map = new AiMapping { GameId = g.Id, GameName = g.Name, Created = DateTime.Now, Model = resp.Model.ToString() ?? Model };
        foreach (var r in raw.Mappings)
            if (Validate(r, files, lines) is { } item && !map.Items.Any(i => SameLine(i, item)))
                map.Items.Add(item);
        Save(map);
        return map;
    }

    /// <summary>Only links to lines that really exist, with two different values, one of which is in the file now.</summary>
    private static AiMappingItem? Validate(Raw r, List<string> files, List<SettingEntry> lines)
    {
        if (r.FileId < 0 || r.FileId >= files.Count) return null;
        if (!Enum.TryParse<Feature>(r.Feature, out var feature)) return null;
        var on = r.OnValue.Trim().Trim('"');
        var off = r.OffValue.Trim().Trim('"');
        if (on.Length == 0 || off.Length == 0 || on.Equals(off, StringComparison.OrdinalIgnoreCase)) return null;
        var line = lines.FirstOrDefault(l => l.Source.Equals(files[r.FileId], StringComparison.OrdinalIgnoreCase) &&
                                             l.Section.Equals(r.Section, StringComparison.OrdinalIgnoreCase) &&
                                             l.Key.Equals(r.Key, StringComparison.OrdinalIgnoreCase));
        if (line is null) return null;
        var cur = line.Value.Trim().Trim('"');
        if (!cur.Equals(on, StringComparison.OrdinalIgnoreCase) && !cur.Equals(off, StringComparison.OrdinalIgnoreCase)) return null;
        return new AiMappingItem
        {
            File = line.Source, Section = line.Section, Key = line.Key, Feature = feature, OnValue = on, OffValue = off,
            Current = line.Value, Note = r.Note, Confidence = r.Confidence,
        };
    }

    private static bool SameLine(AiMappingItem a, AiMappingItem b) =>
        a.File.Equals(b.File, StringComparison.OrdinalIgnoreCase) && a.Section.Equals(b.Section, StringComparison.OrdinalIgnoreCase) &&
        a.Key.Equals(b.Key, StringComparison.OrdinalIgnoreCase);

    /// <summary>The same checks as for Claude's answer, without calling the API (used by the tests).</summary>
    public static AiMappingItem? ValidateProposal(int fileId, string section, string key, string feature, string on, string off,
                                                   List<string> files, List<SettingEntry> lines) =>
        Validate(new Raw(fileId, section, key, feature, on, off, "high", ""), files, lines);
}
