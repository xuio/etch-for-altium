using System.Security.Cryptography;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>Opaque, hash-bound capture of Altium's native SI/PI exchange carriers.</summary>
internal static class SiPiCarrierActions
{
    private static readonly string ProviderHash = DesignMerkle.QualifiedHash(new JsonObject
    {
        ["provider"] = "org.etch.si-pi-native-carriers",
        ["version"] = "1.0.0",
        ["primary"] = "ipc-2581",
        ["secondary"] = "odb++",
        ["payload_policy"] = "opaque",
        ["isolation"] = "one-native-folder-medium-per-carrier"
    });

    internal static object Capture(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "si_pi.carriers.capture params", "project_path", "pcb_path", "pcb_bundle_directory", "outjob_path",
            "output_directory", "variant_name", "policy_hash", "expected_project_sha256", "expected_pcb_sha256",
            "expected_pcb_manifest_hash", "expected_outjob_sha256", "carriers", "receipt_path", "artifact_path");
        var config = ServerConfig.Load();
        var projectPath = config.RequireAllowedPath(Required(parameters, "project_path"));
        var pcbPath = config.RequireAllowedPath(Required(parameters, "pcb_path"));
        var bundleRoot = config.RequireAllowedPath(Required(parameters, "pcb_bundle_directory"));
        var outjobPath = config.RequireAllowedPath(Required(parameters, "outjob_path"));
        var outputRoot = config.RequireAllowedPath(Required(parameters, "output_directory"));
        var receiptPath = config.RequireAllowedPath(Required(parameters, "receipt_path"));
        var policyHash = RequiredHash(parameters, "policy_hash");
        var expectedProject = RequiredHash(parameters, "expected_project_sha256");
        var expectedPcb = RequiredHash(parameters, "expected_pcb_sha256");
        var expectedManifest = RequiredHash(parameters, "expected_pcb_manifest_hash");
        var expectedOutjob = RequiredHash(parameters, "expected_outjob_sha256");
        if (!File.Exists(projectPath) || !projectPath.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PROJECT_NOT_FOUND", projectPath);
        if (!File.Exists(pcbPath) || !pcbPath.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", pcbPath);
        if (!File.Exists(outjobPath) || !outjobPath.EndsWith(".OutJob", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "OUTJOB_NOT_FOUND", outjobPath);
        if (Directory.Exists(outputRoot) && Directory.EnumerateFileSystemEntries(outputRoot).Any())
            throw new ApiException(409, "CARRIER_OUTPUT_NOT_EMPTY", outputRoot);
        Directory.CreateDirectory(outputRoot);
        RequireFileHash(projectPath, expectedProject);
        RequireFileHash(pcbPath, expectedPcb);
        RequireFileHash(outjobPath, expectedOutjob);

        var manifestPath = Path.Combine(bundleRoot, "manifest.json");
        _ = DesignMerkle.VerifyBundle(manifestPath, bundleRoot);
        var manifest = JsonNode.Parse(File.ReadAllBytes(manifestPath))!.AsObject();
        if (!FileSha256.Matches(expectedManifest, manifest["content_hash"]?.GetValue<string>()))
            throw new ApiException(409, "PCB_MANIFEST_HASH_STALE", manifestPath, new
            {
                expected = expectedManifest,
                actual = manifest["content_hash"]?.GetValue<string>()
            });
        if (manifest["native"]?["path"]?.GetValue<string>() is not string nativePath || !Path.GetFullPath(nativePath).Equals(Path.GetFullPath(pcbPath), StringComparison.OrdinalIgnoreCase)
            || !FileSha256.Matches(expectedPcb, manifest["native"]?["sha256"]?.GetValue<string>()))
            throw new ApiException(409, "PCB_MANIFEST_NATIVE_BINDING_MISMATCH", manifestPath);
        if (manifest["policy_hash"]?.GetValue<string>() != policyHash)
            throw new ApiException(409, "PCB_MANIFEST_POLICY_MISMATCH", manifestPath);
        var loss = DesignMerkle.ReadRootDocument(manifestPath, bundleRoot, "loss");
        if (loss["complete"]?.GetValue<bool>() != true || (loss["blockers"]?.AsArray().Count ?? 0) != 0)
            throw new ApiException(422, "PCB_MIRROR_LOSS_BLOCKS_CARRIER", manifestPath, loss);
        var stack = DesignMerkle.ReadCollections(manifestPath, bundleRoot).SelectMany(pair => pair.Value?.AsArray().OfType<JsonObject>() ?? [])
            .SingleOrDefault(value => value["address"]?.GetValue<string>() == "pcb/layer-stack/physical" && value["resource_type"]?.GetValue<string>() == "layer-stack")
            ?? throw new ApiException(422, "PCB_LAYER_STACK_RESOURCE_MISSING", manifestPath);
        var stackHash = DesignMerkle.QualifiedHash(stack);

        if (!parameters.TryGetProperty("carriers", out var carrierElement) || carrierElement.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "CARRIERS_REQUIRED", "carriers");
        var requested = carrierElement.EnumerateArray().Select(ParseCarrier).ToArray();
        if (requested.Length != 2 || requested.Count(value => value.Kind == "ipc-2581" && value.Role == "primary") != 1 || requested.Count(value => value.Kind == "odb++" && value.Role == "secondary") != 1)
            throw new ApiException(400, "CARRIER_SET_INVALID", "Exactly primary IPC-2581 and secondary ODB++ are required.");
        if (requested.Select(value => value.OutputMedium).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 2)
            throw new ApiException(400, "CARRIER_MEDIA_NOT_ISOLATED", "Each carrier requires a distinct native Folder Structure medium.");

        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        if (project.DM_IndexOfSourceDocument(pcbPath) < 0 || project.DM_IndexOfSourceDocument(outjobPath) < 0)
            throw new ApiException(422, "CARRIER_SOURCE_NOT_PROJECT_MEMBER", projectPath);
        _ = IClientHelper.GetDocumentByPath(client, outjobPath) ?? IClientHelper.OpenDocument(client, "OUTPUTJOB", outjobPath) ?? throw new ApiException(422, "OUTJOB_OPEN_FAILED", outjobPath);
        var rows = new JsonArray();
        foreach (var carrier in requested.OrderBy(value => value.Role, StringComparer.Ordinal))
        {
            // OutJobActions.Run deliberately closes and reopens the document to
            // restore the authored compound-storage bytes exactly. Every IWSM
            // projection obtained before that close becomes invalid, so resolve
            // the workspace document afresh for every carrier transaction.
            var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", ""));
            var model = IWorkspaceHelper.DM_GetOutputJobDocumentByPath(workspace, outjobPath) ?? throw new ApiException(422, "OUTJOB_MODEL_UNAVAILABLE", outjobPath);
            var medium = Enumerable.Range(0, model.GetState_OutputMediumCount()).Select(index => IWSM_OutputJobDocumentHelper.GetState_OutputMedium(model, index))
                .SingleOrDefault(value => value is not null && value.GetState_Name().Equals(carrier.OutputMedium, StringComparison.OrdinalIgnoreCase))
                ?? throw new ApiException(404, "CARRIER_MEDIUM_NOT_FOUND", carrier.OutputMedium);
            var enabled = Enumerable.Range(0, model.GetState_MediumOutputersCount(medium)).Select(index => IWSM_OutputJobDocumentHelper.GetState_MediumOutputer(model, medium, index)).Where(value => value is not null).Cast<IOutputer>().ToArray();
            if (enabled.Length != 1)
                throw new ApiException(422, "CARRIER_MEDIUM_NOT_ISOLATED", carrier.OutputMedium, new
                {
                    enabled = enabled.Select(value => ((WS_Interfaces.IWSM_Outputer)(object)value).DM_ViewName()).ToArray()
                });
            var outputer = (WS_Interfaces.IWSM_Outputer)(object)enabled[0];
            if (!outputer.DM_ViewName().Equals(carrier.ViewName, StringComparison.OrdinalIgnoreCase) || !MatchesGenerator(carrier.Kind, outputer.DM_GeneratorName(), outputer.DM_ViewName()))
                throw new ApiException(422, "CARRIER_GENERATOR_MISMATCH", carrier.ViewName, new
                {
                    actual_view = outputer.DM_ViewName(),
                    actual_generator = outputer.DM_GeneratorName()
                });
            var parameterRows = Enumerable.Range(0, outputer.DM_ParameterCount()).Select(index => outputer.DM_Parameters(index)).Where(value => value is not null)
                .Select(value => new JsonObject { ["name"] = value!.DM_Name(), ["value"] = value.DM_Value() ?? "" }).OrderBy(value => value["name"]!.GetValue<string>(), StringComparer.Ordinal).ToArray();
            var settings = new JsonObject
            {
                ["kind"] = carrier.Kind,
                ["role"] = carrier.Role,
                ["output_medium"] = carrier.OutputMedium,
                ["view_name"] = outputer.DM_ViewName(),
                ["generator_name"] = outputer.DM_GeneratorName(),
                ["document_path"] = outputer.DM_GetDocumentPath(),
                ["print_order"] = outputer.GetPrintOrderForOutputMedium(carrier.OutputMedium),
                ["parameters"] = new JsonArray(parameterRows)
            };
            var carrierRoot = Path.Combine(outputRoot, carrier.Kind == "ipc-2581" ? "ipc-2581" : "odbpp");
            var runRequest = JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath,
                path = outjobPath,
                output_directory = carrierRoot,
                output_kind = "folder",
                output_medium = carrier.OutputMedium,
                overwrite_existing = false,
                open_output = false,
                variant_name = carrier.VariantName
            }, JsonOptions.Default);
            var run = JsonSerializer.SerializeToNode(OutJobActions.Run(client, runRequest), JsonOptions.Default)!.AsObject();
            var files = run["files"]?.AsArray() ?? throw new ApiException(422, "CARRIER_ARTIFACTS_MISSING", carrier.Kind);
            if (files.Count == 0 || files.OfType<JsonObject>().Any(file => (file["bytes"]?.GetValue<long>() ?? 0) <= 0))
                throw new ApiException(422, "CARRIER_ARTIFACTS_INVALID", carrier.Kind);
            var canonicalRoot = Path.GetFullPath(carrierRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var artifacts = new JsonArray();
            foreach (var file in files.OfType<JsonObject>().OrderBy(file => file["path"]?.GetValue<string>(), StringComparer.OrdinalIgnoreCase))
            {
                var path = Path.GetFullPath(file["path"]?.GetValue<string>() ?? throw new ApiException(422, "CARRIER_ARTIFACT_PATH_MISSING", carrier.Kind));
                if (!path.StartsWith(canonicalRoot, StringComparison.OrdinalIgnoreCase))
                    throw new ApiException(422, "CARRIER_ARTIFACT_OUTSIDE_ROOT", path);
                var rawHash = file["sha256"]?.GetValue<string>() ?? throw new ApiException(422, "CARRIER_ARTIFACT_HASH_MISSING", path);
                artifacts.Add(new JsonObject
                {
                    ["path"] = path,
                    ["relative_path"] = Path.GetRelativePath(carrierRoot, path).Replace('\\', '/'),
                    ["bytes"] = file["bytes"]?.DeepClone(),
                    ["last_write_utc"] = file["last_write_utc"]?.DeepClone(),
                    ["sha256"] = rawHash.StartsWith("sha256:", StringComparison.Ordinal) ? rawHash : "sha256:" + rawHash.ToLowerInvariant()
                });
            }
            rows.Add(new JsonObject
            {
                ["kind"] = carrier.Kind,
                ["role"] = carrier.Role,
                ["variant_name"] = carrier.VariantName,
                ["settings"] = settings,
                ["settings_hash"] = DesignMerkle.QualifiedHash(settings),
                ["artifact_root"] = carrierRoot,
                ["artifacts"] = artifacts,
                ["native_run"] = run
            });
        }
        RequireFileHash(projectPath, expectedProject);
        RequireFileHash(pcbPath, expectedPcb);
        RequireFileHash(outjobPath, expectedOutjob);
        var receipt = new JsonObject
        {
            ["schema"] = "org.etch.si-pi-carrier-capture",
            ["version"] = "1.0.0",
            ["status"] = "captured",
            ["project"] = new JsonObject { ["path"] = projectPath, ["sha256"] = expectedProject },
            ["pcb"] = new JsonObject { ["path"] = pcbPath, ["sha256"] = expectedPcb, ["manifest_path"] = manifestPath, ["manifest_hash"] = expectedManifest, ["policy_hash"] = policyHash, ["layer_stack_address"] = "pcb/layer-stack/physical", ["layer_stack_hash"] = stackHash },
            ["outjob"] = new JsonObject { ["path"] = outjobPath, ["sha256"] = expectedOutjob },
            ["provider_hash"] = ProviderHash,
            ["carriers"] = rows,
            ["opaque_payload_policy"] = "capture-and-hash-only; no IPC-2581 XML or ODB++ payload parsing, interpretation, rewriting or replacement authority",
            ["production_documents_touched"] = false,
            ["authority"] = "verified managed PCB mirror plus exact native project membership and isolated native IWSM OutJob generator runs with fresh nonzero allowlisted artifact hashes"
        };
        ProviderDocuments.StampAndWrite(receiptPath, receipt);
        return new
        {
            status = "captured",
            receipt_path = receiptPath,
            receipt_hash = receipt["content_hash"]?.GetValue<string>(),
            project_sha256 = expectedProject,
            pcb_sha256 = expectedPcb,
            pcb_manifest_hash = expectedManifest,
            layer_stack_hash = stackHash,
            outjob_sha256 = expectedOutjob,
            provider_hash = ProviderHash,
            carriers = rows,
            authority = receipt["authority"]?.GetValue<string>()
        };
    }

    private sealed record Carrier(string Kind, string Role, string OutputMedium, string ViewName, string? VariantName);
    private static Carrier ParseCarrier(JsonElement value)
    {
        JsonFields.Only(value, "carrier", "kind", "role", "output_medium", "view_name", "variant_name");
        var kind = Required(value, "kind").ToLowerInvariant();
        var role = Required(value, "role").ToLowerInvariant();
        if (kind is not ("ipc-2581" or "odb++"))
            throw new ApiException(400, "CARRIER_KIND_INVALID", kind);
        if (role is not ("primary" or "secondary"))
            throw new ApiException(400, "CARRIER_ROLE_INVALID", role);
        return new(kind, role, Required(value, "output_medium"), Required(value, "view_name"), JsonFields.String(value, "variant_name"));
    }
    private static bool MatchesGenerator(string kind, string generator, string view)
    {
        var value = (generator + " " + view).Replace("_", "-").Replace(" ", "").ToUpperInvariant();
        return kind == "ipc-2581"
            ? value.Contains("IPC-2581") || value.Contains("IPC2581")
            : generator.Equals("ODB", StringComparison.OrdinalIgnoreCase) || value.Contains("ODB++") || value.Contains("ODBPP");
    }
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string RequiredHash(JsonElement value, string name)
    {
        var hash = Required(value, name);
        if (!hash.StartsWith("sha256:", StringComparison.Ordinal) || hash.Length != 71 || !hash[7..].All(char.IsAsciiHexDigit))
            throw new ApiException(400, "HASH_INVALID", name);
        return hash.ToLowerInvariant();
    }
    private static string FileHash(string path)
    {
        using var stream = File.OpenRead(path);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static void RequireFileHash(string path, string expected)
    {
        var actual = FileHash(path);
        if (actual != expected)
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new
            {
                expected,
                actual
            });
    }
}
