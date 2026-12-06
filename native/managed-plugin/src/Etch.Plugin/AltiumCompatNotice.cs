using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.Plugin;

/// <summary>Pure parts of the one-time "new Altium version" notice (no Altium, no host state), shared with the Mac tests:
/// the decision (probe summary + qualification records + shown-state → one line or none) and the shown-state file
/// (org.etch.altium-notice-shown v1, next to altium-qualification.json, written atomically). The notice only suggests
/// the check; it never runs it and is never a dialog.</summary>
internal static class AltiumCompatNotice
{
    internal const string StateFileName = "altium-notice-shown.json";
    internal const string StateSchema = "org.etch.altium-notice-shown";
    internal const string NewBuild = "new-build";
    internal const string HostFloor = "host-floor";
    private const int MaxHiddenNamed = 5;
    private const int MaxEntries = 64;

    /// <summary>What the probe says about the running build. Compatible counts compatible-unverified actions too.</summary>
    internal sealed record Input(string AltiumVersion, IReadOnlyDictionary<string, string> Modules, bool HostIncompatible,
        int Actions, int Compatible, IReadOnlyList<string> Hidden, int Families);

    internal sealed record Notice(string Key, string Kind, string AltiumVersion, IReadOnlyDictionary<string, string> Modules, string Message);

    /// <summary>The build is known when the manifest named modules and every one of them was hashed.</summary>
    internal static bool BuildKnown(IReadOnlyDictionary<string, string> modules) =>
        modules.Count > 0 && modules.Values.All(v => v is not ("missing" or "unreadable") && v.Length > 0);

    internal static string Key(string kind, string altiumVersion, IReadOnlyDictionary<string, string> modules) =>
        kind + "|" + altiumVersion + "|" + string.Join(",", modules.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value.ToLowerInvariant()));

    /// <summary>The notice to show now, or null: none without a UI; the host-floor line once per build when the plugin base
    /// or an implemented interface no longer fits; otherwise the new-build line once per build that no qualification record
    /// applies to (a qualified build, or one already told, gets nothing).</summary>
    internal static Notice? Decide(Input input, IEnumerable<JsonNode?> records, IReadOnlySet<string> shown, bool hasUi)
    {
        if (!hasUi)
            return null;
        if (input.HostIncompatible)
        {
            var hostKey = Key(HostFloor, input.AltiumVersion, input.Modules);
            return shown.Contains(hostKey) ? null : new Notice(hostKey, HostFloor, input.AltiumVersion, input.Modules,
                $"etch: Altium {input.AltiumVersion}: {AltiumCompatCore.HostIncompatibleMessage} (`etch update check`)");
        }
        // An unknown build can never be qualified (no record can match it), so a "run the check" line would mislead.
        if (!BuildKnown(input.Modules) || records.Any(r => AltiumCompatCore.Applies(r, input.AltiumVersion, input.Modules)))
            return null;
        var key = Key(NewBuild, input.AltiumVersion, input.Modules);
        return shown.Contains(key) ? null : new Notice(key, NewBuild, input.AltiumVersion, input.Modules, NewBuildMessage(input));
    }

    internal static string NewBuildMessage(Input input)
    {
        var hidden = input.Hidden.Order(StringComparer.Ordinal).ToArray();
        var line = $"etch: Altium {input.AltiumVersion} is new — API surface compatible for {input.Compatible}/{input.Actions} actions, {hidden.Length} hidden; " +
            $"writes in {input.Families} families wait for a check: run `etch upgrade check` (self test), `etch upgrade qualify --manual`, " +
            "or wait for the maintainer list (`etch update check`)";
        if (hidden.Length > 0)
            line += $". Hidden: {string.Join(", ", hidden.Take(MaxHiddenNamed))}" +
                (hidden.Length > MaxHiddenNamed ? $" and {hidden.Length - MaxHiddenNamed} more" : "") + "; see `etch doctor`";
        return line;
    }

    /// <summary>Keys of the notices already shown. A missing or unreadable file counts as "nothing shown" (it only remembers
    /// a message, and the next write replaces it).</summary>
    internal static HashSet<string> ShownKeys(string path) => Entries(path).Select(e => (string?)e?["key"]).OfType<string>().ToHashSet(StringComparer.Ordinal);

    /// <summary>Remember a shown notice (temp file + rename; the newest 64 entries are kept).</summary>
    internal static void MarkShown(string path, Notice notice, DateTimeOffset at)
    {
        var entries = Entries(path).Where(e => (string?)e?["key"] != notice.Key).ToList();
        entries.Add(new JsonObject
        {
            ["key"] = notice.Key,
            ["kind"] = notice.Kind,
            ["altium_version"] = notice.AltiumVersion,
            ["modules_sha256"] = new JsonObject(notice.Modules.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value))),
            ["at"] = at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture)
        });
        var document = new JsonObject
        {
            ["schema"] = StateSchema,
            ["version"] = 1,
            ["shown"] = new JsonArray(entries.TakeLast(MaxEntries).Select(e => e?.DeepClone()).ToArray())
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var stage = path + ".stage-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(stage, AltiumCompatCore.Sorted(document)!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n", new System.Text.UTF8Encoding(false));
            File.Move(stage, path, true);
        }
        finally
        {
            if (File.Exists(stage))
                File.Delete(stage);
        }
    }

    private static List<JsonNode?> Entries(string path)
    {
        try
        {
            if (!File.Exists(path))
                return [];
            return JsonNode.Parse(File.ReadAllText(path)) is JsonObject { } doc && (string?)doc["schema"] == StateSchema && doc["shown"] is JsonArray shown
                ? shown.Where(e => e is JsonObject).ToList() : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return []; }
    }
}
