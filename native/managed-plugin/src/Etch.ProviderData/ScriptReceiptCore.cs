using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Portable part of the system.script.apply receipt: one Pull row per targeted document and the before/after diff.
/// </summary>
public static class ScriptReceiptCore
{
    /// <summary>
    /// One Pull row: file hash and modified flag, plus, for a document open in memory with a primitive walk (SchDoc,
    /// PcbDoc), its primitive count and a content fingerprint. A script that edits without PreProcess/PostProcess leaves
    /// the bytes and the modified flag unchanged; the count/fingerprint still differ. Null when not read (other kinds).
    /// </summary>
    public static JsonObject Row(string path, string? sha256, bool modified, IReadOnlyCollection<string>? primitiveKeys) => new()
    {
        ["path"] = path, ["sha256"] = sha256, ["modified"] = modified,
        ["primitives"] = primitiveKeys?.Count, ["fingerprint"] = primitiveKeys is null ? null : Fingerprint(primitiveKeys)
    };

    /// <summary>
    /// One schematic primitive key: object kind, unique id, location and the RAW stored text. rawText is the unconverted
    /// text of a text-bearing object (label, parameter, net label, power port, text frame), e.g. "=CurrentTime"; Altium's
    /// identifier/description strings carry the EVALUATED text (the current time, date, path), which would make two reads
    /// of an unchanged sheet differ. Objects without stored text use the identifier. Shared by script receipts and SCH IR.
    /// geometry (SchGeometry) is the raw shape of a non-text object (wire/bus/polyline vertices, line/rectangle corner,
    /// arc radii and angles): the location alone misses a count-preserving vertex move. Null keeps the key unchanged.
    /// </summary>
    public static string SchKey(string objectId, string uniqueId, int x, int y, string? identifier, string? rawText, string? geometry = null) =>
        FormattableString.Invariant($"{objectId}|{uniqueId}|{x},{y}|{SchIdentity(identifier, rawText)}") + (geometry is null ? "" : "|" + geometry);

    /// <summary>The one raw-text identity rule for schematic records, shared by <see cref="SchKey"/> (script receipts)
    /// and the SCH IR spec (Etch.Plugin SchTextIdentity.Stabilize): the raw stored text wins over the evaluated
    /// identifier; a record without stored text keeps its identifier.</summary>
    public static string? SchIdentity(string? identifier, string? rawText) => rawText ?? identifier;

    /// <summary>Raw geometry field of a non-text SCH key: "v=x,y;x,y" (vertices or corner) and "s=a,b" (radii, angles).</summary>
    public static string SchGeometry(IEnumerable<(int X, int Y)> points, params double[] scalars)
    {
        var text = "v=" + string.Join(";", points.Select(p => FormattableString.Invariant($"{p.X},{p.Y}")));
        return scalars.Length == 0 ? text : text + "|s=" + string.Join(",", scalars.Select(s => s.ToString("R", System.Globalization.CultureInfo.InvariantCulture)));
    }

    /// <summary>Order-free hash of the per-primitive keys (iteration order alone is not a change): "sha256:" + 16 hex.</summary>
    public static string Fingerprint(IEnumerable<string> primitiveKeys)
    {
        var sorted = primitiveKeys.Order(StringComparer.Ordinal).ToArray();
        var bytes = System.Text.Encoding.UTF8.GetBytes(string.Join("\n", sorted));
        return "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant()[..16];
    }

    private static readonly string[] Fields = { "sha256", "modified", "primitives", "fingerprint" };

    public static JsonObject Diff(JsonArray before, JsonArray after)
    {
        static Dictionary<string, JsonObject> Index(JsonArray rows) => rows.OfType<JsonObject>()
            .GroupBy(r => r["path"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var b = Index(before); var a = Index(after);
        var changed = a.Keys.Where(b.ContainsKey).Where(k => !JsonNode.DeepEquals(a[k], b[k])).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return new JsonObject
        {
            ["before"] = before.Count, ["after"] = after.Count,
            ["changed"] = new JsonArray(changed.Select(k => (JsonNode?)new JsonObject
            {
                ["path"] = k,
                ["fields"] = new JsonArray(Fields.Where(f => !JsonNode.DeepEquals(a[k][f], b[k][f])).Select(f => (JsonNode?)f).ToArray()),
                ["before"] = b[k].DeepClone(), ["after"] = a[k].DeepClone()
            }).ToArray()),
            ["opened"] = new JsonArray(a.Keys.Except(b.Keys, StringComparer.OrdinalIgnoreCase).Order().Select(k => (JsonNode?)k).ToArray()),
            ["closed"] = new JsonArray(b.Keys.Except(a.Keys, StringComparer.OrdinalIgnoreCase).Order().Select(k => (JsonNode?)k).ToArray()),
            ["unchanged"] = a.Keys.Count(k => b.ContainsKey(k)) - changed.Length
        };
    }
}
