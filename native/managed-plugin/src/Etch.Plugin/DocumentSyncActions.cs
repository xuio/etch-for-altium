using System.Text.Json;
using System.Security.Cryptography;
using System.IO;
using Etch.ProviderData;

namespace Etch.Plugin;

internal static class DocumentSyncActions
{
    internal static object Contract(JsonElement parameters)
    {
        JsonFields.Only(parameters, "sync.document.contract params", "path");
        if (!parameters.TryGetProperty("path", out var pathValue))
            return ManagedDocumentSyncContract.Describe();
        if (pathValue.ValueKind != JsonValueKind.String)
            throw new ApiException(400, "PATH_INVALID", "sync.document.contract params.path must be a string.");
        var path = ServerConfig.Load().RequireAllowedPath(pathValue.GetString()!);
        return ManagedDocumentSyncContract.Describe(path);
    }

    internal static object ProbeSelfWrite(JsonElement parameters)
    {
        JsonFields.Only(parameters, "sync.self_write_guard.probe params", "path");
        if (!parameters.TryGetProperty("path", out var pathValue) || pathValue.ValueKind != JsonValueKind.String)
            throw new ApiException(400, "PATH_REQUIRED", "sync.self_write_guard.probe requires string params.path.");
        var path = ServerConfig.Load().RequireAllowedPath(pathValue.GetString()!);
        if (!File.Exists(path))
            throw new ApiException(404, "DOCUMENT_NOT_FOUND", path);
        var before = Hash(path);
        var beforeActive = EtchSelfWriteGuard.IsActive;
        bool insideActive;
        using (EtchSelfWriteGuard.BeginSelfSave())
            insideActive = EtchSelfWriteGuard.IsActive;
        var afterActive = EtchSelfWriteGuard.IsActive;
        EtchSelfWriteGuard.Note(path);
        var hashMatched = EtchSelfWriteGuard.IsSelfWrite(path);
        var after = Hash(path);
        if (!string.Equals(before, after, StringComparison.Ordinal))
            throw new ApiException(422, "SELF_WRITE_PROBE_MUTATED_FILE", path);
        return new
        {
            status = "passed",
            path,
            before_active = beforeActive,
            inside_lease_active = insideActive,
            after_dispose_active = afterActive,
            recorded_hash_suppresses_reentry = hashMatched,
            native_sha256_before = before,
            native_sha256_after = after,
            file_mutated = false,
            authority = "shared ProviderData EtchSelfWriteGuard depth lease plus exact file-hash note"
        };
    }

    internal static object ProbeMutationGuard(JsonElement parameters)
    {
        JsonFields.Only(parameters, "sync.mutation_guard.probe params", "path");
        if (!parameters.TryGetProperty("path", out var pathValue) || pathValue.ValueKind != JsonValueKind.String)
            throw new ApiException(400, "PATH_REQUIRED", "sync.mutation_guard.probe requires string params.path.");
        var path = ServerConfig.Load().RequireAllowedPath(pathValue.GetString()!);
        if (!File.Exists(path))
            throw new ApiException(404, "DOCUMENT_NOT_FOUND", path);
        var before = Hash(path);
        if (!EtchSelfWriteGuard.IsActive)
            throw new ApiException(500, "MUTATION_GUARD_NOT_ACTIVE", "Dispatcher did not establish the central self-write lease.");
        var after = Hash(path);
        return new
        {
            status = "passed",
            path,
            inside_dispatcher_self_write_lease = true,
            native_sha256_before = before,
            native_sha256_after = after,
            file_mutated = false,
            authority = "central MainThreadDispatcher mutation lease; post-action exact-hash note is performed by the host"
        };
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
