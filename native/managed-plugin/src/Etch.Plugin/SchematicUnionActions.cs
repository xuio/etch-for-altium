using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

// Schematic unions (gap S14). Read: the record field UnionIndex through the public
// ISch_BasicContainer.ExportToParameters() (the serialized authority, also the readback after reopen).
// Write: the SDK SCH.ISch_* projection has no union member, and its iterator hands out COM RCWs
// (System.__ComObject on 26.12.2.9). The setter is resolved per object by typed interface tests in order
// (SchUnionWriteRouteCore): the COM-visible SCHInterfaces.IGraphicalObject.SetState_UnionIndex (the RCW answers
// QueryInterface, as for the other SCHInterfaces casts), then the engine class
// Altium.Sch.DataModel.EngineObjects.SchGraphicalObject.SetState_UnionIndex (owning public interface
// ISchDataGraphicalObject.SetUnionIndex); neither = 501 before any change. Typed object API only: no Sch:ManageUnions process
// call, no non-SDK UnionManager, no reflection, no dialog. Planning lives in SchematicUnionPlanCore.
internal static class SchematicUnionActions
{
    internal const string Action = "schematic.unions.inspect";
    internal const string PlanAction = "schematic.unions.plan";
    internal const string ApplyAction = "schematic.unions.apply";
    private const string WriteRoute = "typed SCHInterfaces.IGraphicalObject.SetState_UnionIndex (COM), else Altium.Sch.DataModel.EngineObjects.SchGraphicalObject.SetState_UnionIndex";
    private static readonly SchUnionWriteRouteCore.Route[] WriteRoutes =
    [
        new("SCHInterfaces.IGraphicalObject.SetState_UnionIndex",
            native => native is SCHInterfaces.IGraphicalObject graphical ? new Action<int>(graphical.SetState_UnionIndex) : null),
        new("Altium.Sch.DataModel.EngineObjects.SchGraphicalObject.SetState_UnionIndex",
            native => native is Altium.Sch.DataModel.EngineObjects.SchGraphicalObject engine ? new Action<int>(engine.SetState_UnionIndex) : null),
    ];

    private sealed record Row(SCH.ISch_BasicContainer Native, SchematicUnionPlanCore.Member Member, string Kind, string Identifier, string Description);

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, $"{Action} params", "path", "all_objects", "artifact_path");
        var path = RequirePath(parameters, Action);
        var allObjects = JsonFields.Bool(parameters, "all_objects", false);
        var document = Open(client, path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, Action, static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        var rows = Rows(path);
        var groups = new SortedDictionary<int, List<object>>();
        foreach (var row in rows.Where(value => value.Member.UnionIndex > 0))
        {
            if (!groups.TryGetValue(row.Member.UnionIndex, out var members))
                groups[row.Member.UnionIndex] = members = new List<object>();
            members.Add(Record(row));
        }
        var result = new
        {
            path,
            sha256 = Etch.ProviderData.FileSha256.Hex(path),
            document_modified_before_inspection = guard.InitiallyModified,
            primitive_count = rows.Count,
            union_count = groups.Count,
            unions = groups.Select(pair => new { union_index = pair.Key, member_count = pair.Value.Count, members = pair.Value }).ToArray(),
            objects = allObjects ? rows.Select(Record).ToArray() : null,
            write_route = $"{PlanAction} / {ApplyAction}: {WriteRoute}",
            authority = "ISch_BasicContainer.ExportToParameters record field UnionIndex"
        };
        return InspectionArtifacts.Complete(parameters, guard.Seal(result));
    }

    internal static object Plan(IClient client, JsonElement parameters)
    {
        RefuseRenamed(parameters);
        JsonFields.Only(parameters, $"{PlanAction} params", "path", "create", "break_indexes");
        var path = RequirePath(parameters, PlanAction);
        var request = ParseRequest(parameters);
        var document = Open(client, path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, PlanAction, static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        var sha = Hash(path);
        var plan = Compute(sha, Rows(path), request);
        var result = SchematicUnionPlanCore.ToJson(plan);
        result["path"] = path;
        result["document_modified_before_inspection"] = guard.InitiallyModified;
        result["apply"] = $"{ApplyAction} with the same path/create/break_indexes, expected_sha256 = source_sha256 and if_hash";
        return guard.Seal(result);
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        RefuseRenamed(parameters);
        JsonFields.Only(parameters, $"{ApplyAction} params", "path", "create", "break_indexes", "expected_sha256", "if_hash", "fault_after");
        var path = RequirePath(parameters, ApplyAction);
        var request = ParseRequest(parameters);
        var expected = RequiredString(parameters, "expected_sha256").Replace("sha256:", "", StringComparison.OrdinalIgnoreCase).Trim().ToLowerInvariant();
        var ifHash = RequiredString(parameters, "if_hash").Trim().ToLowerInvariant();
        var faultAfter = JsonFields.String(parameters, "fault_after");
        if (faultAfter is not null && faultAfter != "save")
            throw new ApiException(400, "INVALID_PARAMS", "fault_after (test-only) accepts only \"save\".");
        var actual = Hash(path);
        if (!actual.Equals(expected, StringComparison.Ordinal))
            throw new ApiException(409, "SHA256_MISMATCH", path, new { expected, actual });
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, path);   // CLOSEAUDIT2: a rollback reopens/re-shows an operator-open document
        var preexisting = IClientHelper.GetDocumentByPath(client, path);
        if (preexisting is not null && preexisting.GetModified() && !OpenedModifiedDocuments.OpenedByThisJob(path))
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        var document = Open(client, path);
        var rows = Rows(path);
        var plan = Compute(expected, rows, request);
        if (!plan.IfHash.Equals(ifHash, StringComparison.Ordinal))
            throw new ApiException(409, "IF_HASH_MISMATCH", "The SchDoc membership or the request differs from the plan.", new { expected = ifHash, actual = plan.IfHash });
        if (plan.Assignments.Count == 0)
            return new { status = "noop", path, sha256 = expected, plan = SchematicUnionPlanCore.ToJson(plan), authority = "UnionIndex readback: already as requested, document not saved" };
        var targets = plan.Assignments.Select(assignment => (assignment, row: rows.Single(row => row.Member.UniqueId.Equals(assignment.UniqueId, StringComparison.OrdinalIgnoreCase) && row.Member.ObjectId == assignment.ObjectId)))
            .Select(target => (target.assignment, target.row, binding: SchUnionWriteRouteCore.Resolve(target.row.Native, WriteRoutes))).ToArray();
        var unsupported = targets.Where(target => target.binding is null)
            .Select(target => new { unique_id = target.assignment.UniqueId, runtime_type = target.row.Native.GetType().FullName }).ToArray();
        if (unsupported.Length > 0)
            throw new ApiException(501, "SCH_UNION_WRITE_UNAVAILABLE", "These objects expose no typed union setter; nothing was changed.", new { objects = unsupported, routes = WriteRoutes.Select(route => route.Name).ToArray() });
        var routesUsed = string.Join(" + ", targets.Select(target => target.binding!.Route).Distinct(StringComparer.Ordinal));

        var backup = Backup(path);
        var phase = "set";
        try
        {
            foreach (var (assignment, _, binding) in targets)
                binding!.Set(assignment.To);
            phase = "save";
            document.SetModified(true);
            PcbPreSave.Clear(document);
            if (!Etch.ProviderData.RestartRollbackCore.Sealed(document.DoSafeFileSave("")))
                throw new ApiException(422, "SCHDOC_SAVE_REJECTED", path);
            if (faultAfter == "save")
                throw new ApiException(500, "SCH_UNION_FAULT_INJECTED", "Test-only failure after save.");
            phase = "close";
            Close(client, path);
            phase = "reopen";
            _ = Open(client, path);
            phase = "readback";
            var reopened = Rows(path);
            var mismatches = SchematicUnionPlanCore.Verify(plan, reopened.Select(row => row.Member).ToArray());
            if (mismatches.Length > 0)
                throw new ApiException(422, "SCH_UNION_READBACK_MISMATCH", "Reopened SchDoc membership differs from the plan.", new { mismatches });
            return new
            {
                status = "applied",
                path,
                backup,
                input_sha256 = expected,
                output_sha256 = Hash(path),
                output_content_sha256 = SchDocContentHash.TrySha256(path),
                plan = SchematicUnionPlanCore.ToJson(plan),
                route = routesUsed,
                authority = $"typed {routesUsed}, safe-save, close/reopen ExportToParameters readback and byte-exact rollback"
            };
        }
        catch (Exception error)
        {
            bool reloaded, verified;
            try
            {
                // Clear the flag first: closing a modified document raises Altium's save prompt.
                IClientHelper.GetDocumentByPath(client, path)?.SetModified(false);
                Close(client, path);
                File.Copy(backup, path, true);
                if (!Hash(path).Equals(expected, StringComparison.Ordinal))
                    throw new IOException("restored hash mismatch");
                reloaded = priorDoc.ReloadRestored(client);   // DIRTYFIX1: SCH memory = restored file (CLOSELIVE5 d3cd0512/d5105089)
                priorDoc.Settle(client);
                verified = priorDoc.RollbackVerified(client, reloaded);
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "Union apply failed and rollback could not be verified.", new { phase, apply_error = error.Message, rollback_error = rollback.Message, backup }); }
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(verified, backup);   // LINKSBAK2 (CLOSEAUDIT6D pattern)
            throw new ApiException(422, "SCH_UNION_APPLY_ROLLED_BACK", "Union apply failed; the original SchDoc was restored.", new { backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup), phase, error = error.Message, code = (error as ApiException)?.Code, details = (error as ApiException)?.Details, backup, rollback_verified = verified, reloaded, rollback_diag = priorDoc.RollbackDiag(client) });
        }
    }

    private static SchematicUnionPlanCore.Plan Compute(string sha, IReadOnlyList<Row> rows, SchematicUnionPlanCore.Request request)
    {
        try { return SchematicUnionPlanCore.Compute(sha, rows.Select(row => row.Member).ToArray(), request); }
        catch (SchematicUnionPlanCore.PlanException error) { throw new ApiException(error.Status, error.Code, error.Message, error.Details); }
    }

    private static void RefuseRenamed(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
            return;
        try { SchematicUnionPlanCore.RefuseRenamedParams(parameters.EnumerateObject().Select(property => property.Name)); }
        catch (SchematicUnionPlanCore.PlanException error) { throw new ApiException(error.Status, error.Code, error.Message, error.Details); }
    }

    private static SchematicUnionPlanCore.Request ParseRequest(JsonElement parameters)
    {
        try { return SchematicUnionPlanCore.RequestFromJson(JsonNode.Parse(parameters.GetRawText())!.AsObject()); }
        catch (SchematicUnionPlanCore.PlanException error) { throw new ApiException(error.Status, error.Code, error.Message, error.Details); }
    }

    private static object Record(Row row) => new
    {
        object_id = row.Member.ObjectId,
        object_kind = row.Kind,
        identifier = row.Identifier,
        description = row.Description,
        unique_id = row.Member.UniqueId,
        union_index = row.Member.UnionIndex,
        locked = row.Member.Locked
    };

    // Top-level objects of the sheet (unions join top-level objects only), read from the serialized record.
    private static List<Row> Rows(string path)
    {
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", path);
        var rows = new List<Row>();
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                var record = value.ExportToParameters();
                var id = value.Internal_GetState_ObjectId();
                rows.Add(new Row(value, new SchematicUnionPlanCore.Member(value.GetState_UniqueId() ?? "", id, UnionIndex(record) ?? 0, RecordFlag(record, "Locked")),
                    AltiumEnum.NameOf((SCH.TObjectId)id) ?? "", value.GetState_IdentifierString() ?? "", value.GetState_DescriptionString() ?? ""));
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
        return rows;
    }

    // Record fields are |NAME=value pairs; names compare case-insensitively. Absent, empty or
    // non-numeric means the primitive is in no union.
    internal static int? UnionIndex(string? record)
    {
        var text = RecordField(record, "UnionIndex");
        return text is not null && int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    internal static bool RecordFlag(string? record, string name) => RecordField(record, name) is { } value
        && (value.Equals("T", StringComparison.OrdinalIgnoreCase) || value.Equals("TRUE", StringComparison.OrdinalIgnoreCase));

    private static string? RecordField(string? record, string name)
    {
        if (string.IsNullOrEmpty(record))
            return null;
        foreach (var field in record.Split('|'))
        {
            var equals = field.IndexOf('=');
            if (equals > 0 && field[..equals].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                return field[(equals + 1)..].Trim();
        }
        return null;
    }

    private static string RequirePath(JsonElement parameters, string action)
    {
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("path", out var pathValue) || pathValue.ValueKind != JsonValueKind.String)
            throw new ApiException(400, "PATH_REQUIRED", $"{action} requires string params.path.");
        var path = ServerConfig.Load().RequireAllowedPath(pathValue.GetString() ?? "");
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        if (!path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "UNSUPPORTED_SCHEMATIC_KIND", path);
        return path;
    }

    private static string RequiredString(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString())
        ? item.GetString()! : throw new ApiException(400, "INVALID_PARAMS", $"{name} is required.");

    // DIRTYFIX6F (DIRTYFIXLIVE9B: the inspect's own open of a rolled-back sheet came up modified, unrecorded, and was
    // refused MODIFIED_JOB_DOCUMENT_NOT_CLOSED): a recorded open (SCH-REFRESH-TITLE rule decides at job end).
    private static IServerDocument Open(IClient client, string path) => OpenedModifiedDocuments.Open(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);

    private static void Close(IClient client, string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            if (document is null)
                return;
            IClientHelper.CloseDocument(client, document);
            Thread.Sleep(50);
        }
        throw new ApiException(422, "SCHDOC_CLOSE_FAILED", path);
    }

    private static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = Path.Combine(root, $"{Path.GetFileName(path)}.{DateTime.UtcNow:yyyyMMddHHmmssfff}.bak");
        File.Copy(path, backup, false);
        Etch.ProviderData.RestartRollbackCore.Track(path, backup);
        return backup;
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
