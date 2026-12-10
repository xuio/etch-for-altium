using System.Security.Cryptography;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using DXP;

namespace Etch.Plugin;

/// <summary>Hash-bound, journaled candidate Draftsman plan/apply.</summary>
internal static class DraftsmanStateActions
{
    internal static object Initialize(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.draftsman.initialize params", "project_path", "pcb_path", "path", "template_path", "observed_bundle_path", "receipt_path", "pdf_path", "items");
        var config = ServerConfig.Load();
        var project = config.RequireAllowedPath(Required(parameters, "project_path"));
        var pcb = config.RequireAllowedPath(Required(parameters, "pcb_path"));
        var path = config.RequireAllowedPath(Required(parameters, "path"));
        var template = config.RequireAllowedPath(Required(parameters, "template_path"));
        var observed = config.RequireAllowedPath(Required(parameters, "observed_bundle_path"));
        var receiptPath = config.RequireAllowedPath(Required(parameters, "receipt_path"));
        var pdfPath = config.RequireAllowedPath(Required(parameters, "pdf_path"));
        if (File.Exists(path))
            throw new ApiException(409, "OUTPUT_EXISTS", path);
        if (!File.Exists(project) || !File.Exists(pcb) || !File.Exists(template))
            throw new ApiException(404, "DRAFTSMAN_INITIALIZE_INPUT_NOT_FOUND", "A required project, PCB or template file is missing.", new
            {
                project,
                pcb,
                template
            });
        var projectBefore = QualifiedHash(project);
        var pcbBefore = QualifiedHash(pcb);
        var templateHash = QualifiedHash(template);
        Directory.CreateDirectory(Path.GetDirectoryName(receiptPath)!);
        var initialize = new JsonObject { { "project_path", project }, { "pcb_path", pcb }, { "path", path }, { "template_path", template }, { "overwrite", false } };
        var seededItemCount = 0;
        if (parameters.TryGetProperty("items", out var items))
        {
            if (items.ValueKind != JsonValueKind.Array)
                throw new ApiException(400, "DRAFTSMAN_ITEMS_INVALID", "items must be an array.");
            seededItemCount = items.GetArrayLength();
            initialize["items"] = JsonNode.Parse(items.GetRawText());
        }
        var created = ReOverlay.Require(o => o.Draftsman, "draftsman").Initialize(client, JsonSerializer.SerializeToElement(initialize, JsonOptions.Default));
        var pull = DraftsmanMirrorActions.Pull(client, JsonSerializer.SerializeToElement(new
        {
            path,
            output_directory = observed,
            force_refresh = true,
            snapshot_path = receiptPath + ".snapshot.json"
        }, JsonOptions.Default));
        var manifest = ProviderDocuments.Read(Path.Combine(observed, "manifest.json"));
        var loss = DesignMerkle.ReadRootDocument(Path.Combine(observed, "manifest.json"), observed, "loss");
        if (loss["complete"]?.GetValue<bool>() != true || (loss["blockers"]?.AsArray().Count ?? 0) != 0)
            throw new ApiException(422, "DRAFTSMAN_INITIALIZE_LOSS", "Created Draftsman document is observe-only.", loss.DeepClone());
        if (QualifiedHash(pcb) != pcbBefore)
            throw new ApiException(422, "DRAFTSMAN_SOURCE_CHURN", pcb);
        var pdf = ReOverlay.Require(o => o.Draftsman, "draftsman").ExportPdf(client, JsonSerializer.SerializeToElement(new
        {
            path,
            output_path = pdfPath,
            overwrite = true
        }, JsonOptions.Default));
        var receipt = new JsonObject { { "schema", "org.etch.draftsman-initialize-receipt" }, { "version", DesignMerkle.Version }, { "status", "created" }, { "path", path }, { "project_path", project }, { "project_sha256_before", projectBefore }, { "project_sha256_after", QualifiedHash(project) }, { "pcb_path", pcb }, { "pcb_sha256", pcbBefore }, { "template_path", template }, { "template_sha256", templateHash }, { "seeded_item_count", seededItemCount }, { "native_sha256", QualifiedHash(path) }, { "observed_manifest_hash", manifest["content_hash"]?.DeepClone() }, { "loss_complete", true }, { "native_pdf", JsonSerializer.SerializeToNode(pdf, JsonOptions.Default) }, { "completed_unix_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
        Stamp(receiptPath, receipt);
        return new
        {
            status = "created",
            path,
            observed_bundle_path = observed,
            manifest_hash = manifest["content_hash"]?.GetValue<string>(),
            loss_complete = true,
            seeded_item_count = seededItemCount,
            source_document_churn = false,
            receipt_path = receiptPath,
            pdf,
            created,
            authority = "explicit template-bound native PcbDrawing initialization, native item cloning, source binding, safe-save/reopen, strict pull and native PDF proof"
        };
    }

    internal static object Plan(JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.draftsman.plan params", "path", "desired_bundle_path", "observed_bundle_path", "plan_path", "artifact_path");
        var input = Inputs(parameters);
        var plan = Build(input);
        DesignMerkle.WriteBomFree(input.PlanPath, plan, true);
        return new
        {
            status = plan["blockers"]?.AsArray().Count == 0 ? "planned" : "blocked",
            path = input.Path,
            plan_path = input.PlanPath,
            plan_hash = plan["content_hash"]?.GetValue<string>(),
            summary = plan["summary"]?.DeepClone(),
            altium_object_model_touched = false,
            authority = "shared .NET low-tier Draftsman IR-v2 planner"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.draftsman.apply params", "path", "desired_bundle_path", "observed_bundle_path", "plan_path", "expected_plan_hash", "journal_path", "receipt_path", "approval_path", "attribution_ledger_path", "pdf_path", "fault_after", "artifact_path");
        var input = Inputs(parameters);
        var config = ServerConfig.Load();
        var expected = Required(parameters, "expected_plan_hash");
        var journalPath = config.RequireAllowedPath(Required(parameters, "journal_path"));
        var receiptPath = config.RequireAllowedPath(Required(parameters, "receipt_path"));
        var pdfPath = config.RequireAllowedPath(Required(parameters, "pdf_path"));
        ApprovalAttributionActions.Preflight(parameters);
        var saved = ApprovalInputGuard.Plan(() => SavedPlanInputs.Draftsman(input.PlanPath));
        OutputFolders.Prepare(parameters, config, "journal_path", "receipt_path", "attribution_ledger_path", "pdf_path", "artifact_path");
        using var stateLock = ProviderStateLock.Acquire(input.Path, "design.draftsman.apply");
        var fresh = Build(input);
        if (!FileSha256.Matches(expected, saved["content_hash"]?.GetValue<string>()) || !FileSha256.Matches(expected, fresh["content_hash"]?.GetValue<string>()) || !JsonNode.DeepEquals(saved, fresh))
            throw new ApiException(409, "DRAFTSMAN_PLAN_STALE", "Saved and freshly reproduced Draftsman plans differ.");
        if ((fresh["blockers"]?.AsArray().Count ?? 0) != 0)
            throw new ApiException(409, "DRAFTSMAN_PLAN_BLOCKED", "Draftsman plan has blockers.", fresh["blockers"]?.DeepClone());
        var attribution = ApprovalAttributionActions.Require(parameters, fresh);
        var nativeBefore = QualifiedHash(input.Path);
        if (nativeBefore != fresh["native_sha256"]?.GetValue<string>())
            throw new ApiException(409, "NATIVE_STATE_STALE", "Draftsman document changed after planning.");
        // The installed Draftsman extension exposes its document model through
        // a live editor view. Prove that precondition before journal/backup so
        // a hidden/disabled window can never fail in the mutation interval.
        _ = ReOverlay.Require(o => o.Draftsman, "draftsman").NativeSnapshot(client, input.Path);
        var nativePreflight = QualifiedHash(input.Path);
        if (nativePreflight != nativeBefore)
            throw new ApiException(422, "DRAFTSMAN_PREFLIGHT_MUTATED_DOCUMENT", input.Path);
        var desired = Index(DesignMerkle.ReadCollections(Path.Combine(input.DesiredRoot, "manifest.json"), input.DesiredRoot));
        var nativeOperations = Translate(fresh, desired, input.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);
        var backup = journalPath + ".native.bak";
        { File.Copy(input.Path, backup, true); Etch.ProviderData.RestartRollbackCore.Track(input.Path, backup); }
        var source = Source(desired);
        var sourceHash = source is not null && File.Exists(source) ? QualifiedHash(source!) : null;
        var journal = new JsonObject { { "schema", "org.etch.draftsman-transaction-journal" }, { "version", DesignMerkle.Version }, { "status", "prepared" }, { "path", input.Path }, { "plan_hash", expected }, { "native_sha256_before", nativeBefore }, { "backup_path", backup }, { "started_unix_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
        Stamp(journalPath, journal);
        try
        {
            journal["status"] = "mutating";
            Stamp(journalPath, journal);
            var raw = new JsonObject { { "path", input.Path }, { "expected_sha256", nativeBefore[7..] }, { "operations", nativeOperations } };
            var fault = JsonFields.Int(parameters, "fault_after", -1);
            if (fault > 0)
                raw["fault_after"] = fault;
            _ = ReOverlay.Require(o => o.Draftsman, "draftsman").Apply(client, JsonSerializer.SerializeToElement(raw, JsonOptions.Default));
            _ = DraftsmanMirrorActions.Pull(client, JsonSerializer.SerializeToElement(new
            {
                path = input.Path,
                output_directory = input.ObservedRoot,
                force_refresh = true,
                snapshot_path = journalPath + ".applied.snapshot.json"
            }, JsonOptions.Default));
            var second = Build(input);
            if ((second["operations"]?.AsArray().Count ?? 0) != 0 || (second["blockers"]?.AsArray().Count ?? 0) != 0)
                throw new ApiException(422, "DRAFTSMAN_CONVERGENCE_FAILED", "Save/reopen/pull did not produce an empty second plan.", new
                {
                    summary = second["summary"]?.DeepClone(),
                    operations = second["operations"]?.DeepClone(),
                    blockers = second["blockers"]?.DeepClone()
                });
            if (sourceHash is not null && QualifiedHash(source!) != sourceHash)
                throw new ApiException(422, "DRAFTSMAN_SOURCE_CHURN", source!);
            var pdf = ReOverlay.Require(o => o.Draftsman, "draftsman").ExportPdf(client, JsonSerializer.SerializeToElement(new
            {
                path = input.Path,
                output_path = pdfPath,
                overwrite = true
            }, JsonOptions.Default));
            var receipt = new JsonObject { { "schema", "org.etch.draftsman-apply-receipt" }, { "version", DesignMerkle.Version }, { "status", "converged" }, { "path", input.Path }, { "plan_hash", expected }, { "native_sha256_before", nativeBefore }, { "native_sha256_after", QualifiedHash(input.Path) }, { "second_plan_hash", second["content_hash"]?.DeepClone() }, { "second_plan_empty", true }, { "source_document_churn", false }, { "native_pdf", JsonSerializer.SerializeToNode(pdf, JsonOptions.Default) }, { "completed_unix_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
            ApprovalAttributionActions.Attach(receipt, attribution);
            Stamp(receiptPath, receipt);
            journal["status"] = "complete";
            journal["receipt_path"] = receiptPath;
            journal["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Stamp(journalPath, journal);
            ApprovalAttributionActions.Commit(attribution, receiptPath, receipt["content_hash"]!.GetValue<string>());
            return new
            {
                status = "converged",
                path = input.Path,
                plan_hash = expected,
                native_sha256 = QualifiedHash(input.Path),
                second_plan_hash = second["content_hash"]?.GetValue<string>(),
                second_plan_empty = true,
                source_document_churn = false,
                journal_path = journalPath,
                receipt_path = receiptPath,
                pdf,
                authority = "preflighted live Draftsman model, backup-first serial setters, safe-save/reopen/pull, empty second plan and native PDF"
            };
        }
        catch (Exception error)
        {
            try
            {
                ReOverlay.Require(o => o.Draftsman, "draftsman").CloseForTransaction(client, input.Path);
                File.Copy(backup, input.Path, true);
                if (QualifiedHash(input.Path) != nativeBefore)
                    throw new IOException("Restored Draftsman hash mismatch.");
                _ = DraftsmanMirrorActions.Pull(client, JsonSerializer.SerializeToElement(new
                {
                    path = input.Path,
                    output_directory = input.ObservedRoot,
                    force_refresh = true,
                    snapshot_path = journalPath + ".rollback.snapshot.json"
                }, JsonOptions.Default));
                if (sourceHash is not null && QualifiedHash(source!) != sourceHash)
                    throw new IOException("Source PCB changed during rollback.");
                journal["status"] = "rolled-back";
                journal["rollback_verified"] = true;
                journal["error"] = error.Message;
                journal["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Stamp(journalPath, journal);
            }
            catch (Exception rollback) { throw new ApiException(500, "DRAFTSMAN_ROLLBACK_FAILED", "Draftsman apply and byte-exact rollback both failed.", new { apply_error = error.Message, rollback_error = rollback.Message, journal_path = journalPath }); }
            throw new ApiException(422, "DRAFTSMAN_APPLY_ROLLED_BACK", "Draftsman apply failed; byte-exact document and observed mirror were restored.", new
            {
                error = error.Message,
                code = (error as ApiException)?.Code,
                details = (error as ApiException)?.Details,
                journal_path = journalPath,
                rollback_verified = true
            });
        }
    }

    private static JsonArray Translate(JsonObject plan, Dictionary<string, JsonObject> desired, string path)
    {
        var pages = desired.Values.Where(value => value["resource_type"]?.GetValue<string>() == "page").ToDictionary(value => Required(value, "address"), value => value["spec"]?["index"]?.GetValue<int>() ?? 0, StringComparer.Ordinal);
        var result = new JsonArray();
        foreach (var operation in plan["operations"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            var address = Required(operation, "address");
            var resource = desired[address];
            var type = resource["resource_type"]?.GetValue<string>();
            var action = operation["action"]?.GetValue<string>();
            var spec = resource["spec"]!.AsObject();
            var paths = operation["changes"]!.AsArray().OfType<JsonObject>().Select(value => value["path"]?.GetValue<string>() ?? "").ToArray();
            if (type == "document")
            {
                if (paths.Any(value => value.Contains("source_pcb_path", StringComparison.Ordinal) || value.Contains("SourceDocumentName", StringComparison.Ordinal)))
                    result.Add(new JsonObject { { "op", "bind_source" }, { "properties", new JsonObject { { "pcb_path", spec["source_pcb_path"]?.GetValue<string>() } } } });
                var documentProperties = new JsonObject();
                if (paths.Any(value => value.Contains("units", StringComparison.OrdinalIgnoreCase)))
                    documentProperties["Units"] = spec["units"]?.DeepClone();
                AddScalarChanges(documentProperties, paths, resource["altium"]?["properties"]?["properties"] as JsonObject, "/altium/properties/properties/values/");
                documentProperties.Remove("SourceDocumentName");
                if (documentProperties.Count > 0)
                    result.Add(new JsonObject { { "op", "document_update" }, { "properties", documentProperties } });
                continue;
            }
            if (type == "page")
            {
                var index = spec["index"]!.GetValue<int>();
                if (action == "create")
                    result.Add(new JsonObject { { "op", "add_page" } });
                var properties = new JsonObject();
                if (action == "create" || paths.Any(value => value == "/spec/name" || value.EndsWith("/Caption", StringComparison.Ordinal)))
                    properties["Caption"] = spec["name"]?.DeepClone();
                if ((action == "create" || paths.Any(value => value is "/spec/width_nm" or "/spec/height_nm" || value.EndsWith("/Size", StringComparison.Ordinal))) && spec["width_nm"] is not null && spec["height_nm"] is not null)
                    properties["Size"] = new JsonObject { { "width", NmToDip(spec["width_nm"]!.GetValue<long>()) }, { "height", NmToDip(spec["height_nm"]!.GetValue<long>()) } };
                AddScalarChanges(properties, paths, resource["altium"]?["properties"] as JsonObject, "/altium/properties/values/");
                result.Add(new JsonObject { { "op", "page_update" }, { "page", index }, { "properties", properties } });
                continue;
            }
            if (type != "item")
                continue;
            var id = int.Parse(spec["unique_id"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);
            var page = pages[spec["page_address"]!.GetValue<string>()];
            if (action == "create")
            {
                var kind = Required(spec, "item_kind");
                var item = new JsonObject { { "type", CreateAlias(kind) }, { "page", page }, { "expected_id", id }, { "clone_from", new JsonObject { { "path", path }, { "page", page }, { "type", kind }, { "occurrence", 1 } } } };
                if (spec["at_nm"] is JsonArray createAt)
                {
                    item["x_mm"] = NmToDip(createAt[0]!.GetValue<long>());
                    item["y_mm"] = NmToDip(createAt[1]!.GetValue<long>());
                }
                if (spec["bounds_nm"] is JsonArray createBounds)
                {
                    item["width_mm"] = NmToDip(createBounds[0]!.GetValue<long>());
                    item["height_mm"] = NmToDip(createBounds[1]!.GetValue<long>());
                }
                var createProperties = new JsonObject();
                if (spec["rotation_udeg"] is JsonValue createRotation)
                    createProperties["Rotation"] = RotationName(createRotation.GetValue<long>());
                if (spec["text"] is not null)
                    createProperties["Text"] = spec["text"]?.DeepClone();
                if (createProperties.Count > 0)
                    item["properties"] = createProperties;
                result.Add(new JsonObject { { "op", "add" }, { "page", page }, { "item", item } });
                continue;
            }
            if (paths.Any(value => value.StartsWith("/spec/drill_intent", StringComparison.Ordinal)))
                result.Add(new JsonObject { { "op", "drill_config" }, { "page", page }, { "id", id }, { "intent", spec["drill_intent"]?.DeepClone() } });
            var updateProperties = new JsonObject();
            if (paths.Any(value => value == "/spec/at_nm" || value.Contains("Location", StringComparison.Ordinal)) && spec["at_nm"] is JsonArray at)
                updateProperties["Location"] = new JsonObject { { "x", NmToDip(at[0]!.GetValue<long>()) }, { "y", NmToDip(at[1]!.GetValue<long>()) } };
            if (paths.Any(value => value == "/spec/bounds_nm" || value.Contains("Size", StringComparison.Ordinal)) && spec["bounds_nm"] is JsonArray bounds)
                updateProperties["Size"] = new JsonObject { { "width", NmToDip(bounds[0]!.GetValue<long>()) }, { "height", NmToDip(bounds[1]!.GetValue<long>()) } };
            if (paths.Any(value => value == "/spec/rotation_udeg" || value.Contains("Rotation", StringComparison.Ordinal)) && spec["rotation_udeg"] is JsonValue rotation)
                updateProperties["Rotation"] = RotationName(rotation.GetValue<long>());
            if (paths.Any(value => value == "/spec/text" || value.Contains("Text", StringComparison.Ordinal)) && spec["text"] is not null)
                updateProperties["Text"] = spec["text"]?.DeepClone();
            AddScalarChanges(updateProperties, paths, spec["settings"] as JsonObject, "/spec/settings/values/");
            AddScalarChanges(updateProperties, paths, resource["altium"]?["properties"] as JsonObject, "/altium/properties/values/");
            if (updateProperties.Count > 0)
                result.Add(new JsonObject { { "op", "update" }, { "page", page }, { "id", id }, { "properties", updateProperties } });
        }
        if (result.Count == 0)
            throw new ApiException(422, "DRAFTSMAN_PLAN_HAS_NO_NATIVE_SETTERS", path);
        return result;
    }
    private static void AddScalarChanges(JsonObject target, IReadOnlyCollection<string> paths, JsonObject? envelope, string prefix)
    {
        if (envelope?["values"] is not JsonObject)
            return;
        foreach (var path in paths.Where(value => value.StartsWith(prefix, StringComparison.Ordinal)))
        {
            var parts = path[prefix.Length..].Split('/');
            if (parts.Length == 0 || parts.Length % 2 == 0 || parts.Where((_, index) => index % 2 == 1).Any(value => value != "values"))
                continue;
            JsonObject? source = envelope;
            var destination = target;
            var valid = true;
            for (var index = 0; index < parts.Length - 1; index += 2)
            {
                if (source?["values"]?[parts[index]] is not JsonObject nested)
                {
                    valid = false;
                    break;
                }
                source = nested;
                if (destination[parts[index]] is not JsonObject patch)
                {
                    patch = new JsonObject { { "values", new JsonObject() } };
                    destination[parts[index]] = patch;
                }
                destination = patch["values"]!.AsObject();
            }
            if (!valid)
                continue;
            var name = parts[^1];
            if (name is "Id" or "Document" or "Page" or "BoardReference" or "ItemType" or "ItemTypeName" or "Stored" or "NeedBoardData")
                continue;
            if (source?["values"]?[name] is JsonValue value)
                destination[name] = value.DeepClone();
            else if (source?["values"]?[name] is null)
                destination[name] = null;
        }
    }
    private static string RotationName(long value) => value switch { 90_000_000 => "Ccw90", 180_000_000 => "Ccw180", 270_000_000 => "Ccw270", _ => "Ccw0" };
    private static double NmToDip(long value) => value * 96d / 25_400_000d;
    private static string CreateAlias(string kind) => kind switch { "BoardAssemblyView" => "assembly_view", "BoardFabricationView" => "fabrication_view", "BoardRealisticView" => "realistic_view", "BoardDrillView" => "drill_view", "DrillTable" => "drill_table", "LayerStackLegend" => "layer_stack_legend", "TransmissionLineTable" => "transmission_line_table", "BillOfMaterials" => "bom", "Table" => "table", "Text" => "text", "Note" => "note", "Line" => "line", "Rectangle" => "rectangle", "Circle" => "circle", "Picture" => "picture", _ => throw new ApiException(422, "DRAFTSMAN_ITEM_KIND_UNSUPPORTED", kind) };
    private static InputsValue Inputs(JsonElement parameters)
    {
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "path"));
        var desired = config.RequireAllowedPath(Required(parameters, "desired_bundle_path"));
        var observed = config.RequireAllowedPath(Required(parameters, "observed_bundle_path"));
        var plan = config.RequireAllowedPath(Required(parameters, "plan_path"));
        if (!File.Exists(path) || !File.Exists(Path.Combine(desired, "manifest.json")) || !File.Exists(Path.Combine(observed, "manifest.json")))
            throw new ApiException(404, "DRAFTSMAN_STATE_INPUT_NOT_FOUND", path);
        return new(path, desired, observed, plan);
    }
    private static JsonObject Build(InputsValue input) => DraftsmanPlanCore.Build(Path.Combine(input.DesiredRoot, "manifest.json"), input.DesiredRoot, Path.Combine(input.ObservedRoot, "manifest.json"), input.ObservedRoot);
    private static Dictionary<string, JsonObject> Index(JsonObject collections) => collections.SelectMany(pair => pair.Value?.AsArray().OfType<JsonObject>() ?? []).ToDictionary(value => Required(value, "address"), value => value, StringComparer.Ordinal);
    private static string? Source(Dictionary<string, JsonObject> resources) => resources.Values.SingleOrDefault(value => value["resource_type"]?.GetValue<string>() == "document")?["spec"]?["source_pcb_path"]?.GetValue<string>();
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name); private static string Required(JsonObject value, string name) => value[name]?.GetValue<string>() is { Length: > 0 } result ? result : throw new ApiException(422, "DRAFTSMAN_SPEC_FIELD_REQUIRED", name); private static string QualifiedHash(string path)
    {
        using var stream = File.OpenRead(path);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static void Stamp(string path, JsonObject value)
    {
        value.Remove("content_hash");
        value["content_hash"] = ProviderDocuments.QualifiedHash(value);
        DesignMerkle.WriteBomFree(path, value, true);
    }
    private sealed record InputsValue(string Path, string DesiredRoot, string ObservedRoot, string PlanPath);
}
