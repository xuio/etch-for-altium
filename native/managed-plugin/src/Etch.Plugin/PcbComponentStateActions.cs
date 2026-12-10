using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Read-only exact native component-placement inspection.</summary>
internal static class PcbComponentStateActions
{
    /// <summary>Read the actual primitives of placed footprints without creating a library or modifying the board.</summary>
    internal static object InspectPrimitives(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.component_primitives.inspect params", "path", "designators", "model_output_directory", "artifact_path");
        var path = ServerConfig.Load().RequireAllowedPath(Required(parameters, "path"));
        if (!path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        if (!parameters.TryGetProperty("designators", out var requested) || requested.ValueKind != JsonValueKind.Array || requested.GetArrayLength() is < 1 or > 16)
            throw new ApiException(400, "DESIGNATORS_REQUIRED", "Select 1–16 placed components for bounded primitive inspection.");
        var selected = requested.EnumerateArray().Select(value => value.GetString() ?? throw new ApiException(400, "STRING_REQUIRED", "designators"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var modelDirectory = JsonFields.String(parameters, "model_output_directory") is { } directory
            ? ServerConfig.Load().RequireAllowedPath(directory) : null;
        if (modelDirectory is not null)
            Directory.CreateDirectory(modelDirectory);
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path)
            ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "pcb.component_primitives.inspect", static (message, details) => new ApiException(500, "READ_ONLY_COMPONENT_INSPECTION_MUTATED_DOCUMENT", message, details));
        {
            var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
            var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
            var rows = new List<object>();
            foreach (var component in PcbRuleActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject")).Cast<PCB.IPCB_Component>())
            {
                var placement = PcbMirrorActions.Component(component);
                var designator = placement["designator"]?.GetValue<string>() ?? "";
                if (!selected.Contains(designator))
                    continue;
                var page = LibraryActions.InspectPcbPrimitives((PCB.IPCB_Group)component, designator, 0, 5000);
                if (page.Total != page.Items.Length)
                    throw new ApiException(422, "PCB_COMPONENT_PRIMITIVES_TRUNCATED", designator, new
                    {
                        total = page.Total,
                        limit = 5000
                    });
                var models = new List<object>();
                if (modelDirectory is not null)
                {
                    var group = (PCB.IPCB_Group)component;
                    var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group) ?? throw new ApiException(422, "PCB_PRIMITIVE_ITERATOR_UNAVAILABLE", designator);
                    try
                    {
                        iterator.SetState_FilterAll();
                        for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null;
                             primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                        {
                            if (primitive.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject"))
                                continue;
                            var body = (PCB.IPCB_ComponentBody)primitive;
                            var model = PCB.IPCB_ComponentBodyHelper.GetModel(body) ?? throw new ApiException(422, "COMPONENT_BODY_MODEL_UNAVAILABLE", designator);
                            var modelPath = Path.Combine(modelDirectory, designator + "-body-" + models.Count + ".step");
                            if (File.Exists(modelPath))
                                throw new ApiException(409, "MODEL_OUTPUT_EXISTS", modelPath);
                            if (!body.SaveModelToFile(modelPath) || !File.Exists(modelPath) || new FileInfo(modelPath).Length < 64)
                                throw new ApiException(422, "MODEL_EXPORT_FAILED", designator);
                            models.Add(new
                            {
                                path = modelPath,
                                sha256 = Hash(modelPath),
                                source_file_name = model.GetFileName(),
                                model_checksum = model.GetChecksum(),
                                embedded = model.GetEmbed(),
                                body_unique_name = body.UniqueName()
                            });
                        }
                    }
                    finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
                }
                rows.Add(new
                {
                    placement,
                    pattern = component.GetState_Pattern(),
                    primitive_count = page.Total,
                    primitives = page.Items,
                    models
                });
                selected.Remove(designator);
            }
            if (selected.Count != 0)
                throw new ApiException(404, "PCB_COMPONENT_NOT_FOUND", "Requested placed components were not found.", new
                {
                    missing = selected.Order(StringComparer.OrdinalIgnoreCase).ToArray()
                });
            return InspectionArtifacts.Complete(parameters, guard.Seal(new
            {
                path,
                native_sha256 = "sha256:" + guard.HashBefore,
                components = rows,
                view_focus_required = false,
                coordinate_frame = "PcbDoc board coordinates; apply inverse native component placement for footprint-local coordinates",
                authority = "typed IPCB_Component group iterator and the same primitive codec as native PcbLib inspection"
            }));
        }
    }

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.components.inspect params", "path", "designators", "artifact_path");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        var selected = parameters.TryGetProperty("designators", out var designators)
            ? designators.EnumerateArray().Select(value => value.GetString() ?? throw new ApiException(400, "STRING_REQUIRED", "designators"))
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path)
            ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "pcb.components.inspect", static (message, details) => new ApiException(500, "READ_ONLY_COMPONENT_INSPECTION_MUTATED_DOCUMENT", message, details));
        {
            var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
            var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
            var objects = PcbRuleActions.Objects(board);
            var classes = objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eClassObject"))
                .Cast<PCB.IPCB_ObjectClass>()
                .Where(value => PCB.IPCB_ObjectClassHelper.GetState_MemberKind(value) == AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_Component"))
                .GroupBy(value => value.GetState_Name() ?? "", StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
            var componentRooms = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var room in PcbRuleActions.Rules(board).Where(value => PCB.IPCB_RuleHelper.GetState_RuleKind(value) == AltiumEnum.Value<PCB.TRuleKind>("eRule_ConfinementConstraint")))
            {
                var name = room.GetState_Name() ?? "";
                var className = ComponentClassName(room.GetState_Scope1Expression());
                if (name.Length == 0 || className is null || !classes.TryGetValue(className, out var matches) || matches.Length != 1)
                    continue;
                var nativeClass = matches[0];
                var count = ((PCB.IPCB_ObjectClass2)nativeClass).GetState_MembersCount();
                for (var index = 0; index < count; index++)
                {
                    var designator = nativeClass.GetState_MemberName(index) ?? "";
                    if (!componentRooms.TryGetValue(designator, out var rooms))
                        componentRooms[designator] = rooms = [];
                    rooms.Add(Mint("pcb/room/", name));
                }
            }
            var components = objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject"))
                .Cast<PCB.IPCB_Component>().Select(native =>
                {
                    var record = PcbMirrorActions.Component(native);
                    PcbComponentSwapActions.AddSideFields(record, native);
                    return record;
                }).Where(value =>
                    selected is null || selected.Contains(value["designator"]?.GetValue<string>() ?? ""))
                .OrderBy(value => value["correlation_key"]?.GetValue<string>(), StringComparer.Ordinal).Select(value =>
                {
                    var key = value["correlation_key"]?.GetValue<string>() ?? "";
                    var designator = value["designator"]?.GetValue<string>() ?? "";
                    value["default_address"] = Mint("pcb/component/c-", key);
                    value["room_addresses"] = new JsonArray((componentRooms.GetValueOrDefault(designator) ?? [])
                        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(room => (JsonNode?)room).ToArray());
                    return value;
                }).ToArray();
            if (selected is not null)
            {
                var found = components.Select(value => value["designator"]?.GetValue<string>() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
                var missing = selected.Where(value => !found.Contains(value)).Order(StringComparer.OrdinalIgnoreCase).ToArray();
                if (missing.Length != 0)
                    throw new ApiException(404, "PCB_COMPONENT_NOT_FOUND", "Requested component designators were not found.", new
                    {
                        missing
                    });
            }
            return InspectionArtifacts.Complete(parameters, guard.Seal(new
            {
                path,
                native_sha256 = "sha256:" + guard.HashBefore,
                component_count = components.Length,
                components,
                exact_fields = new[] { "at_nm", "rotation_udeg", "side", "layer", "mirrored", "flipped_on_layer", "locked", "room_addresses", "correlation_key" },
                view_focus_required = false,
                authority = "typed IPCB_Component/IPCB_Group placement state plus native confinement-rule and component-class membership"
            }));
        }
    }

    internal static object ValidatePlacement(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.components.validate_placement params", "path", "designators", "drc_report_path", "capture_output_directory", "views", "width", "height", "artifact_path");
        // Every required field is checked before Inspect opens the document, so a bad call never leaves it open.
        Required(parameters, "capture_output_directory");
        Required(parameters, "drc_report_path");
        var requestedPath = ServerConfig.Load().RequireAllowedPath(Required(parameters, "path"));
        var openedByAction = IClientHelper.GetDocumentByPath(client, requestedPath) is null;
        var hashAtStart = DocumentLifecycleCore.TryFileSha256(requestedPath);
        try
        {
            return ValidatePlacementOpened(client, parameters, requestedPath, openedByAction, hashAtStart);
        }
        catch (Exception) when (openedByAction)
        {
            CloseAfterFailedRead(client, requestedPath, hashAtStart);
            throw;
        }
    }

    private static object ValidatePlacementOpened(IClient client, JsonElement parameters, string requestedPath, bool openedByAction, string? hashAtStart)
    {
        var path = Required(parameters, "path");
        var designators = parameters.TryGetProperty("designators", out var requested) ? requested.EnumerateArray().Select(value => value.GetString()!).ToArray() : [];
        if (designators.Length == 0)
            throw new ApiException(400, "PLACEMENT_COMPONENTS_REQUIRED", "At least one declared component designator is required.");
        // Whether the document was open before this action, and its file hash: a document the action opened itself is
        // closed without saving when the guarded flag restore refuses (ReadOnlyFlagsCore.DrcReadFlagOutcome), so this
        // read never leaves a document open and modified behind it.
        var inspect = Inspect(client, JsonSerializer.SerializeToElement(new
        {
            path,
            designators
        }, JsonOptions.Default));
        var inspection = JsonSerializer.SerializeToElement(inspect, JsonOptions.Default);
        var nativePath = inspection.GetProperty("path").GetString() ?? path;
        var uniqueIds = inspection.GetProperty("components").EnumerateArray().Select(value => value.GetProperty("unique_id").GetString() ?? "").ToArray();
        // Removing transient violation markers marks the document modified although its bytes are
        // unchanged; restore a clean document's flag afterwards (host 2026-10-05: the job lifecycle
        // refused MODIFIED_JOB_DOCUMENT_NOT_CLOSED, also on main).
        var document = IClientHelper.GetDocumentByPath(client, nativePath);
        var initiallyModified = document?.GetModified() ?? false;
        // Before-state for the guarded flag restore after DRC (file hash + in-memory fingerprint, markers excluded).
        var hashBefore = initiallyModified ? null : hashAtStart;
        var fingerprintBefore = initiallyModified ? null : ReadOnlyJobFlags.Fingerprint(nativePath);
        var clearedBeforeCapture = PcbActions.ClearTransientViolations(nativePath);
        PcbActions.ResetErrorMarkers(client, nativePath);
        var views = parameters.TryGetProperty("views", out var viewValues) ? viewValues.EnumerateArray().Select(value => value.GetString()!).ToArray() : new[] { "2d", "top", "bottom", "isometric" };
        var render = RenderActions.RenderDocument(client, JsonSerializer.SerializeToElement(new
        {
            path,
            output_directory = Required(parameters, "capture_output_directory"),
            width = JsonFields.Int(parameters, "width", 1600),
            height = JsonFields.Int(parameters, "height", 1000),
            force = true,
            views,
            selected_unique_ids = uniqueIds
        }, JsonOptions.Default));
        var renderData = JsonSerializer.SerializeToElement(render, JsonOptions.Default);
        // Native DRC leaves violation markers in the graphical view. Capture the
        // declared source state first so validation overlays cannot contaminate
        // the visual evidence, then run the authoritative native DRC gate.
        var report = Required(parameters, "drc_report_path");
        var drc = PcbActions.RunDrc(client, JsonSerializer.SerializeToElement(new
        {
            path,
            report_path = report
        }, JsonOptions.Default));
        var drcData = JsonSerializer.SerializeToElement(drc, JsonOptions.Default);
        var clearedAfterEvidence = PcbActions.ClearTransientViolations(nativePath);
        PcbActions.ResetErrorMarkers(client, nativePath);
        // DRC sets the flag; clear it only when the file and the design fingerprint are unchanged (never unconditionally),
        // else close a document this action opened itself without saving.
        var modifiedFlag = SettleDrcReadFlag(client, nativePath, document, initiallyModified, openedByAction, hashBefore, fingerprintBefore);
        // Component collisions come from pcb.drc's dedicated kind-24 pass (C3): the main pass only
        // carries them when the board's batch rule set includes Component Clearance. Room Definition
        // stays a main-pass rule.
        bool MainPassMatches(JsonElement value, string rule) =>
            (value.GetProperty("description").GetString() ?? "").Contains(rule, StringComparison.OrdinalIgnoreCase)
            || (value.GetProperty("short_descriptor").GetString() ?? "").Contains(rule, StringComparison.OrdinalIgnoreCase);
        var mainViolations = drcData.GetProperty("violations").EnumerateArray().ToArray();
        var roomViolations = mainViolations.Where(value => MainPassMatches(value, "Room Definition")).ToArray();
        var collision = drcData.TryGetProperty("collision", out var collisionValue) && collisionValue.ValueKind == JsonValueKind.Object ? collisionValue : (JsonElement?)null;
        var collisionChecked = collision is { } block && block.TryGetProperty("kind_checked", out var checkedValue) && checkedValue.ValueKind == JsonValueKind.True;
        var clearanceViolations = collisionChecked
            ? collision!.Value.GetProperty("violations").EnumerateArray().ToArray()
            : mainViolations.Where(value => MainPassMatches(value, "Component Clearance")).ToArray();
        var findings = new List<object>();
        if (clearanceViolations.Length + roomViolations.Length != 0)
            findings.Add(new
            {
                code = "NATIVE_PLACEMENT_DRC_FAILED",
                report_path = report,
                violation_count = clearanceViolations.Length + roomViolations.Length,
                component_clearance_source = collisionChecked ? "pcb.drc collision pass (kind 24)" : "pcb.drc main pass",
                component_clearance_violations = clearanceViolations,
                room_violations = roomViolations
            });
        if (!collisionChecked)
            findings.Add(new
            {
                code = "NATIVE_COLLISION_KIND_NOT_CHECKED",
                reason = collision is { } skipped && skipped.TryGetProperty("reason", out var reasonValue) ? reasonValue.GetString() : "collision pass absent"
            });
        if (renderData.GetProperty("capture_count").GetInt32() != views.Length)
            findings.Add(new
            {
                code = "PLACEMENT_CAPTURE_SET_INCOMPLETE",
                expected = views.Length,
                actual = renderData.GetProperty("capture_count").GetInt32()
            });
        return InspectionArtifacts.Complete(parameters, new
        {
            status = findings.Count == 0 ? "passed" : "failed",
            passed = findings.Count == 0,
            path,
            declared_designators = designators,
            findings,
            inspection = inspect,
            drc,
            placement_native_drc_violation_count = clearanceViolations.Length + roomViolations.Length,
            // Main-pass rows only: the collision pass has its own report.
            unrelated_native_drc_violation_count = drcData.GetProperty("native_violation_count").GetInt32() - roomViolations.Length
                - mainViolations.Count(value => MainPassMatches(value, "Component Clearance")),
            transient_violation_markers = new
            {
                cleared_before_capture = clearedBeforeCapture,
                cleared_after_evidence = clearedAfterEvidence,
                reset_command = "PCB:ResetAllErrorMarkers",
                restored_clean_view = true
            },
            render,
            capture_fresh = true,
            capture_views = views,
            modified_flag = modifiedFlag,
            authority = "typed exact component readback, native IPCB_Board batch DRC and forced native RenderToDC selected-component captures"
        });
    }

    /// <summary>Leave the validated document as the action found it after DRC (ReadOnlyFlagsCore.DrcReadFlagOutcome decides):
    /// clear the flag through the guarded restore, or close a document this action opened itself without saving. Never saves.</summary>
    private static JsonObject SettleDrcReadFlag(IClient client, string path, IServerDocument? opened, bool initiallyModified, bool openedByAction, string? hashBefore, string? fingerprintBefore)
    {
        var document = IClientHelper.GetDocumentByPath(client, path) ?? opened;
        var modifiedNow = document?.GetModified() ?? false;
        string? refusal = null;
        if (!initiallyModified && modifiedNow && document is not null
            && ReadOnlyJobFlags.TryRestore(document, path, hashBefore ?? "", DocumentLifecycleCore.TryFileSha256(path) ?? "", fingerprintBefore, out refusal))
            refusal = null;
        var outcome = ReadOnlyFlagsCore.DrcReadFlagOutcome(initiallyModified, modifiedNow, openedByAction, refusal);
        if (outcome == "discard-close" && document is not null)
        {
            document.SetModified(false);
            if (!document.GetModified())
                IClientHelper.CloseDocument(client, document);
            if (IClientHelper.GetDocumentByPath(client, path) is { } still)
            {
                still.SetModified(true); // close failed: the document stays visibly modified
                outcome = "discard-close-failed";
            }
        }
        return new JsonObject { ["outcome"] = outcome, ["reason"] = refusal, ["opened_by_action"] = openedByAction };
    }

    /// <summary>The action failed after it opened the document itself: close it without saving while its file bytes are
    /// unchanged (ReadOnlyFlagsCore.FailedReadOutcome). Never throws, so the original error is what the caller sees.</summary>
    private static void CloseAfterFailedRead(IClient client, string path, string? hashAtStart)
    {
        try
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            if (ReadOnlyFlagsCore.FailedReadOutcome(true, document is not null, hashAtStart, DocumentLifecycleCore.TryFileSha256(path)) != "discard-close" || document is null)
                return;
            var wasModified = document.GetModified();
            document.SetModified(false);
            IClientHelper.CloseDocument(client, document);
            if (wasModified && IClientHelper.GetDocumentByPath(client, path) is { } still)
                still.SetModified(true); // close failed: the document stays visibly modified
        }
        catch (Exception)
        {
            // the job lifecycle census still reports a document left open
        }
    }

    private static string? ComponentClassName(string? scope)
    {
        const string prefix = "InComponentClass('";
        if (scope is null || !scope.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !scope.EndsWith("')", StringComparison.Ordinal))
            return null;
        return scope[prefix.Length..^2];
    }

    private static string Mint(string prefix, string seed) => prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed))).ToLowerInvariant()[..20];
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string Required(JsonElement value, string name) => JsonFields.String(value, name) ?? throw new ApiException(400, "FIELD_REQUIRED", name);
}
