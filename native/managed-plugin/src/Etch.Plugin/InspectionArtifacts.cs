using System.Security.Cryptography;
using System.Text.Json;
using System.IO;

namespace Etch.Plugin;

internal static class InspectionArtifacts
{
    internal static object Complete(JsonElement parameters, object result)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_PARAMS", "Inspection parameters must be an object.");
        if (!parameters.TryGetProperty("artifact_path", out var value))
            return result;
        if (value.ValueKind != JsonValueKind.String)
            throw new ApiException(400, "INVALID_FIELD_TYPE", "artifact_path must be a string.");
        var path = ServerConfig.Load().RequireAllowedPath(value.GetString() ?? "");
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "INSPECTION_ARTIFACT_EXTENSION_INVALID", "Inspection artifacts must use a .json extension.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(result, JsonOptions.Indented);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return new
        {
            artifact = new
            {
                path,
                bytes = bytes.LongLength,
                sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                media_type = "application/json"
            },
            response_embedded = false,
            authority = "atomic allowlisted JSON inspection artifact"
        };
    }

    internal static (int Offset, int Limit) Page(JsonElement parameters, int defaultLimit = 500, int maximumLimit = 5000)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_PARAMS", "Inspection parameters must be an object.");
        var offset = JsonFields.Int(parameters, "page_offset", 0);
        var limit = JsonFields.Int(parameters, "page_limit", defaultLimit);
        if (offset < 0)
            throw new ApiException(400, "INVALID_PAGE_OFFSET", "page_offset must be non-negative.");
        if (limit < 1 || limit > maximumLimit)
            throw new ApiException(400, "INVALID_PAGE_LIMIT", $"page_limit must be between 1 and {maximumLimit}.");
        return (offset, limit);
    }
}
