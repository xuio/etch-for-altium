using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>pcb.reannotate.plan/apply: positional re-annotation of a PcbDoc (top side first, then bottom, each in the
/// requested processing order of the component locations; numbering per prefix from start_index) computed by
/// SchematicAnnotationCore and written to the component designators through the PCB object API. With project_path the
/// new designators are back-annotated to the project's SchDocs through the component link (SourceUniqueId; every part of the package),
/// written through the SCH object API in the same job. Apply is plan-bound, backs up every file it writes, saves,
/// reopens, reads all designators back and re-plans to empty; any mismatch restores every backup.</summary>
internal static class PcbReannotateActions
{
    private const string PlanSchema = "org.etch.pcb-reannotate-plan";

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.reannotate.plan params", "path", "project_path", "order", "start_index", "artifact_path");
        var (path, sheets) = Scope(parameters);
        _ = OpenedModifiedDocuments.Open(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        foreach (var sheet in sheets)
            _ = OpenedModifiedDocuments.Open(client, "SCH", sheet) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", sheet);
        var (plan, _) = BuildPlan(path, sheets, parameters);
        return InspectionArtifacts.Complete(parameters, new { plan, plan_hash = plan["content_hash"]!.GetValue<string>(), change_count = plan["changes"]!.AsArray().Count, schematic_change_count = plan["schematic_changes"]!.AsArray().Count });
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.reannotate.apply params", "path", "project_path", "order", "start_index", "expected_plan_hash", "fault_after");
        var expectedPlan = parameters.TryGetProperty("expected_plan_hash", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", "expected_plan_hash");
        var fault = AnnotateTransaction.FaultAfter(parameters, "pcb-write", "sch-write", "readback");
        var (path, sheets) = Scope(parameters);
        var files = new[] { path }.Concat(sheets).ToArray();
        AnnotateTransaction.RequireCandidateTargets(files, "REANNOTATE_APPROVAL_REQUIRED");
        var openBefore = AnnotateTransaction.OpenBefore(client, files, "Refusing to re-annotate with unsaved changes.");
        return AnnotateTransaction.Run(client, files, openBefore, _ => ApplyOpened(client, parameters, path, sheets, openBefore, expectedPlan, fault));
    }

    private static object ApplyOpened(IClient client, JsonElement parameters, string path, IReadOnlyList<string> sheets, HashSet<string> openBefore, string expectedPlan, string? fault)
    {
        var (plan, planned) = BuildPlan(path, sheets, parameters);
        var planHash = plan["content_hash"]!.GetValue<string>();
        AnnotateTransaction.Core(() => AnnotateApply.RequirePlanHash(expectedPlan, planHash, "REANNOTATE_PLAN_STALE", "The re-annotation plan no longer matches the documents."));
        var pcbChanges = plan["changes"]!.AsArray().OfType<JsonObject>().ToArray();
        var schChanges = plan["schematic_changes"]!.AsArray().OfType<JsonObject>().ToArray();
        if (pcbChanges.Length == 0)
            return new { status = "no-op", plan_hash = planHash, applied_count = 0 };
        var written = new[] { path }.Concat(schChanges.Select(change => change["sheet_path"]!.GetValue<string>()).Distinct(StringComparer.OrdinalIgnoreCase)).ToArray();
        var hashes = written.ToDictionary(file => file, Hash, StringComparer.OrdinalIgnoreCase);
        AutomationModule.LeaseDocumentPaths(written);
        var backups = written.ToDictionary(file => file, AnnotateTransaction.Backup, StringComparer.OrdinalIgnoreCase);
        var phase = "pcb-write";
        try
        {
            var board = Board(path);
            var components = Components(board).ToDictionary(component => component.GetState_UniqueId() ?? "", StringComparer.OrdinalIgnoreCase);
            foreach (var change in pcbChanges)
            {
                var component = components[change["stable_id"]!.GetValue<string>()];
                var name = PCB.IPCB_ComponentHelper.GetState_Name(component) ?? throw new ApiException(422, "PCB_DESIGNATOR_UNAVAILABLE", change["before"]!.GetValue<string>());
                if (name.GetState_Text() != change["before"]!.GetValue<string>())
                    throw new ApiException(409, "REANNOTATE_PLAN_STALE", "A designator changed after planning.", new { before = change["before"]!.GetValue<string>() });
                component.BeginModify();
                try { name.SetState_Text(change["after"]!.GetValue<string>()); }
                finally { component.EndModify(); }
            }
            AnnotateTransaction.Fault(fault, "pcb-write");
            Save(client, path);
            phase = "sch-write";
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "");
            foreach (var sheet in written.Skip(1))
            {
                var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, sheet) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", sheet);
                var parts = SchComponents(schematic).ToDictionary(component => component.GetState_UniqueId(), StringComparer.OrdinalIgnoreCase);
                foreach (var change in schChanges.Where(change => string.Equals(change["sheet_path"]!.GetValue<string>(), sheet, StringComparison.OrdinalIgnoreCase)))
                {
                    var designator = SCH.ISch_ComponentHelper.GetState_SchDesignator(parts[change["stable_id"]!.GetValue<string>()]) ?? throw new ApiException(422, "SCH_DESIGNATOR_UNAVAILABLE", sheet);
                    if (designator.GetState_Text() != change["before"]!.GetValue<string>())
                        throw new ApiException(409, "REANNOTATE_PLAN_STALE", "A schematic designator changed after planning.", new { before = change["before"]!.GetValue<string>() });
                    designator.SetState_Text(change["after"]!.GetValue<string>());
                }
                schematic.GraphicallyInvalidate();
                AnnotateTransaction.Fault(fault, "sch-write");
                Save(client, sheet);
            }
            phase = "reopen";
            foreach (var file in written)
                AnnotateTransaction.Close(client, file);
            foreach (var file in new[] { path }.Concat(sheets))
                _ = AnnotateTransaction.Open(client, file);
            phase = "readback";
            var (second, replanned) = BuildPlan(path, sheets, parameters);
            var report = ReannotateCore.ApplyReport(planned, replanned);
            var pcbNow = second["components"]!.AsArray().OfType<JsonObject>().ToDictionary(item => item["stable_id"]!.GetValue<string>(), item => item["designator"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase);
            var schNow = SchDesignators(sheets);
            var mismatches = ReannotateCore.ReadbackMismatches(pcbChanges.Concat(schChanges).Select(change => (change["stable_id"]!.GetValue<string>(), change["after"]!.GetValue<string>())), pcbNow.Concat(schNow).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase));
            if (mismatches.Count != 0 || !report.SecondPlanEmpty)
                throw new ApiException(422, "REANNOTATE_READBACK_MISMATCH", "Reopened documents do not carry the planned designators.", new { mismatches = mismatches.Select(item => new { stable_id = item.StableId, expected = item.Expected, actual = item.Actual }).ToArray(), second_changes = second["changes"]!.AsArray().Count, second_schematic_changes = second["schematic_changes"]!.AsArray().Count });
            AnnotateTransaction.Fault(fault, "readback");
            var outputs = written.Select(file => new { path = file, input_sha256 = hashes[file], output_sha256 = Hash(file), backup = backups[file] }).ToArray();
            return new
            {
                status = "applied",
                plan_hash = planHash,
                applied_count = pcbChanges.Length,
                schematic_applied_count = schChanges.Length,
                applied = new JsonArray([.. pcbChanges.Select(change => change.DeepClone())]),
                files = outputs,
                schematic_unmatched = sheets.Count == 0 ? null : new JsonArray([.. report.SchematicUnmatched.Select(designator => (JsonNode?)designator)]),
                second_plan_empty = true,
                authority = "IPCB_Component name text (BeginModify/EndModify) and ISch_Designator text, schematic parts linked by the PCB component's SourceUniqueId, safe-save, close/reopen readback (PCB + schematic duplicate check through the re-plan), re-plan to empty, rollback from backups"
            };
        }
        catch (Exception error)
        {
            throw AnnotateTransaction.Rollback(client, written, backups, hashes, openBefore, phase, error, "REANNOTATE_ROLLED_BACK", "Re-annotation failed; the original documents were restored.");
        }
    }

    private static (JsonObject Plan, ReannotateCore.Result Result) BuildPlan(string path, IReadOnlyList<string> sheets, JsonElement parameters)
    {
        var order = parameters.TryGetProperty("order", out var value) ? value.ValueKind == JsonValueKind.String ? value.GetString()! : throw new ApiException(400, "INVALID_FIELD_TYPE", "order must be a string.") : "across-then-down";
        var start = parameters.TryGetProperty("start_index", out var startValue) ? startValue.ValueKind == JsonValueKind.Number && startValue.TryGetInt32(out var number) ? number : throw new ApiException(400, "INVALID_FIELD_TYPE", "start_index must be an integer.") : 1;
        if (Array.IndexOf(SchematicAnnotationCore.Orders, order) < 0)
            throw new ApiException(400, "INVALID_ANNOTATE_ORDER", $"order must be one of {string.Join(", ", SchematicAnnotationCore.Orders)}.");
        if (start < 0 || start > 1_000_000)
            throw new ApiException(400, "INVALID_FIELD_VALUE", "start_index must be between 0 and 1000000.");
        var pcb = new List<ReannotateCore.PcbPart>();
        foreach (var component in Components(Board(path)))
        {
            var bottom = ((PCB.TV6_Layer)((PCB.IPCB_Primitive)component).Internal_GetState_Layer()).ToString() == "eV6_BottomLayer";
            var group = (PCB.IPCB_Group)component;
            pcb.Add(new(component.GetState_UniqueId() ?? "", bottom ? 1 : 0, PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? "", group.GetState_XLocation(), group.GetState_YLocation(), component.GetState_SourceUniqueId() ?? ""));
        }
        List<ReannotateCore.SchPart>? sch = null;
        if (sheets.Count != 0)
        {
            sch = [];
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "");
            for (var index = 0; index < sheets.Count; index++)
                foreach (var component in SchComponents(SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, sheets[index]) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", sheets[index])))
                    sch.Add(new(component.GetState_UniqueId(), index, SCH.ISch_ComponentHelper.GetState_SchDesignator(component)?.GetState_Text() ?? "", component.GetState_CurrentPartID(), component.GetState_PartCountNoPart0(), component.GetState_LibReference() ?? ""));
        }
        ReannotateCore.Result result;
        try { result = ReannotateCore.Plan(pcb, sch, order, start); }
        catch (AnnotateRefusal refusal) { throw AnnotateTransaction.Refused(refusal); }
        var plan = new JsonObject
        {
            { "schema", PlanSchema },
            { "version", "1.1.0" },
            { "order", order },
            { "start_index", start },
            { "path", path },
            { "sha256", Hash(path) },
            { "sheets", new JsonArray([.. sheets.Select(sheet => (JsonNode?)new JsonObject { { "path", sheet }, { "sha256", Hash(sheet) } })]) },
            { "components", new JsonArray([.. pcb.Select(part => (JsonNode?)new JsonObject { { "stable_id", part.StableId }, { "designator", part.Designator }, { "side", part.Side == 0 ? "top" : "bottom" }, { "at_internal", new JsonArray(part.X, part.Y) }, { "source_unique_id", part.SourceUniqueId } })]) },
            { "changes", new JsonArray([.. result.Pcb.Changes.Select(change => (JsonNode?)new JsonObject { { "stable_id", change.StableId }, { "before", change.Before }, { "after", change.After } })]) },
            { "skipped", new JsonArray([.. result.Pcb.Skipped.Select(skip => (JsonNode?)new JsonObject { { "stable_id", skip.StableId }, { "designator", skip.Designator }, { "reason", skip.Reason } })]) },
            { "schematic_changes", new JsonArray([.. result.Schematic.Select(change => (JsonNode?)new JsonObject { { "stable_id", change.StableId }, { "sheet_path", sheets[change.Sheet] }, { "before", change.Before }, { "after", change.After }, { "link", change.Link } })]) },
            { "schematic_unmatched", sch is null ? null : new JsonArray([.. result.Unmatched.Select(key => (JsonNode?)key)]) }
        };
        plan["content_hash"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plan.ToJsonString()))).ToLowerInvariant();
        return (plan, result);
    }

    private static (string Path, IReadOnlyList<string> Sheets) Scope(JsonElement parameters)
    {
        var path = parameters.TryGetProperty("path", out var value) && value.ValueKind == JsonValueKind.String ? Path.GetFullPath(value.GetString()!) : throw new ApiException(400, "FIELD_REQUIRED", "path");
        if (!path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        if (!parameters.TryGetProperty("project_path", out var project))
            return (path, []);
        var projectPath = project.ValueKind == JsonValueKind.String ? Path.GetFullPath(project.GetString()!) : throw new ApiException(400, "INVALID_FIELD_TYPE", "project_path must be a string.");
        return (path, AnnotateTransaction.Core(() => ReannotateCore.ReannotateProjectSheets(projectPath)));
    }

    private static PCB.IPCB_Board Board(string path) =>
        PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", ""), path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);

    private static PCB.IPCB_Component[] Components(PCB.IPCB_Board board) =>
        [.. PcbRuleActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject")).Cast<PCB.IPCB_Component>()];

    private static SCH.ISch_Component[] SchComponents(SCH.ISch_Document schematic)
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

    private static Dictionary<string, string> SchDesignators(IReadOnlyList<string> sheets)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "");
        foreach (var sheet in sheets)
            foreach (var component in SchComponents(SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, sheet) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", sheet)))
                map[component.GetState_UniqueId()] = SCH.ISch_ComponentHelper.GetState_SchDesignator(component)?.GetState_Text() ?? "";
        return map;
    }

    private static void Save(IClient client, string path)
    {
        var document = IClientHelper.GetDocumentByPath(client, path) ?? throw new ApiException(422, "DOCUMENT_NOT_OPEN", path);
        document.SetModified(true);
        PcbPreSave.Clear(document);
        if (!Etch.ProviderData.RestartRollbackCore.Sealed(document.DoSafeFileSave("")))
            throw new ApiException(422, "DOCUMENT_SAVE_REJECTED", path);
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
