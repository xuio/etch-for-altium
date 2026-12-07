using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using DXP;
using EDP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>
/// Multi-channel design (Altium's "Repeat" sheet symbols) as inspect + a hash-bound plan/apply pair, through typed public
/// SDK calls only. The channel count is the <c>Repeat(name,first,last)</c> designator of a sheet symbol (ISch_SheetName
/// text); channel and room naming are the project's Multi-Channel options (IWSM_Project.SetChannelRoomNamingStyle /
/// SetChannelDesignatorFormat / SetChannelRoomLevelSeperator; read back through EDP.IProject). The compiled channels
/// are read from the project's physical documents (IDocument.DM_PhysicalDocument: channel index/prefix, physical
/// designators per channel). Rooms and component classes per channel reach the PCB through the existing ECO route
/// (pcb.eco.plan/apply), not here.
/// </summary>
internal static class ChannelActions
{
    private const string PlanSchema = "org.etch.schematic-channels-plan";
    private const string InspectSchema = "org.etch.schematic-channels";
    private const string Version = "1.0.0";

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.channels.inspect params", "project_path", "artifact_path");
        var projectPath = ProjectPath(parameters);
        var project = WorkspaceActions.ResolveProject(parameters);
        var compile = Compile(client, project, projectPath, false);
        var result = Compiled(project, projectPath);
        result["compile"] = compile;
        return InspectionArtifacts.Complete(parameters, result);
    }

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.channels.plan params", "project_path", "desired", "artifact_path");
        var projectPath = ProjectPath(parameters);
        var desired = Desired(parameters);
        var project = WorkspaceActions.ResolveProject(parameters);
        var plan = BuildPlan(client, project, projectPath, desired);
        return InspectionArtifacts.Complete(parameters, new
        {
            plan,
            plan_hash = plan["content_hash"]!.GetValue<string>(),
            operation_count = plan["operations"]!.AsArray().Count,
            blocker_count = plan["blockers"]!.AsArray().Count,
            authority = "typed ISch_SheetSymbol/ISch_SheetName designator read and EDP.IProject channel options compared against the desired channel state"
        });
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.channels.apply params", "project_path", "desired", "expected_plan_hash");
        var projectPath = ProjectPath(parameters);
        var desired = Desired(parameters);
        var expected = JsonFields.String(parameters, "expected_plan_hash") is { Length: > 0 } value ? value : throw new ApiException(400, "FIELD_REQUIRED", "expected_plan_hash");
        var project = WorkspaceActions.ResolveProject(parameters);
        var projectDocument = IProjectHelper.DM_ServerDocument(project);
        if (projectDocument is not null && projectDocument.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to change channels of a project with unsaved changes.", new { path = projectPath });
        var plan = BuildPlan(client, project, projectPath, desired);
        var planHash = plan["content_hash"]!.GetValue<string>();
        if (!FixedHash(expected, planHash))
            throw new ApiException(409, "CHANNELS_PLAN_STALE", "The channels plan no longer matches the project.", new { expected, actual = planHash });
        if (plan["blockers"]!.AsArray().Count != 0)
            throw new ApiException(409, "CHANNELS_PLAN_BLOCKED", "A blocked channels plan cannot be applied.", plan["blockers"]!.DeepClone());
        var operations = plan["operations"]!.AsArray().OfType<JsonObject>().ToArray();
        if (operations.Length == 0)
            return new { status = "no-op", project_path = projectPath, plan_hash = planHash, applied_count = 0 };
        var documents = operations.Where(op => op["kind"]!.GetValue<string>() == "sheet-symbol-repeat").Select(op => op["path"]!.GetValue<string>()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var path in documents)
            if (IClientHelper.GetDocumentByPath(client, path) is { } open && open.GetModified())
                throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to change an open modified SchDoc.", new { path });
        var touched = documents.Append(projectPath).ToArray();
        var hashes = touched.ToDictionary(path => path, Hash, StringComparer.OrdinalIgnoreCase);
        AutomationModule.LeaseDocumentPaths(touched);
        var backups = touched.ToDictionary(path => path, ReusableBlockActions.Backup, StringComparer.OrdinalIgnoreCase);
        var phase = "sheet-symbols";
        try
        {
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
            foreach (var path in documents)
            {
                phase = "sheet-symbols:" + Path.GetFileName(path);
                var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
                var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
                var names = SheetNames(schematic);
                foreach (var op in operations.Where(op => op["kind"]!.GetValue<string>() == "sheet-symbol-repeat" && op["path"]!.GetValue<string>().Equals(path, StringComparison.OrdinalIgnoreCase)))
                {
                    var name = names.TryGetValue(op["stable_id"]!.GetValue<string>(), out var found) ? found : throw new ApiException(404, "CHANNEL_SHEET_SYMBOL_NOT_FOUND", op["stable_id"]!.GetValue<string>());
                    var after = op["after"]!.GetValue<string>();
                    name.SetState_Text(after);
                    name.SetState_OverrideDisplayString(after);
                }
                schematic.GraphicallyInvalidate();
                document.SetModified(true);
                if (!document.DoSafeFileSave(""))
                    throw new ApiException(422, "SCHDOC_SAVE_REJECTED", path);
            }
            var naming = operations.Where(op => op["kind"]!.GetValue<string>() == "project-channel-option").ToArray();
            if (naming.Length != 0)
            {
                phase = "project-options";
                if (project is not WS_Interfaces.IWSM_Project wsm)
                    throw new ApiException(503, "PROJECT_OPTIONS_NATIVE_INTERFACE_UNAVAILABLE", "Loaded project does not expose IWSM_Project.");
                wsm.BeginUpdate();
                try
                {
                    foreach (var op in naming)
                    {
                        var after = op["after"]!.GetValue<string>();
                        switch (op["field"]!.GetValue<string>())
                        {
                            case "room_naming_style": wsm.SetChannelRoomNamingStyle((RT_Workspace.TChannelRoomNamingStyle)ChannelPlanCore.StyleValue(after)); break;
                            case "designator_format": wsm.SetChannelDesignatorFormat(after); break;
                            case "room_level_separator": wsm.SetChannelRoomLevelSeperator(after); break;
                        }
                    }
                    ((RT_Workspace.IProject)(object)project).DM_SetModified();
                }
                finally { wsm.EndUpdate(); }
                wsm.Save();
            }
            phase = "compile";
            var compile = Compile(client, project, projectPath, true);
            phase = "readback";
            var second = BuildPlan(client, project, projectPath, desired);
            if (second["operations"]!.AsArray().Count != 0)
                throw new ApiException(422, "CHANNELS_SECOND_PLAN_NOT_EMPTY", "The project did not converge to the desired channels.", second["operations"]!.DeepClone());
            var compiled = Compiled(project, projectPath);
            var mismatch = ChannelCountMismatch(operations, compiled);
            if (mismatch.Count != 0)
                throw new ApiException(422, "CHANNELS_COMPILED_COUNT_MISMATCH", "The compiled project does not expand the repeated sheets to the planned channel count.", mismatch);
            return new
            {
                status = "applied",
                project_path = projectPath,
                plan_hash = planHash,
                applied_count = operations.Length,
                hashes_before = hashes,
                hashes_after = touched.ToDictionary(path => path, Hash, StringComparer.OrdinalIgnoreCase),
                backups,
                compile,
                second_plan_empty = true,
                channels = compiled,
                authority = "typed ISch_SheetName text + safe-save; IWSM_Project channel option setters + Save; DM_Compile; empty second plan; compiled physical-document readback"
            };
        }
        catch (Exception error)
        {
            try
            {
                foreach (var path in documents)
                    ReusableBlockActions.ClosePath(client, path);
                foreach (var (path, backup) in backups)
                {
                    File.Copy(backup, path, true);
                    if (!Hash(path).Equals(hashes[path], StringComparison.OrdinalIgnoreCase))
                        throw new IOException("restored hash mismatch: " + Path.GetFileName(path));
                }
                // The in-memory project still holds the options set above: reload it from the restored file.
                if (IProjectHelper.DM_ServerDocument(project) is { } prj && prj.GetModified())
                    prj.SetModified(false);
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "Channels apply failed and rollback could not be verified.", new { phase, apply_error = error.Message, rollback_error = rollback.Message, backups }); }
            throw new ApiException(422, "CHANNELS_APPLY_ROLLED_BACK", "Channels apply failed; the original files were restored.", new { phase, error = error.Message, code = (error as ApiException)?.Code, details = (error as ApiException)?.Details, backups });
        }
    }

    // ---------------------------------------------------------------- plan

    private static JsonObject BuildPlan(IClient client, IProject project, string projectPath, JsonObject desired)
    {
        var observed = Observed(client, project, projectPath, desired);
        var (operations, blockers) = ChannelPlanCore.Diff(desired, observed);
        // The core works on file names; the host resolves them back to the project's document paths.
        var paths = observed["channels"]!.AsArray().OfType<JsonObject>().ToDictionary(row => row["document"]!.GetValue<string>() + "|" + row["stable_id"]!.GetValue<string>(), row => row["path"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var op in operations.OfType<JsonObject>().Where(op => op["kind"]!.GetValue<string>() == "sheet-symbol-repeat"))
            op["path"] = paths[op["document"]!.GetValue<string>() + "|" + op["stable_id"]!.GetValue<string>()];
        var plan = new JsonObject
        {
            { "schema", PlanSchema }, { "version", Version }, { "project_path", projectPath }, { "project_sha256", Hash(projectPath) },
            { "documents", new JsonArray(observed["channels"]!.AsArray().OfType<JsonObject>().Select(row => row["path"]!.GetValue<string>()).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Select(path => (JsonNode?)new JsonObject { { "path", path }, { "sha256", Hash(path) } }).ToArray()) },
            { "desired", desired.DeepClone() }, { "observed", observed }, { "operations", operations }, { "blockers", blockers },
            { "summary", new JsonObject { { "empty", operations.Count == 0 }, { "operation_count", operations.Count }, { "blocker_count", blockers.Count } } }
        };
        plan["content_hash"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plan.ToJsonString()))).ToLowerInvariant();
        return plan;
    }

    /// <summary>Sheet symbols of the documents the desired state names (read natively from the SchDoc) and the
    /// project's channel naming options.</summary>
    private static JsonObject Observed(IClient client, IProject project, string projectPath, JsonObject desired)
    {
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var projectDocuments = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath())
            .OfType<string>().Where(path => path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase)).ToArray();
        var named = (desired["channels"] as JsonArray ?? []).OfType<JsonObject>().Select(row => row["document"]?.GetValue<string>() ?? "").Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var rows = new JsonArray();
        foreach (var leaf in named)
        {
            var path = projectDocuments.FirstOrDefault(value => ChannelPlanCore.LeafName(value).Equals(ChannelPlanCore.LeafName(leaf), StringComparison.OrdinalIgnoreCase));
            if (path is null)
                continue; // the core reports CHANNEL_SHEET_SYMBOL_NOT_FOUND
            AutomationModule.LeaseDocumentPaths([path]);
            var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
            var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
            foreach (var (stableId, name) in SheetNames(schematic).OrderBy(pair => pair.Key, StringComparer.Ordinal))
                rows.Add(new JsonObject { { "document", ChannelPlanCore.LeafName(path) }, { "path", path }, { "stable_id", stableId }, { "designator", name.GetState_Text() ?? "" } });
        }
        return new JsonObject { { "channels", rows }, { "naming", Naming(project) } };
    }

    private static Dictionary<string, SCH.ISch_SheetName> SheetNames(SCH.ISch_Document schematic)
    {
        var names = new Dictionary<string, SCH.ISch_SheetName>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in ReusableBlockActions.RootObjects(schematic))
        {
            if (AltiumEnum.NameOf((SCH.TObjectId)value.Internal_GetState_ObjectId()) is not "eSheetSymbol")
                continue;
            var name = SCH.ISch_SheetSymbolHelper.GetState_SchSheetName((SCH.ISch_SheetSymbol)value);
            if (name is not null)
                names[value.GetState_UniqueId() ?? ""] = name;
        }
        return names;
    }

    private static JsonObject Naming(IProject project) => new()
    {
        { "room_naming_style", ChannelPlanCore.StyleName(Convert.ToInt32(IProjectHelper.DM_ChannelRoomNamingStyle(project))) ?? Convert.ToInt32(IProjectHelper.DM_ChannelRoomNamingStyle(project)).ToString() },
        { "designator_format", project.DM_ChannelDesignatorFormat() ?? "" },
        { "room_level_separator", project.DM_ChannelRoomLevelSeperator() ?? "" }
    };

    // ---------------------------------------------------------------- compile and compiled readback

    /// <summary>DM_Compile with a census of the documents Altium marks modified while compiling (the multi-channel
    /// lifecycle question). <paramref name="saveProjectTransient"/> is reserved for apply.</summary>
    private static JsonObject Compile(IClient client, IProject project, string projectPath, bool saveProjectTransient)
    {
        var sources = PcbEcoActions.SchematicDocumentSources(project);
        AutomationModule.LeaseDocumentPaths(sources.Select(value => value.Path).Append(projectPath).ToArray());
        var before = ModifiedCensus(client, project, projectPath);
        project.DM_ClearViolations();
        if (!project.DM_Compile())
            throw new ApiException(422, "PROJECT_COMPILE_FAILED", "Project compilation failed.", new { violation_count = project.DM_ViolationCount() });
        var after = ModifiedCensus(client, project, projectPath);
        var flipped = after.Where(pair => pair.Value && !(before.TryGetValue(pair.Key, out var was) && was)).Select(pair => pair.Key).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return new JsonObject
        {
            { "violation_count", project.DM_ViolationCount() },
            { "modified_by_compile", new JsonArray(flipped.Select(path => (JsonNode?)new JsonObject { { "document", ChannelPlanCore.LeafName(path) }, { "sha256_unchanged", true } }).ToArray()) }
        };
    }

    private static Dictionary<string, bool> ModifiedCensus(IClient client, IProject project, string projectPath)
    {
        var census = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (IProjectHelper.DM_ServerDocument(project) is { } prj)
            census[projectPath] = prj.GetModified();
        foreach (var (path, _) in PcbEcoActions.SchematicDocumentSources(project))
            if (IClientHelper.GetDocumentByPath(client, path) is { } open)
                census[path] = open.GetModified();
        return census;
    }

    private static JsonObject Compiled(IProject project, string projectPath)
    {
        var sheets = new JsonArray();
        for (var index = 0; index < project.DM_LogicalDocumentCount(); index++)
        {
            var logical = IProjectHelper.DM_LogicalDocuments(project, index);
            if (logical is null || !logical.DM_DocumentKind().Equals("SCH", StringComparison.OrdinalIgnoreCase))
                continue;
            var symbols = new JsonArray();
            for (var s = 0; s < logical.DM_SheetSymbolCount(); s++)
                if (IDocumentHelper.DM_SheetSymbols(logical, s) is { } symbol)
                {
                    var repeat = ChannelPlanCore.ParseRepeat(symbol.DM_LogicalDesignator());
                    symbols.Add(new JsonObject { { "stable_id", symbol.DM_UniqueId() ?? "" }, { "designator", symbol.DM_LogicalDesignator() ?? "" }, { "file_name", symbol.DM_SheetSymbolFileName() ?? "" }, { "child_sheet_count", symbol.DM_ChildSheetCount() }, { "channel_count", repeat?.Count ?? 1 } });
                }
            var channels = new JsonArray();
            for (var p = 0; p < logical.DM_PhysicalDocumentCount(); p++)
            {
                var physical = IDocumentHelper.DM_PhysicalDocument(logical, p);
                if (physical is null)
                    continue;
                var parts = new JsonArray();
                for (var i = 0; i < physical.DM_PartCount(); i++)
                    if (IDocumentHelper.DM_Parts(physical, i) is { } part)
                        parts.Add(new JsonObject { { "designator", part.DM_FullPhysicalDesignator() ?? part.DM_PhysicalDesignator() ?? "" }, { "logical_designator", part.DM_LogicalDesignator() ?? "" }, { "channel_offset", part.DM_ChannelOffset() }, { "unique_id_path", part.DM_UniqueIdPath() ?? "" } });
                var rooms = new JsonArray();
                for (var r = 0; r < physical.DM_RoomCount(); r++)
                    if (IDocumentHelper.DM_Rooms(physical, r) is { } room)
                        rooms.Add((JsonNode?)(room.DM_RoomName() ?? ""));
                channels.Add(new JsonObject
                {
                    { "channel_index", physical.DM_ChannelIndex() }, { "channel_prefix", physical.DM_ChannelPrefix() ?? "" }, { "physical_name", physical.DM_FileName() ?? "" },
                    { "rooms", rooms }, { "parts", new JsonArray(parts.OfType<JsonObject>().OrderBy(row => row["designator"]!.GetValue<string>(), StringComparer.Ordinal).Select(row => (JsonNode?)row.DeepClone()).ToArray()) }
                });
            }
            if (symbols.Count == 0 && channels.Count <= 1)
                continue;
            sheets.Add(new JsonObject { { "document", ChannelPlanCore.LeafName(logical.DM_FullPath()) }, { "sheet_symbols", symbols }, { "physical_documents", channels } });
        }
        return new JsonObject { { "schema", InspectSchema }, { "version", Version }, { "project", ChannelPlanCore.LeafName(projectPath) }, { "naming", Naming(project) }, { "sheets", sheets } };
    }

    private static JsonArray ChannelCountMismatch(JsonObject[] operations, JsonObject compiled)
    {
        var mismatch = new JsonArray();
        foreach (var op in operations.Where(op => op["kind"]!.GetValue<string>() == "sheet-symbol-repeat"))
        {
            var symbol = compiled["sheets"]!.AsArray().OfType<JsonObject>().SelectMany(sheet => sheet["sheet_symbols"]!.AsArray().OfType<JsonObject>())
                .FirstOrDefault(row => row["stable_id"]!.GetValue<string>().Equals(op["stable_id"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase));
            var want = op["channel_count_after"]!.GetValue<int>();
            if (symbol is null || symbol["channel_count"]!.GetValue<int>() != want)
                mismatch.Add(new JsonObject { { "stable_id", op["stable_id"]!.DeepClone() }, { "expected", want }, { "compiled", symbol?["channel_count"]?.DeepClone() } });
        }
        return mismatch;
    }

    // ---------------------------------------------------------------- helpers

    private static string ProjectPath(JsonElement parameters)
    {
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "project_path") is { Length: > 0 } value ? value : throw new ApiException(400, "FIELD_REQUIRED", "project_path"));
        if (!path.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "INVALID_EXTENSION", path);
        return File.Exists(path) ? path : throw new ApiException(404, "PROJECT_FILE_NOT_FOUND", path);
    }

    private static JsonObject Desired(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("desired", out var value) || value.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "FIELD_REQUIRED", "desired must be an object {channels:[{document, stable_id, name, first, last | single}], naming:{...}}.");
        var desired = JsonNode.Parse(value.GetRawText())!.AsObject();
        foreach (var key in desired.Select(pair => pair.Key))
            if (key is not ("channels" or "naming"))
                throw new ApiException(400, "UNKNOWN_FIELD", "desired." + key);
        if (desired["naming"] is JsonObject naming)
            foreach (var key in naming.Select(pair => pair.Key))
                if (key is not ("room_naming_style" or "designator_format" or "room_level_separator"))
                    throw new ApiException(400, "UNKNOWN_FIELD", "desired.naming." + key);
        return desired;
    }

    private static string Hash(string path) => FileSha256.Hex(path);
    private static bool FixedHash(string expected, string actual) => expected.Length == 64 && actual.Length == 64 && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected.ToLowerInvariant()), Encoding.ASCII.GetBytes(actual.ToLowerInvariant()));
}
