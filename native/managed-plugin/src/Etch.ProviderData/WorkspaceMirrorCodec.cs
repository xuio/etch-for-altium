using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

public sealed record WorkspaceProjection(JsonObject BundleInput, string[] DirtyAddresses, string[] ReusedAddresses, string[] RemovedAddresses);

public static class WorkspaceMirrorCodec
{
    public const string SnapshotSchema = "org.etch.workspace-native-snapshot";
    public static readonly string ProviderFingerprint = DesignMerkle.QualifiedHash(new JsonObject { { "codec", "org.etch.workspace-mirror" }, { "version", DesignMerkle.Version }, { "revision", "m10-file-backed-member-graph" }, { "coverage", "workspace-settings,ordered-members,project-and-document-hashes,loss" } });
    public static readonly string DefaultPolicyHash = DesignMerkle.QualifiedHash(new JsonObject { { "policy", "org.etch.workspace-observe-v1" }, { "machine_local_preferences", "block" }, { "open_window_state", "exclude" } });

    public static WorkspaceProjection Project(JsonObject snapshot, JsonObject? prior = null, string? policyHash = null)
    {
        Only(snapshot, "workspace snapshot", "schema", "version", "document_id", "path", "native_sha256", "workspace_version", "settings", "members", "blockers");
        if (Required(snapshot, "schema") != SnapshotSchema || Required(snapshot, "version") != DesignMerkle.Version)
            throw new InvalidDataException("Unsupported workspace snapshot.");
        var path = Required(snapshot, "path");
        var settings = Object(snapshot, "settings");
        var blockers = (snapshot["blockers"] as JsonArray)?.DeepClone().AsArray() ?? throw new InvalidDataException("workspace blockers required");
        var resources = new List<JsonObject> { Resource("workspace/root", "workspace", new JsonObject { { "name", Leaf(path) }, { "settings", settings.DeepClone() } }, "IWSM_Workspace", new JsonObject { { "workspace_version", snapshot["workspace_version"]?.DeepClone() }, { "settings", settings.DeepClone() } }) };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var orders = new HashSet<int>();
        foreach (var node in snapshot["members"]?.AsArray() ?? throw new InvalidDataException("workspace members required"))
        {
            var member = node as JsonObject ?? throw new InvalidDataException("workspace member must be object");
            Only(member, "workspace member", "section", "project_path", "order", "enabled", "properties");
            var projectPath = Required(member, "project_path");
            var order = member["order"]?.GetValue<int>() ?? throw new InvalidDataException("member order required");
            if (order < 0)
                throw new InvalidDataException("member order invalid");
            var duplicate = !seen.Add(projectPath);
            if (duplicate)
                AddBlocker(blockers, "WORKSPACE_DUPLICATE_MEMBER", projectPath);
            if (!orders.Add(order))
                AddBlocker(blockers, "WORKSPACE_DUPLICATE_ORDER", order);
            if (duplicate)
                continue;
            var key = projectPath.Replace('\\', '/').ToLowerInvariant();
            resources.Add(Resource("workspace/member/p-" + StableId(key), "member", new JsonObject { { "project_path", projectPath }, { "order", order }, { "enabled", member["enabled"]?.DeepClone() } }, "IWSM_Project", new JsonObject { { "section", member["section"]?.DeepClone() }, { "properties", member["properties"]?.DeepClone() } }));
        }
        var indexed = (prior?["resources"] as JsonArray ?? []).OfType<JsonObject>().ToDictionary(value => Required(value, "address"), StringComparer.Ordinal);
        var projected = resources.OrderBy(value => Required(value, "address"), StringComparer.Ordinal).ToArray();
        var dirty = projected.Where(value => !indexed.TryGetValue(Required(value, "address"), out var old) || DesignMerkle.QualifiedHash(old) != DesignMerkle.QualifiedHash(value)).Select(value => Required(value, "address")).ToArray();
        var reused = projected.Where(value => indexed.TryGetValue(Required(value, "address"), out var old) && DesignMerkle.QualifiedHash(old) == DesignMerkle.QualifiedHash(value)).Select(value => Required(value, "address")).ToArray();
        var current = projected.Select(value => Required(value, "address")).ToHashSet(StringComparer.Ordinal);
        var removed = indexed.Keys.Where(value => !current.Contains(value)).Order(StringComparer.Ordinal).ToArray();
        var bundle = new JsonObject { { "document_kind", "dsnwrk" }, { "document_id", Required(snapshot, "document_id") }, { "native", new JsonObject { { "path", path }, { "sha256", Required(snapshot, "native_sha256") }, { "provider_fingerprint", ProviderFingerprint } } }, { "policy_hash", policyHash ?? DefaultPolicyHash }, { "collections", new JsonObject { { "resources", new JsonArray(projected.Select(value => (JsonNode?)value).ToArray()) } } }, { "loss_report", new JsonObject { { "schema", "org.etch.design-loss-report" }, { "version", DesignMerkle.Version }, { "complete", blockers.Count == 0 }, { "blockers", blockers } } }, { "assets", new JsonObject { { "schema", "org.etch.asset-index" }, { "version", DesignMerkle.Version }, { "assets", new JsonArray() } } } };
        return new(bundle, dirty, reused, removed);
    }

    public static JsonObject Query(string manifestPath, string objects)
    {
        _ = DesignMerkle.VerifyBundle(manifestPath, objects);
        var manifest = ProviderDocuments.Read(manifestPath);
        var resources = DesignMerkle.ReadCollections(manifestPath, objects)["resources"]!.AsArray().OfType<JsonObject>();
        var members = new JsonArray();
        foreach (var resource in resources.Where(value => value["resource_type"]?.GetValue<string>() == "member").OrderBy(value => value["spec"]?["order"]?.GetValue<int>()))
        {
            var spec = Object(resource, "spec");
            var path = Required(spec, "project_path");
            var exists = File.Exists(path);
            members.Add(new JsonObject { { "address", Required(resource, "address") }, { "order", spec["order"]?.DeepClone() }, { "project_path", path }, { "enabled", spec["enabled"]?.DeepClone() }, { "exists", exists }, { "project_sha256", exists ? Hash(path) : null }, { "documents", exists ? ProjectDocuments(path) : new JsonArray() } });
        }
        var result = new JsonObject { { "schema", "org.etch.workspace-query" }, { "version", DesignMerkle.Version }, { "manifest_hash", manifest["content_hash"]?.DeepClone() }, { "member_count", members.Count }, { "members", members }, { "all_members_present", members.All(value => value?["exists"]?.GetValue<bool>() == true) }, { "all_documents_present", members.SelectMany(value => value?["documents"]?.AsArray() ?? []).All(value => value?["exists"]?.GetValue<bool>() == true) }, { "open_window_state_consulted", false }, { "altium_object_model_touched", false } };
        result["content_hash"] = DesignMerkle.QualifiedHash(result);
        return result;
    }

    private static JsonArray ProjectDocuments(string projectPath)
    {
        var rows = new List<JsonObject>();
        string? section = null;
        foreach (var raw in File.ReadLines(projectPath))
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1];
                continue;
            }
            if (section is null || !section.StartsWith("Document", StringComparison.OrdinalIgnoreCase) || !int.TryParse(section[8..], out var order) || !line.StartsWith("DocumentPath=", StringComparison.OrdinalIgnoreCase))
                continue;
            var relative = line[(line.IndexOf('=') + 1)..];
            var path = Path.IsPathRooted(relative) ? Path.GetFullPath(relative) : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(projectPath)!, relative));
            var exists = File.Exists(path);
            rows.Add(new JsonObject { { "order", order }, { "path", path }, { "exists", exists }, { "sha256", exists ? Hash(path) : null } });
        }
        return new JsonArray(rows.OrderBy(value => value["order"]!.GetValue<int>()).Select(value => (JsonNode?)value).ToArray());
    }
    private static JsonObject Resource(string address, string type, JsonObject spec, string kind, JsonObject props)
    {
        var value = new JsonObject { { "schema", "org.etch.workspace-resource" }, { "version", DesignMerkle.Version }, { "address", address }, { "resource_type", type }, { "ownership", "observe" }, { "spec", spec }, { "altium", new JsonObject { { "object_kind", kind }, { "round_trip_required", true }, { "properties", props } } } };
        _ = Domain4State.ValidateResource(value);
        return value;
    }
    public static string MemberAddress(string projectPath)
    {
        var key = projectPath.Replace('\\', '/').ToLowerInvariant();
        return "workspace/member/p-" + StableId(key);
    }

    public static string NativeInput(JsonObject collections, string targetPath)
    {
        var resources = collections.SelectMany(pair => pair.Value?.AsArray().OfType<JsonObject>() ?? []).ToArray();
        var root = resources.SingleOrDefault(value => value["resource_type"]?.GetValue<string>() == "workspace") ?? throw new InvalidDataException("Workspace root resource required.");
        var settings = root["spec"]?["settings"] as JsonObject ?? throw new InvalidDataException("Workspace settings required.");
        var sections = new SortedDictionary<string, SortedDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in settings)
        {
            var split = pair.Key.IndexOf('.');
            if (split <= 0 || split == pair.Key.Length - 1)
                throw new InvalidDataException("Workspace setting keys must be Section.Key: " + pair.Key);
            Put(sections, pair.Key[..split], pair.Key[(split + 1)..], Scalar(pair.Value, pair.Key));
        }
        if (!sections.TryGetValue("ProjectGroup", out var group) || group.GetValueOrDefault("Version") != "1.0")
            throw new InvalidDataException("ProjectGroup.Version=1.0 is required.");
        foreach (var resource in resources.Where(value => value["resource_type"]?.GetValue<string>() == "member").OrderBy(value => value["spec"]?["order"]?.GetValue<int>()))
        {
            var spec = resource["spec"] as JsonObject ?? throw new InvalidDataException("Member spec required.");
            var order = spec["order"]?.GetValue<int>() ?? throw new InvalidDataException("Member order required.");
            var section = "Project" + (order + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var properties = resource["altium"]?["properties"]?["properties"] as JsonObject;
            if (properties is not null)
                foreach (var pair in properties)
                    if (!pair.Key.Equals("ProjectPath", StringComparison.OrdinalIgnoreCase))
                        Put(sections, section, pair.Key, Scalar(pair.Value, section + "." + pair.Key));
            Put(sections, section, "ProjectPath", Path.GetFullPath(Required(spec, "project_path")));
        }
        var builder = new StringBuilder();
        WriteSection(builder, "ProjectGroup", sections["ProjectGroup"], "Version");
        foreach (var section in sections.Keys.Where(value => !value.Equals("ProjectGroup", StringComparison.OrdinalIgnoreCase) && !value.StartsWith("Project", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase))
            WriteSection(builder, section, sections[section]);
        foreach (var section in sections.Keys.Where(value => value.StartsWith("Project", StringComparison.OrdinalIgnoreCase) && !value.Equals("ProjectGroup", StringComparison.OrdinalIgnoreCase)).OrderBy(ProjectOrder))
            WriteSection(builder, section, sections[section], "ProjectPath");
        return builder.ToString();
    }

    private static void WriteSection(StringBuilder builder, string name, SortedDictionary<string, string> values, string? first = null)
    {
        RejectToken(name, "section");
        builder.Append('[').Append(name).Append("]\r\n");
        if (first is not null && values.TryGetValue(first, out var head))
            builder.Append(first).Append('=').Append(head).Append("\r\n");
        foreach (var pair in values)
            if (!pair.Key.Equals(first, StringComparison.OrdinalIgnoreCase))
                builder.Append(pair.Key).Append('=').Append(pair.Value).Append("\r\n");
        builder.Append("\r\n");
    }
    private static int ProjectOrder(string value) => int.TryParse(value[7..], out var result) ? result : int.MaxValue;
    private static void Put(SortedDictionary<string, SortedDictionary<string, string>> sections, string section, string key, string value)
    {
        RejectToken(section, "section");
        RejectToken(key, "key");
        RejectValue(value);
        if (!sections.TryGetValue(section, out var values))
        {
            values = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            sections.Add(section, values);
        }
        if (!values.TryAdd(key, value))
            throw new InvalidDataException("Duplicate workspace setting: " + section + "." + key);
    }
    private static string Scalar(JsonNode? value, string name) => value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : throw new InvalidDataException("Workspace setting must be a string: " + name);
    private static void RejectToken(string value, string context)
    {
        if (string.IsNullOrWhiteSpace(value) || value.IndexOfAny(['[', ']', '=', '\r', '\n']) >= 0)
            throw new InvalidDataException("Invalid workspace " + context + ": " + value);
    }
    private static void RejectValue(string value)
    {
        if (value.IndexOfAny(['\r', '\n']) >= 0)
            throw new InvalidDataException("Workspace values cannot contain line breaks.");
    }
    private static void AddBlocker(JsonArray blockers, string code, JsonNode detail)
    {
        if (!blockers.OfType<JsonObject>().Any(value => value["code"]?.GetValue<string>() == code && JsonNode.DeepEquals(value["detail"], detail)))
            blockers.Add(new JsonObject { { "code", code }, { "detail", detail.DeepClone() } });
    }
    private static string Hash(string path) => "sha256:" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant(); private static string StableId(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.Normalize(NormalizationForm.FormC)))).ToLowerInvariant()[..20]; private static string Leaf(string path)
    {
        var value = path.Replace('\\', '/');
        return value[(value.LastIndexOf('/') + 1)..];
    }
    private static JsonObject Object(JsonObject value, string key) => value[key] as JsonObject ?? throw new InvalidDataException(key + " required"); private static string Required(JsonObject value, string key) => value[key]?.GetValue<string>() is { Length: > 0 } result ? result : throw new InvalidDataException(key + " required"); private static void Only(JsonObject value, string context, params string[] fields)
    {
        var allowed = fields.ToHashSet(StringComparer.Ordinal);
        var unknown = value.Select(pair => pair.Key).Where(key => !allowed.Contains(key)).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0)
            throw new InvalidDataException(context + " has unknown fields: " + string.Join(", ", unknown));
    }
}
