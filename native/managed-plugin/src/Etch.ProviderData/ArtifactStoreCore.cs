using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

public sealed class ArtifactStoreException : Exception
{
    public string Code
    {
        get;
    }
    public ArtifactStoreException(string code, string message) : base(message) => Code = code;
}

/// <summary>Portable, content-addressed storage for large evidence artifacts.</summary>
public static class ArtifactStoreCore
{
    private sealed record PutOutcome(JsonObject Reference, bool Created);
    public const string ReferenceSchema = "org.etch.artifact-reference";
    public const string SetSchema = "org.etch.artifact-set";
    public const string Version = "1.0.0";

    public static JsonObject Put(string root, string sourcePath, string mediaType, string logicalKind)
        => PutWithDisposition(root, sourcePath, mediaType, logicalKind).Reference;

    private static PutOutcome PutWithDisposition(string root, string sourcePath, string mediaType, string logicalKind)
    {
        if (!File.Exists(sourcePath))
            throw new ArtifactStoreException("ARTIFACT_SOURCE_MISSING", sourcePath);
        if (string.IsNullOrWhiteSpace(mediaType) || string.IsNullOrWhiteSpace(logicalKind))
            throw new ArtifactStoreException("ARTIFACT_METADATA_INVALID", "media type and logical kind are required");
        var (hash, length) = Hash(sourcePath);
        var destination = ObjectPath(root, hash);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var created = false;
        if (File.Exists(destination))
            VerifyObject(destination, hash, length);
        else
        {
            var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(sourcePath, temporary, false);
                VerifyObject(temporary, hash, length);
                File.Move(temporary, destination, false);
                created = true;
            }
            catch (IOException) when (File.Exists(destination)) { VerifyObject(destination, hash, length); }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        return new PutOutcome(Reference(hash, length, mediaType, logicalKind), created);
    }

    public static JsonObject PutBytes(string root, ReadOnlySpan<byte> bytes, string mediaType, string logicalKind)
    {
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var destination = ObjectPath(root, hash);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (File.Exists(destination))
            VerifyObject(destination, hash, bytes.Length);
        else
        {
            var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, bytes.ToArray());
                VerifyObject(temporary, hash, bytes.Length);
                File.Move(temporary, destination, false);
            }
            catch (IOException) when (File.Exists(destination)) { VerifyObject(destination, hash, bytes.Length); }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        return Reference(hash, bytes.Length, mediaType, logicalKind);
    }

    public static string Resolve(string root, JsonObject reference)
    {
        var schema = reference["schema"]?.GetValue<string>();
        if (schema == ReferenceSchema)
        {
            if (reference["version"]?.GetValue<string>() != Version)
                throw new ArtifactStoreException("ARTIFACT_REFERENCE_VERSION_UNSUPPORTED", "unsupported artifact-reference version");
            _ = Required(reference, "media_type");
            _ = Required(reference, "logical_kind");
            var hash = Bare(Required(reference, "sha256"));
            var length = RequiredLong(reference, "bytes");
            var path = ObjectPath(root, hash);
            if (!File.Exists(path))
                throw new ArtifactStoreException("ARTIFACT_OBJECT_MISSING", path);
            VerifyObject(path, hash, length);
            return path;
        }
        if (schema is not null)
            throw new ArtifactStoreException("ARTIFACT_REFERENCE_SCHEMA_UNSUPPORTED", schema);
        // Compatibility reader for receipts written by older versions.
        var legacyPath = Required(reference, "path");
        if (!File.Exists(legacyPath))
            throw new ArtifactStoreException("LEGACY_ARTIFACT_MISSING", legacyPath);
        var expected = Bare(Required(reference, "sha256"));
        var expectedLength = reference["bytes"]?.GetValue<long>() ?? new FileInfo(legacyPath).Length;
        VerifyObject(legacyPath, expected, expectedLength);
        return legacyPath;
    }

    public static JsonObject BuildSet(string root, IEnumerable<(string Path, string MediaType, string LogicalKind)> artifacts)
    {
        var input = artifacts.ToArray();
        var references = new JsonArray();
        long logicalBytes = 0, newBytes = 0, reusedBytes = 0;
        var newObjects = 0;
        var reusedObjects = 0;
        foreach (var item in input)
        {
            var outcome = PutWithDisposition(root, item.Path, item.MediaType, item.LogicalKind);
            var reference = outcome.Reference;
            var length = reference["bytes"]!.GetValue<long>();
            logicalBytes += length;
            if (outcome.Created)
            {
                newObjects++;
                newBytes += length;
            }
            else
            {
                reusedObjects++;
                reusedBytes += length;
            }
            references.Add(reference);
        }
        var unique = references.OfType<JsonObject>().GroupBy(value => Required(value, "sha256"), StringComparer.Ordinal).Select(group => group.First()).ToArray();
        var storedBytes = unique.Sum(value => value["bytes"]!.GetValue<long>());
        var result = new JsonObject
        {
            ["schema"] = SetSchema,
            ["version"] = Version,
            ["artifact_count"] = references.Count,
            ["unique_object_count"] = unique.Length,
            ["logical_bytes"] = logicalBytes,
            ["unique_bytes"] = storedBytes,
            ["deduplicated_bytes"] = logicalBytes - storedBytes,
            ["dedup_ratio_basis_points"] = logicalBytes == 0 ? 0 : (long)Math.Round((logicalBytes - storedBytes) * 10000.0 / logicalBytes, MidpointRounding.AwayFromZero),
            ["new_object_count"] = newObjects,
            ["reused_object_count"] = reusedObjects,
            ["new_bytes"] = newBytes,
            ["reused_bytes"] = reusedBytes,
            ["store_write_ratio_basis_points"] = logicalBytes == 0 ? 0 : (long)Math.Round(newBytes * 10000.0 / logicalBytes, MidpointRounding.AwayFromZero),
            ["artifacts"] = references,
            ["authority"] = "raw-byte SHA-256 content addressing; immutable objects; no time-based expiry"
        };
        result["content_hash"] = ProviderDocuments.QualifiedHash(result);
        return result;
    }

    public static JsonObject VerifySet(string root, JsonObject set)
    {
        if (Required(set, "schema") != SetSchema || Required(set, "version") != Version)
            throw new ArtifactStoreException("ARTIFACT_SET_SCHEMA_UNSUPPORTED", "unsupported artifact-set schema/version");
        var supplied = Required(set, "content_hash");
        var clone = set.DeepClone().AsObject();
        clone.Remove("content_hash");
        var actual = ProviderDocuments.QualifiedHash(clone);
        if (!string.Equals(supplied, actual, StringComparison.Ordinal))
            throw new ArtifactStoreException("ARTIFACT_SET_HASH_MISMATCH", $"expected={supplied} actual={actual}");
        var references = (set["artifacts"]?.AsArray().OfType<JsonObject>() ?? throw new ArtifactStoreException("ARTIFACT_SET_INVALID", "artifacts array is required")).ToArray();
        foreach (var reference in references)
            Resolve(root, reference);
        var logicalBytes = references.Sum(value => RequiredLong(value, "bytes"));
        var unique = references.GroupBy(value => Required(value, "sha256"), StringComparer.Ordinal).Select(group => group.First()).ToArray();
        var uniqueBytes = unique.Sum(value => RequiredLong(value, "bytes"));
        var artifactCount = RequiredLong(set, "artifact_count");
        var newObjectCount = RequiredLong(set, "new_object_count");
        var reusedObjectCount = RequiredLong(set, "reused_object_count");
        var newBytes = RequiredLong(set, "new_bytes");
        var reusedBytes = RequiredLong(set, "reused_bytes");
        var dedupRatio = logicalBytes == 0 ? 0 : (long)Math.Round((logicalBytes - uniqueBytes) * 10000.0 / logicalBytes, MidpointRounding.AwayFromZero);
        var storeWriteRatio = logicalBytes == 0 ? 0 : (long)Math.Round(newBytes * 10000.0 / logicalBytes, MidpointRounding.AwayFromZero);
        if (artifactCount != references.Length || RequiredLong(set, "unique_object_count") != unique.Length || RequiredLong(set, "logical_bytes") != logicalBytes || RequiredLong(set, "unique_bytes") != uniqueBytes || RequiredLong(set, "deduplicated_bytes") != logicalBytes - uniqueBytes || RequiredLong(set, "dedup_ratio_basis_points") != dedupRatio || newObjectCount + reusedObjectCount != artifactCount || newBytes + reusedBytes != logicalBytes || RequiredLong(set, "store_write_ratio_basis_points") != storeWriteRatio)
            throw new ArtifactStoreException("ARTIFACT_SET_SUMMARY_MISMATCH", "artifact-set summary does not match its references");
        return set;
    }

    public static string ObjectPath(string root, string hash)
    {
        var bare = Bare(hash);
        if (bare.Length != 64 || bare.Any(value => !Uri.IsHexDigit(value)))
            throw new ArtifactStoreException("ARTIFACT_HASH_INVALID", hash);
        return Path.Combine(Path.GetFullPath(root), "objects", "sha256", bare[..2], bare);
    }

    private static JsonObject Reference(string hash, long length, string mediaType, string logicalKind) => new()
    {
        ["schema"] = ReferenceSchema,
        ["version"] = Version,
        ["sha256"] = "sha256:" + hash,
        ["bytes"] = length,
        ["media_type"] = mediaType,
        ["logical_kind"] = logicalKind
    };
    private static void VerifyObject(string path, string expectedHash, long expectedLength)
    {
        var (actualHash, actualLength) = Hash(path);
        if (actualLength != expectedLength)
            throw new ArtifactStoreException("ARTIFACT_SIZE_MISMATCH", $"{path}: expected={expectedLength} actual={actualLength}");
        if (!string.Equals(actualHash, Bare(expectedHash), StringComparison.OrdinalIgnoreCase))
            throw new ArtifactStoreException("ARTIFACT_HASH_MISMATCH", $"{path}: expected={expectedHash} actual={actualHash}");
    }
    private static (string Hash, long Length) Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return (Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(), stream.Length);
    }
    private static string Bare(string value) => value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? value[7..] : value;
    private static string Required(JsonObject value, string name) => value[name]?.GetValue<string>() is { Length: > 0 } text ? text : throw new ArtifactStoreException("ARTIFACT_REFERENCE_INVALID", name + " is required");
    private static long RequiredLong(JsonObject value, string name)
    {
        if (value[name] is JsonValue node)
        {
            if (node.TryGetValue<long>(out var wide) && wide >= 0)
                return wide;
            if (node.TryGetValue<int>(out var signed) && signed >= 0)
                return signed;
            if (node.TryGetValue<uint>(out var unsigned))
                return unsigned;
            if (node.TryGetValue<ulong>(out var widest) && widest <= long.MaxValue)
                return (long)widest;
        }
        throw new ArtifactStoreException("ARTIFACT_REFERENCE_INVALID", name + " must be non-negative");
    }
}
