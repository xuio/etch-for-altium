using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// COPPER-PLANHASH1: the hash of the wire nets design.pcb.copper.apply receives, in the DesignMerkle canonical form
/// the host planner uses (copper_apply.nets_hash): each row's net/remove_members/add_members, in order. The native
/// write recomputes it from what it received and refuses a mismatch before any write. No Altium calls.
/// </summary>
public static class CopperNetsHash
{
    public const string MismatchCode = "COPPER_PLAN_HASH_MISMATCH";
    private static readonly string[] WireKeys = { "net", "remove_members", "add_members" };

    public static string Compute(JsonElement nets)
    {
        if (nets.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("nets must be an array");
        var rows = new JsonArray();
        foreach (var row in nets.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("each nets row must be an object");
            var wire = new JsonObject();
            foreach (var key in WireKeys)
                if (row.TryGetProperty(key, out var value))
                    wire[key] = JsonNode.Parse(value.GetRawText());
            rows.Add(wire);
        }
        return DesignMerkle.QualifiedHash(rows);
    }

    /// <summary>(actual hash, null) when <paramref name="expected"/> equals it ordinally (lower-case sha256:...),
    /// else (actual hash, <see cref="MismatchCode"/>).</summary>
    public static (string Actual, string? Code) Check(JsonElement nets, string expected)
    {
        var actual = Compute(nets);
        return (actual, string.Equals(actual, expected, StringComparison.Ordinal) ? null : MismatchCode);
    }
}
