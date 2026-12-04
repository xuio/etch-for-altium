using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>Altium-free composition of already-authoritative project state evidence.</summary>
public static class ProjectStatusCore
{
    public const string InputSchema = "org.etch.project-status-input";
    public const string ReportSchema = "org.etch.project-status";
    public const string Version = "0.1.0";

    public static JsonObject Build(JsonObject input, bool cachedOnly = false)
    {
        RequireSchema(input);
        var project = input["project"] as JsonObject ?? throw new InvalidDataException("project object is required");
        Only(project, "project", "id", "path");
        var projectId = Required(project, "id");
        var resourceRows = new JsonArray();
        var advisoryResources = new JsonArray();
        var resources = Objects(input, "resources").ToArray();
        var resourceIds = UniqueIds(resources, "resource");
        var nativeReads = 0;
        var drift = 0;
        var blocked = 0;
        var unknown = 0;
        foreach (var resource in resources.OrderBy(value => Required(value, "id"), StringComparer.Ordinal))
        {
            Only(resource, "resource", "id", "kind", "native_path", "mirror_path", "mirror_native_sha256", "plan_path", "freshness_path", "last_apply_path", "last_approval_path");
            var id = Required(resource, "id");
            var kind = Required(resource, "kind");
            var nativePath = Optional(resource, "native_path");
            var mirrorPath = Optional(resource, "mirror_path");
            var mirror = ReadOptional(mirrorPath);
            var freshness = ReadOptional(Optional(resource, "freshness_path"));
            var plan = ReadOptional(Optional(resource, "plan_path"));
            var directNative = !cachedOnly && nativePath is not null && File.Exists(nativePath) ? QualifiedFileHash(nativePath) : null;
            if (directNative is not null)
                nativeReads++;
            var cachedNative = UniqueString(freshness, "native_sha256");
            cachedNative = cachedNative is null ? null : Qualified(cachedNative);
            var actualNative = directNative ?? cachedNative;
            var nativeHashSource = directNative is not null ? "native-file" : cachedNative is not null ? "cached-freshness" : "unknown";
            var expectedNative = Optional(resource, "mirror_native_sha256") ?? UniqueString(mirror, "native_sha256") ?? UniqueString(freshness, "native_sha256");
            expectedNative = expectedNative is null ? null : Qualified(expectedNative);
            var nativeMirror = actualNative is null || expectedNative is null ? "unknown" : actualNative == expectedNative ? "current" : "stale";
            var freshnessState = FreshnessState(freshness, actualNative, expectedNative);
            var planState = PlanState(plan, out var changeCount, out var blockerCount);
            var state = blockerCount > 0 ? "blocked" : nativeMirror == "stale" || freshnessState == "stale" || planState == "drift" ? "drift" : nativeMirror == "current" && freshnessState != "stale" && planState == "clean" ? "clean" : "unknown";
            if (state == "blocked")
                blocked++;
            else if (state == "drift")
                drift++;
            else if (state == "unknown")
                unknown++;
            resourceRows.Add(new JsonObject
            {
                ["row_id"] = RowId(projectId, "resource", id),
                ["id"] = id,
                ["kind"] = kind,
                ["state"] = state,
                ["native_vs_mirror"] = nativeMirror,
                ["freshness"] = freshnessState,
                ["plan_state"] = planState,
                ["actual_native_sha256"] = actualNative,
                ["mirror_native_sha256"] = expectedNative,
                ["plan_change_count"] = changeCount,
                ["plan_blocker_count"] = blockerCount,
                ["mirror_content_hash"] = DeclaredHash(mirror),
                ["plan_content_hash"] = DeclaredHash(plan),
                ["last_apply"] = EvidenceSummary(ReadOptional(Optional(resource, "last_apply_path"))),
                ["last_approval"] = EvidenceSummary(ReadOptional(Optional(resource, "last_approval_path")))
            });
            advisoryResources.Add(new JsonObject { { "id", id }, { "native_hash_source", nativeHashSource }, { "native_path", nativePath }, { "mirror_path", mirrorPath }, { "plan_path", Optional(resource, "plan_path") }, { "freshness_path", Optional(resource, "freshness_path") }, { "last_apply_path", Optional(resource, "last_apply_path") }, { "last_approval_path", Optional(resource, "last_approval_path") } });
        }
        var syncRows = new JsonArray();
        var syncDrift = 0;
        var syncEntries = Objects(input, "sync").ToArray();
        _ = UniqueIds(syncEntries, "sync");
        foreach (var entry in syncEntries.OrderBy(value => Required(value, "id"), StringComparer.Ordinal))
        {
            Only(entry, "sync entry", "id", "artifact_path", "resource_ids");
            var id = Required(entry, "id");
            var artifact = SyncResultCore.Verify(ReadRequired(Required(entry, "artifact_path")));
            RequireKnownResources(entry, resourceIds);
            var inSync = artifact["in_sync"]!.GetValue<bool>();
            if (!inSync)
                syncDrift++;
            syncRows.Add(new JsonObject { { "row_id", RowId(projectId, "sync", id) }, { "id", id }, { "state", inSync ? "in-sync" : "out-of-sync" }, { "difference_count", artifact["difference_count"]!.DeepClone() }, { "content_hash", artifact["content_hash"]!.DeepClone() }, { "resource_ids", Strings(entry, "resource_ids") } });
        }
        var cacheRows = StateRows(projectId, "cache", Objects(input, "caches").ToArray(), resourceIds, out var invalidCaches, out var unknownCaches);
        var calibrationRows = StateRows(projectId, "calibration", Objects(input, "calibrations").ToArray(), resourceIds, out var invalidCalibrations, out var unknownCalibrations);
        var overall = blocked > 0 ? "blocked" : drift + syncDrift + invalidCaches + invalidCalibrations > 0 ? "drift" : unknown + unknownCaches + unknownCalibrations > 0 ? "incomplete" : "clean";
        var canonical = new JsonObject
        {
            ["project_id"] = projectId,
            ["status"] = overall,
            ["resources"] = resourceRows,
            ["sync"] = syncRows,
            ["caches"] = cacheRows,
            ["calibrations"] = calibrationRows,
            ["summary"] = new JsonObject { { "resource_count", resourceRows.Count }, { "clean_resource_count", resourceRows.OfType<JsonObject>().Count(value => value["state"]?.GetValue<string>() == "clean") }, { "drift_resource_count", drift }, { "blocked_resource_count", blocked }, { "unknown_resource_count", unknown }, { "out_of_sync_count", syncDrift }, { "invalid_cache_count", invalidCaches }, { "unknown_cache_count", unknownCaches }, { "invalid_calibration_count", invalidCalibrations }, { "unknown_calibration_count", unknownCalibrations } }
        };
        var report = new JsonObject
        {
            ["schema"] = ReportSchema,
            ["version"] = Version,
            ["status"] = overall,
            ["canonical"] = canonical,
            ["content_hash"] = DesignMerkle.QualifiedHash(canonical),
            ["advisory"] = new JsonObject { { "generated_utc", DateTimeOffset.UtcNow.ToString("O") }, { "project_path", Optional(project, "path") }, { "resources", advisoryResources }, { "native_contact", new JsonObject { { "altium_object_model_access", false }, { "native_file_reads", nativeReads }, { "cached_only", cachedOnly }, { "authority", "cached evidence plus optional direct native-file SHA-256; no Altium process required" } } } }
        };
        return Verify(report);
    }

    public static JsonObject Verify(JsonObject report)
    {
        Only(report, "status report", "schema", "version", "status", "canonical", "content_hash", "advisory");
        if (Required(report, "schema") != ReportSchema || Required(report, "version") != Version)
            throw new InvalidDataException("Unsupported project-status schema/version.");
        var canonical = report["canonical"] as JsonObject ?? throw new InvalidDataException("canonical status payload is required");
        var expected = DesignMerkle.QualifiedHash(canonical);
        if (Required(report, "content_hash") != expected)
            throw new InvalidDataException("project-status content hash mismatch");
        var projectId = Required(canonical, "project_id");
        var resources = RequiredArray(canonical, "resources");
        var sync = RequiredArray(canonical, "sync");
        var caches = RequiredArray(canonical, "caches");
        var calibrations = RequiredArray(canonical, "calibrations");
        ValidateRows(projectId, "resource", resources);
        ValidateRows(projectId, "sync", sync);
        ValidateRows(projectId, "cache", caches);
        ValidateRows(projectId, "calibration", calibrations);
        AssertPortable(canonical);
        var clean = Count(resources, "state", "clean");
        var drift = Count(resources, "state", "drift");
        var blocked = Count(resources, "state", "blocked");
        var unknown = Count(resources, "state", "unknown");
        var outOfSync = Count(sync, "state", "out-of-sync");
        var invalidCaches = Count(caches, "state", "invalidated");
        var unknownCaches = Count(caches, "state", "unknown");
        var invalidCalibrations = Count(calibrations, "state", "invalidated");
        var unknownCalibrations = Count(calibrations, "state", "unknown");
        var summary = canonical["summary"] as JsonObject ?? throw new InvalidDataException("status summary is required");
        var expectedSummary = new JsonObject { { "resource_count", resources.Count }, { "clean_resource_count", clean }, { "drift_resource_count", drift }, { "blocked_resource_count", blocked }, { "unknown_resource_count", unknown }, { "out_of_sync_count", outOfSync }, { "invalid_cache_count", invalidCaches }, { "unknown_cache_count", unknownCaches }, { "invalid_calibration_count", invalidCalibrations }, { "unknown_calibration_count", unknownCalibrations } };
        if (!JsonNode.DeepEquals(summary, expectedSummary))
            throw new InvalidDataException("project-status summary mismatch");
        var derived = blocked > 0 ? "blocked" : drift + outOfSync + invalidCaches + invalidCalibrations > 0 ? "drift" : unknown + unknownCaches + unknownCalibrations > 0 ? "incomplete" : "clean";
        if (Required(report, "status") != derived || Required(canonical, "status") != derived)
            throw new InvalidDataException("project-status derived status mismatch");
        return report;
    }

    private static JsonArray StateRows(string projectId, string domain, JsonObject[] entries, HashSet<string> resourceIds, out int invalidCount, out int unknownCount)
    {
        var rows = new JsonArray();
        invalidCount = 0;
        unknownCount = 0;
        _ = UniqueIds(entries, domain);
        foreach (var entry in entries.OrderBy(value => Required(value, "id"), StringComparer.Ordinal))
        {
            Only(entry, domain + " entry", "id", "kind", "status_path", "resource_ids");
            RequireKnownResources(entry, resourceIds);
            var id = Required(entry, "id");
            var evidence = ReadRequired(Required(entry, "status_path"));
            var state = Validity(evidence);
            if (state == "invalidated")
                invalidCount++;
            else if (state == "unknown")
                unknownCount++;
            rows.Add(new JsonObject { { "row_id", RowId(projectId, domain, id) }, { "id", id }, { "kind", Required(entry, "kind") }, { "state", state }, { "status", evidence["status"]?.DeepClone() }, { "content_hash", DeclaredHash(evidence) }, { "raw_sha256", QualifiedFileHash(Required(entry, "status_path")) }, { "resource_ids", Strings(entry, "resource_ids") } });
        }
        return rows;
    }

    private static string Validity(JsonObject evidence)
    {
        if (evidence["invalidated"]?.GetValue<bool>() == true)
            return "invalidated";
        if (evidence["valid"] is JsonValue valid && valid.TryGetValue<bool>(out var validValue))
            return validValue ? "current" : "invalidated";
        if (evidence["auto_accept_enabled"] is JsonValue enabled && enabled.TryGetValue<bool>(out var enabledValue) && !enabledValue)
            return "invalidated";
        var status = evidence["status"]?.GetValue<string>()?.ToLowerInvariant();
        return status switch
        {
            "hit" or "valid" or "current" or "passed" or "verified" or "ready" or "calibrated" => "current",
            "stale" or "invalid" or "invalidated" or "expired" or "calibration-pending" or "blocked" or "failed" => "invalidated",
            _ => "unknown"
        };
    }

    private static string FreshnessState(JsonObject? evidence, string? actual, string? expected)
    {
        if (actual is not null && expected is not null && actual != expected)
            return "stale";
        var state = (evidence?["sync_state"] ?? evidence?["state"])?.GetValue<string>()?.ToLowerInvariant();
        return state switch
        {
            "fresh" or "self-write-suppressed" => "fresh",
            "stale" or "failed" or "error" or "stale-native-hash" => "stale",
            _ => evidence is null ? "unknown" : state ?? "unknown"
        };
    }

    private static string PlanState(JsonObject? plan, out int changes, out int blockers)
    {
        changes = 0;
        blockers = 0;
        if (plan is null)
            return "unknown";
        if (plan["summary"] is JsonObject summary)
        {
            changes = Int(summary, "change_count");
            blockers = Int(summary, "blocker_count");
        }
        if (plan["blockers"] is JsonArray blockerRows)
            blockers = Math.Max(blockers, blockerRows.Count);
        if (changes == 0 && plan["operations"] is JsonArray operations)
            changes = operations.OfType<JsonObject>().Count(row => row["action"]?.GetValue<string>() is not ("no-op" or "preserve" or null));
        if (plan["changed"] is JsonValue changed && changed.TryGetValue<bool>(out var changedValue) && changedValue)
            changes = Math.Max(1, changes);
        return blockers > 0 ? "blocked" : changes > 0 ? "drift" : "clean";
    }

    private static JsonNode? EvidenceSummary(JsonObject? value)
    {
        if (value is null)
            return null;
        return new JsonObject { { "schema", value["schema"]?.DeepClone() }, { "status", value["status"]?.DeepClone() }, { "content_hash", DeclaredHash(value) }, { "plan_hash", value["plan_hash"]?.DeepClone() }, { "tier", value["tier"]?.DeepClone() }, { "principal", value["principal"]?.DeepClone() ?? value["principal_identity"]?.DeepClone() }, { "recorded_utc", value["recorded_utc"]?.DeepClone() ?? value["applied_utc"]?.DeepClone() ?? value["decision_utc"]?.DeepClone() } };
    }
    private static string? DeclaredHash(JsonObject? value) => value?["content_hash"]?.GetValue<string>() ?? value?["plan_hash"]?.GetValue<string>();
    private static string? UniqueString(JsonObject? value, string key)
    {
        if (value is null)
            return null;
        var values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Walk(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                foreach (var pair in obj)
                {
                    if (pair.Key == key && pair.Value is JsonValue scalar && scalar.TryGetValue<string>(out var text))
                        values.Add(text);
                    Walk(pair.Value);
                }
            }
            else if (node is JsonArray array)
                foreach (var child in array)
                    Walk(child);
        }
        Walk(value);
        return values.Count switch
        {
            0 => null,
            1 => values.Single(),
            _ => throw new InvalidDataException($"Ambiguous {key} values in evidence")
        };
    }
    private static JsonArray Strings(JsonObject value, string name) => value[name] is JsonArray array ? new JsonArray(array.Select(node => node?.GetValue<string>() ?? throw new InvalidDataException(name + " values must be strings")).Order(StringComparer.Ordinal).Select(text => (JsonNode?)text).ToArray()) : new JsonArray();
    private static JsonArray RequiredArray(JsonObject value, string name) => value[name] as JsonArray ?? throw new InvalidDataException(name + " array is required");
    private static int Count(JsonArray rows, string key, string expected) => rows.OfType<JsonObject>().Count(value => value[key]?.GetValue<string>() == expected);
    private static void ValidateRows(string projectId, string domain, JsonArray rows)
    {
        string? prior = null;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.OfType<JsonObject>())
        {
            var id = Required(row, "id");
            if (!ids.Add(id))
                throw new InvalidDataException($"Duplicate {domain} status row: {id}");
            if (prior is not null && string.CompareOrdinal(prior, id) > 0)
                throw new InvalidDataException($"{domain} status rows are not deterministically ordered");
            prior = id;
            if (Required(row, "row_id") != RowId(projectId, domain, id))
                throw new InvalidDataException($"{domain} stable row identity mismatch: {id}");
        }
        if (rows.Count != ids.Count)
            throw new InvalidDataException(domain + " status rows must be objects");
    }
    private static void AssertPortable(JsonNode value)
    {
        void Walk(JsonNode? node, string? key = null)
        {
            if (key is not null && (key.Equals("path", StringComparison.OrdinalIgnoreCase) || key.EndsWith("_path", StringComparison.OrdinalIgnoreCase) || key.Contains("mtime", StringComparison.OrdinalIgnoreCase) || key.Contains("host", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("machine-local field in canonical status: " + key);
            if (node is JsonObject obj)
                foreach (var pair in obj)
                    Walk(pair.Value, pair.Key);
            else if (node is JsonArray array)
                foreach (var child in array)
                    Walk(child, key);
            else if (node is JsonValue scalar && scalar.TryGetValue<string>(out var text) && (text.StartsWith('/') || text.StartsWith("\\\\") || (text.Length > 2 && char.IsLetter(text[0]) && text[1] == ':' && (text[2] == '\\' || text[2] == '/'))))
                throw new InvalidDataException("filesystem path in canonical status");
        }
        Walk(value);
    }
    private static HashSet<string> UniqueIds(IEnumerable<JsonObject> rows, string domain)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
            if (!result.Add(Required(row, "id")))
                throw new InvalidDataException($"Duplicate {domain} id: {Required(row, "id")}");
        return result;
    }
    private static void RequireKnownResources(JsonObject entry, HashSet<string> known)
    {
        foreach (var value in Strings(entry, "resource_ids").Select(node => node!.GetValue<string>()))
            if (!known.Contains(value))
                throw new InvalidDataException("Unknown resource id: " + value);
    }
    private static IEnumerable<JsonObject> Objects(JsonObject input, string name) => input[name] is JsonArray rows ? rows.Select(node => node as JsonObject ?? throw new InvalidDataException(name + " entries must be objects")) : [];
    private static JsonObject ReadRequired(string path) => ReadOptional(path) ?? throw new FileNotFoundException("Status evidence not found", path);
    private static JsonObject? ReadOptional(string? path) => path is null ? null : File.Exists(path) ? ProviderDocuments.Read(path) : throw new FileNotFoundException("Status evidence not found", path);
    private static string QualifiedFileHash(string path)
    {
        using var stream = File.OpenRead(path);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string Qualified(string value)
    {
        var result = value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? value.ToLowerInvariant() : "sha256:" + value.ToLowerInvariant();
        if (result.Length != 71 || result[7..].Any(character => !Uri.IsHexDigit(character)))
            throw new InvalidDataException("Expected qualified SHA-256: " + value);
        return result;
    }
    private static string RowId(string projectId, string domain, string id) => DesignMerkle.QualifiedHash(new JsonObject { { "project_id", projectId }, { "domain", domain }, { "id", id } });
    private static int Int(JsonObject value, string name) => value[name] is JsonValue node && node.TryGetValue<int>(out var result) && result >= 0 ? result : 0;
    private static string Required(JsonObject value, string name) => value[name]?.GetValue<string>() is { Length: > 0 } text ? text : throw new InvalidDataException(name + " is required");
    private static string? Optional(JsonObject value, string name) => value[name]?.GetValue<string>();
    private static void RequireSchema(JsonObject input)
    {
        Only(input, "status input", "schema", "version", "project", "resources", "sync", "caches", "calibrations");
        if (Required(input, "schema") != InputSchema || Required(input, "version") != Version)
            throw new InvalidDataException("Unsupported project-status input schema/version.");
    }
    private static void Only(JsonObject value, string context, params string[] fields)
    {
        var allowed = fields.ToHashSet(StringComparer.Ordinal);
        var unknown = value.Select(pair => pair.Key).Where(key => !allowed.Contains(key)).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0)
            throw new InvalidDataException($"Unknown {context} fields: {string.Join(", ", unknown)}");
    }
}
