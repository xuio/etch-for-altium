using System.Security.Cryptography;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using DXP;

namespace Etch.Plugin;

internal static class DraftsmanMirrorActions
{
    internal static object Pull(IClient client, JsonElement parameters)
    {
        using var profAction = Prof.Span("draftsman.pull");
        JsonFields.Only(parameters, "design.draftsman.pull params", "path", "output_directory", "snapshot_path", "policy_hash", "force_refresh");
        JsonFields.Require(parameters, "path", "output_directory");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "path"));
        // The mirror codec is the PCB drawing's (drill topology, board views). A harness or multi-board drawing is refused
        // by kind with a pointer to the typed route that reads it (design.draftsman.drawing.plan reads a .HarDwf).
        if (File.Exists(path) && (path.EndsWith(".HarDwf", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".MbDwf", StringComparison.OrdinalIgnoreCase)))
            throw new ApiException(409, "DRAFTSMAN_PULL_KIND_UNSUPPORTED", "design.draftsman.pull mirrors a .PCBDwf; read a .HarDwf with design.draftsman.drawing.plan.", new { path, extension = Path.GetExtension(path) });
        if (!File.Exists(path) || !path.EndsWith(".PCBDwf", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "DRAFTSMAN_NOT_FOUND", path);
        var output = config.RequireAllowedPath(Required(parameters, "output_directory"));
        if (File.Exists(output))
            throw new ApiException(400, "BUNDLE_OUTPUT_NOT_DIRECTORY", output);
        var policy = JsonFields.String(parameters, "policy_hash") ?? DraftsmanMirrorCodec.DefaultPolicyHash;
        var nativeHash = "sha256:" + Hash(path);
        var manifestPath = Path.Combine(output, "manifest.json");
        JsonObject? prior = null;
        if (File.Exists(manifestPath))
        {
            try
            {
                var manifest = JsonNode.Parse(File.ReadAllBytes(manifestPath))!.AsObject();
                if (!JsonFields.Bool(parameters, "force_refresh", false) && manifest["native"]?["sha256"]?.GetValue<string>() == nativeHash && manifest["native"]?["provider_fingerprint"]?.GetValue<string>() == DraftsmanMirrorCodec.ProviderFingerprint && manifest["policy_hash"]?.GetValue<string>() == policy)
                    return new
                    {
                        status = "cache-hit",
                        path,
                        output_directory = output,
                        native_sha256 = nativeHash,
                        manifest_hash = manifest["content_hash"]?.GetValue<string>(),
                        verified = DesignMerkle.VerifyBundle(manifestPath, output),
                        altium_object_model_touched = false,
                        dirty_resource_count = 0,
                        authority = "native PCBDwf hash/provider/policy cache over recursively verified bundle"
                    };
                prior = DesignMerkle.ReadCollections(manifestPath, output);
            }
            catch (Exception error) when (error is InvalidDataException or JsonException or IOException) { throw new ApiException(409, "PRIOR_DRAFTSMAN_MIRROR_INVALID", error.Message); }
        }
        var before = Hash(path);
        var raw = ReOverlay.Require(o => o.Draftsman, "draftsman").NativeSnapshot(client, path);
        // Opening a PCBDwf makes Altium open its bound source PcbDoc. That PcbDoc is not a *_path
        // parameter, so lease it or reconciliation fails the pull with UNEXPECTED_DOCUMENT_OPENED (live 26.12).
        if (raw["source_document"] is JsonValue sourceValue && sourceValue.TryGetValue<string>(out var sourceDocument)
            && !string.IsNullOrWhiteSpace(sourceDocument) && File.Exists(sourceDocument))
            AutomationModule.LeaseDocumentPaths([sourceDocument]);
        var after = Hash(path);
        if (before != after)
            throw new ApiException(500, "READ_ONLY_PULL_MUTATED_DOCUMENT", path);
        var snapshot = new JsonObject { { "schema", DraftsmanMirrorCodec.SnapshotSchema }, { "version", DesignMerkle.Version }, { "document_id", "draftsman:" + Path.GetFileName(path) }, { "path", path }, { "native_sha256", "sha256:" + before }, { "source_document", raw["source_document"]?.DeepClone() }, { "source_drill_topology", raw["source_drill_topology"]?.DeepClone() }, { "document_kind", raw["document_kind"]?.DeepClone() }, { "document_runtime_type", raw["document_runtime_type"]?.DeepClone() }, { "document_properties", raw["document_properties"]?.DeepClone() }, { "pages", raw["pages"]?.DeepClone() }, { "blockers", raw["blockers"]?.DeepClone() }, { "property_dispositions", raw["property_dispositions"]?.DeepClone() } };
        if (JsonFields.String(parameters, "snapshot_path") is string snapshotPath)
        {
            snapshotPath = config.RequireAllowedPath(snapshotPath);
            DesignMerkle.WriteBomFree(snapshotPath, snapshot, true);
        }
        var projection = DraftsmanMirrorCodec.Project(snapshot, prior, policy);
        var stage = output + ".stage-" + Guid.NewGuid().ToString("N");
        var backup = output + ".previous-" + Guid.NewGuid().ToString("N");
        try
        {
            var built = DesignMerkle.BuildBundle(projection.BundleInput, stage);
            var verified = DesignMerkle.VerifyBundle(Path.Combine(stage, "manifest.json"), stage);
            if (Directory.Exists(output))
                Directory.Move(output, backup);
            Directory.Move(stage, output);
            if (Directory.Exists(backup))
                Directory.Delete(backup, true);
            var manifest = ProviderDocuments.Read(Path.Combine(output, "manifest.json"));
            return new
            {
                status = "pulled",
                path,
                output_directory = output,
                native_sha256 = "sha256:" + before,
                manifest_hash = manifest["content_hash"]?.GetValue<string>(),
                provider_fingerprint = DraftsmanMirrorCodec.ProviderFingerprint,
                dirty_resource_count = projection.DirtyAddresses.Length,
                dirty_addresses = projection.DirtyAddresses,
                reused_resource_count = projection.ReusedAddresses.Length,
                reused_addresses = projection.ReusedAddresses,
                removed_resource_count = projection.RemovedAddresses.Length,
                removed_addresses = projection.RemovedAddresses,
                loss_complete = projection.BundleInput["loss_report"]?["complete"]?.GetValue<bool>(),
                loss_blocker_count = projection.BundleInput["loss_report"]?["blockers"]?.AsArray().Count,
                object_count = built["object_count"]?.GetValue<int>(),
                verified,
                altium_object_model_touched = true,
                read_only_unchanged = true,
                authority = "serial live PcbDrawing read, strict typed property census, shared .NET IR-v2 projection"
            };
        }
        catch { if (Directory.Exists(stage)) Directory.Delete(stage, true); if (!Directory.Exists(output) && Directory.Exists(backup)) Directory.Move(backup, output); throw; }
    }

    internal static object Query(JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.draftsman.query params", "manifest_path", "objects_path", "dirty_addresses", "artifact_path");
        JsonFields.Require(parameters, "manifest_path", "objects_path");
        var config = ServerConfig.Load();
        var manifest = config.RequireAllowedPath(Required(parameters, "manifest_path"));
        var objects = config.RequireAllowedPath(Required(parameters, "objects_path"));
        JsonObject? dirty = null;
        if (parameters.TryGetProperty("dirty_addresses", out var values))
        {
            if (values.ValueKind != JsonValueKind.Array)
                throw new ApiException(400, "DIRTY_ADDRESSES_INVALID", "");
            dirty = new JsonObject { { "dirty_addresses", JsonNode.Parse(values.GetRawText()) } };
        }
        var result = DraftsmanMirrorCodec.Query(manifest, objects, dirty);
        return InspectionArtifacts.Complete(parameters, result);
    }
    internal static object Capture(IClient client, JsonElement parameters)
    {
        using var profAction = Prof.Span("draftsman.capture");
        JsonFields.Only(parameters, "design.draftsman.capture params", "path", "manifest_path", "objects_path", "page_address", "output_directory", "width", "height", "force");
        JsonFields.Require(parameters, "path", "manifest_path", "objects_path", "page_address", "output_directory");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "path"));
        var manifestPath = config.RequireAllowedPath(Required(parameters, "manifest_path"));
        var objects = config.RequireAllowedPath(Required(parameters, "objects_path"));
        var pageAddress = Required(parameters, "page_address");
        _ = DesignMerkle.VerifyBundle(manifestPath, objects);
        var manifest = ProviderDocuments.Read(manifestPath);
        if (manifest["native"]?["path"]?.GetValue<string>() is not string nativePath || !Path.GetFullPath(nativePath).Equals(Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "DRAFTSMAN_CAPTURE_SOURCE_MISMATCH", path);
        var page = DesignMerkle.ReadCollections(manifestPath, objects)["resources"]!.AsArray().OfType<JsonObject>().SingleOrDefault(value => value["address"]?.GetValue<string>() == pageAddress && value["resource_type"]?.GetValue<string>() == "page") ?? throw new ApiException(404, "DRAFTSMAN_PAGE_ADDRESS_NOT_FOUND", pageAddress);
        var index = page["spec"]?["index"]?.GetValue<int>() ?? throw new ApiException(422, "DRAFTSMAN_PAGE_INDEX_MISSING", pageAddress);
        var selection = ReOverlay.Require(o => o.Draftsman, "draftsman").SelectPageForCapture(client, path, index);
        var request = new Dictionary<string, object?> { { "path", path }, { "output_directory", config.RequireAllowedPath(Required(parameters, "output_directory")) }, { "width", JsonFields.Int(parameters, "width", 1600) }, { "height", JsonFields.Int(parameters, "height", 1000) }, { "force", JsonFields.Bool(parameters, "force", false) }, { "views", new[] { "2d" } } };
        var render = RenderActions.RenderDocument(client, JsonSerializer.SerializeToElement(request, JsonOptions.Default));
        return new
        {
            status = "captured",
            page_address = pageAddress,
            page_index = index,
            manifest_hash = manifest["content_hash"]?.GetValue<string>(),
            selection,
            render,
            authority = "hash-bound IR page address to exact DrawingDocument.CurrentPage object to established native Draftsman capture path"
        };
    }
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name); private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
