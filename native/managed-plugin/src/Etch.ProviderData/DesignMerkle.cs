using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace Etch.ProviderData;

/// <summary>
/// Canonical, content-addressed IR-v2 storage shared by the in-Altium plugin
/// and the standalone etch CLI.  It contains no Altium object-model calls.
/// </summary>
public static class DesignMerkle
{
    public const string Version = "2.0.0";
    public const int LeafCapacity = 32;
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false,
        SkipValidation = false
    };

    public sealed class ObjectStore
    {
        private readonly SortedDictionary<string, byte[]> _objects = new(StringComparer.Ordinal);

        public IReadOnlyDictionary<string, byte[]> Objects => _objects;

        public JsonObject Add(JsonNode value, string mediaType)
        {
            if (string.IsNullOrWhiteSpace(mediaType))
                throw new InvalidDataException("Content object requires a media type.");
            var bytes = CanonicalBytes(value);
            var hash = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (_objects.TryGetValue(hash, out var prior) && !prior.AsSpan().SequenceEqual(bytes))
                throw new InvalidDataException("Content-address collision: " + hash);
            _objects[hash] = bytes;
            return new JsonObject
            {
                ["hash"] = hash,
                ["media_type"] = mediaType,
                ["bytes"] = bytes.LongLength
            };
        }

        public void WriteTo(string root)
        {
            foreach (var (qualified, bytes) in _objects)
            {
                var hex = qualified["sha256:".Length..];
                var path = Path.Combine(root, "objects", "sha256", hex[..2], hex[2..]);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(temporary, bytes);
                File.Move(temporary, path, true);
            }
        }
    }

    private sealed record Entry(string Address, string KeyHash, JsonObject ObjectReference);

    public static byte[] CanonicalBytes(JsonNode value) => CanonicalBytes(value, true);

    /// <summary>Canonical bytes; <paramref name="skipRootContentHash"/> false keeps a root <c>content_hash</c>
    /// (a file that stores its own hash, e.g. the project state, AUTH2D), true is the hashing form.</summary>
    public static byte[] CanonicalBytes(JsonNode value, bool skipRootContentHash)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
            WriteCanonical(writer, value, skipRootContentHash);
        return stream.ToArray();
    }

    public static string QualifiedHash(JsonNode value) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(CanonicalBytes(value))).ToLowerInvariant();

    /// <summary>
    /// Detached copy of a native action result that IR v2 can hash: every JSON number that is not a
    /// 64-bit integer (a millimetre bound, a reflected double getter, a contact point) becomes its exact
    /// invariant JSON literal as a string ("115.847"). Integers, strings, booleans and nulls are unchanged.
    /// Reports that embed whole native results (design.check: snapshot, ECO, DRC, messages) use this
    /// before <see cref="QualifiedHash"/>, which rejects floating-point numbers.
    /// </summary>
    public static JsonNode? IrNumbers(JsonNode? value)
    {
        switch (value)
        {
            case null:
                return null;
            case JsonObject obj:
            {
                var copy = new JsonObject();
                foreach (var (key, child) in obj)
                    copy[key] = IrNumbers(child);
                return copy;
            }
            case JsonArray array:
            {
                var copy = new JsonArray();
                foreach (var child in array)
                    copy.Add(IrNumbers(child));
                return copy;
            }
            default:
                if (value.GetValueKind() != JsonValueKind.Number)
                    return value.DeepClone();
                var raw = value.ToJsonString();
                return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer)
                    ? JsonValue.Create(integer)
                    : JsonValue.Create(raw);
        }
    }

    public static JsonObject ManifestHashPayload(JsonObject value)
    {
        var payload = value.DeepClone().AsObject();
        payload.Remove("content_hash");
        if (payload["native"] is JsonObject native)
            native.Remove("path");
        return payload;
    }

    public static string ManifestHash(JsonObject value) => QualifiedHash(ManifestHashPayload(value));

    public static JsonObject BuildCollection(IEnumerable<JsonObject> resources, ObjectStore store)
    {
        var entries = new List<Entry>();
        var addresses = new HashSet<string>(StringComparer.Ordinal);
        foreach (var resource in resources)
        {
            var address = resource["address"]?.GetValue<string>()?.Normalize(NormalizationForm.FormC);
            if (string.IsNullOrWhiteSpace(address))
                throw new InvalidDataException("Every Merkle resource requires a nonempty address.");
            if (!addresses.Add(address))
                throw new InvalidDataException("Duplicate resource address: " + address);
            var schema = resource["schema"]?.GetValue<string>() ?? throw new InvalidDataException("Resource has no schema: " + address);
            if (resource["version"]?.GetValue<string>() != Version)
                throw new InvalidDataException("Resource is not IR v2: " + address);
            var mediaType = ResourceMediaType(schema);
            var objectReference = store.Add(resource, mediaType);
            var keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(address))).ToLowerInvariant();
            entries.Add(new Entry(address, keyHash, objectReference));
        }
        entries.Sort((left, right) => string.CompareOrdinal(left.Address, right.Address));
        return BuildNode(entries, store, "", 0);
    }

    public static JsonObject BuildBundle(JsonObject source, string outputDirectory)
    {
        RequireOnly(source, "bundle input", "document_kind", "document_id", "native", "policy_hash", "collections", "loss_report", "assets");
        var documentKind = RequiredString(source, "document_kind");
        if (documentKind is not ("pcbdoc" or "mbadoc" or "schdoc" or "pcblib" or "schlib" or
            "outjob" or "project-variants" or "pcbdwf" or "dsnwrk" or "release"))
            throw new InvalidDataException("Unsupported IR-v2 document kind: " + documentKind);
        ValidateNativeBinding(source["native"] as JsonObject ?? throw new InvalidDataException("Bundle input requires native binding."));
        var store = new ObjectStore();
        var collectionReferences = new JsonObject();
        var collections = source["collections"] as JsonObject ?? throw new InvalidDataException("Bundle input requires collections.");
        foreach (var (name, value) in collections.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (value is not JsonArray array)
                throw new InvalidDataException("Collection must be an array: " + name);
            var resources = array.Select(item => item as JsonObject ?? throw new InvalidDataException("Collection item must be an object: " + name)).ToArray();
            var root = BuildCollection(resources, store);
            collectionReferences[name] = new JsonObject
            {
                ["resource_count"] = resources.Length,
                ["root"] = root
            };
        }
        var boardRoot = new JsonObject
        {
            ["schema"] = "org.etch.design-root",
            ["version"] = Version,
            ["document_kind"] = documentKind,
            ["collections"] = collectionReferences
        };
        var boardReference = store.Add(boardRoot, "application/vnd.etch.design-root+json");
        var assets = source["assets"]?.DeepClone() ?? new JsonObject { ["schema"] = "org.etch.asset-index", ["version"] = Version, ["assets"] = new JsonArray() };
        RequireSchemaVersion(assets, "org.etch.asset-index", "asset index");
        var assetReference = store.Add(assets, "application/vnd.etch.asset-index+json");
        var loss = source["loss_report"]?.DeepClone() ?? throw new InvalidDataException("Bundle input requires loss_report.");
        RequireSchemaVersion(loss, "org.etch.design-loss-report", "loss report");
        var lossReference = store.Add(loss, "application/vnd.etch.loss-report+json");
        var manifest = new JsonObject
        {
            ["schema"] = "org.etch.design-manifest",
            ["version"] = Version,
            ["document_kind"] = documentKind,
            ["document_id"] = RequiredString(source, "document_id").Normalize(NormalizationForm.FormC),
            ["native"] = source["native"]!.DeepClone(),
            ["policy_hash"] = RequiredHash(source, "policy_hash"),
            ["roots"] = new JsonObject
            {
                ["board"] = boardReference,
                ["assets"] = assetReference,
                ["loss"] = lossReference
            }
        };
        manifest["content_hash"] = ManifestHash(manifest);
        Directory.CreateDirectory(outputDirectory);
        store.WriteTo(outputDirectory);
        WriteBomFree(Path.Combine(outputDirectory, "manifest.json"), manifest, indented: true);
        return new JsonObject
        {
            ["manifest"] = manifest,
            ["object_count"] = store.Objects.Count,
            ["object_hashes"] = new JsonArray(store.Objects.Keys.Select(hash => (JsonNode?)hash).ToArray())
        };
    }

    public static JsonObject VerifyBundle(string manifestPath, string objectRoot)
    {
        var manifestBytes = File.ReadAllBytes(manifestPath);
        if (manifestBytes.Length >= 3 && manifestBytes[0] == 0xef && manifestBytes[1] == 0xbb && manifestBytes[2] == 0xbf)
            throw new InvalidDataException("Manifest must be UTF-8 without BOM.");
        var manifest = JsonNode.Parse(manifestBytes) as JsonObject
            ?? throw new InvalidDataException("Manifest is not a JSON object.");
        if (manifest["schema"]?.GetValue<string>() != "org.etch.design-manifest" || manifest["version"]?.GetValue<string>() != Version)
            throw new InvalidDataException("Unsupported design manifest.");
        var expectedManifestHash = manifest["content_hash"]?.GetValue<string>() ?? "";
        if (!FileSha256.Matches(expectedManifestHash, ManifestHash(manifest)))
            throw new InvalidDataException("Manifest content_hash mismatch.");
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var active = new HashSet<string>(StringComparer.Ordinal);
        var roots = manifest["roots"] as JsonObject ?? throw new InvalidDataException("Manifest has no roots.");
        void Visit(JsonObject reference)
        {
            var hash = RequiredString(reference, "hash");
            RequireQualifiedHash(hash, "object reference");
            if (active.Contains(hash))
                throw new InvalidDataException("Cyclic content reference: " + hash);
            if (visited.Contains(hash))
                return;
            active.Add(hash);
            var hex = hash["sha256:".Length..];
            var path = Path.Combine(objectRoot, "objects", "sha256", hex[..2], hex[2..]);
            if (!File.Exists(path))
                throw new InvalidDataException("Missing content object: " + hash);
            var bytes = File.ReadAllBytes(path);
            var actual = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (actual != hash)
                throw new InvalidDataException("Content object hash mismatch: " + hash);
            if (reference["bytes"]?.GetValue<long>() != bytes.LongLength)
                throw new InvalidDataException("Content object byte count mismatch: " + hash);
            var node = JsonNode.Parse(bytes) ?? throw new InvalidDataException("Content object is invalid JSON: " + hash);
            if (!bytes.AsSpan().SequenceEqual(CanonicalBytes(node)))
                throw new InvalidDataException("Content object is not canonical: " + hash);
            var declaredMediaType = RequiredString(reference, "media_type");
            var expectedMediaType = MediaTypeFor(node);
            if (declaredMediaType != expectedMediaType)
                throw new InvalidDataException($"Content object media type mismatch for {hash}: {declaredMediaType} != {expectedMediaType}");
            var references = new List<JsonObject>();
            FindReferences(node, references);
            foreach (var child in references)
                Visit(child);
            active.Remove(hash);
            visited.Add(hash);
        }
        foreach (var value in roots.Select(pair => pair.Value))
            Visit(value as JsonObject ?? throw new InvalidDataException("Root reference is invalid."));
        var storeRoot = Path.Combine(objectRoot, "objects", "sha256");
        if (Directory.Exists(storeRoot))
        {
            foreach (var path in Directory.EnumerateFiles(storeRoot, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(storeRoot, path).Replace(Path.DirectorySeparatorChar.ToString(), "").Replace(Path.AltDirectorySeparatorChar.ToString(), "");
                if (relative.Length != 64 || !relative.All(char.IsAsciiHexDigit))
                    throw new InvalidDataException("Invalid content object path: " + path);
                var qualified = "sha256:" + relative.ToLowerInvariant();
                if (!visited.Contains(qualified))
                    throw new InvalidDataException("Unreferenced content object: " + qualified);
            }
        }
        return new JsonObject
        {
            ["status"] = "verified",
            ["manifest_hash"] = expectedManifestHash,
            ["object_count"] = visited.Count,
            ["authority"] = "shared .NET canonical bytes plus recursive content-address verification"
        };
    }

    /// <summary>Read all addressed resources from a verified bundle.</summary>
    public static JsonObject ReadCollections(string manifestPath, string objectRoot)
    {
        _ = VerifyBundle(manifestPath, objectRoot);
        var manifest = JsonNode.Parse(File.ReadAllBytes(manifestPath)) as JsonObject
            ?? throw new InvalidDataException("Manifest is not a JSON object.");
        JsonObject ReadReference(JsonObject reference)
        {
            var hash = RequiredString(reference, "hash");
            var hex = hash["sha256:".Length..];
            var path = Path.Combine(objectRoot, "objects", "sha256", hex[..2], hex[2..]);
            return JsonNode.Parse(File.ReadAllBytes(path)) as JsonObject
                ?? throw new InvalidDataException("Referenced object is not a JSON object: " + hash);
        }
        void ReadNode(JsonObject reference, JsonArray resources)
        {
            var node = ReadReference(reference);
            var kind = RequiredString(node, "kind");
            if (kind == "leaf")
            {
                foreach (var entry in node["entries"]?.AsArray() ?? throw new InvalidDataException("Merkle leaf has no entries."))
                {
                    var resourceReference = entry?["object"] as JsonObject ?? throw new InvalidDataException("Merkle entry has no object reference.");
                    resources.Add(ReadReference(resourceReference));
                }
                return;
            }
            if (kind != "internal")
                throw new InvalidDataException("Unknown Merkle node kind: " + kind);
            foreach (var child in node["children"]?.AsObject().OrderBy(pair => pair.Key, StringComparer.Ordinal)
                         ?? throw new InvalidDataException("Merkle branch has no children."))
                ReadNode(child.Value as JsonObject ?? throw new InvalidDataException("Merkle child reference is invalid."), resources);
        }
        var boardReference = manifest["roots"]?["board"] as JsonObject ?? throw new InvalidDataException("Manifest has no board root.");
        var board = ReadReference(boardReference);
        var result = new JsonObject();
        foreach (var (name, collection) in board["collections"]?.AsObject().OrderBy(pair => pair.Key, StringComparer.Ordinal)
                     ?? throw new InvalidDataException("Design root has no collections."))
        {
            var root = collection?["root"] as JsonObject ?? throw new InvalidDataException("Collection has no root: " + name);
            var resources = new JsonArray();
            ReadNode(root, resources);
            result[name] = resources;
        }
        return result;
    }

    /// <summary>Read one verified manifest root document (board, assets, or loss).</summary>
    public static JsonObject ReadRootDocument(string manifestPath, string objectRoot, string rootName)
    {
        _ = VerifyBundle(manifestPath, objectRoot);
        var manifest = JsonNode.Parse(File.ReadAllBytes(manifestPath)) as JsonObject
            ?? throw new InvalidDataException("Manifest is not a JSON object.");
        var reference = manifest["roots"]?[rootName] as JsonObject
            ?? throw new InvalidDataException("Manifest has no " + rootName + " root.");
        var hash = RequiredString(reference, "hash");
        var hex = hash["sha256:".Length..];
        var path = Path.Combine(objectRoot, "objects", "sha256", hex[..2], hex[2..]);
        return JsonNode.Parse(File.ReadAllBytes(path)) as JsonObject
            ?? throw new InvalidDataException("Referenced root is not a JSON object: " + hash);
    }

    /// <summary>Compare verified bundles by addressed resource hash without decoding unchanged resource bodies.</summary>
    public static JsonObject DiffBundles(string beforeManifest, string beforeRoot, string afterManifest, string afterRoot)
    {
        var before = ReadResourceIndex(beforeManifest, beforeRoot);
        var after = ReadResourceIndex(afterManifest, afterRoot);
        var addresses = before.Keys.Union(after.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var changes = new JsonArray();
        foreach (var address in addresses)
        {
            before.TryGetValue(address, out var oldHash);
            after.TryGetValue(address, out var newHash);
            if (oldHash == newHash)
                continue;
            changes.Add(new JsonObject
            {
                ["address"] = address,
                ["action"] = oldHash is null ? "create" : newHash is null ? "delete" : "update",
                ["before_hash"] = oldHash,
                ["after_hash"] = newHash
            });
        }
        return new JsonObject
        {
            ["schema"] = "org.etch.design-resource-diff",
            ["version"] = Version,
            ["change_count"] = changes.Count,
            ["changes"] = changes,
            ["authority"] = "verified Merkle leaf address/object references; unchanged resource bodies are not decoded"
        };
    }

    private static Dictionary<string, string> ReadResourceIndex(string manifestPath, string objectRoot)
    {
        var manifestBytes = File.ReadAllBytes(manifestPath);
        if (manifestBytes.Length >= 3 && manifestBytes[0] == 0xef && manifestBytes[1] == 0xbb && manifestBytes[2] == 0xbf)
            throw new InvalidDataException("Manifest must be UTF-8 without BOM.");
        var manifest = JsonNode.Parse(manifestBytes) as JsonObject
            ?? throw new InvalidDataException("Manifest is not a JSON object.");
        if (manifest["schema"]?.GetValue<string>() != "org.etch.design-manifest" || manifest["version"]?.GetValue<string>() != Version)
            throw new InvalidDataException("Unsupported design manifest.");
        if (manifest["content_hash"]?.GetValue<string>() != ManifestHash(manifest))
            throw new InvalidDataException("Manifest content_hash mismatch.");

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var active = new HashSet<string>(StringComparer.Ordinal);
        byte[] ReadVerifiedBytes(JsonObject reference)
        {
            var hash = RequiredString(reference, "hash");
            RequireQualifiedHash(hash, "object reference");
            var hex = hash["sha256:".Length..];
            var path = Path.Combine(objectRoot, "objects", "sha256", hex[..2], hex[2..]);
            if (!File.Exists(path))
                throw new InvalidDataException("Missing content object: " + hash);
            var bytes = File.ReadAllBytes(path);
            var actual = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (actual != hash)
                throw new InvalidDataException("Content object hash mismatch: " + hash);
            if (reference["bytes"]?.GetValue<long>() != bytes.LongLength)
                throw new InvalidDataException("Content object byte count mismatch: " + hash);
            visited.Add(hash);
            return bytes;
        }
        JsonObject ReadDecoded(JsonObject reference)
        {
            var hash = RequiredString(reference, "hash");
            var bytes = ReadVerifiedBytes(reference);
            var node = JsonNode.Parse(bytes) as JsonObject
                ?? throw new InvalidDataException("Referenced object is not a JSON object: " + hash);
            if (!bytes.AsSpan().SequenceEqual(CanonicalBytes(node)))
                throw new InvalidDataException("Content object is not canonical: " + hash);
            var declaredMediaType = RequiredString(reference, "media_type");
            var expectedMediaType = MediaTypeFor(node);
            if (declaredMediaType != expectedMediaType)
                throw new InvalidDataException($"Content object media type mismatch for {hash}: {declaredMediaType} != {expectedMediaType}");
            return node;
        }
        void VisitDecodedTree(JsonObject reference)
        {
            var hash = RequiredString(reference, "hash");
            if (active.Contains(hash))
                throw new InvalidDataException("Cyclic content reference: " + hash);
            if (visited.Contains(hash))
                return;
            active.Add(hash);
            var node = ReadDecoded(reference);
            var references = new List<JsonObject>();
            FindReferences(node, references);
            foreach (var child in references)
                VisitDecodedTree(child);
            active.Remove(hash);
        }
        void ReadNode(JsonObject reference, Dictionary<string, string> index)
        {
            var node = ReadDecoded(reference);
            var kind = RequiredString(node, "kind");
            if (kind == "leaf")
            {
                foreach (var entry in node["entries"]?.AsArray() ?? throw new InvalidDataException("Merkle leaf has no entries."))
                {
                    var address = entry?["address"]?.GetValue<string>() ?? throw new InvalidDataException("Merkle entry has no address.");
                    var objectReference = entry?["object"] as JsonObject ?? throw new InvalidDataException("Merkle entry has no object reference.");
                    var hash = RequiredString(objectReference, "hash");
                    _ = ReadVerifiedBytes(objectReference); // Hash and size only: never parse unchanged resource bodies.
                    if (!index.TryAdd(address, hash))
                        throw new InvalidDataException("Duplicate resource address across collections: " + address);
                }
                return;
            }
            if (kind != "internal")
                throw new InvalidDataException("Unknown Merkle node kind: " + kind);
            foreach (var child in node["children"]?.AsObject().OrderBy(pair => pair.Key, StringComparer.Ordinal)
                         ?? throw new InvalidDataException("Merkle branch has no children."))
                ReadNode(child.Value as JsonObject ?? throw new InvalidDataException("Merkle child reference is invalid."), index);
        }
        var roots = manifest["roots"] as JsonObject ?? throw new InvalidDataException("Manifest has no roots.");
        var board = ReadDecoded(roots["board"] as JsonObject ?? throw new InvalidDataException("Manifest has no board root."));
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var collection in board["collections"]?.AsObject().Select(pair => pair.Value)
                     ?? throw new InvalidDataException("Design root has no collections."))
            ReadNode(collection?["root"] as JsonObject ?? throw new InvalidDataException("Collection has no root."), result);

        VisitDecodedTree(roots["assets"] as JsonObject ?? throw new InvalidDataException("Manifest has no assets root."));
        VisitDecodedTree(roots["loss"] as JsonObject ?? throw new InvalidDataException("Manifest has no loss root."));
        var storeRoot = Path.Combine(objectRoot, "objects", "sha256");
        if (Directory.Exists(storeRoot))
        {
            foreach (var path in Directory.EnumerateFiles(storeRoot, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(storeRoot, path).Replace(Path.DirectorySeparatorChar.ToString(), "").Replace(Path.AltDirectorySeparatorChar.ToString(), "");
                if (relative.Length != 64 || !relative.All(char.IsAsciiHexDigit))
                    throw new InvalidDataException("Invalid content object path: " + path);
                var qualified = "sha256:" + relative.ToLowerInvariant();
                if (!visited.Contains(qualified))
                    throw new InvalidDataException("Unreferenced content object: " + qualified);
            }
        }
        return result;
    }

    public static void WriteBomFree(string path, JsonNode value, bool indented)
    {
        OutputFolderCore.RefuseDesignFile(path, "path");           // state, plan and snapshot documents never replace a design
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var options = new JsonSerializerOptions
        {
            WriteIndented = indented,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver()
        };
        File.WriteAllText(path, value.ToJsonString(options) + "\n", new UTF8Encoding(false));
    }

    private static JsonObject BuildNode(IReadOnlyList<Entry> entries, ObjectStore store, string prefix, int depth)
    {
        if (entries.Count <= LeafCapacity || depth >= 64)
        {
            var leaf = new JsonObject
            {
                ["schema"] = "org.etch.merkle-node",
                ["version"] = Version,
                ["kind"] = "leaf",
                ["prefix"] = prefix,
                ["entries"] = new JsonArray(entries.OrderBy(entry => entry.Address, StringComparer.Ordinal).Select(entry => (JsonNode?)new JsonObject
                {
                    ["address"] = entry.Address,
                    ["key_hash"] = "sha256:" + entry.KeyHash,
                    ["object"] = entry.ObjectReference.DeepClone()
                }).ToArray())
            };
            return store.Add(leaf, "application/vnd.etch.merkle-node+json");
        }
        var children = new JsonObject();
        foreach (var group in entries.GroupBy(entry => entry.KeyHash[depth]).OrderBy(group => group.Key))
            children[group.Key.ToString()] = BuildNode(group.ToArray(), store, prefix + group.Key, depth + 1);
        var branch = new JsonObject
        {
            ["schema"] = "org.etch.merkle-node",
            ["version"] = Version,
            ["kind"] = "internal",
            ["prefix"] = prefix,
            ["children"] = children
        };
        return store.Add(branch, "application/vnd.etch.merkle-node+json");
    }

    private static void FindReferences(JsonNode? value, List<JsonObject> references)
    {
        switch (value)
        {
            case JsonObject obj when obj["hash"] is JsonValue && obj["media_type"] is JsonValue && obj["bytes"] is JsonValue:
                references.Add(obj);
                break;
            case JsonObject obj:
                foreach (var (_, child) in obj)
                    FindReferences(child, references);
                break;
            case JsonArray array:
                foreach (var item in array)
                    FindReferences(item, references);
                break;
        }
    }

    private static string ResourceMediaType(string schema) => schema switch
    {
        "org.etch.pcb-resource" => "application/vnd.etch.pcb-resource+json",
        "org.etch.pcb-route-geometry" => "application/vnd.etch.pcb-route-geometry+json",
        "org.etch.multiboard-resource" => "application/vnd.etch.multiboard-resource+json",
        "org.etch.wrapped-v1-resource" => "application/vnd.etch.wrapped-v1-resource+json",
        "org.etch.output-job-resource" => "application/vnd.etch.output-job-resource+json",
        "org.etch.project-variant-resource" => "application/vnd.etch.project-variant-resource+json",
        "org.etch.draftsman-resource" => "application/vnd.etch.draftsman-resource+json",
        "org.etch.workspace-resource" => "application/vnd.etch.workspace-resource+json",
        _ => throw new InvalidDataException("Unsupported IR-v2 resource schema: " + schema)
    };

    private static string MediaTypeFor(JsonNode node)
    {
        var schema = (node as JsonObject)?["schema"]?.GetValue<string>() ?? throw new InvalidDataException("Content object has no schema.");
        return schema switch
        {
            "org.etch.design-root" => "application/vnd.etch.design-root+json",
            "org.etch.asset-index" => "application/vnd.etch.asset-index+json",
            "org.etch.design-loss-report" => "application/vnd.etch.loss-report+json",
            "org.etch.merkle-node" => "application/vnd.etch.merkle-node+json",
            _ => ResourceMediaType(schema)
        };
    }

    private static void ValidateNativeBinding(JsonObject native)
    {
        RequireOnly(native, "native binding", "path", "sha256", "provider_fingerprint");
        _ = RequiredString(native, "path");
        _ = RequiredHash(native, "sha256");
        _ = RequiredHash(native, "provider_fingerprint");
    }

    private static void RequireSchemaVersion(JsonNode node, string schema, string label)
    {
        if (node is not JsonObject obj || obj["schema"]?.GetValue<string>() != schema || obj["version"]?.GetValue<string>() != Version)
            throw new InvalidDataException($"Invalid {label} schema/version.");
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonNode? node, bool root)
    {
        if (node is null)
        {
            writer.WriteNullValue();
            return;
        }
        switch (node)
        {
            case JsonObject obj:
                writer.WriteStartObject();
                var normalizedKeys = obj.Select(pair => (Key: pair.Key.Normalize(NormalizationForm.FormC), pair.Value)).ToArray();
                if (normalizedKeys.Select(pair => pair.Key).Distinct(StringComparer.Ordinal).Count() != normalizedKeys.Length)
                    throw new InvalidDataException("Unicode key normalization collision.");
                foreach (var (key, value) in normalizedKeys.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    if (root && key == "content_hash")
                        continue;
                    writer.WritePropertyName(key);
                    WriteCanonical(writer, value, false);
                }
                writer.WriteEndObject();
                break;
            case JsonArray array:
                writer.WriteStartArray();
                foreach (var value in array)
                    WriteCanonical(writer, value, false);
                writer.WriteEndArray();
                break;
            case JsonValue value:
                WriteValue(writer, value);
                break;
            default:
                throw new InvalidDataException("Unsupported JSON node.");
        }
    }

    private static void WriteValue(Utf8JsonWriter writer, JsonValue value)
    {
        switch (value.GetValueKind())
        {
            case JsonValueKind.String:
                writer.WriteStringValue(value.GetValue<string>().Normalize(NormalizationForm.FormC));
                return;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                return;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                return;
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                writer.WriteNullValue();
                return;
            case JsonValueKind.Number:
                var raw = value.ToJsonString();
                if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
                    throw new InvalidDataException("IR v2 forbids floating-point or out-of-range JSON numbers: " + raw);
                writer.WriteNumberValue(integer);
                return;
            default:
                throw new InvalidDataException("Unsupported canonical JSON value.");
        }
    }

    private static string RequiredString(JsonObject value, string key) =>
        value[key]?.GetValue<string>() is { Length: > 0 } result ? result : throw new InvalidDataException("Missing string: " + key);

    private static string RequiredHash(JsonObject value, string key)
    {
        var result = RequiredString(value, key);
        RequireQualifiedHash(result, key);
        return result;
    }

    private static void RequireQualifiedHash(string value, string label)
    {
        if (value.Length != 71 || !value.StartsWith("sha256:", StringComparison.Ordinal) || !value[7..].All(char.IsAsciiHexDigit) || value[7..] != value[7..].ToLowerInvariant())
            throw new InvalidDataException(label + " must be a lowercase qualified SHA-256 hash.");
    }

    private static void RequireOnly(JsonObject value, string label, params string[] allowed)
    {
        var set = allowed.ToHashSet(StringComparer.Ordinal);
        var unknown = value.Select(pair => pair.Key).Where(key => !set.Contains(key)).OrderBy(key => key, StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0)
            throw new InvalidDataException(label + " has unknown fields: " + string.Join(", ", unknown));
    }
}
