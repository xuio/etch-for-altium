using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>schematic.annotate.plan/apply: etch computes the designators (SchematicAnnotationCore) and writes them through
/// the SCH object API (ISch_Designator text), no annotate dialog. Scope is the listed sheets or every SchDoc of a
/// project file in project order; numbering is unique across the scope. Apply is hash-bound to the plan, backs up every
/// sheet it writes, saves, closes, reopens, reads every designator back and re-plans to empty; any mismatch restores the
/// backups.</summary>
internal static class SchematicAnnotateActions
{
    private const string PlanSchema = "org.etch.schematic-annotate-plan";
    private const string Version = "1.0.0";

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.annotate.plan params", "paths", "project_path", "mode", "order", "start_index", "renumber", "artifact_path");
        var sheets = Sheets(parameters);
        var guards = new List<ReadOnlyDocumentGuard>();
        foreach (var sheet in sheets)
        {
            var document = OpenedModifiedDocuments.Open(client, "SCH", sheet) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", sheet);
            guards.Add(ReadOnlyDocumentGuard.Begin(document, sheet, "schematic.annotate.plan", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details)));
        }
        var plan = BuildPlan(sheets, parameters);
        var unchanged = guards.Select(guard => guard.Verify()).ToArray();
        return InspectionArtifacts.Complete(parameters, new
        {
            plan,
            plan_hash = plan["content_hash"]!.GetValue<string>(),
            change_count = plan["changes"]!.AsArray().Count,
            read_only_unchanged = unchanged.All(value => value is JsonValue v && v.TryGetValue<bool>(out var flag) && flag) ? (JsonNode)true : new JsonArray([.. unchanged.Select(value => value.DeepClone())]),
            authority = "typed ISch_Component designator, lock, part id and location reads; etch-computed numbering"
        });
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.annotate.apply params", "paths", "project_path", "mode", "order", "start_index", "renumber", "expected_plan_hash", "fault_after");
        var expectedPlan = parameters.TryGetProperty("expected_plan_hash", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", "expected_plan_hash");
        var fault = AnnotateTransaction.FaultAfter(parameters, "write", "save", "readback");
        var sheets = Sheets(parameters);
        AnnotateTransaction.RequireCandidateTargets(sheets, "ANNOTATE_APPROVAL_REQUIRED");
        var openBefore = AnnotateTransaction.OpenBefore(client, sheets, "Refusing to annotate a sheet with unsaved changes.");
        // Sheets this job opened (no-op, stale plan, other sheets in scope, written ones) are closed by Run, on success
        // and on error; a close failure is a warning; a modified one is left for the job lifecycle to report.
        return AnnotateTransaction.Run(client, sheets, openBefore, warnings => ApplyOpened(client, parameters, sheets, openBefore, expectedPlan, fault, warnings));
    }

    private static object ApplyOpened(IClient client, JsonElement parameters, IReadOnlyList<string> sheets, HashSet<string> openBefore, string expectedPlan, string? fault, AnnotateApply.Warnings warnings)
    {
        var plan = BuildPlan(sheets, parameters);
        var planHash = plan["content_hash"]!.GetValue<string>();
        AnnotateTransaction.Core(() => AnnotateApply.RequirePlanHash(expectedPlan, planHash, "ANNOTATE_PLAN_STALE", "The annotation plan no longer matches the sheets."));
        var changes = plan["changes"]!.AsArray().OfType<JsonObject>().ToArray();
        if (changes.Length == 0)
            return new { status = "no-op", plan_hash = planHash, applied_count = 0, sheets = plan["sheets"]!.DeepClone() };
        var written = changes.Select(change => change["sheet_path"]!.GetValue<string>()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var hashes = written.ToDictionary(path => path, Hash, StringComparer.OrdinalIgnoreCase);
        AutomationModule.LeaseDocumentPaths(written);
        var backups = written.ToDictionary(path => path, AnnotateTransaction.Backup, StringComparer.OrdinalIgnoreCase);
        var phase = "write";
        try
        {
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "");
            foreach (var sheet in written)
            {
                phase = "write:" + Path.GetFileName(sheet);
                var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, sheet) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", sheet);
                var components = Components(schematic).ToDictionary(component => component.GetState_UniqueId(), StringComparer.OrdinalIgnoreCase);
                foreach (var change in changes.Where(change => string.Equals(change["sheet_path"]!.GetValue<string>(), sheet, StringComparison.OrdinalIgnoreCase)))
                {
                    var component = components[change["stable_id"]!.GetValue<string>()];
                    var designator = SCH.ISch_ComponentHelper.GetState_SchDesignator(component) ?? throw new ApiException(422, "SCH_DESIGNATOR_UNAVAILABLE", change["stable_id"]!.GetValue<string>());
                    if (designator.GetState_Text() != change["before"]!.GetValue<string>())
                        throw new ApiException(409, "ANNOTATE_PLAN_STALE", "A designator changed after planning.", new { stable_id = change["stable_id"]!.GetValue<string>() });
                    designator.SetState_Text(change["after"]!.GetValue<string>());
                }
                schematic.GraphicallyInvalidate();
                AnnotateTransaction.Fault(fault, "write");
                var document = IClientHelper.GetDocumentByPath(client, sheet) ?? throw new ApiException(422, "SCHDOC_NOT_OPEN", sheet);
                document.SetModified(true);
                phase = "save:" + Path.GetFileName(sheet);
                PcbPreSave.Clear(document);
                if (!Etch.ProviderData.RestartRollbackCore.Sealed(document.DoSafeFileSave("")))
                    throw new ApiException(422, "SCHDOC_SAVE_REJECTED", sheet);
                AnnotateTransaction.Fault(fault, "save");
            }
            phase = "reopen";
            foreach (var sheet in written)
            {
                AnnotateTransaction.Close(client, sheet);
                _ = AnnotateTransaction.Open(client, sheet);
            }
            phase = "readback";
            var expected = changes.ToDictionary(change => change["stable_id"]!.GetValue<string>(), change => change["after"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase);
            var before = plan["parts"]!.AsArray().OfType<JsonObject>().ToDictionary(part => part["stable_id"]!.GetValue<string>(), part => part["designator"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase);
            var mismatches = new JsonArray();
            foreach (var part in ReadParts(sheets))
            {
                var want = expected.TryGetValue(part.StableId, out var after) ? after : before.GetValueOrDefault(part.StableId);
                if (want != part.Designator)
                    mismatches.Add(new JsonObject { { "stable_id", part.StableId }, { "expected", want }, { "actual", part.Designator } });
            }
            if (mismatches.Count != 0 || ReadParts(sheets).Count != before.Count)
                throw new ApiException(422, "ANNOTATE_READBACK_MISMATCH", "Reopened sheets do not carry the planned designators.", new { mismatches, part_count = before.Count });
            var second = BuildPlan(sheets, parameters);
            if (second["changes"]!.AsArray().Count != 0)
                throw new ApiException(422, "ANNOTATE_READBACK_MISMATCH", "A second plan on the reopened sheets is not empty.", new { remaining = second["changes"]!.DeepClone() });
            AnnotateTransaction.Fault(fault, "readback");
            var outputs = written.Select(sheet => new { path = sheet, input_sha256 = hashes[sheet], output_sha256 = Hash(sheet), output_content_sha256 = SchDocContentHash.TrySha256(sheet), backup = backups[sheet] }).ToArray();
            // Sheets this job opened are closed now, before Altium can raise a deferred modified flag on the reopened copy.
            // The files are written and verified at this point, so a close failure is a warning, not an error.
            AnnotateTransaction.CloseJobOpened(client, written, openBefore, warnings);
            return new
            {
                status = "applied",
                plan_hash = planHash,
                applied_count = changes.Length,
                applied = new JsonArray([.. changes.Select(change => change.DeepClone())]),
                sheets = outputs,
                duplicates_after = second["duplicates_after"]!.GetValue<int>(),
                second_plan_empty = true,
                authority = "ISch_Designator.SetState_Text on the planned parts, safe-save, close/reopen, full designator readback, re-plan to empty, rollback from backups"
            };
        }
        catch (Exception error)
        {
            throw AnnotateTransaction.Rollback(client, written, backups, hashes, openBefore, phase, error, "ANNOTATE_ROLLED_BACK", "Annotation failed; the original sheets were restored.");
        }
    }

    private static JsonObject BuildPlan(IReadOnlyList<string> sheets, JsonElement parameters)
    {
        var mode = OptionalString(parameters, "mode") ?? "annotate";
        var order = OptionalString(parameters, "order") ?? "across-then-down";
        var start = parameters.TryGetProperty("start_index", out var value) ? value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : throw new ApiException(400, "INVALID_FIELD_TYPE", "start_index must be an integer.") : 1;
        if (Array.IndexOf(SchematicAnnotationCore.Modes, mode) < 0)
            throw new ApiException(400, "INVALID_ANNOTATE_MODE", $"mode must be one of {string.Join(", ", SchematicAnnotationCore.Modes)}.");
        if (Array.IndexOf(SchematicAnnotationCore.Orders, order) < 0)
            throw new ApiException(400, "INVALID_ANNOTATE_ORDER", $"order must be one of {string.Join(", ", SchematicAnnotationCore.Orders)}.");
        if (start < 0 || start > 1_000_000)
            throw new ApiException(400, "INVALID_FIELD_VALUE", "start_index must be between 0 and 1000000.");
        var renumber = !parameters.TryGetProperty("renumber", out var flag) || (flag.ValueKind is JsonValueKind.True or JsonValueKind.False ? flag.GetBoolean() : throw new ApiException(400, "INVALID_FIELD_TYPE", "renumber must be a boolean."));
        var parts = ReadParts(sheets);
        var result = AnnotateTransaction.Core(() => SchematicAnnotationCore.Plan(parts, mode, order, start, renumber));
        var plan = new JsonObject
        {
            { "schema", PlanSchema },
            { "version", Version },
            { "mode", mode },
            { "order", order },
            { "start_index", start },
            { "renumber", renumber },
            { "sheets", new JsonArray([.. sheets.Select(sheet => (JsonNode?)new JsonObject { { "path", sheet }, { "sha256", Hash(sheet) } })]) },
            { "parts", new JsonArray([.. parts.Select(part => (JsonNode?)new JsonObject { { "stable_id", part.StableId }, { "sheet_path", sheets[part.Sheet] }, { "designator", part.Designator }, { "locked", part.Locked }, { "part_id", part.PartId }, { "part_count", part.PartCount }, { "lib_reference", part.LibReference }, { "at_internal", new JsonArray(part.X, part.Y) } })]) },
            { "changes", new JsonArray([.. result.Changes.Select(change => (JsonNode?)new JsonObject { { "stable_id", change.StableId }, { "sheet_path", sheets[change.Sheet] }, { "before", change.Before }, { "after", change.After } })]) },
            { "skipped", new JsonArray([.. result.Skipped.Select(skip => (JsonNode?)new JsonObject { { "stable_id", skip.StableId }, { "sheet_path", sheets[skip.Sheet] }, { "designator", skip.Designator }, { "reason", skip.Reason } })]) },
            { "duplicates_before", result.DuplicatesBefore },
            { "duplicates_after", result.DuplicatesAfter },
            { "part_count", result.PartCount }
        };
        plan["content_hash"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plan.ToJsonString()))).ToLowerInvariant();
        return plan;
    }

    private static List<SchematicAnnotationCore.Part> ReadParts(IReadOnlyList<string> sheets)
    {
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var parts = new List<SchematicAnnotationCore.Part>();
        for (var index = 0; index < sheets.Count; index++)
        {
            var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, sheets[index]) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", sheets[index]);
            foreach (var component in Components(schematic))
            {
                var at = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)component);
                parts.Add(new(component.GetState_UniqueId(), index, SCH.ISch_ComponentHelper.GetState_SchDesignator(component)?.GetState_Text() ?? "",
                    component.GetState_DesignatorLocked(), at.X, at.Y, component.GetState_CurrentPartID(), component.GetState_PartCountNoPart0(), component.GetState_LibReference() ?? ""));
            }
        }
        return parts;
    }

    private static SCH.ISch_Component[] Components(SCH.ISch_Document schematic)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", "");
        var values = new List<SCH.ISch_Component>();
        try
        {
            for (var item = SCH.ISch_IteratorHelper.FirstSchObject(iterator); item is not null; item = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                if (item.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                    values.Add((SCH.ISch_Component)item);
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
        return [.. values];
    }

    /// <summary>The listed SchDocs (in the given order) or the SchDocs of a project file (in project order).</summary>
    private static IReadOnlyList<string> Sheets(JsonElement parameters)
    {
        var hasPaths = parameters.TryGetProperty("paths", out var paths);
        var project = OptionalString(parameters, "project_path");
        if (hasPaths == (project is not null))
            throw new ApiException(400, "ANNOTATE_SCOPE_REQUIRED", "Give exactly one of paths (SchDocs) or project_path (PrjPcb).");
        List<string>? listed = null;
        if (hasPaths)
        {
            if (paths.ValueKind != JsonValueKind.Array || paths.GetArrayLength() == 0 || paths.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
                throw new ApiException(400, "INVALID_FIELD_TYPE", "paths must be a non-empty array of SchDoc paths.");
            listed = [.. paths.EnumerateArray().Select(item => item.GetString()!)];
        }
        try { return ReannotateCore.Sheets(listed, project is null ? null : Path.GetFullPath(project)); }
        catch (AnnotateRefusal refusal) { throw AnnotateTransaction.Refused(refusal); }
    }

    private static string? OptionalString(JsonElement parameters, string name) =>
        !parameters.TryGetProperty(name, out var value) ? null : value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : throw new ApiException(400, "INVALID_FIELD_TYPE", $"{name} must be a non-empty string.");

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
