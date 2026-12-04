using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>Altium-free, hash-bound OutJob planner. Candidate OutJob writes are low tier.</summary>
public static class OutJobPlanCore
{
    public const string PlanSchema = "org.etch.outjob-plan";

    public static JsonObject Build(string desiredManifestPath, string desiredRoot, string observedManifestPath, string observedRoot)
    {
        var desiredManifest = Read(desiredManifestPath, desiredRoot);
        var observedManifest = Read(observedManifestPath, observedRoot);
        if (desiredManifest["document_kind"]?.GetValue<string>() != "outjob" || observedManifest["document_kind"]?.GetValue<string>() != "outjob")
            throw new InvalidDataException("OutJob planning requires two outjob manifests.");
        foreach (var key in new[] { "provider_fingerprint", "policy_hash" })
        {
            var left = key == "policy_hash" ? desiredManifest[key]?.GetValue<string>() : desiredManifest["native"]?[key]?.GetValue<string>();
            var right = key == "policy_hash" ? observedManifest[key]?.GetValue<string>() : observedManifest["native"]?[key]?.GetValue<string>();
            if (left != right)
                throw new InvalidDataException($"Desired and observed {key} differ.");
        }
        RequireLossComplete(desiredManifestPath, desiredRoot, "desired");
        RequireLossComplete(observedManifestPath, observedRoot, "observed");
        var desired = Index(DesignMerkle.ReadCollections(desiredManifestPath, desiredRoot));
        var observed = Index(DesignMerkle.ReadCollections(observedManifestPath, observedRoot));
        var operations = new JsonArray();
        var blockers = new JsonArray();
        foreach (var (address, after) in desired.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (after["ownership"]?.GetValue<string>() != "managed")
                continue;
            observed.TryGetValue(address, out var before);
            var changes = Changes(before, after);
            if (after["resource_type"]?.GetValue<string>() == "generator")
                for (var index = changes.Count - 1; index >= 0; index--)
                    if (changes[index]?["path"]?.GetValue<string>() == "/spec/output_path")
                        changes.RemoveAt(index);
            if (changes.Count == 0)
                continue;
            var action = before is null ? "create" : "update";
            var operation = new JsonObject
            {
                ["address"] = address,
                ["action"] = action,
                ["before_hash"] = before is null ? null : DesignMerkle.QualifiedHash(before),
                ["after_hash"] = DesignMerkle.QualifiedHash(after),
                ["risk"] = "low",
                ["required_approvals"] = new JsonArray(),
                ["changes"] = changes
            };
            operations.Add(operation);
            var reason = UnsupportedReason(after, action, changes);
            if (reason is not null)
            {
                var blocker = operation.DeepClone().AsObject();
                blocker["action"] = "blocked";
                blocker["reason"] = reason;
                blockers.Add(blocker);
            }
        }
        var affected = operations.OfType<JsonObject>().Select(row => row["address"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray();
        var plan = new JsonObject
        {
            ["schema"] = PlanSchema,
            ["version"] = DesignMerkle.Version,
            ["document_kind"] = "outjob",
            ["desired_root"] = desiredManifest["content_hash"]?.DeepClone(),
            ["observed_root"] = observedManifest["content_hash"]?.DeepClone(),
            ["native_sha256"] = observedManifest["native"]?["sha256"]?.DeepClone(),
            ["policy_hash"] = desiredManifest["policy_hash"]?.DeepClone(),
            ["provider_fingerprint"] = observedManifest["native"]?["provider_fingerprint"]?.DeepClone(),
            ["operations"] = operations,
            ["blockers"] = blockers,
            ["approvals"] = new JsonArray(),
            ["summary"] = new JsonObject
            {
                ["operation_count"] = operations.Count,
                ["change_count"] = operations.OfType<JsonObject>().Sum(row => row["changes"]?.AsArray().Count ?? 0),
                ["blocker_count"] = blockers.Count,
                ["approval_count"] = 0,
                ["affected_addresses"] = new JsonArray(affected.Select(value => (JsonNode?)value).ToArray())
            }
        };
        plan["content_hash"] = DesignMerkle.QualifiedHash(plan);
        return plan;
    }

    public static void RequirePlan(JsonObject plan)
    {
        if (ApprovalInputs.Text(plan["schema"]) != PlanSchema || ApprovalInputs.Text(plan["version"]) != DesignMerkle.Version)
            throw new InvalidDataException("Unsupported OutJob plan.");
        if (ApprovalInputs.Text(plan["content_hash"]) != DesignMerkle.QualifiedHash(plan))
            throw new InvalidDataException("OutJob plan hash mismatch.");
    }

    private static string? UnsupportedReason(JsonObject resource, string action, JsonArray changes)
    {
        var type = resource["resource_type"]?.GetValue<string>();
        if (type is not ("media" or "generator" or "release-setting"))
            return "writer not promoted for resource_type=" + type;
        if (action == "create" && type == "release-setting")
            return "release-setting is a singleton and cannot be created";
        // Native creation supplies identity/default parameter state through
        // CreateOutputer or a same-class medium clone. Exact save/re-pull is
        // the acceptance test; any native default mismatch rolls back.
        if (action == "create")
            return null;
        var allowed = type switch
        {
            "media" => new[] { "/spec/name", "/spec/output_path", "/spec/enabled", "/spec/print_order", "/altium/properties/settings/output_base_path", "/altium/properties/settings/release_managed", "/altium/properties/settings/output_filename_special_string", "/altium/properties/settings/output_filename", "/altium/properties/settings/output_filename_multi", "/altium/properties/settings/use_output_name_for_multi", "/altium/properties/settings/open_output", "/altium/properties/settings/outputer_prefix", "/altium/properties/settings/outputer_value", "/altium/properties/settings/media_value" },
            "generator" => new[] { "/spec/enabled", "/spec/variant_name", "/spec/settings/explicit_target_file", "/altium/properties/print_order" },
            _ => new[] { "/spec/value/variant_name", "/spec/value/target_medium", "/spec/value/silent_file_generation" }
        };
        var unsupported = changes.OfType<JsonObject>().Select(change => change["path"]?.GetValue<string>() ?? "").Where(path => !allowed.Contains(path, StringComparer.Ordinal) && !(type == "generator" && path.StartsWith("/spec/settings/parameters/", StringComparison.Ordinal))).ToArray();
        return unsupported.Length == 0 ? null : "unpromoted OutJob fields: " + string.Join(", ", unsupported);
    }

    private static JsonObject Read(string path, string root)
    {
        _ = DesignMerkle.VerifyBundle(path, root);
        return JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
    }
    private static void RequireLossComplete(string manifestPath, string root, string label)
    {
        var loss = DesignMerkle.ReadRootDocument(manifestPath, root, "loss");
        if (loss["complete"]?.GetValue<bool>() != true || (loss["blockers"]?.AsArray().Count ?? 0) != 0)
            throw new InvalidDataException($"The {label} OutJob bundle is observe-only.");
    }
    private static Dictionary<string, JsonObject> Index(JsonObject collections) => collections.SelectMany(pair => pair.Value?.AsArray().OfType<JsonObject>() ?? [])
        .ToDictionary(resource => resource["address"]!.GetValue<string>(), resource => resource, StringComparer.Ordinal);
    private static JsonArray Changes(JsonObject? before, JsonObject after)
    {
        var result = new JsonArray();
        Walk("/spec", before?["spec"], after["spec"], result);
        Walk("/altium", before?["altium"], after["altium"], result);
        return result;
    }
    private static void Walk(string path, JsonNode? before, JsonNode? after, JsonArray output)
    {
        if (JsonNode.DeepEquals(before, after))
            return;
        if (before is JsonObject left && after is JsonObject right)
        {
            foreach (var key in left.Select(pair => pair.Key).Union(right.Select(pair => pair.Key), StringComparer.Ordinal).Order(StringComparer.Ordinal))
                Walk(path + "/" + key.Replace("~", "~0").Replace("/", "~1"), left[key], right[key], output);
            return;
        }
        output.Add(new JsonObject { ["path"] = path, ["before"] = before?.DeepClone(), ["after"] = after?.DeepClone() });
    }
}
