using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Hash-bound SchDoc sheet format. Native style/orientation stay authoritative; etch does not draw the border.</summary>
internal static class SchematicDocumentActions
{
    internal static object SetSheet(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.document.set-sheet params", "fault_after", "path", "expected_sha256", "style", "orientation", "use_custom", "custom_width_nm", "custom_height_nm");
        var faultAfter = JsonFields.String(parameters, "fault_after");   // CLOSEAUDIT4C: test-only rollback canary, fails right after the save
        if (faultAfter is not (null or "save"))
            throw new ApiException(400, "INVALID_FIELD_VALUE", "fault_after (test-only) accepts only \"save\".", new { field = "fault_after", value = faultAfter });
        var path = ServerConfig.Load().RequireAllowedPath(Required(parameters, "path"));
        if (!path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "UNSUPPORTED_DOCUMENT_KIND", path);
        if (!File.Exists(path))
            throw new ApiException(404, "SCHDOC_NOT_FOUND", path);
        var expected = Required(parameters, "expected_sha256");
        var actual = HashFile(path);
        if (!FileSha256.Matches(expected, actual))
            throw new ApiException(409, "NATIVE_STATE_STALE", "SchDoc changed after inspection.", new
            {
                expected,
                actual
            });
        var styleName = Required(parameters, "style");
        var style = ParseSheetStyle(styleName);
        var orientation = ParseOrientation(JsonFields.String(parameters, "orientation") ?? "landscape");
        var useCustom = JsonFields.Bool(parameters, "use_custom", false);
        if (useCustom && styleName is not "custom")
            throw new ApiException(400, "CUSTOM_SHEET_STYLE_REQUIRED", "use_custom requires style=custom.");
        if (!useCustom && styleName is "custom")
            throw new ApiException(400, "STANDARD_SHEET_STYLE_REQUIRED", "style=custom requires use_custom=true.");
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, path);   // CLOSEAUDIT2: a rollback reopens/re-shows an operator-open document
        var preexisting = IClientHelper.GetDocumentByPath(client, path);
        if (preexisting is not null && preexisting.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to mutate an open modified SchDoc.", new
            {
                path
            });
        var backupRoot = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(backupRoot);
        var backup = Path.Combine(backupRoot, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        try
        {
            var document = preexisting ?? IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
            var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
            ApplySheetFormat(schematic, style, orientation, useCustom, CustomCoord(parameters, "custom_width_nm"), CustomCoord(parameters, "custom_height_nm"));
            document.SetModified(true);
            SchDocSave.Commit(document, path);
            if (faultAfter == "save") throw new ApiException(500, "SCHEMATIC_SET_SHEET_FORCED_FAULT", "Test-only fault after the save (fault_after=save); the job rolls back.");
            Close(client, path);
            _ = IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(500, "SCHDOC_REOPEN_FAILED", path);
            var readback = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(500, "SCHDOC_READBACK_FAILED", path);
            var described = RenderActions.DescribeSchDocSheet(readback);
            if (!ReadbackMatches(readback, style, orientation, useCustom))
                throw new ApiException(422, "SHEET_FORMAT_READBACK_MISMATCH", path, described);
            return new
            {
                status = "applied",
                path,
                backup,
                input_sha256 = actual,
                output_sha256 = HashFile(path),
                output_content_sha256 = SchDocContentHash.TrySha256(path),
                sheet = described,
                authority = "ISch_DocumentHelper.SetState_SheetStyle/Orientation plus UseCustomSheet; native border generator stays authoritative"
            };
        }
        catch (Exception applyError)
        {
            var reloaded = true;   // CLOSEAUDIT5: rollback_verified in the reply (ROLLBACKVERIFY pattern)
            var rollbackVerified = true;
            try
            {
                Close(client, path);
                File.Copy(backup, path, true);
                if (!HashFile(path).Equals(actual, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("restored hash mismatch");
                reloaded &= priorDoc.ReloadRestored(client);   // DIRTYFIX1: SCH memory = restored file
                priorDoc.Settle(client);
                rollbackVerified &= priorDoc.RollbackVerified(client, reloaded);
            }
            catch (Exception rollbackError)
            {
                throw new ApiException(500, "ROLLBACK_FAILED", "Sheet format apply failed and rollback could not be verified.", new
                {
                    backup,
                    apply_error = applyError.Message,
                    rollback_error = rollbackError.Message
                });
            }
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup);   // CLOSEAUDIT6D
            throw new ApiException(422, "SHEET_FORMAT_ROLLED_BACK", "Sheet format apply failed; the original file was restored.", new
            {
                backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup),
                rollback_verified = rollbackVerified,
                reloaded,
                backup,
                error = applyError.Message,
                apply_code = (applyError as ApiException)?.Code,
                apply_details = (applyError as ApiException)?.Details,
                rollback_diag = priorDoc.RollbackDiag(client)   // DIRTYFIX5 (CLOSELIVE13 0c461603): held_release readable
            });
        }
    }

    // Standard title block (the default; the ANSI variant is not handled): 3500 x 800 mil in the bottom-right
    // corner inside the sheet margin (measured on Altium's own render of an
    // A4 sheet). Value positions sit under or beside Altium's own captions,
    // in mil relative to the block's bottom-left corner. Date, File and Size
    // are filled by Altium itself; Date, Project and GeneratedBy are stored
    // as document parameters only.
    internal const int TitleBlockWidthMil = 3500;
    internal static readonly IReadOnlyDictionary<string, (int X, int Y)> TitleBlockValueAt = new Dictionary<string, (int X, int Y)>(StringComparer.Ordinal)
    {
        ["Title"] = (100, 560),
        ["DocumentNumber"] = (600, 260),
        ["Revision"] = (2600, 260),
        ["SheetNumber"] = (2250, 100),
        ["SheetTotal"] = (2430, 100),
        ["DrawnBy"] = (2500, 10)
    };

    /// <summary>Per-document title-block values: document parameters plus one "=Name" special-string label per
    /// visible field of the standard title block. Idempotent: earlier etch labels and parameters of the same name are replaced.</summary>
    internal static object ApplyTitleBlock(IClient client, string path, string expectedSha256, IReadOnlyDictionary<string, string> fields)
    {
        path = ServerConfig.Load().RequireAllowedPath(path);
        var actual = HashFile(path);
        if (!FileSha256.Matches(expectedSha256, actual))
            throw new ApiException(409, "NATIVE_STATE_STALE", "SchDoc changed after inspection.", new { expected = expectedSha256, actual });
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, path);   // CLOSEAUDIT2: a rollback reopens/re-shows an operator-open document
        var preexisting = IClientHelper.GetDocumentByPath(client, path);
        if (preexisting is not null && preexisting.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to mutate an open modified SchDoc.", new { path });
        var backupRoot = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(backupRoot);
        var backup = Path.Combine(backupRoot, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".title.bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        try
        {
            var document = preexisting ?? IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
            var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
            var parameterId = (int)AltiumEnum.Value<SCH.TObjectId>("eParameter");
            var labelId = (int)AltiumEnum.Value<SCH.TObjectId>("eLabel");
            var placeLabels = schematic.GetState_TitleBlockOn();
            (long X, long Y) origin = (0, 0);
            if (placeLabels)
            {
                if (!RenderActions.SchSheetSizeMm(schematic, out var widthMm, out _))
                    throw new ApiException(422, "SHEET_SIZE_UNAVAILABLE", path);
                var custom = schematic.GetState_UseCustomSheet();
                var margin = custom ? schematic.GetState_CustomMarginWidth() : schematic.GetState_SheetMarginWidth();
                origin = (NativeUnits.NanometersToCoord(checked((long)Math.Round(widthMm * 1_000_000))) - margin - TitleBlockWidthMil * 10_000L, margin);
            }
            var stale = new List<SCH.ISch_BasicContainer>();
            var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", path);
            try
            {
                for (var child = SCH.ISch_IteratorHelper.FirstSchObject(iterator); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                {
                    var objectId = child.Internal_GetState_ObjectId();
                    if (objectId == parameterId && fields.ContainsKey(((SCH.ISch_Parameter)child).GetState_Name()))
                        stale.Add(child);
                    else if (objectId == labelId && TitleBlockLabelField(child.GetState_Text()) is { } field && fields.ContainsKey(field) && (child.GetState_UniqueId() ?? "").StartsWith("ETB", StringComparison.Ordinal))
                        stale.Add(child);
                }
            }
            finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
            foreach (var value in stale)
                schematic.RemoveSchObject(value);
            var labels = new List<string>();
            foreach (var pair in fields.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                var parameter = SCH.ISch_ServerInterfaceHelper.SchObjectFactory(server, AltiumEnum.Value<SCH.TObjectId>("eParameter"), AltiumEnum.Value<SCH.TObjectCreationMode>("eCreate_Default")) as SCH.ISch_Parameter
                    ?? throw new ApiException(422, "PARAMETER_CREATE_FAILED", pair.Key);
                parameter.SetState_UniqueId(TitleBlockId("P", path, pair.Key));
                parameter.SetState_Name(pair.Key);
                parameter.SetState_Text(pair.Value);
                schematic.AddSchObject(parameter);
                if (!placeLabels || !TitleBlockValueAt.TryGetValue(pair.Key, out var at))
                    continue;
                var label = SCH.ISch_ServerInterfaceHelper.SchObjectFactory(server, AltiumEnum.Value<SCH.TObjectId>("eLabel"), AltiumEnum.Value<SCH.TObjectCreationMode>("eCreate_Default")) as SCH.ISch_Label
                    ?? throw new ApiException(422, "LABEL_CREATE_FAILED", pair.Key);
                label.SetState_UniqueId(TitleBlockId("L", path, pair.Key));
                label.SetState_Text("=" + pair.Key);
                ((SCH.ISch_GraphicalObject)label).SetState_Location(new DXP.Point { X = checked((int)(origin.X + at.X * 10_000L)), Y = checked((int)(origin.Y + at.Y * 10_000L)) });
                schematic.AddSchObject(label);
                labels.Add(pair.Key);
            }
            document.SetModified(true);
            SchDocSave.Commit(document, path);
            Close(client, path);
            _ = IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(500, "SCHDOC_REOPEN_FAILED", path);
            var readback = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(500, "SCHDOC_READBACK_FAILED", path);
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
            var shown = new Dictionary<string, string?>(StringComparer.Ordinal);
            iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(readback) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", path);
            try
            {
                for (var child = SCH.ISch_IteratorHelper.FirstSchObject(iterator); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                {
                    var objectId = child.Internal_GetState_ObjectId();
                    if (objectId == parameterId && AltiumCast.Sch<SCH.ISch_Parameter>(child, "eParameter") is { } parameter && fields.ContainsKey(parameter.GetState_Name()))
                        parameters[parameter.GetState_Name()] = parameter.GetState_Text();
                    else if (objectId == labelId && child is SCH.ISch_Label label && (label.GetState_UniqueId() ?? "").StartsWith("ETB", StringComparison.Ordinal) && TitleBlockLabelField(label.GetState_Text()) is { } field)
                        shown[field] = label.GetState_CalculatedValueString();
                }
            }
            finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(readback, ref owned); }
            var mismatched = fields.Where(pair => !parameters.TryGetValue(pair.Key, out var value) || value != pair.Value).Select(pair => pair.Key)
                .Concat(labels.Where(key => !shown.ContainsKey(key))).Distinct().ToArray();
            if (mismatched.Length > 0)
                throw new ApiException(422, "TITLE_BLOCK_READBACK_MISMATCH", path, new { mismatched, parameters, shown });
            return new
            {
                status = "applied",
                path,
                backup,
                input_sha256 = actual,
                output_sha256 = HashFile(path),
                output_content_sha256 = SchDocContentHash.TrySha256(path),
                title_block_on = placeLabels,
                parameters,
                labels = shown,
                authority = "AD26 document eParameter objects plus '=Name' eLabel special strings at the standard title-block cells; safe-save, close/reopen, readback"
            };
        }
        catch (Exception applyError)
        {
            var rollbackVerified = false;   // CLOSEAUDIT7: ROLLBACKVERIFY pattern
            try
            {
                Close(client, path);
                File.Copy(backup, path, true);
                if (!HashFile(path).Equals(actual, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("restored hash mismatch");
                var reloaded = priorDoc.ReloadRestored(client);   // DIRTYFIX1: SCH memory = restored file
                priorDoc.Settle(client);
                rollbackVerified = priorDoc.RollbackVerified(client, reloaded);
            }
            catch (Exception rollbackError)
            {
                throw new ApiException(500, "ROLLBACK_FAILED", "Title-block apply failed and rollback could not be verified.", new { backup, apply_error = applyError.Message, rollback_error = rollbackError.Message });
            }
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup); /* CLOSEAUDIT7 */
            throw new ApiException(422, "TITLE_BLOCK_ROLLED_BACK", "Title-block apply failed; the original file was restored.", new
            {
                backup_cleanup = backupCleanup,
                backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup),
                rollback_verified = rollbackVerified,
                backup,
                error = applyError.Message,
                apply_code = (applyError as ApiException)?.Code,
                apply_details = (applyError as ApiException)?.Details
            });
        }
    }

    private static string? TitleBlockLabelField(string? text) => text is { Length: > 1 } && text[0] == '=' ? text[1..] : null;

    // Stable 8-character IDs ("ETB" + kind + 4 hex) so a re-apply replaces only etch's own objects.
    // The document name is part of the hash: Altium replaces UniqueIDs that repeat across the
    // documents of one project, which would hide the second sheet's labels from readback.
    private static string TitleBlockId(string kind, string path, string field) =>
        "ETB" + kind + CanonicalJson.Hash(new { document = Path.GetFileName(path).ToUpperInvariant(), title_block = field })[..4].ToUpperInvariant();

    internal static void ApplySheetFormat(SCH.ISch_Document schematic, SCH.TSheetStyle style, SCH.TSheetOrientation orientation, bool useCustom, int? customX, int? customY)
    {
        SCH.ISch_DocumentHelper.SetState_WorkspaceOrientation(schematic, orientation);
        if (useCustom)
        {
            if (customX is null || customY is null)
                throw new ApiException(400, "CUSTOM_SHEET_SIZE_REQUIRED", "Custom sheets require custom_width_nm and custom_height_nm.");
            schematic.SetState_CustomX(customX.Value);
            schematic.SetState_CustomY(customY.Value);
            schematic.SetState_UseCustomSheet(true);
        }
        else
        {
            SCH.ISch_DocumentHelper.SetState_SheetStyle(schematic, style);
            schematic.SetState_UseCustomSheet(false);
        }
    }

    internal static SCH.TSheetStyle ParseSheetStyle(string name) => name.Trim().ToUpperInvariant() switch
    {
        "A4" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetA4"),
        "A3" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetA3"),
        "A2" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetA2"),
        "A1" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetA1"),
        "A0" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetA0"),
        "A" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetA"),
        "B" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetB"),
        "C" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetC"),
        "D" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetD"),
        "E" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetE"),
        "LETTER" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetLetter"),
        "LEGAL" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetLegal"),
        "TABLOID" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetTabloid"),
        "CUSTOM" => AltiumEnum.Value<SCH.TSheetStyle>("eSheetA4"),
        _ => throw new ApiException(400, "UNSUPPORTED_SHEET_STYLE", name)
    };

    internal static SCH.TSheetOrientation ParseOrientation(string name) => name.Trim().ToLowerInvariant() switch
    {
        "landscape" => AltiumEnum.Value<SCH.TSheetOrientation>("eLandscape"),
        "portrait" => AltiumEnum.Value<SCH.TSheetOrientation>("ePortrait"),
        _ => throw new ApiException(400, "UNSUPPORTED_SHEET_ORIENTATION", name)
    };

    internal static string DefaultSheetStyle(JsonElement policy)
    {
        if (policy.ValueKind == JsonValueKind.Object && policy.TryGetProperty("sheet_style", out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
            return value.GetString()!;
        return "A4";
    }

    private static bool ReadbackMatches(SCH.ISch_Document schematic, SCH.TSheetStyle style, SCH.TSheetOrientation orientation, bool useCustom)
    {
        if (schematic.GetState_UseCustomSheet() != useCustom)
            return false;
        if (SCH.ISch_DocumentHelper.GetState_WorkspaceOrientation(schematic) != orientation)
            return false;
        return useCustom || SCH.ISch_DocumentHelper.GetState_SheetStyle(schematic) == style;
    }

    private static int? CustomCoord(JsonElement parameters, string name)
    {
        if (!parameters.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Undefined || value.ValueKind == JsonValueKind.Null)
            return null;
        return NativeUnits.NanometersToCoord(value, name);
    }

    private static void Close(IClient client, string path)
    {
        var document = IClientHelper.GetDocumentByPath(client, path);
        if (document is not null)
            ForegroundLease.CloseDocument(client, document);
    }

    private static string Required(JsonElement parameters, string name)
    {
        if (!parameters.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new ApiException(400, "FIELD_REQUIRED", name);
        return value.GetString()!;
    }

    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);
    // ---- Port cross references: native process Sch:CrossReference on the project; etch reads ISch_Port.CrossRef back.

    internal static object PortCrossRefsInspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.port_refs.inspect params", "project_path");
        var sheets = ProjectSheets(parameters);
        foreach (var sheet in sheets)
            _ = OpenedModifiedDocuments.Open(client, "SCH", sheet) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", sheet); // recorded open (BATCH-FIX11 F3)
        var hashes = sheets.Select(sheet => (Path: sheet, Sha256: HashFile(sheet))).ToArray();
        var ports = ReadPorts(sheets);
        return new
        {
            status = "inspected",
            sheets = hashes.Select(sheet => new { path = sheet.Path, sha256 = sheet.Sha256 }),
            sheets_sha256 = SchematicDirectivePlan.SheetSetDigest(hashes),
            port_count = ports.Count,
            with_cross_ref = ports.Count(port => !string.IsNullOrWhiteSpace(port.CrossRef)),
            ports = ports.Select(port => new { sheet = Path.GetFileName(port.Sheet), name = port.Name, cross_ref = port.CrossRef }),
            cross_ref_scope = SchematicDirectivePlan.PortCrossRefScope,
            project_cross_ref = PortCrossRefProjectState(WorkspaceActions.ResolveProject(parameters)),
            note = SchematicDirectivePlan.PortCrossRefSessionNote
        };
    }

    // Saves the project file natively (ProjectSave: the file-backed server document, verified write). Only a PrjPcb: a
    // PrjMbd container is never saved (its save raises the sign-in dialog). Returns the save route, null when not saved.
    private static string? SaveProjectForCrossRefs(JsonElement parameters, string projectPath)
    {
        if (!projectPath.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase))
            return null;
        return ProjectSave.Save(WorkspaceActions.ResolveProject(parameters));
    }

    // Project-level cross reference state through the typed Edp project interfaces (read-only).
    internal static object PortCrossRefProjectState(EDP.IProject project)
    {
        var wsm = project as WS_Interfaces.IWSM_Project;
        int? autoCrossReferences = null;
        _ = AltiumCast.TryTyped(() => autoCrossReferences = ((RT_Workspace.IProjectProperties)project).DM_GetAutoCrossReferences());
        var projectPath = project.DM_ProjectFullPath();
        return new
        {
            project_path = projectPath,
            project_sha256 = File.Exists(projectPath) ? HashFile(projectPath) : null,
            added_to_project = wsm?.DM_IsCrossRefAddedToProject(),
            auto_cross_references = autoCrossReferences,
            follow_main_settings = wsm?.GetCrossRefFollowFromMainSettings(),
            ports = wsm is null ? null : AltiumEnum.NameOf(wsm.DM_CrossRefPorts()),
            cross_sheets = wsm?.DM_CrossRefCrossSheets(),
            sheet_entries = wsm?.DM_CrossRefSheetEntries()
        };
    }

    internal static object PortCrossRefsApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.port_refs.apply params", "project_path", "mode", "expected_sheets_sha256");
        var mode = Required(parameters, "mode");
        var processParameters = SchematicDirectivePlan.PortCrossRefProcessParameters(mode);
        var expected = Required(parameters, "expected_sheets_sha256");
        var sheets = ProjectSheets(parameters);
        var hashes = sheets.Select(sheet => (Path: sheet, Sha256: HashFile(sheet))).ToArray();
        var actual = SchematicDirectivePlan.SheetSetDigest(hashes);
        if (!FileSha256.Matches(expected, actual))
            throw new ApiException(409, "NATIVE_STATE_STALE", "Project schematics changed after inspection.", new { expected, actual });
        var priorDocs = sheets.Select(sheet => PcbRuleActions.PriorDocumentState.Capture(client, sheet, "SCH")).ToArray();   // CLOSEAUDIT3: one per path, captured before the job opens anything
        var modified = sheets.Where(sheet => IClientHelper.GetDocumentByPath(client, sheet)?.GetModified() == true).ToArray();
        if (modified.Length > 0)
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to run a project-wide port cross reference change with unsaved sheets.", new { paths = modified });
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
        var backups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var projectPath = WorkspaceActions.ResolveProject(parameters).DM_ProjectFullPath();
        var projectHashBefore = HashFile(projectPath);
        var projectBackup = Path.Combine(Path.GetDirectoryName(projectPath)!, EtchSidecars.Backups, Path.GetFileName(projectPath) + "." + stamp + ".portref.bak");
        Directory.CreateDirectory(Path.GetDirectoryName(projectBackup)!);
        { File.Copy(projectPath, projectBackup, false); Etch.ProviderData.RestartRollbackCore.Track(projectPath, projectBackup); }
        foreach (var sheet in sheets)
        {
            var backupRoot = Path.Combine(Path.GetDirectoryName(sheet)!, EtchSidecars.Backups);
            Directory.CreateDirectory(backupRoot);
            backups[sheet] = Path.Combine(backupRoot, Path.GetFileName(sheet) + "." + stamp + ".portref.bak");
            { File.Copy(sheet, backups[sheet], false); Etch.ProviderData.RestartRollbackCore.Track(sheet, backups[sheet]); }
        }
        try
        {
            foreach (var sheet in sheets)
                _ = IClientHelper.GetDocumentByPath(client, sheet) ?? IClientHelper.OpenDocument(client, "SCH", sheet) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", sheet);
            _ = WorkspaceActions.OpenShownDocument(client, "SCH", sheets[0]);
            var portsBefore = ReadPorts(sheets);
            var projectStateBefore = PortCrossRefProjectState(WorkspaceActions.ResolveProject(parameters));
            NativeProcessPolicy.Dispatch(client, "Sch:CrossReference", ref processParameters, IClientHelper.GetCurrentView(client));
            System.Windows.Forms.Application.DoEvents();
            var projectStateAfterProcess = PortCrossRefProjectState(WorkspaceActions.ResolveProject(parameters));
            // Altium marks the sheets modified (also on a repeated add) and they are saved so no unsaved state is left
            // behind, but the cross references are session-only: after a reload from disk (a later job) Altium 26.12
            // returns ISch_Port.CrossRef empty and draws no cross reference (default preferences). The close/reopen below
            // does not reload project sheets, so the readback is the in-session state.
            var saved = new List<string>();
            foreach (var sheet in sheets)
            {
                var document = IClientHelper.GetDocumentByPath(client, sheet);
                if (document is null || !document.GetModified())
                    continue;
                SchDocSave.Commit(document, sheet);
                saved.Add(sheet);
            }
            foreach (var sheet in sheets)
                Close(client, sheet);
            foreach (var sheet in sheets)
                _ = IClientHelper.OpenDocument(client, "SCH", sheet) ?? throw new ApiException(500, "SCHDOC_REOPEN_FAILED", sheet);
            var ports = ReadPorts(sheets);
            var verdict = SchematicDirectivePlan.PortCrossRefReadback(mode, ports);
            if (verdict != "ok")
                throw new ApiException(422, verdict, "Port cross reference readback does not match the requested mode.", new
                {
                    mode,
                    ports = ports.Select(port => new { sheet = Path.GetFileName(port.Sheet), name = port.Name, cross_ref = port.CrossRef })
                });
            // Project scope: the process sets the project flag in memory only; save the project natively, close and reopen
            // it (a real reload from disk) and read the flag and the ports back. Persisted only on that readback.
            // The project auto cross reference setting is written through the typed project interface first (add = 1,
            // remove = 0); false when the project does not expose IProjectProperties.
            var autoTarget = SchematicDirectivePlan.PortCrossRefAutoTarget(mode);
            var autoSet = AltiumCast.TryTyped(() => ((RT_Workspace.IProjectProperties)WorkspaceActions.ResolveProject(parameters)).DM_SetAutoCrossReferences(autoTarget));
            var projectSaveRoute = SaveProjectForCrossRefs(parameters, projectPath);
            var projectSaved = projectSaveRoute is not null;
            var projectHashAfter = HashFile(projectPath);
            foreach (var sheet in sheets)
                Close(client, sheet);
            _ = WorkspaceActions.CloseProject(client, JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
            _ = WorkspaceActions.OpenProject(client, JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
            foreach (var sheet in sheets)
                _ = IClientHelper.GetDocumentByPath(client, sheet) ?? IClientHelper.OpenDocument(client, "SCH", sheet) ?? throw new ApiException(500, "SCHDOC_REOPEN_FAILED", sheet);
            var reloadedPorts = ReadPorts(sheets);
            var reloadedProject = WorkspaceActions.ResolveProject(parameters);
            var addedAfterReload = (reloadedProject as WS_Interfaces.IWSM_Project)?.DM_IsCrossRefAddedToProject();
            var withCrossRefAfterReload = reloadedPorts.Count(port => !string.IsNullOrWhiteSpace(port.CrossRef));
            var persisted = SchematicDirectivePlan.PortCrossRefPersisted(mode, projectSaved, addedAfterReload, withCrossRefAfterReload);
            var projectStateAfterReload = PortCrossRefProjectState(reloadedProject);
            // A save that carries no persisted change is undone: close the project (close never saves), restore the
            // project file byte-exact from the backup, verify the hash and open the project again.
            var projectRestored = false;
            if (SchematicDirectivePlan.PortCrossRefRestoreProject(persisted, projectHashBefore, HashFile(projectPath)))
            {
                foreach (var sheet in sheets)
                    Close(client, sheet);
                _ = WorkspaceActions.CloseProject(client, JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
                File.Copy(projectBackup, projectPath, true);
                if (!HashFile(projectPath).Equals(projectHashBefore, StringComparison.OrdinalIgnoreCase))
                    throw new IOException(projectPath + ": restored project hash mismatch");
                _ = WorkspaceActions.OpenProject(client, JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
                projectRestored = true;
            }
            var after = sheets.Select(sheet => (Path: sheet, Sha256: HashFile(sheet))).ToArray();
            return new
            {
                status = saved.Count == 0 ? "noop" : "applied",
                mode,
                process = "Sch:CrossReference",
                process_parameters = processParameters,
                input_sheets_sha256 = actual,
                output_sheets_sha256 = SchematicDirectivePlan.SheetSetDigest(after),
                saved = saved.Select(Path.GetFileName),
                backups = backups.Values,
                port_count = ports.Count,
                with_cross_ref = ports.Count(port => !string.IsNullOrWhiteSpace(port.CrossRef)),
                changed_port_count = SchematicDirectivePlan.ChangedPortCount(portsBefore, ports),
                ports = ports.Select(port => new { sheet = Path.GetFileName(port.Sheet), name = port.Name, cross_ref = port.CrossRef }),
                cross_ref_scope = SchematicDirectivePlan.PortCrossRefScopeFor(persisted),
                cross_refs_persisted = persisted,
                project_saved = projectSaved,
                project_save_route = projectSaveRoute,
                project_sha256_before = projectHashBefore,
                project_sha256_after = projectHashAfter,
                project_restored = projectRestored,
                project_sha256_final = HashFile(projectPath),
                project_backup = projectBackup,
                auto_cross_references_target = autoTarget,
                auto_cross_references_set = autoSet,
                with_cross_ref_after_project_reload = withCrossRefAfterReload,
                project_cross_ref_before = projectStateBefore,
                project_cross_ref_after_process = projectStateAfterProcess,
                project_cross_ref_after_reload = projectStateAfterReload,
                note = SchematicDirectivePlan.PortCrossRefNoteFor(mode, persisted),
                authority = "native Sch:CrossReference (Reports > Port Cross Reference) plus in-session ISch_Port.CrossRef read-back"
            };
        }
        catch (Exception applyError)
        {
            var rollbackErrors = new List<string>();
            foreach (var sheet in sheets)
            {
                try
                {
                    if (IClientHelper.GetDocumentByPath(client, sheet) is { } open)
                    {
                        open.SetModified(false);
                        ForegroundLease.CloseDocument(client, open);
                    }
                    File.Copy(backups[sheet], sheet, true);
                    if (!HashFile(sheet).Equals(hashes.Single(hash => hash.Path == sheet).Sha256, StringComparison.OrdinalIgnoreCase))
                        rollbackErrors.Add(sheet + ": restored hash mismatch");
                }
                catch (Exception rollbackError)
                {
                    rollbackErrors.Add(sheet + ": " + rollbackError.Message);
                }
            }
            try
            {
                // Project rollback: a saved project file is restored byte-exact after the project is closed (close never saves).
                if (!HashFile(projectPath).Equals(projectHashBefore, StringComparison.OrdinalIgnoreCase))
                {
                    _ = WorkspaceActions.CloseProject(client, JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
                    File.Copy(projectBackup, projectPath, true);
                    if (!HashFile(projectPath).Equals(projectHashBefore, StringComparison.OrdinalIgnoreCase))
                        rollbackErrors.Add(projectPath + ": restored hash mismatch");
                }
            }
            catch (Exception rollbackError)
            {
                rollbackErrors.Add(projectPath + ": " + rollbackError.Message);
            }
            var verified = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);   // CLOSEAUDIT6: ROLLBACKVERIFY per sheet (SCH reload from disk)
            foreach (var priorDoc in priorDocs)   // CLOSEAUDIT3: reopen/re-show what the operator had open, after every restore
            {
                try { var reloaded = priorDoc.ReloadRestored(client); priorDoc.Settle(client); verified[priorDoc.Path] = priorDoc.RollbackVerified(client, reloaded); }
                catch (Exception settleError) { verified[priorDoc.Path] = false; rollbackErrors.Add(priorDoc.Path + ": " + settleError.Message); }
            }
            if (rollbackErrors.Count > 0)
                throw new ApiException(500, "ROLLBACK_FAILED", "Port cross reference change failed and rollback could not be verified.", new { backups = backups.Values, project_backup = projectBackup, apply_error = applyError.Message, rollback_errors = rollbackErrors });
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(verified.Values.All(value => value), backups.Values.Append(projectBackup));   // CLOSEAUDIT6D
            throw new ApiException(422, "PORT_CROSS_REF_ROLLED_BACK", "Port cross reference change failed; the original sheets and project file were restored.", new
            {
                backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup),
                rollback_verified = verified.Values.All(value => value),
                sheets_verified = verified,
                backups = backups.Values,
                project_backup = projectBackup,
                error = applyError.Message,
                apply_code = (applyError as ApiException)?.Code,
                apply_details = (applyError as ApiException)?.Details
            });
        }
    }

    // Sheet numbering, title-block parameters and local sheet template for every schematic sheet of a project.
    // inspect = read + (with a spec) the re-plan; apply = hash-bound write through ISch_Document/ISch_Parameter.
    private sealed record SheetSpec(string? Order, string[]? SheetOrder, string? DocumentNumber, Dictionary<string, string> Parameters, string? TemplatePath, string TemplateMode = "reference")
    {
        internal bool Empty => Order is null && Parameters.Count == 0 && TemplatePath is null;
    }

    private sealed record SheetState(Dictionary<string, string> Parameters, string TemplateFileName, bool ShowTemplateGraphics, List<string> TemplateObjects);

    private static SheetSpec ReadSheetSpec(JsonElement parameters)
    {
        string[]? sheetOrder = null;
        if (parameters.TryGetProperty("sheet_order", out var orderValue) && orderValue.ValueKind != JsonValueKind.Null)
            sheetOrder = orderValue.ValueKind == JsonValueKind.Array && orderValue.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String)
                ? orderValue.EnumerateArray().Select(item => item.GetString()!).ToArray()
                : throw new ApiException(400, "INVALID_PARAMETER", "sheet_order must be an array of sheet file names.");
        var shared = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (parameters.TryGetProperty("parameters", out var fields) && fields.ValueKind != JsonValueKind.Null)
        {
            if (fields.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "INVALID_PARAMETER", "parameters must be an object of name -> text.");
            foreach (var field in fields.EnumerateObject())
                shared[field.Name] = field.Value.ValueKind == JsonValueKind.String ? field.Value.GetString()! : throw new ApiException(400, "INVALID_PARAMETER", "parameters." + field.Name + " must be a string.");
        }
        var template = JsonFields.String(parameters, "template_path");
        if (!string.IsNullOrEmpty(template))
        {
            template = ServerConfig.Load().RequireAllowedPath(template);
            if (!template.EndsWith(".SchDot", StringComparison.OrdinalIgnoreCase) || !File.Exists(template))
                throw new ApiException(422, "SHEET_TEMPLATE_NOT_FOUND", "template_path must be an existing local .SchDot file.", new { template_path = template });
        }
        var templateMode = SchematicDirectivePlan.RequireTemplateMode(JsonFields.String(parameters, "template_mode"));
        if (templateMode == "redraw" && template is null)
            throw new ApiException(400, "TEMPLATE_PATH_REQUIRED", "template_mode=redraw needs template_path (a local .SchDot, or \"\" to remove the template).");
        var order = JsonFields.String(parameters, "order");
        if (order is null && sheetOrder is not null)
            throw new ApiException(400, "SHEET_ORDER_CONFLICT", "sheet_order needs order=explicit.");
        return new SheetSpec(order, sheetOrder, JsonFields.String(parameters, "document_number"), shared, template, templateMode);
    }

    private static SheetState ReadSheetState(string sheet)
    {
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, sheet) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", sheet);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var templates = new List<string>();
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", sheet);
        try
        {
            iterator.SetState_FilterAll();
            iterator.SetState_IterationDepth((int)AltiumEnum.Value<SCH.TIterationDepth>("eIterateFirstLevel"));
            for (var child = SCH.ISch_IteratorHelper.FirstSchObject(iterator); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                // Object id only: a COM-backed "is ISch_Template" test matches every primitive.
                if (AltiumCast.Sch<SCH.ISch_Parameter>(child, "eParameter") is { } parameter && !string.IsNullOrEmpty(parameter.GetState_Name()))
                    values.TryAdd(parameter.GetState_Name(), parameter.GetState_Text() ?? "");
                else if (AltiumCast.Sch<SCH.ISch_Template>(child, "eTemplate") is { } drawn)
                    templates.Add(drawn.GetState_FileName() ?? "");
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
        return new SheetState(values, schematic.GetState_TemplateFileName() ?? "", schematic.GetState_ShowTemplateGraphics(), templates);
    }

    private static List<(string Sheet, SortedDictionary<string, string> Desired, Dictionary<string, string> Parameters, string Template)> PlanSheets(string[] sheets, SheetSpec spec, IReadOnlyDictionary<string, SheetState> states)
    {
        var ordered = spec.Order is null ? sheets : SchematicDirectivePlan.OrderSheets(spec.Order, sheets, spec.SheetOrder);
        var rows = new List<(string, SortedDictionary<string, string>, Dictionary<string, string>, string)>();
        for (var index = 0; index < ordered.Count; index++)
        {
            var sheet = ordered[index];
            var desired = SchematicDirectivePlan.DesiredSheetParameters(spec.Parameters, spec.Order is null ? null : index + 1, ordered.Count, spec.DocumentNumber);
            var parameterStates = desired.ToDictionary(pair => pair.Key, pair => SchematicDirectivePlan.SheetParameterState(states[sheet].Parameters, pair.Key, pair.Value), StringComparer.OrdinalIgnoreCase);
            rows.Add((sheet, desired, parameterStates, spec.TemplateMode == "redraw"
                ? SchematicDirectivePlan.TemplateRedrawState(states[sheet].TemplateFileName, states[sheet].TemplateObjects, spec.TemplatePath)
                : SchematicDirectivePlan.TemplateState(states[sheet].TemplateFileName, spec.TemplatePath)));
        }
        return rows;
    }

    private static object SheetRow(string sheet, string sha256, SheetState state) => new
    {
        sheet = Path.GetFileName(sheet),
        sha256,
        parameters = new SortedDictionary<string, string>(state.Parameters, StringComparer.OrdinalIgnoreCase),
        template_file_name = state.TemplateFileName,
        show_template_graphics = state.ShowTemplateGraphics,
        template_objects = state.TemplateObjects
    };

    private static object PlanRows(IEnumerable<(string Sheet, SortedDictionary<string, string> Desired, Dictionary<string, string> Parameters, string Template)> plan) =>
        plan.Select(row => new
        {
            sheet = Path.GetFileName(row.Sheet),
            parameters = row.Desired.ToDictionary(pair => pair.Key, pair => new { value = pair.Value, state = row.Parameters[pair.Key] }),
            template = row.Template
        }).ToArray();

    private static bool PlanConverged(IEnumerable<(string Sheet, SortedDictionary<string, string> Desired, Dictionary<string, string> Parameters, string Template)> plan) =>
        SchematicDirectivePlan.Converged(plan.SelectMany(row => row.Parameters.Values.Append(row.Template)));

    internal static object SheetsInspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.sheets.inspect params", "project_path", "order", "sheet_order", "document_number", "parameters", "template_path", "template_mode");
        var spec = ReadSheetSpec(parameters);
        var sheets = ProjectSheets(parameters);
        var hashes = sheets.Select(sheet => (Path: sheet, Sha256: HashFile(sheet))).ToArray();
        var modified = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var sheet in sheets)
        {
            var open = IClientHelper.GetDocumentByPath(client, sheet);
            modified[sheet] = open?.GetModified() == true;
            _ = open ?? IClientHelper.OpenDocument(client, "SCH", sheet) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", sheet);
        }
        var states = sheets.ToDictionary(sheet => sheet, ReadSheetState, StringComparer.OrdinalIgnoreCase);
        foreach (var sheet in sheets)
            if (!modified[sheet] && IClientHelper.GetDocumentByPath(client, sheet) is { } document && document.GetModified())
                document.SetModified(false);
        var after = sheets.Select(sheet => (Path: sheet, Sha256: HashFile(sheet))).ToArray();
        if (SchematicDirectivePlan.SheetSetDigest(after) != SchematicDirectivePlan.SheetSetDigest(hashes))
            throw new ApiException(500, "SCHDOC_MUTATED_FILE", "A read-only sheet inspection changed a file.");
        var plan = spec.Empty ? null : PlanSheets(sheets, spec, states);
        return new
        {
            status = "inspected",
            sheets_sha256 = SchematicDirectivePlan.SheetSetDigest(hashes),
            sheets = sheets.Select(sheet => SheetRow(sheet, hashes.Single(hash => hash.Path == sheet).Sha256, states[sheet])),
            unsaved = sheets.Where(sheet => modified[sheet]).Select(Path.GetFileName),
            plan = plan is null ? null : PlanRows(plan),
            converged = plan is null ? (bool?)null : PlanConverged(plan)
        };
    }

    internal static object SheetsApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.sheets.apply params", "project_path", "expected_sheets_sha256", "order", "sheet_order", "document_number", "parameters", "template_path", "template_mode", "fault_after");
        var spec = ReadSheetSpec(parameters);
        var fault = AnnotateTransaction.FaultAfter(parameters, "template", "save");
        if (spec.Empty)
            throw new ApiException(400, "EMPTY_SHEET_SPEC", "Pass order, parameters and/or template_path.");
        var expected = Required(parameters, "expected_sheets_sha256");
        var sheets = ProjectSheets(parameters);
        var hashes = sheets.Select(sheet => (Path: sheet, Sha256: HashFile(sheet))).ToArray();
        var actual = SchematicDirectivePlan.SheetSetDigest(hashes);
        if (!FileSha256.Matches(expected, actual))
            throw new ApiException(409, "NATIVE_STATE_STALE", "Project schematics changed after inspection.", new { expected, actual });
        var priorDocs = sheets.Select(sheet => PcbRuleActions.PriorDocumentState.Capture(client, sheet, "SCH")).ToArray();   // CLOSEAUDIT3: one per path, captured before the job opens anything
        var modified = sheets.Where(sheet => IClientHelper.GetDocumentByPath(client, sheet)?.GetModified() == true).ToArray();
        if (modified.Length > 0)
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to change sheets with unsaved edits.", new { paths = modified });
        foreach (var sheet in sheets)
            _ = IClientHelper.GetDocumentByPath(client, sheet) ?? IClientHelper.OpenDocument(client, "SCH", sheet) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", sheet);
        var plan = PlanSheets(sheets, spec, sheets.ToDictionary(sheet => sheet, ReadSheetState, StringComparer.OrdinalIgnoreCase));
        var pending = plan.Where(row => !SchematicDirectivePlan.Converged(row.Parameters.Values.Append(row.Template))).ToArray();
        if (pending.Length == 0)
            return new { status = "noop", input_sheets_sha256 = actual, plan = PlanRows(plan), converged = true };
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
        var backups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var processes = new List<object>();
        foreach (var row in pending)
        {
            var backupRoot = Path.Combine(Path.GetDirectoryName(row.Sheet)!, EtchSidecars.Backups);
            Directory.CreateDirectory(backupRoot);
            backups[row.Sheet] = Path.Combine(backupRoot, Path.GetFileName(row.Sheet) + "." + stamp + ".sheets.bak");
            { File.Copy(row.Sheet, backups[row.Sheet], false); Etch.ProviderData.RestartRollbackCore.Track(row.Sheet, backups[row.Sheet]); }
        }
        try
        {
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
            foreach (var row in pending)
            {
                var document = IClientHelper.GetDocumentByPath(client, row.Sheet) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", row.Sheet);
                if (spec.TemplateMode == "redraw" && row.Template == "remove")
                {
                    // Object API: Sch:RemoveTemplate raises its document-scope dialog even with Silent=True (live 1.8.7), so the
                    // drawn template objects (ISch_Template with their graphics) are removed directly and the field cleared.
                    var native = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, row.Sheet) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", row.Sheet);
                    var drawnTemplates = new List<SCH.ISch_Template>();
                    var templateIterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(native) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", row.Sheet);
                    try
                    {
                        templateIterator.SetState_FilterAll();
                        templateIterator.SetState_IterationDepth((int)AltiumEnum.Value<SCH.TIterationDepth>("eIterateFirstLevel"));
                        for (var child = SCH.ISch_IteratorHelper.FirstSchObject(templateIterator); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(templateIterator))
                            if (AltiumCast.Sch<SCH.ISch_Template>(child, "eTemplate") is { } drawnTemplate)
                                drawnTemplates.Add(drawnTemplate);
                    }
                    finally { var owned = templateIterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(native, ref owned); }
                    var removedFiles = drawnTemplates.Select(drawnTemplate => drawnTemplate.GetState_FileName() ?? "").ToArray();
                    foreach (var drawnTemplate in drawnTemplates)
                        native.RemoveSchObject(drawnTemplate);
                    native.SetState_TemplateFileName("");
                    native.SetState_ShowTemplateGraphics(false);
                    native.GraphicallyInvalidate();
                    processes.Add(new { sheet = Path.GetFileName(row.Sheet), process = "ISch_Document.RemoveSchObject(ISch_Template)", removed_template_objects = removedFiles });
                }
                else if (spec.TemplateMode == "redraw" && row.Template != "noop")
                {
                    // Altium's own template command redraws the sheet from the .SchDot (Silent = no scope/parameter dialog,
                    // this document only; it keeps existing parameters and adds the template's new ones). Parameters are
                    // written after it, so requested values win over template defaults.
                    var namesBefore = ReadSheetState(row.Sheet).Parameters.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    _ = WorkspaceActions.OpenShownDocument(client, "SCH", row.Sheet);
                    const string process = "Sch:ChangeCurrentTemplate";
                    var processParameters = "FileName=" + spec.TemplatePath + "|TemplateSource=Local|Silent=True";
                    NativeProcessPolicy.Dispatch(client, process, ref processParameters, IClientHelper.GetCurrentView(client));
                    System.Windows.Forms.Application.DoEvents();
                    var drawn = ReadSheetState(row.Sheet);
                    processes.Add(new
                    {
                        sheet = Path.GetFileName(row.Sheet),
                        process,
                        process_parameters = processParameters,
                        template_objects = drawn.TemplateObjects,
                        parameters_added_by_template = drawn.Parameters.Keys.Where(name => !namesBefore.Contains(name)).Order(StringComparer.OrdinalIgnoreCase).ToArray()
                    });
                }
                AnnotateTransaction.Fault(fault, "template");
                var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, row.Sheet) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", row.Sheet);
                var existing = new Dictionary<string, SCH.ISch_Parameter>(StringComparer.OrdinalIgnoreCase);
                var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", row.Sheet);
                try
                {
                    iterator.SetState_FilterAll();
                    iterator.SetState_IterationDepth((int)AltiumEnum.Value<SCH.TIterationDepth>("eIterateFirstLevel"));
                    for (var child = SCH.ISch_IteratorHelper.FirstSchObject(iterator); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                        if (AltiumCast.Sch<SCH.ISch_Parameter>(child, "eParameter") is { } parameter && !string.IsNullOrEmpty(parameter.GetState_Name()))
                            existing.TryAdd(parameter.GetState_Name(), parameter);
                }
                finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
                foreach (var (name, value) in row.Desired)
                {
                    // Current state, not the plan row: a template redraw above may have added or changed parameters.
                    if (existing.TryGetValue(name, out var current))
                    {
                        if (!string.Equals(current.GetState_Text() ?? "", value, StringComparison.Ordinal))
                            current.SetState_Text(value);
                    }
                    else
                    {
                        var parameter = SCH.ISch_ServerInterfaceHelper.SchObjectFactory(server, AltiumEnum.Value<SCH.TObjectId>("eParameter"), AltiumEnum.Value<SCH.TObjectCreationMode>("eCreate_Default")) as SCH.ISch_Parameter
                            ?? throw new ApiException(422, "PARAMETER_CREATE_FAILED", name);
                        parameter.SetState_Name(name);
                        parameter.SetState_Text(value);
                        schematic.AddSchObject(parameter);
                    }
                }
                if (spec.TemplateMode == "reference" && row.Template != "noop")
                {
                    schematic.SetState_TemplateFileName(spec.TemplatePath ?? "");
                    schematic.SetState_ShowTemplateGraphics(row.Template == "update");
                }
                document.SetModified(true);
                SchDocSave.Commit(document, row.Sheet);
                AnnotateTransaction.Fault(fault, "save");
            }
            foreach (var row in pending)
                Close(client, row.Sheet);
            foreach (var row in pending)
                _ = IClientHelper.OpenDocument(client, "SCH", row.Sheet) ?? throw new ApiException(500, "SCHDOC_REOPEN_FAILED", row.Sheet);
            var states = sheets.ToDictionary(sheet => sheet, ReadSheetState, StringComparer.OrdinalIgnoreCase);
            var replan = PlanSheets(sheets, spec, states);
            if (!PlanConverged(replan))
                throw new ApiException(422, "SHEETS_READBACK_MISMATCH", "Sheet parameters/template do not read back as requested.", new { plan = PlanRows(replan) });
            var after = sheets.Select(sheet => (Path: sheet, Sha256: HashFile(sheet))).ToArray();
            return new
            {
                status = "applied",
                input_sheets_sha256 = actual,
                output_sheets_sha256 = SchematicDirectivePlan.SheetSetDigest(after),
                saved = pending.Select(row => Path.GetFileName(row.Sheet)),
                backups = backups.Values,
                plan = PlanRows(plan),
                sheets = sheets.Select(sheet => SheetRow(sheet, after.Single(hash => hash.Path == sheet).Sha256, states[sheet])),
                template_mode = spec.TemplateMode,
                processes,
                authority = spec.TemplateMode == "redraw"
                    ? "Sch:ChangeCurrentTemplate (Silent, this document) / ISch_Template removal + ISch_Parameter writes, safe-save/close/reopen and native re-plan (field + drawn ISch_Template)"
                    : "ISch_Parameter / ISch_Document.SetState_TemplateFileName writes plus safe-save/close/reopen and native re-plan"
            };
        }
        catch (Exception applyError)
        {
            var rollbackErrors = new List<string>();
            foreach (var (sheet, backup) in backups)
            {
                try
                {
                    if (IClientHelper.GetDocumentByPath(client, sheet) is { } open)
                    {
                        open.SetModified(false);
                        ForegroundLease.CloseDocument(client, open);
                    }
                    File.Copy(backup, sheet, true);
                    if (!HashFile(sheet).Equals(hashes.Single(hash => hash.Path == sheet).Sha256, StringComparison.OrdinalIgnoreCase))
                        rollbackErrors.Add(sheet + ": restored hash mismatch");
                }
                catch (Exception rollbackError) { rollbackErrors.Add(sheet + ": " + rollbackError.Message); }
            }
            var verified = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var priorDoc in priorDocs)   // CLOSEAUDIT3: reopen/re-show what the operator had open, after every restore
            {
                try
                {
                    var reloaded = priorDoc.ReloadRestored(client);   // CLOSEAUDIT4 (CLOSELIVE8 34967fb12): every restored sheet, pre- and post-save
                    priorDoc.Settle(client);
                    verified[priorDoc.Path] = priorDoc.RollbackVerified(client, reloaded);
                }
                catch (Exception settleError) { verified[priorDoc.Path] = false; rollbackErrors.Add(priorDoc.Path + ": " + settleError.Message); }
            }
            if (rollbackErrors.Count > 0)
                throw new ApiException(500, "ROLLBACK_FAILED", "Sheet change failed and rollback could not be verified.", new { backups = backups.Values, apply_error = applyError.Message, rollback_errors = rollbackErrors });
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(verified.Values.All(value => value), backups.Values); /* CLOSEAUDIT7 */
            throw new ApiException(422, "SHEETS_ROLLED_BACK", "Sheet change failed; the original sheets were restored.", new
            {
                backup_cleanup = backupCleanup,
                backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup),
                backups = backups.Values,
                error = applyError.Message,
                apply_code = (applyError as ApiException)?.Code,
                apply_details = (applyError as ApiException)?.Details,
                rollback_verified = verified.Values.All(value => value),
                sheets_verified = verified
            });
        }
    }

    private static string[] ProjectSheets(JsonElement parameters)
    {
        var project = WorkspaceActions.ResolveProject(parameters);
        var sheets = Enumerable.Range(0, project.DM_LogicalDocumentCount())
            .Select(index => EDP.IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath())
            .Where(path => !string.IsNullOrWhiteSpace(path) && path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
            .Select(path => ServerConfig.Load().RequireAllowedPath(path!))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (sheets.Length == 0)
            throw new ApiException(422, "PROJECT_HAS_NO_SCHEMATICS", "The project has no schematic sheets.");
        AutomationModule.LeaseDocumentPaths(sheets);
        return sheets;
    }

    private static List<(string Sheet, string Name, string CrossRef)> ReadPorts(IEnumerable<string> sheets)
    {
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var ports = new List<(string Sheet, string Name, string CrossRef)>();
        foreach (var sheet in sheets)
        {
            var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, sheet) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", sheet);
            var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", sheet);
            try
            {
                for (var child = SCH.ISch_IteratorHelper.FirstSchObject(iterator); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                    if (AltiumCast.Sch<SCH.ISch_Port>(child, "ePort") is { } port)
                        ports.Add((sheet, port.GetState_Name() ?? "", port.GetState_CrossRef() ?? ""));
            }
            finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
        }
        return ports;
    }
}
