using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;

namespace Etch.Plugin;

internal sealed record JobArtifact(string Id, string Name, string Path, long? Bytes, string Sha256, string MediaType, bool Exists);

/// <summary>Discovers only hash-bound files explicitly returned by one authenticated job.</summary>
internal static class JobArtifacts
{
    internal static JobArtifact[] List(ManagedJob job)
    {
        var found = new Dictionary<string, JobArtifact>(StringComparer.Ordinal);
        if (job.Result is not null)
            Walk(JsonSerializer.SerializeToElement(job.Result, JsonOptions.Default), found);
        if (job.Messages?.Artifact is { } message)
            Add(message.Path, message.Sha256, message.Bytes, message.MediaType, found);
        return found.Values.OrderBy(value => value.Name, StringComparer.OrdinalIgnoreCase).ThenBy(value => value.Id, StringComparer.Ordinal).ToArray();
    }

    internal static JobArtifact Resolve(ManagedJob job, string id)
        => Resolve(List(job), job.Id, id);

    internal static JobArtifact Resolve(IEnumerable<JobArtifact> artifacts, string jobId, string id)
    {
        var artifact = artifacts.SingleOrDefault(value => value.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
            ?? throw new ApiException(404, "JOB_ARTIFACT_NOT_FOUND", $"Artifact {id} is not attached to job {jobId}.");
        if (!artifact.Exists)
            throw new ApiException(404, "ARTIFACT_NOT_FOUND", artifact.Path);
        Authorize(artifact.Path);
        return artifact;
    }

    private static void Walk(JsonElement value, Dictionary<string, JobArtifact> found)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var properties = value.EnumerateObject().ToDictionary(item => item.Name, item => item.Value, StringComparer.OrdinalIgnoreCase);
            if (properties.TryGetValue("path", out var path) && path.ValueKind == JsonValueKind.String &&
               properties.TryGetValue("sha256", out var sha) && sha.ValueKind == JsonValueKind.String)
            {
                long? bytes = null;
                if (properties.TryGetValue("bytes", out var size) && size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out var count))
                    bytes = count;
                var media = properties.TryGetValue("media_type", out var type) && type.ValueKind == JsonValueKind.String ? type.GetString() : null;
                Add(path.GetString(), sha.GetString(), bytes, media, found);
            }
            foreach (var property in properties.Values)
                Walk(property, found);
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray())
                Walk(item, found);
    }

    private static void Add(string? supplied, string? suppliedHash, long? bytes, string? media, Dictionary<string, JobArtifact> found)
    {
        if (string.IsNullOrWhiteSpace(supplied) || string.IsNullOrWhiteSpace(suppliedHash) || suppliedHash.Length != 64 || suppliedHash.Any(value => !Uri.IsHexDigit(value)))
            return;
        string path;
        try
        {
            path = Path.GetFullPath(supplied);
        }
        catch { return; }
        var hash = suppliedHash.ToLowerInvariant();
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant() + "\n" + hash))).ToLowerInvariant()[..32];
        found[id] = new(id, Path.GetFileName(path), path, bytes, hash, media ?? MediaType(path), File.Exists(path));
    }

    private static void Authorize(string path)
    {
        try
        {
            ServerConfig.Load().RequireAllowedPath(path);
            return;
        }
        catch (ApiException) { }
        var internalRoot = Path.GetFullPath(Path.Combine(ServerConfig.Root, "message-artifacts")) + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(path);
        if (!candidate.StartsWith(internalRoot, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(403, "JOB_ARTIFACT_PATH_NOT_ALLOWED", "The job artifact is outside the configured and internal evidence roots.");
    }

    private static string MediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".json" => "application/json",
        ".html" => "text/html; charset=utf-8",
        ".pdf" => "application/pdf",
        ".txt" or ".log" => "text/plain; charset=utf-8",
        _ => "application/octet-stream"
    };
}
