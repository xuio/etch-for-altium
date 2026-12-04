using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>Portable hashing and review-queue projection for the single-snapshot project review pipeline.</summary>
public static class ProjectReviewCore
{
    public const string ReportSchema = "org.etch.project-review-report";
    public const string QueueSchema = "org.etch.design-review-queue";
    public const string Version = "1.0.0";
    public static readonly string ProviderFingerprint = ProviderDocuments.QualifiedHash(new JsonObject
    {
        ["provider"] = "org.etch.project-review-core",
        ["version"] = Version,
        ["contract"] = "one-project-resolution,one-native-compile,shared-compiled-snapshot,portable-primary-hash,content-addressed-side-artifacts"
    });
    public static readonly string LegacyProviderFingerprint = ProviderDocuments.QualifiedHash(new JsonObject
    {
        ["provider"] = "org.etch.project-review-core",
        ["version"] = Version,
        ["contract"] = "one-project-resolution,one-native-compile,shared-compiled-snapshot,portable-primary-hash,hash-bound-side-artifacts"
    });
    private static readonly string[] RequiredConsumers = ["messages", "sync", "drc", "captures", "review-queue"];
    private static readonly string[] RequiredGates = ["design-check", "messages", "sync", "drc", "captures", "review-queue"];

    public static JsonObject BuildQueue(JsonObject designReport, JsonObject visualManifest, string outputJson, string outputHtml)
    {
        VerifyDesignReport(designReport);
        var source = Object(visualManifest, "source");
        var render = Object(visualManifest, "render");
        var sourcePath = Required(source, "path");
        var sourceHash = Qualified(Required(source, "sha256"));
        var requested = (designReport["capture_requests"] as JsonArray ?? []).OfType<JsonObject>()
            .ToDictionary(value => Required(value, "path"), value => Required(value, "source_sha256"), StringComparer.OrdinalIgnoreCase);
        if (!requested.TryGetValue(sourcePath, out var expected) || Qualified(expected) != sourceHash)
            throw new InvalidDataException("visual manifest is not selected by the design-check report or has a stale source hash");
        var queueRoot = Path.GetDirectoryName(Path.GetFullPath(outputJson))!;
        var captures = new JsonArray();
        foreach (var row in (render["captures"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var path = Required(row, "path");
            if (!File.Exists(path))
                throw new FileNotFoundException("native capture is missing", path);
            var actual = "sha256:" + HashFile(path);
            var supplied = Qualified(Required(row, "sha256"));
            if (actual != supplied)
                throw new InvalidDataException("native capture hash mismatch: " + path);
            var relative = Path.GetRelativePath(queueRoot, Path.GetFullPath(path)).Replace('\\', '/');
            captures.Add(new JsonObject
            {
                ["document_sha256"] = sourceHash,
                ["view"] = row["view"]?.DeepClone(),
                ["layer"] = row["layer"]?.DeepClone(),
                ["relative_path"] = relative,
                ["sha256"] = actual,
                ["stable"] = row["stable"]?.DeepClone()
            });
        }
        var messages = Object(designReport, "messages")["messages"] as JsonArray ?? [];
        var findings = designReport["findings"] as JsonArray ?? [];
        var queue = new JsonObject
        {
            ["schema"] = QueueSchema,
            ["version"] = Version,
            ["report_hash"] = Required(designReport, "content_hash"),
            ["status"] = findings.Count == 0 ? "ready" : "attention",
            ["findings"] = findings.DeepClone(),
            ["messages"] = messages.DeepClone(),
            ["cross_document"] = new JsonObject { { "sync", designReport["eco_sync"]?.DeepClone() }, { "pcb_mba", designReport["mba_sync"]?.DeepClone() } },
            ["captures"] = captures,
            ["waivers"] = (designReport["mba_validation"]?["findings"] as JsonArray)?.DeepClone() ?? new JsonArray(),
            ["authority"] = "shared .NET projection of hash-verified native diagnostics and native Altium captures; no UI-focus identity"
        };
        queue["content_hash"] = ProviderDocuments.QualifiedHash(queue);
        ProviderDocuments.Write(outputJson, queue);
        File.WriteAllText(outputHtml, Html(queue), new UTF8Encoding(false));
        return queue;
    }

    public static JsonObject StampReport(JsonObject report)
    {
        report["schema"] = ReportSchema;
        report["version"] = Version;
        report["provider_fingerprint"] = ProviderFingerprint;
        report["content_hash"] = ProviderDocuments.QualifiedHash(CanonicalPayload(report));
        return VerifyReport(report);
    }

    public static JsonObject VerifyReport(JsonObject report)
    {
        if (Required(report, "schema") != ReportSchema || Required(report, "version") != Version)
            throw new InvalidDataException("unsupported project-review report schema/version");
        var fingerprint = Required(report, "provider_fingerprint");
        if (fingerprint != ProviderFingerprint && fingerprint != LegacyProviderFingerprint)
            throw new InvalidDataException("project-review provider fingerprint mismatch");
        if (report["artifact_set"] is not null && fingerprint != ProviderFingerprint)
            throw new InvalidDataException("content-addressed project review requires the current provider fingerprint");
        var pipeline = Object(report, "pipeline");
        if (Int(pipeline, "project_resolution_count") != 1 || Int(pipeline, "compile_count") != 1)
            throw new InvalidDataException("project review must resolve and compile exactly once");
        var pcbOpenCount = Int(pipeline, "pcb_document_open_count");
        var pcbAlreadyOpen = pipeline["pcb_document_already_open"]?.GetValue<bool>() ?? throw new InvalidDataException("project review PCB open provenance is required");
        if (pcbOpenCount is < 0 or > 1 || pcbAlreadyOpen != (pcbOpenCount == 0))
            throw new InvalidDataException("project review PCB open provenance is inconsistent");
        if (pipeline["source_unchanged"]?.GetValue<bool>() != true || pipeline["compiled_snapshot_reused"]?.GetValue<bool>() != true)
            throw new InvalidDataException("project review did not prove one unchanged shared compiled snapshot");
        var consumers = (pipeline["compiled_snapshot_consumers"] as JsonArray ?? []).Select(value => value?.GetValue<string>() ?? "").ToHashSet(StringComparer.Ordinal);
        if (!consumers.SetEquals(RequiredConsumers))
            throw new InvalidDataException("project review compiled-snapshot consumers are incomplete");
        var gates = report["gates"] as JsonArray ?? throw new InvalidDataException("project review gates are required");
        var names = gates.OfType<JsonObject>().Select(value => Required(value, "name")).ToHashSet(StringComparer.Ordinal);
        if (!names.SetEquals(RequiredGates) || gates.OfType<JsonObject>().Any(value => Required(value, "execution_status") != "succeeded"))
            throw new InvalidDataException("project review gate execution is incomplete");
        var supplied = Required(report, "content_hash");
        var actual = ProviderDocuments.QualifiedHash(CanonicalPayload(report));
        if (supplied != actual)
            throw new InvalidDataException($"project-review content hash mismatch: supplied={supplied} actual={actual}");
        return report;
    }

    public static JsonObject CanonicalPayload(JsonObject report)
    {
        var value = new JsonObject
        {
            ["schema"] = report["schema"]?.DeepClone(),
            ["version"] = report["version"]?.DeepClone(),
            ["provider_fingerprint"] = report["provider_fingerprint"]?.DeepClone(),
            ["status"] = report["status"]?.DeepClone(),
            ["bindings"] = report["bindings"]?.DeepClone(),
            ["compiled_snapshot"] = report["compiled_snapshot"]?.DeepClone(),
            ["pipeline"] = report["pipeline"]?.DeepClone(),
            ["gates"] = report["gates"]?.DeepClone(),
            ["performance"] = report["performance"]?.DeepClone()
        };
        if (report["artifact_set"] is JsonNode artifacts)
            value["artifact_set"] = artifacts.DeepClone();
        RejectLocalMetadata(value, "$");
        return value;
    }

    private static void VerifyDesignReport(JsonObject report)
    {
        if (Required(report, "schema") != "org.etch.design-check-report" || Required(report, "version") != DesignMerkle.Version)
            throw new InvalidDataException("unsupported design-check report");
        var expected = DesignMerkle.QualifiedHash(report);
        if (Required(report, "content_hash") != expected)
            throw new InvalidDataException("design-check report hash mismatch");
    }
    private static void RejectLocalMetadata(JsonNode? value, string location)
    {
        if (value is JsonObject obj)
            foreach (var pair in obj)
            {
                var key = pair.Key.ToLowerInvariant();
                if (key.Contains("path", StringComparison.Ordinal) || key.Contains("host", StringComparison.Ordinal) || key.Contains("mtime", StringComparison.Ordinal) || key.Contains("process", StringComparison.Ordinal) || key.Contains("session", StringComparison.Ordinal) || key.Contains("address", StringComparison.Ordinal))
                    throw new InvalidDataException($"machine-local field is forbidden in project-review canonical payload: {location}.{pair.Key}");
                RejectLocalMetadata(pair.Value, location + "." + pair.Key);
            }
        else if (value is JsonArray array)
            for (var index = 0; index < array.Count; index++)
                RejectLocalMetadata(array[index], location + "[" + index + "]");
    }
    private static string Html(JsonObject queue)
    {
        var findings = string.Join("", (queue["findings"] as JsonArray ?? []).OfType<JsonObject>().Select(value => $"<tr><td>{H(value["code"])}</td><td>{H(value["scope"])}</td><td>{H(value["count"])}</td></tr>"));
        var captures = string.Join("", (queue["captures"] as JsonArray ?? []).OfType<JsonObject>().Select(value => $"<figure><img loading='lazy' src='{WebUtility.HtmlEncode(Required(value, "relative_path"))}'><figcaption>{H(value["view"] ?? value["layer"])}</figcaption></figure>"));
        return "<!doctype html><meta charset='utf-8'><title>etch project review</title><style>body{font:14px system-ui;margin:24px;background:#111;color:#eee}table{border-collapse:collapse;width:100%}td,th{border:1px solid #555;padding:6px}figure{display:inline-block;width:46%;vertical-align:top}img{max-width:100%;background:white}code{color:#9ee}</style>" + $"<h1>Project review</h1><p><code>{H(queue["content_hash"])}</code></p><table><tr><th>Code</th><th>Scope</th><th>Count</th></tr>{findings}</table><section>{captures}</section>";
    }
    private static string H(JsonNode? value) => WebUtility.HtmlEncode(value?.ToJsonString().Trim('"') ?? "");
    private static JsonObject Object(JsonObject value, string name) => value[name] as JsonObject ?? throw new InvalidDataException(name + " object is required");
    private static string Required(JsonObject value, string name) => value[name]?.GetValue<string>() is { Length: > 0 } text ? text : throw new InvalidDataException(name + " is required");
    private static int Int(JsonObject value, string name) => value[name]?.GetValue<int>() ?? throw new InvalidDataException(name + " integer is required");
    private static string Qualified(string value) => value.StartsWith("sha256:", StringComparison.Ordinal) ? value : "sha256:" + value;
    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
