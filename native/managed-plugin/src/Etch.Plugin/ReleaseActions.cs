using System.Security.Cryptography;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using DXP;

namespace Etch.Plugin;

internal static class ReleaseActions
{
    internal static object Run(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "release.run params", "run_id", "project_path", "path", "output_directory", "output_kind", "output_medium", "variant_name", "document_paths", "library_paths", "plan_hash", "expected_paths", "expected_products", "artifact_path");
        var runId = RequiredString(parameters, "run_id");
        var projectPath = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "project_path"));
        var outjobPath = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "path"));
        var outputDirectory = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "output_directory"));
        var artifactPath = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "artifact_path"));
        if (Path.GetFullPath(artifactPath).StartsWith(Path.GetFullPath(outputDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "RELEASE_RECEIPT_INSIDE_ARTIFACT_ROOT", "artifact_path must be outside output_directory.");
        if (Directory.Exists(outputDirectory) && Directory.EnumerateFileSystemEntries(outputDirectory).Any())
            throw new ApiException(409, "RELEASE_ROOT_NOT_EMPTY", "A native release requires a dedicated empty output_directory so stale artifacts cannot be admitted.", new
            {
                output_directory = outputDirectory
            });
        Directory.CreateDirectory(outputDirectory);
        var documentPaths = Paths(parameters, "document_paths");
        var libraryPaths = Paths(parameters, "library_paths");
        if (!documentPaths.Contains(projectPath, StringComparer.OrdinalIgnoreCase))
            throw new ApiException(400, "PROJECT_HASH_NOT_DECLARED", "document_paths must include project_path.");
        var planHash = RequiredQualifiedHash(parameters, "plan_hash");
        var (expectedPaths, expectedEntries) = ExpectedEntries(parameters);
        if (expectedPaths.Length == 0 || expectedPaths.Distinct(StringComparer.Ordinal).Count() != expectedPaths.Length)
            throw new ApiException(400, "EXPECTED_PATHS_INVALID", "expected_paths must be nonempty and unique.");
        if (!parameters.TryGetProperty("expected_products", out var expectedProductsElement) || expectedProductsElement.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "EXPECTED_PRODUCTS_REQUIRED", "expected_products must be an array.");
        var expectedProducts = JsonNode.Parse(expectedProductsElement.GetRawText())!.AsArray();
        var started = DateTimeOffset.UtcNow;

        var validationParameters = JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath,
            path = outjobPath
        }, JsonOptions.Default);
        object validation;
        using (Prof.Span("release.validate"))
            validation = OutJobActions.Validate(client, validationParameters);
        using var validationDocument = JsonDocument.Parse(JsonSerializer.Serialize(validation, JsonOptions.Default));
        if (!validationDocument.RootElement.GetProperty("release_ready").GetBoolean())
            throw new ApiException(422, "OUTJOB_RELEASE_PREFLIGHT_FAILED", "The native OutJob model contains unresolved project, source, page or container compatibility.", validation);
        var outjobHash = "sha256:" + HashFile(outjobPath);
        var validationHash = "sha256:" + CanonicalJson.Hash(validationDocument.RootElement);

        var runParameters = new Dictionary<string, object?>
        {
            ["project_path"] = projectPath,
            ["path"] = outjobPath,
            ["output_directory"] = outputDirectory,
            ["output_kind"] = RequiredString(parameters, "output_kind"),
            ["output_medium"] = RequiredString(parameters, "output_medium"),
            ["overwrite_existing"] = true,
            ["open_output"] = false
        };
        if (JsonFields.String(parameters, "variant_name") is { } variant)
            runParameters["variant_name"] = variant;
        object nativeResult;
        using (Prof.Span("release.generate"))
            nativeResult = OutJobActions.Run(client, JsonSerializer.SerializeToElement(runParameters, JsonOptions.Default));
        using var profLedger = Prof.Span("release.ledger");
        using var resultDocument = JsonDocument.Parse(JsonSerializer.Serialize(nativeResult, JsonOptions.Default));
        var freshPaths = resultDocument.RootElement.GetProperty("files").EnumerateArray().Select(file => NormalizeRelative(Path.GetRelativePath(outputDirectory, file.GetProperty("path").GetString()!))).Order(StringComparer.Ordinal).ToArray();
        if (!freshPaths.SequenceEqual(expectedPaths.Order(StringComparer.Ordinal), StringComparer.Ordinal))
            throw new ApiException(422, "RELEASE_FRESH_SET_MISMATCH", "Fresh native outputs do not exactly match expected_paths.", new
            {
                expected = expectedPaths.Order(StringComparer.Ordinal).ToArray(),
                actual = freshPaths
            });

        var ledgerRequest = new JsonObject
        {
            ["schema"] = "org.etch.release-artifact-request",
            ["version"] = DesignMerkle.Version,
            ["run_id"] = runId,
            ["source"] = new JsonObject
            {
                ["document_hashes"] = HashObject(documentPaths),
                ["library_hashes"] = HashObject(libraryPaths),
                ["plan_hash"] = planHash,
                ["provider_fingerprint"] = "sha256:" + HashFile(typeof(ReleaseActions).Assembly.Location)
            },
            ["generator"] = new JsonObject
            {
                ["identity"] = $"{RequiredString(parameters, "output_medium")}:{RequiredString(parameters, "output_kind")}",
                ["settings_hash"] = validationHash,
                ["outjob_hash"] = outjobHash
            },
            ["variant"] = JsonFields.String(parameters, "variant_name"),
            ["artifact_root"] = outputDirectory,
            ["started_utc"] = started.ToString("O"),
            ["finished_utc"] = DateTimeOffset.UtcNow.ToString("O"),
            ["expected_paths"] = expectedEntries
        };
        JsonObject manifest;
        try
        {
            manifest = ReleaseArtifacts.BuildManifest(ledgerRequest, expectedProducts);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException) { throw new ApiException(422, "RELEASE_ARTIFACT_VALIDATION_FAILED", error.Message); }
        var receipt = new
        {
            schema = "org.etch.native-release-receipt",
            version = DesignMerkle.Version,
            status = "passed",
            run_id = runId,
            preflight = validation,
            native_generation = nativeResult,
            manifest
        };
        return InspectionArtifacts.Complete(JsonSerializer.SerializeToElement(new
        {
            artifact_path = artifactPath
        }, JsonOptions.Default), receipt);
    }

    private static JsonObject HashObject(string[] paths)
    {
        var result = new JsonObject();
        foreach (var path in paths.OrderBy(value => value, StringComparer.OrdinalIgnoreCase))
            result[path.Replace('\\', '/')] = "sha256:" + HashFile(path);
        return result;
    }
    private static string[] Paths(JsonElement parameters, string name) => Strings(parameters, name).Select(path => { var allowed = ServerConfig.Load().RequireAllowedPath(path); if (!File.Exists(allowed)) throw new ApiException(404, "RELEASE_SOURCE_NOT_FOUND", allowed); return allowed; }).ToArray();
    private static string[] Strings(JsonElement parameters, string name)
    {
        if (!parameters.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "FIELD_REQUIRED", name);
        return value.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "INVALID_FIELD_TYPE", name + " must contain strings.")).ToArray();
    }
    /// <summary>expected_paths: each entry a relative path or {"path": ..., "allow_empty": true} (a declared-empty
    /// artifact, recorded so in the ledger; every other zero-byte artifact still fails the release).</summary>
    private static (string[] Paths, JsonArray Entries) ExpectedEntries(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("expected_paths", out var value) || value.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "FIELD_REQUIRED", "expected_paths");
        var paths = new List<string>();
        var entries = new JsonArray();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
            {
                var path = NormalizeRelative(item.GetString()!);
                paths.Add(path);
                entries.Add(JsonValue.Create(path));
                continue;
            }
            if (item.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "INVALID_FIELD_TYPE", "expected_paths must contain strings or {\"path\", \"allow_empty\"} objects.");
            JsonFields.Only(item, "expected_paths entry", "path", "allow_empty");
            var entryPath = NormalizeRelative(RequiredString(item, "path"));
            var allowEmpty = item.TryGetProperty("allow_empty", out var flag) && flag.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new ApiException(400, "INVALID_FIELD_TYPE", "allow_empty must be a boolean.")
            };
            paths.Add(entryPath);
            entries.Add(allowEmpty ? new JsonObject { ["path"] = entryPath, ["allow_empty"] = true } : JsonValue.Create(entryPath));
        }
        return (paths.ToArray(), entries);
    }

    private static string NormalizeRelative(string value)
    {
        var normalized = value.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(normalized) || Path.IsPathRooted(normalized) || normalized.Split('/').Any(part => part is "" or "." or ".."))
            throw new ApiException(400, "EXPECTED_PATH_INVALID", value);
        return normalized;
    }
    private static string RequiredQualifiedHash(JsonElement value, string name)
    {
        var result = RequiredString(value, name);
        if (!result.StartsWith("sha256:", StringComparison.Ordinal) || result.Length != 71 || !result[7..].All(char.IsAsciiHexDigit) || result[7..] != result[7..].ToLowerInvariant())
            throw new ApiException(400, "HASH_INVALID", name);
        return result;
    }
    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);
    private static string RequiredString(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
}
