using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>Altium-free, low-tier planner for file-backed workspace state.</summary>
public static class WorkspacePlanCore
{
    public const string PlanSchema = "org.etch.workspace-plan";

    public static JsonObject Build(string desiredManifestPath, string desiredRoot, string? observedManifestPath, string? observedRoot, string targetPath)
    {
        var desired = Read(desiredManifestPath, desiredRoot);
        if (desired["document_kind"]?.GetValue<string>() != "dsnwrk")
            throw new InvalidDataException("Workspace planning requires a dsnwrk desired manifest.");
        RequireLossComplete(desiredManifestPath, desiredRoot, "desired");
        var wanted = Index(DesignMerkle.ReadCollections(desiredManifestPath, desiredRoot));
        JsonObject? observed = null;
        var actual = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (observedManifestPath is not null && observedRoot is not null && File.Exists(observedManifestPath))
        {
            observed = Read(observedManifestPath, observedRoot);
            if (observed["document_kind"]?.GetValue<string>() != "dsnwrk")
                throw new InvalidDataException("Workspace planning requires a dsnwrk observed manifest.");
            RequireLossComplete(observedManifestPath, observedRoot, "observed");
            actual = Index(DesignMerkle.ReadCollections(observedManifestPath, observedRoot));
            if (desired["native"]?["provider_fingerprint"]?.GetValue<string>() != observed["native"]?["provider_fingerprint"]?.GetValue<string>())
                throw new InvalidDataException("Desired and observed workspace provider fingerprints differ.");
            if (desired["policy_hash"]?.GetValue<string>() != observed["policy_hash"]?.GetValue<string>())
                throw new InvalidDataException("Desired and observed workspace policy hashes differ.");
        }
        var operations = new JsonArray();
        var blockers = ValidateDesired(wanted, targetPath);
        foreach (var (address, after) in wanted.OrderBy(value => value.Key, StringComparer.Ordinal))
        {
            if (after["ownership"]?.GetValue<string>() != "managed")
                continue;
            actual.TryGetValue(address, out var before);
            var changes = Changes(before, after);
            if (changes.Count == 0)
                continue;
            operations.Add(Operation(address, before is null ? "create" : "update", after["resource_type"]?.GetValue<string>() ?? "", before, after, changes));
        }
        foreach (var (address, before) in actual.Where(value => value.Value["resource_type"]?.GetValue<string>() == "member" && !wanted.ContainsKey(value.Key)).OrderBy(value => value.Key, StringComparer.Ordinal))
            operations.Add(Operation(address, "delete", "member", before, null, new JsonArray(new JsonObject { { "path", "/resource" }, { "before", before.DeepClone() }, { "after", null } })));
        var affected = operations.OfType<JsonObject>().Select(value => Required(value, "address")).Order(StringComparer.Ordinal).ToArray();
        var plan = new JsonObject { { "schema", PlanSchema }, { "version", DesignMerkle.Version }, { "document_kind", "dsnwrk" }, { "target_path", Path.GetFullPath(targetPath) }, { "desired_root", desired["content_hash"]?.DeepClone() }, { "observed_root", observed?["content_hash"]?.DeepClone() }, { "native_sha256", observed?["native"]?["sha256"]?.DeepClone() }, { "policy_hash", desired["policy_hash"]?.DeepClone() }, { "provider_fingerprint", desired["native"]?["provider_fingerprint"]?.DeepClone() }, { "operations", operations }, { "blockers", blockers }, { "approvals", new JsonArray() }, { "summary", new JsonObject { { "operation_count", operations.Count }, { "change_count", operations.OfType<JsonObject>().Sum(value => value["changes"]?.AsArray().Count ?? 0) }, { "blocker_count", blockers.Count }, { "approval_count", 0 }, { "create_document", observed is null }, { "affected_addresses", new JsonArray(affected.Select(value => (JsonNode?)value).ToArray()) } } } };
        plan["content_hash"] = DesignMerkle.QualifiedHash(plan);
        return plan;
    }

    public static void RequirePlan(JsonObject plan)
    {
        if (ApprovalInputs.Text(plan["schema"]) != PlanSchema || ApprovalInputs.Text(plan["version"]) != DesignMerkle.Version)
            throw new InvalidDataException("Unsupported workspace plan.");
        if (ApprovalInputs.Text(plan["content_hash"]) != DesignMerkle.QualifiedHash(plan))
            throw new InvalidDataException("Workspace plan hash mismatch.");
    }

    private static JsonArray ValidateDesired(Dictionary<string, JsonObject> resources, string targetPath)
    {
        var blockers = new JsonArray();
        var roots = resources.Values.Where(value => value["resource_type"]?.GetValue<string>() == "workspace").ToArray();
        if (roots.Length != 1)
        {
            Block(blockers, "WORKSPACE_ROOT_CARDINALITY", roots.Length);
            return blockers;
        }
        var root = roots[0];
        if (root["ownership"]?.GetValue<string>() != "managed")
            Block(blockers, "WORKSPACE_ROOT_NOT_MANAGED", Required(root, "address"));
        var name = root["spec"]?["name"]?.GetValue<string>();
        if (!string.Equals(name, Path.GetFileName(targetPath), StringComparison.OrdinalIgnoreCase))
            Block(blockers, "WORKSPACE_NAME_TARGET_MISMATCH", name ?? "");
        var settings = root["spec"]?["settings"] as JsonObject;
        if (settings is null || settings.Count != 1 || settings["ProjectGroup.Version"]?.GetValue<string>() != "1.0")
            Block(blockers, "WORKSPACE_SETTINGS_UNPROMOTED", "Only ProjectGroup.Version=1.0 is promoted.");
        if (!JsonNode.DeepEquals(settings, root["altium"]?["properties"]?["settings"]))
            Block(blockers, "WORKSPACE_SETTINGS_ENVELOPE_MISMATCH", Required(root, "address"));
        if (root["altium"]?["properties"]?["workspace_version"]?.GetValue<string>() != "1.0")
            Block(blockers, "WORKSPACE_VERSION_ENVELOPE_MISMATCH", Required(root, "address"));
        var members = resources.Values.Where(value => value["resource_type"]?.GetValue<string>() == "member").OrderBy(value => value["spec"]?["order"]?.GetValue<int>()).ToArray();
        var orders = members.Select(value => value["spec"]?["order"]?.GetValue<int>() ?? -1).ToArray();
        if (!orders.SequenceEqual(Enumerable.Range(0, members.Length)))
            Block(blockers, "WORKSPACE_MEMBER_ORDER_NONCONTIGUOUS", new JsonArray(orders.Select(value => (JsonNode?)value).ToArray()));
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in members)
        {
            var address = Required(member, "address");
            var spec = member["spec"] as JsonObject ?? throw new InvalidDataException("member spec required");
            var path = spec["project_path"]?.GetValue<string>() ?? "";
            var order = spec["order"]?.GetValue<int>() ?? -1;
            if (member["ownership"]?.GetValue<string>() != "managed")
                Block(blockers, "WORKSPACE_MEMBER_NOT_MANAGED", address);
            if (spec["enabled"]?.GetValue<bool>() != true)
                Block(blockers, "WORKSPACE_DISABLED_MEMBER_UNSUPPORTED", address);
            if (!File.Exists(path))
                Block(blockers, "WORKSPACE_MEMBER_MISSING", path);
            if (!paths.Add(Path.GetFullPath(path)))
                Block(blockers, "WORKSPACE_DUPLICATE_MEMBER", path);
            if (address != WorkspaceMirrorCodec.MemberAddress(path))
                Block(blockers, "WORKSPACE_MEMBER_ADDRESS_MISMATCH", address);
            var properties = member["altium"]?["properties"] as JsonObject;
            var expectedSection = "Project" + (order + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (properties?["section"]?.GetValue<string>() != expectedSection)
                Block(blockers, "WORKSPACE_MEMBER_SECTION_MISMATCH", address);
            if (properties?["properties"]?["ProjectPath"]?.GetValue<string>() is not string envelopePath || !string.Equals(Path.GetFullPath(envelopePath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                Block(blockers, "WORKSPACE_MEMBER_PATH_ENVELOPE_MISMATCH", address);
        }
        foreach (var resource in resources.Values.Where(value => value["resource_type"]?.GetValue<string>() is not ("workspace" or "member")))
            Block(blockers, "WORKSPACE_RESOURCE_TYPE_UNSUPPORTED", Required(resource, "address"));
        return blockers;
    }

    private static JsonObject Operation(string address, string action, string type, JsonObject? before, JsonObject? after, JsonArray changes) => new() { { "address", address }, { "action", action }, { "resource_type", type }, { "before_hash", before is null ? null : DesignMerkle.QualifiedHash(before) }, { "after_hash", after is null ? null : DesignMerkle.QualifiedHash(after) }, { "risk", "low" }, { "required_approvals", new JsonArray() }, { "changes", changes } };
    private static JsonArray Changes(JsonObject? before, JsonObject after)
    {
        var result = new JsonArray();
        Walk("/spec", before?["spec"], after["spec"], result);
        Walk("/altium", before?["altium"], after["altium"], result);
        return result;
    }
    private static void Walk(string path, JsonNode? before, JsonNode? after, JsonArray result)
    {
        if (JsonNode.DeepEquals(before, after))
            return;
        if (before is JsonObject left && after is JsonObject right)
        {
            foreach (var key in left.Select(value => value.Key).Union(right.Select(value => value.Key), StringComparer.Ordinal).Order(StringComparer.Ordinal))
                Walk(path + "/" + key.Replace("~", "~0").Replace("/", "~1"), left[key], right[key], result);
            return;
        }
        result.Add(new JsonObject { { "path", path }, { "before", before?.DeepClone() }, { "after", after?.DeepClone() } });
    }
    private static void Block(JsonArray blockers, string code, JsonNode detail)
    {
        blockers.Add(new JsonObject { { "code", code }, { "detail", detail.DeepClone() } });
    }
    private static JsonObject Read(string path, string root)
    {
        _ = DesignMerkle.VerifyBundle(path, root);
        return JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
    }
    private static void RequireLossComplete(string path, string root, string label)
    {
        var loss = DesignMerkle.ReadRootDocument(path, root, "loss");
        if (loss["complete"]?.GetValue<bool>() != true || (loss["blockers"]?.AsArray().Count ?? 0) != 0)
            throw new InvalidDataException($"The {label} workspace bundle is observe-only.");
    }
    private static Dictionary<string, JsonObject> Index(JsonObject collections) => collections.SelectMany(pair => pair.Value?.AsArray().OfType<JsonObject>() ?? []).ToDictionary(value => Required(value, "address"), value => value, StringComparer.Ordinal);
    private static string Required(JsonObject value, string name) => value[name]?.GetValue<string>() is { Length: > 0 } result ? result : throw new InvalidDataException(name + " is required.");
}
