using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Altium-free verifier for the Operations integrated-gate evidence bundle.
/// The manifest binds immutable evidence bytes and declares the small semantic
/// assertions that join independently produced native and host artifacts.
/// </summary>
public static class OperationsIntegratedGate
{
    public const string ManifestSchema = "org.etch.operations-integrated-gate";
    public const string ReceiptSchema = "org.etch.operations-integrated-gate-receipt";
    public const string Version = "1.0.0";
    private static readonly string[] RequiredRoles =
    [
        "save-freshness", "lifecycle-plan", "lifecycle-approval", "lifecycle-apply",
        "lifecycle-second-plan", "fleet", "inbox", "history", "placement-solver",
        "placement-checker", "placement-review", "placement-intake", "native-carriers",
        "si-pi-manifest", "cam-capture"
    ];

    public static JsonObject ManifestHashPayload(JsonObject value)
    {
        var payload = value.DeepClone().AsObject();
        payload.Remove("content_hash");
        payload.Remove("candidate_root");
        RemoveFileLocations(payload["candidate_files"] as JsonArray);
        RemoveFileLocations(payload["production_files"] as JsonArray);
        if (payload["worker"] is JsonObject worker)
            worker.Remove("process_id");
        return payload;
    }

    public static JsonObject ReceiptHashPayload(JsonObject value)
    {
        var payload = value.DeepClone().AsObject();
        payload.Remove("content_hash");
        payload.Remove("candidate_root");
        if (payload["worker"] is JsonObject worker)
            worker.Remove("process_id");
        return payload;
    }

    public static string ManifestHash(JsonObject value) => ProviderDocuments.QualifiedHash(ManifestHashPayload(value));
    public static string ReceiptHash(JsonObject value) => ProviderDocuments.QualifiedHash(ReceiptHashPayload(value));

    private static void RemoveFileLocations(JsonArray? files)
    {
        if (files is null)
            return;
        foreach (var file in files.OfType<JsonObject>())
            file.Remove("path");
    }

    public static JsonObject Verify(JsonObject manifest, string manifestPath)
    {
        RequireOnly(manifest, "manifest", "schema", "version", "candidate_root", "source_commit",
            "worker", "artifacts", "assertions", "bindings", "candidate_files", "production_files", "content_hash");
        RequireString(manifest, "schema", ManifestSchema);
        RequireString(manifest, "version", Version);
        var candidateRoot = RequiredText(manifest, "candidate_root");
        if (!IsAbsoluteNativePath(candidateRoot))
            throw new InvalidDataException("candidate_root must be an absolute native path.");
        RequireQualifiedHash(RequiredText(manifest, "content_hash"), "content_hash");
        var computedManifestHash = ManifestHash(manifest);
        if (!StringComparer.Ordinal.Equals(computedManifestHash, RequiredText(manifest, "content_hash")))
            throw new InvalidDataException("Manifest content_hash does not reproduce.");

        var root = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        var artifacts = ReadArtifacts(manifest["artifacts"]?.AsArray() ?? throw new InvalidDataException("artifacts is required."), root);
        var roles = artifacts.Keys.Order(StringComparer.Ordinal).ToArray();
        var missing = RequiredRoles.Except(roles, StringComparer.Ordinal).ToArray();
        var extra = roles.Except(RequiredRoles, StringComparer.Ordinal).ToArray();
        if (missing.Length > 0 || extra.Length > 0)
            throw new InvalidDataException($"Artifact roles must be exact; missing=[{string.Join(',', missing)}], extra=[{string.Join(',', extra)}].");

        var assertionCount = VerifyAssertions(manifest["assertions"]?.AsArray() ?? throw new InvalidDataException("assertions is required."), artifacts);
        var bindingCount = VerifyBindings(manifest["bindings"]?.AsArray() ?? throw new InvalidDataException("bindings is required."), artifacts);
        var candidateCount = VerifyFilePairs(manifest["candidate_files"]?.AsArray() ?? throw new InvalidDataException("candidate_files is required."), candidateRoot, requireUnchanged: false);
        var productionCount = VerifyFilePairs(manifest["production_files"]?.AsArray() ?? throw new InvalidDataException("production_files is required."), candidateRoot, requireUnchanged: true);

        var receipt = new JsonObject
        {
            ["schema"] = ReceiptSchema,
            ["version"] = Version,
            ["status"] = "passed",
            ["source_commit"] = manifest["source_commit"]?.DeepClone(),
            ["candidate_root"] = candidateRoot,
            ["worker"] = manifest["worker"]?.DeepClone(),
            ["manifest_hash"] = computedManifestHash,
            ["artifact_count"] = artifacts.Count,
            ["artifact_roles"] = new JsonArray(roles.Select(role => (JsonNode?)JsonValue.Create(role)).ToArray()),
            ["assertion_count"] = assertionCount,
            ["binding_count"] = bindingCount,
            ["candidate_file_count"] = candidateCount,
            ["production_file_count"] = productionCount,
            ["replay_key"] = ProviderDocuments.QualifiedHash(new JsonObject
            {
                ["manifest_hash"] = computedManifestHash,
                ["artifact_sha256"] = new JsonArray(artifacts.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => (JsonNode?)JsonValue.Create(pair.Value.Sha256)).ToArray())
            }),
            ["altium_required"] = false,
            ["production_unchanged"] = true
        };
        receipt["content_hash"] = ReceiptHash(receipt);
        return receipt;
    }

    private sealed record Artifact(JsonObject Definition, JsonObject Document, string Sha256);

    private static Dictionary<string, Artifact> ReadArtifacts(JsonArray array, string root)
    {
        if (array.Count == 0)
            throw new InvalidDataException("artifacts must not be empty.");
        var result = new Dictionary<string, Artifact>(StringComparer.Ordinal);
        foreach (var node in array)
        {
            var item = node as JsonObject ?? throw new InvalidDataException("Artifact entry must be an object.");
            RequireOnly(item, "artifact", "role", "path", "sha256");
            var role = RequiredText(item, "role");
            var relative = RequiredText(item, "path").Replace('\\', '/');
            if (Path.IsPathRooted(relative) || relative.Split('/').Any(part => part is "" or "." or ".."))
                throw new InvalidDataException("Artifact path must be normalized and relative: " + relative);
            var expected = NormalizeHash(RequiredText(item, "sha256"));
            var absolute = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!absolute.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException("Artifact escapes manifest directory.");
            if (!File.Exists(absolute))
                throw new FileNotFoundException("Artifact is missing.", absolute);
            var actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(absolute))).ToLowerInvariant();
            if (!StringComparer.Ordinal.Equals(expected, actual))
                throw new InvalidDataException($"Artifact hash mismatch for {role}.");
            var document = ProviderDocuments.Read(absolute);
            if (!result.TryAdd(role, new Artifact(item, document, actual)))
                throw new InvalidDataException("Duplicate artifact role: " + role);
        }
        return result;
    }

    private static int VerifyAssertions(JsonArray assertions, IReadOnlyDictionary<string, Artifact> artifacts)
    {
        if (assertions.Count == 0)
            throw new InvalidDataException("assertions must not be empty.");
        foreach (var node in assertions)
        {
            var item = node as JsonObject ?? throw new InvalidDataException("Assertion must be an object.");
            RequireOnly(item, "assertion", "artifact_role", "pointer", "equals");
            var role = RequiredText(item, "artifact_role");
            if (!artifacts.TryGetValue(role, out var artifact))
                throw new InvalidDataException("Assertion references unknown role: " + role);
            var actual = Resolve(artifact.Document, RequiredText(item, "pointer"));
            if (!JsonNode.DeepEquals(actual, item["equals"]))
                throw new InvalidDataException($"Assertion failed for {role}:{item["pointer"]}.");
        }
        return assertions.Count;
    }

    private static int VerifyBindings(JsonArray bindings, IReadOnlyDictionary<string, Artifact> artifacts)
    {
        if (bindings.Count == 0)
            throw new InvalidDataException("bindings must not be empty.");
        foreach (var node in bindings)
        {
            var item = node as JsonObject ?? throw new InvalidDataException("Binding must be an object.");
            RequireOnly(item, "binding", "left_role", "left_pointer", "right_role", "right_pointer");
            var leftRole = RequiredText(item, "left_role");
            var rightRole = RequiredText(item, "right_role");
            if (!artifacts.TryGetValue(leftRole, out var left) || !artifacts.TryGetValue(rightRole, out var right))
                throw new InvalidDataException("Binding references unknown artifact role.");
            var leftValue = Resolve(left.Document, RequiredText(item, "left_pointer"));
            var rightValue = Resolve(right.Document, RequiredText(item, "right_pointer"));
            if (!JsonNode.DeepEquals(leftValue, rightValue))
                throw new InvalidDataException($"Binding failed: {leftRole} != {rightRole}.");
        }
        return bindings.Count;
    }

    private static int VerifyFilePairs(JsonArray files, string candidateRoot, bool requireUnchanged)
    {
        if (files.Count == 0)
            throw new InvalidDataException((requireUnchanged ? "production" : "candidate") + "_files must not be empty.");
        foreach (var node in files)
        {
            var item = node as JsonObject ?? throw new InvalidDataException("File binding must be an object.");
            RequireOnly(item, "file binding", "path", "before_sha256", "after_sha256");
            var path = RequiredText(item, "path");
            var before = NormalizeHash(RequiredText(item, "before_sha256"));
            var after = NormalizeHash(RequiredText(item, "after_sha256"));
            var withinCandidate = IsPathWithin(path, candidateRoot);
            if (requireUnchanged && withinCandidate)
                throw new InvalidDataException("Production file is inside candidate_root: " + path);
            if (!requireUnchanged && !withinCandidate)
                throw new InvalidDataException("Candidate file is outside candidate_root: " + path);
            if (requireUnchanged && !StringComparer.Ordinal.Equals(before, after))
                throw new InvalidDataException("Production hash changed: " + path);
        }
        return files.Count;
    }

    private static JsonNode? Resolve(JsonNode root, string pointer)
    {
        if (pointer == "")
            return root;
        if (!pointer.StartsWith("/", StringComparison.Ordinal))
            throw new InvalidDataException("JSON pointer must start with '/'.");
        JsonNode? current = root;
        foreach (var raw in pointer[1..].Split('/'))
        {
            var token = raw.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            current = current switch
            {
                JsonObject obj when obj.TryGetPropertyValue(token, out var value) => value,
                JsonArray array when int.TryParse(token, out var index) && index >= 0 && index < array.Count => array[index],
                _ => throw new InvalidDataException("JSON pointer does not resolve: " + pointer)
            };
        }
        return current;
    }

    private static bool IsAbsoluteNativePath(string path) => Path.IsPathRooted(path) || (path.Length > 3 && char.IsLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/'));
    private static bool IsPathWithin(string path, string root)
    {
        var normalizedPath = path.Replace('/', '\\').TrimEnd('\\');
        var normalizedRoot = root.Replace('/', '\\').TrimEnd('\\');
        return normalizedPath.StartsWith(normalizedRoot + "\\", StringComparison.OrdinalIgnoreCase);
    }
    private static string NormalizeHash(string value)
    {
        RequireQualifiedHash(value, "sha256");
        return value[7..];
    }
    private static void RequireQualifiedHash(string value, string name)
    {
        if (!value.StartsWith("sha256:", StringComparison.Ordinal) || value.Length != 71 || value[7..].Any(c => !Uri.IsHexDigit(c) || char.IsUpper(c)))
            throw new InvalidDataException(name + " must be a lowercase qualified SHA-256.");
    }
    private static string RequiredText(JsonObject value, string name) => value[name]?.GetValue<string>() is { Length: > 0 } text ? text : throw new InvalidDataException(name + " is required.");
    private static void RequireString(JsonObject value, string name, string expected)
    {
        if (!StringComparer.Ordinal.Equals(RequiredText(value, name), expected))
            throw new InvalidDataException($"{name} must be {expected}.");
    }
    private static void RequireOnly(JsonObject value, string context, params string[] allowed)
    {
        var names = allowed.ToHashSet(StringComparer.Ordinal);
        var unknown = value.Select(pair => pair.Key).Where(key => !names.Contains(key)).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0)
            throw new InvalidDataException(context + " has unknown fields: " + string.Join(", ", unknown));
    }
}
