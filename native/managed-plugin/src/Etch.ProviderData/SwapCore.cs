using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>pcb.components.swap.plan core, free of the Altium SDK so it runs under unit test (Altium's Swap Components).
/// The declared designators form a cycle: each takes the pose (location, rotation, side) the next one has, the last takes
/// the first's; two designators are a plain swap. Locked, unknown, duplicate or fewer than two designators are refused.
/// Parts whose pose would not change are listed as unchanged. The plan hash binds the file hash and the moves.</summary>
public static class SwapCore
{
    public const string PlanSchema = "org.etch.pcb-components-swap-plan";
    public const int Version = 1;

    public sealed class SwapException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    /// <summary>input: native_sha256, designators[], components[{designator, at_nm[2], rotation_udeg, side, locked}].</summary>
    public static JsonObject Plan(JsonObject input)
    {
        var sha = input["native_sha256"]?.GetValue<string>() ?? "";
        if (!sha.StartsWith("sha256:", StringComparison.Ordinal) || sha.Length != 71)
            throw new SwapException("SWAP_INPUT_INVALID", "native_sha256 must be sha256:<64 hex>.");
        var designators = (input["designators"] as JsonArray ?? []).Select(value => value?.GetValue<string>() ?? "").ToArray();
        if (designators.Length < 2)
            throw new SwapException("SWAP_TOO_FEW_DESIGNATORS", "Give at least two designators to swap.");
        var duplicate = designators.GroupBy(value => value, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new SwapException("SWAP_DESIGNATOR_DUPLICATE", duplicate.Key + " is named more than once.");
        var components = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var row in (input["components"] as JsonArray ?? []).OfType<JsonObject>())
            components[row["designator"]!.GetValue<string>()] = row;
        var missing = designators.Where(value => !components.ContainsKey(value)).ToArray();
        if (missing.Length != 0)
            throw new SwapException("SWAP_COMPONENT_NOT_FOUND", "Not on the board: " + string.Join(", ", missing));
        var locked = designators.Where(value => components[value]["locked"]?.GetValue<bool>() == true).ToArray();
        if (locked.Length != 0)
            throw new SwapException("SWAP_COMPONENT_LOCKED", "Locked parts are never swapped; unlock them first: " + string.Join(", ", locked));
        var moves = new JsonArray();
        var unchanged = new JsonArray();
        for (var index = 0; index < designators.Length; index++)
        {
            var from = Pose(components[designators[index]]);
            var to = Pose(components[designators[(index + 1) % designators.Length]]);
            if (JsonNode.DeepEquals(from, to))
                unchanged.Add(designators[index]);
            else
                moves.Add(new JsonObject { ["designator"] = designators[index], ["from"] = from, ["to"] = to });
        }
        var plan = new JsonObject
        {
            ["schema"] = PlanSchema,
            ["version"] = Version,
            ["native_sha256"] = sha,
            ["designators"] = new JsonArray(designators.Select(value => (JsonNode?)value).ToArray()),
            ["moves"] = moves,
            ["unchanged"] = unchanged
        };
        plan["plan_hash"] = PlanHash(plan);
        return plan;
    }

    /// <summary>sha256 over schema, version, native_sha256 and moves: what apply writes and where.</summary>
    public static string PlanHash(JsonObject plan)
    {
        var body = new JsonObject();
        foreach (var field in new[] { "schema", "version", "native_sha256", "moves" })
            body[field] = plan[field]?.DeepClone();
        return "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body.ToJsonString()))).ToLowerInvariant();
    }

    static JsonObject Pose(JsonObject component)
    {
        var at = component["at_nm"] as JsonArray ?? throw new SwapException("SWAP_INPUT_INVALID", "at_nm missing");
        var side = component["side"]?.GetValue<string>() ?? "top";
        if (side is not ("top" or "bottom"))
            throw new SwapException("SWAP_INPUT_INVALID", "side must be top or bottom");
        return new JsonObject
        {
            ["at_nm"] = new JsonArray(at[0]!.GetValue<long>(), at[1]!.GetValue<long>()),
            ["rotation_udeg"] = component["rotation_udeg"]!.GetValue<long>(),
            ["side"] = side
        };
    }
}
