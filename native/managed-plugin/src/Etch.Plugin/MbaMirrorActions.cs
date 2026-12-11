using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using Etch.ProviderData;
using DXP;
using MBA = RT_MBA;
using MBA2 = RT_MBA2.SDK;

namespace Etch.Plugin;

/// <summary>Mirror-first, read-only native MbaDoc pull into IR-v2.</summary>
internal static class MbaMirrorActions
{
    internal static object Pull(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.mba.pull params", "path", "output_directory", "bindings_path", "snapshot_path", "force_refresh");
        JsonFields.Require(parameters, "path", "output_directory", "bindings_path");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "path"));
        if (!File.Exists(path) || !path.EndsWith(".MbaDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "MBADOC_NOT_FOUND", path);
        var output = config.RequireAllowedPath(Required(parameters, "output_directory"));
        if (File.Exists(output))
            throw new ApiException(400, "BUNDLE_OUTPUT_NOT_DIRECTORY", output);
        if (MirrorBundleTarget.Check(output, path, "mbadoc") is { } unsafeTarget)
            throw new ApiException(409, "BUNDLE_OUTPUT_UNSAFE", "Refused output_directory: " + unsafeTarget.Hint, MirrorBundleTarget.Details(unsafeTarget));
        var bindingsPath = config.RequireAllowedPath(Required(parameters, "bindings_path"));
        if (!File.Exists(bindingsPath))
            throw new ApiException(404, "MBA_CHILD_BINDINGS_NOT_FOUND", bindingsPath);
        var bindings = JsonNode.Parse(File.ReadAllBytes(bindingsPath)) as JsonObject ?? throw new ApiException(400, "MBA_CHILD_BINDINGS_INVALID", bindingsPath);
        VerifyBindings(config, bindings);
        var policyHash = DesignMerkle.QualifiedHash(new JsonObject { ["policy"] = "org.etch.mba-observe-v1", ["bindings_hash"] = DesignMerkle.QualifiedHash(bindings) });
        var nativeHash = "sha256:" + Hash(path);
        var manifestPath = Path.Combine(output, "manifest.json");
        JsonObject? prior = null;
        if (File.Exists(manifestPath))
        {
            try
            {
                var manifest = JsonNode.Parse(File.ReadAllBytes(manifestPath)) as JsonObject;
                if (!JsonFields.Bool(parameters, "force_refresh", false) && manifest?["native"]?["sha256"]?.GetValue<string>() == nativeHash
                    && manifest["native"]?["provider_fingerprint"]?.GetValue<string>() == MbaMirrorCodec.ProviderFingerprint && manifest["policy_hash"]?.GetValue<string>() == policyHash)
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
                        authority = "native MbaDoc hash + verified child-binding policy short-circuit over recursively verified observed bundle"
                    };
                prior = DesignMerkle.ReadCollections(manifestPath, output);
            }
            catch (Exception error) when (error is InvalidDataException or JsonException or IOException)
            {
                throw new ApiException(409, "PRIOR_MBA_MIRROR_INVALID", "Existing MbaDoc mirror cannot be trusted or reused.", new
                {
                    output,
                    error = error.Message
                });
            }
        }
        var context = Open(client, path);
        var sdk = context.Document as MBA2.IMBA2_SDK_Document ?? throw new ApiException(503, "MBA_SDK_DOCUMENT_UNAVAILABLE", path);
        WaitLoaded(sdk);
        if (context.ClientDocument.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Pull requires saved native MbaDoc state.", new
            {
                path
            });
        var before = Hash(path);
        var snapshot = Snapshot(path, context.Document, sdk, before);
        var after = Hash(path);
        if (before != after || context.ClientDocument.GetModified())
            throw new ApiException(500, "READ_ONLY_PULL_MUTATED_DOCUMENT", "MbaDoc changed during read-only pull.", new
            {
                before,
                after,
                modified = context.ClientDocument.GetModified()
            });
        if (JsonFields.String(parameters, "snapshot_path") is string snapshotPath)
        {
            snapshotPath = config.RequireAllowedPath(snapshotPath);
            DesignMerkle.WriteBomFree(snapshotPath, snapshot, true);
        }
        var projected = MbaMirrorCodec.Project(snapshot, bindings, prior);
        var stage = output + ".stage-" + Guid.NewGuid().ToString("N");
        var backup = output + ".previous-" + Guid.NewGuid().ToString("N");
        try
        {
            var built = DesignMerkle.BuildBundle(projected.BundleInput, stage);
            var verified = DesignMerkle.VerifyBundle(Path.Combine(stage, "manifest.json"), stage);
            if (Directory.Exists(output))
                Directory.Move(output, backup);
            Directory.Move(stage, output);
            if (Directory.Exists(backup))
                Directory.Delete(backup, true);
            var manifest = JsonNode.Parse(File.ReadAllBytes(Path.Combine(output, "manifest.json"))) as JsonObject ?? throw new InvalidDataException("Published MbaDoc manifest is invalid.");
            return new
            {
                status = "pulled",
                path,
                output_directory = output,
                native_sha256 = "sha256:" + before,
                manifest_hash = manifest["content_hash"]?.GetValue<string>(),
                provider_fingerprint = MbaMirrorCodec.ProviderFingerprint,
                dirty_resource_count = projected.DirtyAddresses.Length,
                dirty_addresses = projected.DirtyAddresses,
                reused_resource_count = projected.ReusedAddresses.Length,
                reused_addresses = projected.ReusedAddresses,
                removed_resource_count = projected.RemovedAddresses.Length,
                removed_addresses = projected.RemovedAddresses,
                loss_complete = projected.BundleInput["loss_report"]?["complete"]?.GetValue<bool>(),
                loss_blocker_count = projected.BundleInput["loss_report"]?["blockers"]?.AsArray().Count,
                object_count = built["object_count"]?.GetValue<int>(),
                verified,
                altium_object_model_touched = true,
                read_only_unchanged = true,
                authority = "typed IMBA2 serial read plus verified child manifests/contracts and shared .NET IR-v2 Merkle publication"
            };
        }
        catch { if (Directory.Exists(stage)) Directory.Delete(stage, true); if (!Directory.Exists(output) && Directory.Exists(backup)) Directory.Move(backup, output); throw; }
    }

    private static JsonObject Snapshot(string path, MBA.IMBA_ServerDocument document, MBA2.IMBA2_SDK_Document sdk, string hash)
    {
        var parts = new JsonArray();
        for (var index = 0; index < sdk.GetPartCount(); index++)
        {
            var part = sdk.GetPart(index);
            var components = new JsonArray();
            var nativeComponents = part.GetComponents();
            for (var componentIndex = 0; componentIndex < nativeComponents.GetCount(); componentIndex++)
                if (nativeComponents.GetItems(componentIndex) is MBA2.IMBA2_SDK_Component component)
                    components.Add(new JsonObject { ["component_id"] = component.GetComponentId(), ["name"] = component.GetName() ?? "" });
            parts.Add(new JsonObject
            {
                ["part_id"] = part.GetPartId(),
                ["name"] = part.GetName() ?? "",
                ["part_type"] = part.GetPartType().ToString(),
                ["design_file"] = part.GetDesignFileName() ?? "",
                ["document_path"] = part.GetDocumentPath(),
                ["parent_document_path"] = part.GetParentDocumentPath(),
                ["matrix_nm_udeg"] = Matrix(part.GetTransform()),
                ["components"] = components
            });
        }
        var mates = new JsonArray();
        var nativeMates = sdk.GetDataModel().GetMates();
        for (var index = 0; index < nativeMates.GetCount(); index++)
            if (nativeMates.GetItems(index) is MBA2.IMBA2_SDK_MatingPair mate)
            {
                var settings = mate.GetSettings();
                mates.Add(new JsonObject
                {
                    ["mate_id"] = mate.GetMateId(),
                    ["mate_type"] = mate.GetMateType().ToString(),
                    ["orientation"] = mate.GetMateOrientation().ToString(),
                    ["settings"] = new JsonObject { ["offset_nm"] = Vector(settings.Offset), ["rotation_udeg"] = ToLong(settings.Rotation * 1_000_000d) },
                    ["item_a"] = MateItem(mate.GetItemA()),
                    ["item_b"] = MateItem(mate.GetItemB())
                });
            }
        return new JsonObject
        {
            ["schema"] = MbaMirrorCodec.SnapshotSchema,
            ["version"] = DesignMerkle.Version,
            ["document_id"] = "mbadoc:" + Path.GetFileName(path).Normalize(NormalizationForm.FormC),
            ["path"] = path,
            ["native_sha256"] = "sha256:" + hash,
            ["unit"] = sdk.GetDocumentUnit().ToString(),
            ["part_count"] = sdk.GetPartCount(),
            ["mate_count"] = nativeMates.GetCount(),
            ["parts"] = parts,
            ["mates"] = mates,
            ["reviewed_observe_only"] = new JsonArray(new JsonObject { ["address"] = "mba/native/bounds", ["code"] = "NATIVE_BOUNDS_DERIVED", ["review"] = "Native part bounds are derived validation/capture data, not desired transform state." })
        };
    }
    private static JsonObject MateItem(MBA2.IMBA2_SDK_MatingItem item)
    {
        var face = item.GetFace();
        var component = face.GetComponent();
        return new JsonObject { ["part_id"] = component.GetPart().GetPartId(), ["component_id"] = component.GetComponentId(), ["face_id"] = face.GetFaceId(), ["face_glyph_index"] = item.GetFaceGlyphIndex() };
    }
    private static JsonArray Matrix(MBA2.TMBAMat4 m) => new((JsonNode?[])[ToLong(m.M00 * 1e9), ToLong(m.M01 * 1e9), ToLong(m.M02 * 1e9), ToLong(m.M03 * 1e9), ToLong(m.M10 * 1e9), ToLong(m.M11 * 1e9), ToLong(m.M12 * 1e9), ToLong(m.M13 * 1e9), ToLong(m.M20 * 1e9), ToLong(m.M21 * 1e9), ToLong(m.M22 * 1e9), ToLong(m.M23 * 1e9), ToLong(m.M30 * 1e6), ToLong(m.M31 * 1e6), ToLong(m.M32 * 1e6), ToLong(m.M33 * 1e9)]);
    private static JsonArray Vector(MBA2.TMBAVec3 v) => new((JsonNode?[])[ToLong(v.X * 1e6), ToLong(v.Y * 1e6), ToLong(v.Z * 1e6)]);
    private static long ToLong(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value > long.MaxValue || value < long.MinValue)
            throw new InvalidDataException("Native MbaDoc transform is not finite.");
        return checked((long)Math.Round(value, MidpointRounding.AwayFromZero));
    }
    private static void VerifyBindings(ServerConfig config, JsonObject root)
    {
        if (root["schema"]?.GetValue<string>() != MbaMirrorCodec.BindingsSchema || root["version"]?.GetValue<string>() != DesignMerkle.Version)
            throw new ApiException(400, "MBA_CHILD_BINDINGS_INVALID", "Schema/version mismatch.");
        foreach (var row in (root["bindings"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            var bundle = config.RequireAllowedPath(Required(row, "board_bundle_path"));
            var manifestPath = Path.Combine(bundle, "manifest.json");
            var verified = DesignMerkle.VerifyBundle(manifestPath, bundle);
            var expected = Required(row, "board_manifest_hash");
            if (verified["manifest_hash"]?.GetValue<string>() != expected)
                throw new ApiException(409, "CHILD_BOARD_MANIFEST_STALE", bundle, new
                {
                    expected,
                    actual = verified["manifest_hash"]?.GetValue<string>()
                });
            var contract = config.RequireAllowedPath(Required(row, "project_contract_path"));
            var actual = "sha256:" + Hash(contract);
            var contractExpected = Required(row, "project_contract_hash");
            if (actual != contractExpected)
                throw new ApiException(409, "CHILD_PROJECT_CONTRACT_STALE", contract, new
                {
                    expected = contractExpected,
                    actual
                });
        }
    }
    internal static (MBA.IMBA_ServerDocument Document, IServerDocument ClientDocument) Open(IClient client, string path)
    {
        client.StartServer("MultiBoardAssembly");
        var server = IClientHelper.GetServerModuleByName(client, "MultiBoardAssembly") as MBA.IMBA_ServerModule ?? throw new ApiException(503, "MBA_SERVER_UNAVAILABLE", path);
        var kind = client.GetDocumentKindFromDocumentPath(path);
        var clientDocument = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, kind, path) ?? throw new ApiException(422, "MBADOC_CLIENT_OPEN_FAILED", path);
        ForegroundLease.ShowDocument(client, clientDocument);
        var document = server.GetAssemblyByPath(path) ?? server.LoadAssemblyByPath(path) ?? throw new ApiException(422, "MBADOC_OPEN_FAILED", path);
        if (document is not MBA2.IMBA2_SDK_Document)
            throw new ApiException(503, "MBA_SDK_DOCUMENT_UNAVAILABLE", path);
        return (document, clientDocument);
    }
    internal static void WaitLoaded(MBA2.IMBA2_SDK_Document document)
    {
        for (var attempt = 0; attempt < 200 && document.GetPartCount() == 0; attempt++)
        {
            Thread.Sleep(50);
            System.Windows.Forms.Application.DoEvents();
        }
    }
    internal static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Required(JsonObject value, string name) => value[name]?.GetValue<string>() is string text && !string.IsNullOrWhiteSpace(text) ? text : throw new ApiException(400, "FIELD_REQUIRED", name);
}
