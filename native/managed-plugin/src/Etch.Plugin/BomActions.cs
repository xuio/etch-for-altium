using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;
using DXP;
using EDP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Canonical native BOM inspection, review, source-field mutation and export.</summary>
internal static class BomActions
{
    private static readonly string[] ManufacturerAliases = ["Manufacturer", "Manufacturer Name", "Mfr"];
    private static readonly string[] MpnAliases = ["Manufacturer Part Number", "MPN", "Part Number"];
    private static readonly string[] SupplierAliases = ["Supplier", "Supplier Name"];
    private static readonly string[] SupplierPartAliases = ["Supplier Part Number", "Supplier Part", "LCSC Part #", "JLCPCB Part #"];

    internal static object Inspect(JsonElement parameters)
    {
        JsonFields.Only(parameters, "bom.inspect params", "project_path", "variant_name", "grouped", "include_parameters", "artifact_path");
        var project = WorkspaceActions.ResolveProject(parameters);
        project.DM_ClearViolations();
        if (!WorkspaceActions.CompileLeased(project))
            throw new ApiException(422, "PROJECT_COMPILE_FAILED", "Project compilation failed before BOM inspection.", new
            {
                violation_count = project.DM_ViolationCount()
            });
        var flattened = IProjectHelper.DM_DocumentFlattened(project) ?? throw new ApiException(422, "FLATTENED_DOCUMENT_UNAVAILABLE", "Compile did not expose a flattened schematic document.");
        var variantName = JsonFields.String(parameters, "variant_name");
        var variations = Variations(project, variantName);
        var include = JsonFields.Bool(parameters, "include_parameters", true);
        var raw = new List<Part>();
        for (var index = 0; index < flattened.DM_PartCount(); index++)
            if (flattened.Internal_DM_Parts(index) is IPart part)
            {
                var parametersMap = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (var p = 0; p < part.DM_ParameterCount(); p++)
                {
                    var value = part.DM_Parameters(p);
                    if (value is not null && !string.IsNullOrWhiteSpace(value.DM_Name()))
                        parametersMap[value.DM_Name()] = value.DM_Value() ?? value.DM_RawText() ?? "";
                }
                var designator = part.DM_FullPhysicalDesignator() ?? part.DM_PhysicalDesignator() ?? "";
                var sourcePath = part.DM_OwnerDocumentFullPath() ?? "";
                var sourceUniqueId = part.DM_SourceUniqueId() ?? "";
                var sourceDesignator = part.DM_SourceDesignator() ?? "";
                if (include && SourceParameters(sourcePath, sourceUniqueId, sourceDesignator.Length > 0 ? sourceDesignator : designator) is { } source)
                {
                    foreach (var pair in source.Parameters)
                        parametersMap[pair.Key] = pair.Value;
                    if (sourceUniqueId.Length == 0)
                        sourceUniqueId = source.UniqueId;
                    if (sourceDesignator.Length == 0)
                        sourceDesignator = source.Designator;
                }
                variations.TryGetValue(designator, out var variation);
                var description = parametersMap.GetValueOrDefault("Description") ?? part.DM_Description() ?? "";
                raw.Add(new Part(designator, part.DM_FullLogicalDesignator() ?? part.DM_LogicalDesignator() ?? "", part.DM_UniqueId() ?? "", part.DM_UniqueIdPath() ?? "", sourcePath, sourceUniqueId, sourceDesignator, part.DM_LibraryReference() ?? "", part.DM_SourceLibraryName() ?? "", part.DM_Footprint() ?? "", description, variation?.Fitted ?? true, variation?.Alternate ?? "", include ? parametersMap : new(StringComparer.OrdinalIgnoreCase)));
            }
        var parts = raw.GroupBy(p => p.Designator, StringComparer.OrdinalIgnoreCase).Select(MergeMultipart).OrderBy(p => p.Designator, StringComparer.OrdinalIgnoreCase).ToArray();
        var groups = parts.GroupBy(GroupKey, StringComparer.Ordinal).Select(group => new { group_id = CanonicalJson.Hash(new { key = group.Key }), quantity = group.Count(), designators = group.Select(p => p.Designator).OrderBy(v => v, StringComparer.OrdinalIgnoreCase).ToArray(), fitted_quantity = group.Count(p => p.Fitted), item = group.First() }).OrderBy(g => g.designators[0], StringComparer.OrdinalIgnoreCase).ToArray();
        var nativeHashes = ProjectHashes(project);
        var body = new
        {
            schema = "org.etch.bom",
            version = "2.0.0",
            project_path = project.DM_ProjectFullPath(),
            variant_name = variantName,
            generated_utc = DateTimeOffset.UtcNow,
            compiled = true,
            violation_count = project.DM_ViolationCount(),
            native_source_hashes = nativeHashes,
            component_count = parts.Length,
            fitted_count = parts.Count(p => p.Fitted),
            parts,
            groups,
            parameter_aliases = new
            {
                manufacturer = ManufacturerAliases,
                manufacturer_part_number = MpnAliases,
                supplier = SupplierAliases,
                supplier_part_number = SupplierPartAliases
            },
            authority = "AD26 compiled EDP parts, parameters and native project variants"
        };
        var result = new
        {
            body.schema,
            body.version,
            content_sha256 = CanonicalJson.Hash(new
            {
                body.project_path,
                body.variant_name,
                body.native_source_hashes,
                body.parts,
                body.groups
            }),
            body.project_path,
            body.variant_name,
            body.generated_utc,
            body.compiled,
            body.violation_count,
            body.native_source_hashes,
            body.component_count,
            body.fitted_count,
            parts = JsonFields.Bool(parameters, "grouped", false) ? Array.Empty<object>() : body.parts.Cast<object>().ToArray(),
            groups = body.groups.Cast<object>().ToArray(),
            body.parameter_aliases,
            body.authority
        };
        return InspectionArtifacts.Complete(parameters, result);
    }

    internal static object Diff(JsonElement parameters)
    {
        JsonFields.Only(parameters, "bom.diff params", "before_path", "after_path", "artifact_path");
        var (before, beforeFileSha256) = Read(parameters, "before_path");
        var (after, afterFileSha256) = Read(parameters, "after_path");
        var a = Parts(before);
        var b = Parts(after);
        var changes = new List<object>();
        foreach (var key in a.Keys.Union(b.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(v => v, StringComparer.OrdinalIgnoreCase))
        {
            if (!a.TryGetValue(key, out var left))
                changes.Add(new
                {
                    kind = "added",
                    designator = key,
                    after = b[key]
                });
            else if (!b.TryGetValue(key, out var right))
                changes.Add(new
                {
                    kind = "removed",
                    designator = key,
                    before = left
                });
            else if (CanonicalJson.Hash(left) != CanonicalJson.Hash(right))
                changes.Add(new
                {
                    kind = "changed",
                    designator = key,
                    before = left,
                    after = right
                });
        }
        return InspectionArtifacts.Complete(parameters, new
        {
            schema = "org.etch.bom-diff",
            version = "2.1.0",
            // File-bytes hashes (equal to bom.export's sha256 of the same file); canonical-content hashes separately.
            before_sha256 = beforeFileSha256,
            after_sha256 = afterFileSha256,
            before_content_sha256 = CanonicalJson.Hash(before),
            after_content_sha256 = CanonicalJson.Hash(after),
            changed = changes.Count > 0,
            change_count = changes.Count,
            changes,
            authority = "stable-designator canonical BOM semantic diff"
        });
    }

    internal static object Plan(IClient client, JsonElement parameters) => BuildPlan(client, parameters, "bom.plan params").Response;

    // bom.plan: explicit per-component `updates` and/or `bulk` rules (Parameter Manager equivalent: match by library
    // reference / designator / sheet globs; set, remove, rename). Every edit is diffed against the saved source
    // component; only changed rows are listed (compact), the full plan body is one flag away (`full`).
    private static Planned BuildPlan(IClient client, JsonElement parameters, string context)
    {
        JsonFields.Only(parameters, context, "project_path", "expected_project_sha256", "updates", "bulk", "full", "variant_name", "variant_updates");
        var project = WorkspaceActions.ResolveProject(parameters);
        var path = project.DM_ProjectFullPath();
        RequireHash(path, Required(parameters, "expected_project_sha256"));
        var explicitEdits = Updates(parameters);
        var rules = parameters.TryGetProperty("bulk", out var bulk) ? Core(() => ParameterBulkCore.ParseRules(bulk)) : [];
        var variantCount = parameters.TryGetProperty("variant_updates", out var vu) && vu.ValueKind == JsonValueKind.Array ? vu.GetArrayLength() : 0;
        if (explicitEdits.Length == 0 && rules.Length == 0 && variantCount == 0)
            throw new ApiException(400, "BOM_UPDATES_REQUIRED", "updates, bulk or variant_updates is required");
        var sheets = rules.Length > 0 ? ProjectSheets(project) : [];
        var paths = explicitEdits.Select(u => u.SourcePath).Concat(sheets).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
        var documents = paths.Select(p => new { path = p, sha256 = Hash(p), modified = IClientHelper.GetDocumentByPath(client, p)?.GetModified() ?? false }).ToArray();
        if (documents.Any(d => d.modified))
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "BOM source documents must be saved before planning.", documents);
        // Unchanged-detect: diff every edit against the saved source component (loaded read-only for the plan), so a
        // second plan of an applied desired state has zero changes and apply writes nothing.
        // Bulk sheets come from the project, not from a *_path parameter: lease them before the first open, or the
        // lifecycle reports them as UNEXPECTED_DOCUMENT_OPENED.
        AutomationModule.LeaseDocumentPaths(paths);
        foreach (var p in paths)
            _ = IClientHelper.GetDocumentByPath(client, p) ?? IClientHelper.OpenDocument(client, "SCH", p) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", p);
        var components = sheets.SelectMany(ReadComponents).ToArray();
        var bulkEdits = Core(() => ParameterBulkCore.Expand(rules, components));
        var resolved = new List<ParameterBulkCore.Edit>();
        var rows = new List<ParameterBulkCore.Row>();
        var requested = new List<ParameterBulkCore.Edit>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var edit in explicitEdits.Concat(bulkEdits))
        {
            var current = SourceParameters(edit.SourcePath, edit.UniqueId, edit.Designator) ?? throw new ApiException(404, "BOM_SOURCE_COMPONENT_NOT_FOUND", edit.Designator, new { edit.SourcePath, source_unique_id = edit.UniqueId });
            if (!seen.Add(edit.SourcePath + "|" + current.UniqueId))
                throw new ApiException(400, "BOM_UPDATE_OVERLAP", $"{edit.Designator} is edited by more than one update or by an update and a bulk rule", new { edit.SourcePath, unique_id = current.UniqueId });
            var (effective, changed) = Core(() => ParameterBulkCore.Diff(edit with { UniqueId = current.UniqueId }, current.Parameters));
            resolved.Add(effective);
            requested.Add(edit with { UniqueId = current.UniqueId });
            rows.AddRange(changed);
        }
        var changeCount = rows.Count + variantCount;
        var changedDocuments = resolved.Where(ParameterBulkCore.HasChanges).Select(e => e.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase).Select(p => Path.GetFileName(p)).ToArray();
        var table = rows.Select(r => new { sheet = r.Sheet, designator = r.Designator, op = r.Op, parameter = r.Parameter, old = r.Old, @new = r.New }).ToArray();
        var plan = new
        {
            schema = "org.etch.bom-plan",
            version = "2.2.0",
            project_path = path,
            project_sha256 = Hash(path),
            documents,
            bulk = parameters.TryGetProperty("bulk", out var b) ? b.Clone() : JsonDocument.Parse("[]").RootElement.Clone(),
            matched_components = bulkEdits.Length,
            edits = resolved.Where(ParameterBulkCore.HasChanges).Select(e => new { source_path = e.SourcePath, source_unique_id = e.UniqueId, designator = e.Designator, rename = e.Rename, set = e.Set, remove = e.Remove }).ToArray(),
            rows = table,
            change_count = changeCount,
            variant_name = JsonFields.String(parameters, "variant_name"),
            variant_updates = parameters.TryGetProperty("variant_updates", out var variants) ? variants.Clone() : JsonDocument.Parse("[]").RootElement.Clone(),
            derived_fields_immutable = new[] { "quantity", "designators", "group_id" },
            preserves_unowned_objects = true
        };
        var hash = CanonicalJson.Hash(plan);
        var full = JsonFields.Bool(parameters, "full", false);
        var response = full
            ? (object)new { plan, plan_hash = hash, change_count = changeCount, rows = table, applicable = true, authority = "hash-bound native SchDoc component-parameter and project-variant plan" }
            : new { plan_hash = hash, change_count = changeCount, matched_components = bulkEdits.Length, documents_changed = changedDocuments, rows = table, applicable = true, note = "compact: changed rows only; full=true adds the plan body" };
        return new Planned(response, [.. resolved], [.. requested], table, hash, changeCount);
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "bom.apply params", "project_path", "expected_project_sha256", "updates", "bulk", "full", "variant_name", "variant_updates", "expected_plan_hash");
        var planned = BuildPlan(client, Remove(parameters, "expected_plan_hash"), "bom.apply params");
        var actual = planned.Hash;
        if (!Fixed(actual, Required(parameters, "expected_plan_hash")))
            throw new ApiException(409, "BOM_PLAN_STALE", "BOM plan changed after review.", new
            {
                expected = Required(parameters, "expected_plan_hash"),
                actual
            });
        if (planned.ChangeCount == 0)
            return new { status = "unchanged", plan_hash = actual, change_count = 0, authority = "bom.plan unchanged-detect: every update already matches the saved source components; nothing was written" };
        var full = JsonFields.Bool(parameters, "full", false);
        var project = WorkspaceActions.ResolveProject(parameters);
        var projectPath = project.DM_ProjectFullPath();
        // The variant-update route is the legacy seed-only variant writer: refuse it before any sheet is written, so a
        // project outside a canaries folder never gets a half-applied BOM (managed variants use design.variant.plan/apply).
        if (parameters.TryGetProperty("variant_updates", out var variantUpdates) && variantUpdates.ValueKind == JsonValueKind.Array && variantUpdates.GetArrayLength() > 0
            && !EtchPaths.HasRootSegment(Path.GetFullPath(projectPath), "canaries"))
            throw new ApiException(403, "BOM_VARIANT_UPDATES_CANARY_ONLY", "bom.apply writes variant_updates only for seed projects under <work root>\\canaries; use design.variant.plan and design.variant.apply for any other project.", projectPath);
        // Only edits that change something are written; documents without changes are not saved.
        var updates = planned.Edits.Where(ParameterBulkCore.HasChanges).ToArray();
        var paths = updates.Select(u => u.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase).Append(projectPath).ToArray();
        var priorDocs = paths.Where(p => !p.Equals(projectPath, StringComparison.OrdinalIgnoreCase)).Select(p => PcbRuleActions.PriorDocumentState.Capture(client, p, "SCH")).ToArray();   // CLOSEAUDIT3: one per sheet, before the job opens any
        var backups = paths.ToDictionary(p => p, p => Backup(p), StringComparer.OrdinalIgnoreCase);
        var before = paths.ToDictionary(p => p, Hash, StringComparer.OrdinalIgnoreCase);
        var phase = "begin";
        string? activePath = null;
        string? activeDesignator = null;
        try
        {
            foreach (var group in updates.GroupBy(u => u.SourcePath, StringComparer.OrdinalIgnoreCase))
            {
                activePath = group.Key;
                phase = "open-document";
                var document = IClientHelper.GetDocumentByPath(client, group.Key) ?? IClientHelper.OpenDocument(client, "SCH", group.Key) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", group.Key);
                phase = "resolve-sch-server";
                var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "");
                phase = "resolve-native-document";
                var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, group.Key) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", group.Key);
                foreach (var update in group)
                {
                    activeDesignator = update.Designator;
                    phase = "find-component";
                    var component = FindComponent(schematic, update);
                    phase = "apply-parameters";
                    ApplyEdit(server, component, update);
                }
                phase = "mark-modified";
                document.SetModified(true);
                phase = "safe-save";
                PcbPreSave.Clear(document);
                { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
                phase = "close";
                Close(client, group.Key);
                phase = "reopen";
                if (IClientHelper.OpenDocument(client, "SCH", group.Key) is null)
                    throw new ApiException(422, "SCHDOC_REOPEN_FAILED", group.Key);
            }
            phase = "variant-updates";
            ApplyVariantUpdates(parameters, project);
            phase = "post-compile";
            project.DM_ClearViolations();
            if (!WorkspaceActions.CompileLeased(project, client))
                throw new ApiException(422, "POST_BOM_COMPILE_FAILED", "Project failed to compile after BOM source updates.", new
                {
                    violation_count = project.DM_ViolationCount()
                });
            // Readback after save/close/reopen: every requested edit re-diffed against the reopened sheets must be a no-op.
            phase = "readback";
            var residual = planned.Requested.SelectMany(e => ParameterBulkCore.Diff(e, (SourceParameters(e.SourcePath, e.UniqueId, e.Designator) ?? throw new ApiException(404, "BOM_SOURCE_COMPONENT_NOT_FOUND", e.Designator)).Parameters).Rows).ToArray();
            if (residual.Length > 0)
                throw new ApiException(422, "BOM_READBACK_MISMATCH", "Reopened sheets differ from the applied plan.", residual);
            var output = paths.ToDictionary(p => p, Hash, StringComparer.OrdinalIgnoreCase);
            var rows = planned.Rows;
            if (!full)
                return new { status = "applied", plan_hash = actual, change_count = planned.ChangeCount, documents_saved = updates.Select(u => Path.GetFileName(u.SourcePath)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), rows, replan_change_count = 0, authority = "typed SchDoc parameter rename/edit/add/remove, safe-save/reopen/compile, re-diff readback with all-file rollback" };
            return new
            {
                status = "applied",
                plan_hash = actual,
                change_count = planned.ChangeCount,
                rows,
                replan_change_count = 0,
                backups,
                input_sha256 = before,
                output_sha256 = output,
                readback = Inspect(InspectParams(projectPath, JsonFields.String(parameters, "variant_name"), true)),
                authority = "typed SchDoc parameter rename/edit/add/remove, project variant mutation, safe-save/reopen/compile/readback with all-file rollback"
            };
        }
        catch (Exception error)
        {
            var rollbackErrors = new List<string>();
            foreach (var path in paths)
            {
                try { Close(client, path); File.Copy(backups[path], path, true); }
                catch (Exception restoreError) { rollbackErrors.Add(path + ": " + restoreError.Message); }
            }
            var warnings = new List<string>();   // CLOSEAUDIT3B: a failed reopen of an operator-open sheet is reported, never swallowed
            var verified = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);   // CLOSEAUDIT6: ROLLBACKVERIFY per document
            foreach (var priorDoc in priorDocs)
            {
                try { var reloaded = priorDoc.ReloadRestored(client); priorDoc.Settle(client); verified[priorDoc.Path] = priorDoc.RollbackVerified(client, reloaded); }
                catch (Exception settleError) { verified[priorDoc.Path] = false; warnings.Add("reopen failed: " + priorDoc.Path + ": " + settleError.Message); }
            }
            if (rollbackErrors.Count > 0)
                throw new ApiException(500, "ROLLBACK_FAILED", "BOM apply failed and rollback could not be verified.", new { phase, error = error.Message, code = (error as ApiException)?.Code, backups, rollback_errors = rollbackErrors, warnings });
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(verified.Values.All(value => value), backups.Values);   // CLOSEAUDIT6D
            throw new ApiException(422, "BOM_APPLY_ROLLED_BACK", "BOM apply failed; native source files were restored.", new { rollback_verified = verified.Values.All(value => value), documents_verified = verified, phase, active_path = activePath, active_designator = activeDesignator, error = error.Message, exception = error.GetType().FullName, stack = error.StackTrace, code = (error as ApiException)?.Code, backups, warnings, backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup) });
        }
    }

    internal static object Export(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "bom.export params", "project_path", "variant_name", "format", "output_path", "grouped", "jlc", "include_parameters", "outjob_path", "output_directory", "output_kind", "output_medium");
        var format = (JsonFields.String(parameters, "format") ?? (JsonFields.String(parameters, "output_path") is string outputName ? Path.GetExtension(outputName).TrimStart('.') : "")).ToLowerInvariant();
        if (format is "xlsx" or "xls" or "pdf" or "native")
            return new
            {
                status = "exported",
                format,
                native_result = OutJobActions.Run(client, OutJobParams(parameters, format)),
                variant_name = JsonFields.String(parameters, "variant_name"),
                authority = "AD26 native variant-aware OutJob BOM generator and output container"
            };
        // After the native branch: that path takes project_path/outjob_path/output_directory, never output_path.
        JsonFields.Require(parameters, "output_path", "project_path");
        var output = ServerConfig.Load().RequireAllowedPath(Required(parameters, "output_path"));
        OutputFolderCore.RefuseDesignFile(output, "output_path");             // a BOM export never replaces a design file
        var inspected = Inspect(InspectParams(Required(parameters, "project_path"), JsonFields.String(parameters, "variant_name"), JsonFields.Bool(parameters, "include_parameters", true)));
        var root = JsonSerializer.SerializeToElement(inspected, JsonOptions.Default);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        if (format == "json")
            File.WriteAllText(output, JsonSerializer.Serialize(root, JsonOptions.Indented), new UTF8Encoding(false));
        else if (format == "csv")
            WriteCsv(output, root, JsonFields.Bool(parameters, "grouped", true), JsonFields.Bool(parameters, "jlc", false));
        else
            throw new ApiException(400, "BOM_EXPORT_FORMAT_UNSUPPORTED", format, new
            {
                supported = new[] { "json", "csv" },
                native_office_and_pdf = "Use variant-specific native OutJob BOM outputs for XLSX/PDF."
            });
        return new
        {
            status = "exported",
            format,
            output_path = output,
            bytes = new FileInfo(output).Length,
            sha256 = Hash(output),
            variant_name = JsonFields.String(parameters, "variant_name"),
            authority = "canonical BOM JSON/CSV export; native XLSX/PDF remains delegated to OutJob"
        };
    }

    // Rename in place (keeps location, font and visibility), edit in place, add hidden, remove.
    private static void ApplyEdit(SCH.ISch_ServerInterface server, SCH.ISch_Component component, ParameterBulkCore.Edit edit)
    {
        var existing = ComponentParameterObjects(component, edit.Designator);
        foreach (var pair in edit.Rename)
            if (existing.TryGetValue(pair.Key, out var renamed))
                foreach (var p in renamed)
                    p.SetState_Name(pair.Value);
        if (edit.Rename.Count > 0)
            existing = ComponentParameterObjects(component, edit.Designator);
        foreach (var pair in edit.Set)
        {
            if (existing.TryGetValue(pair.Key, out var prior))
            {
                prior[0].SetState_Text(pair.Value);
                foreach (var duplicate in prior.Skip(1))
                    component.RemoveSchObject(duplicate);
                continue;
            }
            var uniqueId = CanonicalJson.Hash(new
            {
                component = component.GetState_UniqueId(),
                parameter = pair.Key
            })[..8].ToUpperInvariant();
            var p = SCH.ISch_ServerInterfaceHelper.SchObjectFactory(server, AltiumEnum.Value<SCH.TObjectId>("eParameter"), AltiumEnum.Value<SCH.TObjectCreationMode>("eCreate_Default")) as SCH.ISch_Parameter ?? throw new ApiException(422, "PARAMETER_CREATE_FAILED", pair.Key);
            p.SetState_UniqueId(uniqueId);
            p.SetState_Name(pair.Key);
            p.SetState_Text(pair.Value);
            p.SetState_ShowName(false);
            p.SetState_IsHidden(true);
            component.AddSchObject(p);
        }
        foreach (var name in edit.Remove)
            if (existing.TryGetValue(name, out var parameters))
                foreach (var p in parameters)
                    component.RemoveSchObject(p);
    }
    private static Dictionary<string, List<SCH.ISch_Parameter>> ComponentParameterObjects(SCH.ISch_Component component, string designator)
    {
        var existing = new Dictionary<string, List<SCH.ISch_Parameter>>(StringComparer.OrdinalIgnoreCase);
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(component) ?? throw new ApiException(422, "COMPONENT_ITERATOR_UNAVAILABLE", designator);
        try
        {
            for (var child = SCH.ISch_IteratorHelper.FirstSchObject(iterator); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                if (child.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eParameter"))
                {
                    var p = (SCH.ISch_Parameter)child;
                    var name = p.GetState_Name();
                    if (!existing.TryGetValue(name, out var matches))
                        existing[name] = matches = [];
                    matches.Add(p);
                }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(component, ref owned); }
        return existing;
    }
    private static string[] ProjectSheets(IProject project) => Enumerable.Range(0, project.DM_LogicalDocumentCount())
        .Select(i => IProjectHelper.DM_LogicalDocuments(project, i))
        .Where(d => d is not null && d.DM_DocumentKind().Equals("SCH", StringComparison.OrdinalIgnoreCase) && File.Exists(d.DM_FullPath()))
        .Select(d => ServerConfig.Load().RequireAllowedPath(d!.DM_FullPath()))
        .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
    private static IEnumerable<ParameterBulkCore.Component> ReadComponents(string path)
    {
        var result = new List<ParameterBulkCore.Component>();
        if (SCH.GlobalVars.SchServer is not { } server || SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) is not { } doc)
            throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(doc) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", path);
        try
        {
            for (var item = SCH.ISch_IteratorHelper.FirstSchObject(iterator); item is not null; item = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                if (item.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                {
                    var component = (SCH.ISch_Component)item;
                    var designator = SCH.ISch_ComponentHelper.GetState_SchDesignator(component)?.GetState_Text() ?? "";
                    result.Add(new(path, component.GetState_UniqueId(), designator, component.GetState_LibReference() ?? "", ParameterValues(component)));
                }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(doc, ref owned); }
        return result;
    }
    private static SortedDictionary<string, string> ParameterValues(SCH.ISch_Component component)
    {
        var values = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var children = SCH.ISch_BasicContainerHelper.SchIterator_Create(component);
        if (children is null)
            return values;
        try
        {
            for (var child = SCH.ISch_IteratorHelper.FirstSchObject(children); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(children))
                if (child.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eParameter"))
                {
                    var p = (SCH.ISch_Parameter)child;
                    values[p.GetState_Name()] = p.GetState_Text() ?? ""; // present-but-empty reads as "", absent as missing
                }
        }
        finally { var ownedChildren = children; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(component, ref ownedChildren); }
        return values;
    }
    private static T Core<T>(Func<T> run)
    {
        try { return run(); }
        catch (ParameterBulkCore.BulkError error) { throw new ApiException(error.Code == "PARAMETER_RENAME_TARGET_EXISTS" ? 409 : 400, error.Code, error.Message); }
    }
    private static SourceParameterState? SourceParameters(string path, string uniqueId, string designator)
    {
        if (path.Length == 0 || SCH.GlobalVars.SchServer is not { } server || SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) is not { } doc)
            return null;
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(doc);
        if (iterator is null)
            return null;
        try
        {
            for (var item = SCH.ISch_IteratorHelper.FirstSchObject(iterator); item is not null; item = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                if (item.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                    continue;
                var component = (SCH.ISch_Component)item;
                var nativeDesignator = SCH.ISch_ComponentHelper.GetState_SchDesignator(component)?.GetState_Text() ?? "";
                if (uniqueId.Length > 0 && !component.GetState_UniqueId().Equals(uniqueId, StringComparison.OrdinalIgnoreCase) || uniqueId.Length == 0 && !nativeDesignator.Equals(designator, StringComparison.OrdinalIgnoreCase))
                    continue;
                return new(component.GetState_UniqueId(), nativeDesignator, ParameterValues(component));
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(doc, ref owned); }
        return null;
    }
    private static SCH.ISch_Component FindComponent(SCH.ISch_Document doc, ParameterBulkCore.Edit update)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(doc) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", update.SourcePath);
        try
        {
            for (var item = SCH.ISch_IteratorHelper.FirstSchObject(iterator); item is not null; item = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                if (item.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                    continue;
                var c = (SCH.ISch_Component)item;
                var designator = SCH.ISch_ComponentHelper.GetState_SchDesignator(c)?.GetState_Text() ?? "";
                if ((update.UniqueId.Length > 0 && c.GetState_UniqueId().Equals(update.UniqueId, StringComparison.OrdinalIgnoreCase)) || (update.UniqueId.Length == 0 && designator.Equals(update.Designator, StringComparison.OrdinalIgnoreCase)))
                    return c;
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(doc, ref owned); }
        throw new ApiException(404, "BOM_SOURCE_COMPONENT_NOT_FOUND", update.Designator, new
        {
            update.SourcePath,
            source_unique_id = update.UniqueId
        });
    }
    private static ParameterBulkCore.Edit[] Updates(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("updates", out var values))
            return [];
        if (values.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "BOM_UPDATES_REQUIRED", "updates must be an array");
        var result = new List<ParameterBulkCore.Edit>();
        foreach (var value in values.EnumerateArray())
        {
            JsonFields.Only(value, "bom update", "source_path", "source_unique_id", "designator", "parameters", "remove_parameters", "rename_parameters");
            var path = ServerConfig.Load().RequireAllowedPath(Required(value, "source_path"));
            if (!File.Exists(path) || !path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
                throw new ApiException(404, "SCHDOC_NOT_FOUND", path);
            var map = StringMap(value, "parameters");
            var rename = StringMap(value, "rename_parameters");
            var remove = value.TryGetProperty("remove_parameters", out _) ? JsonFields.Strings(value, "remove_parameters") : [];
            var designator = Required(value, "designator");
            Core(() => { ParameterBulkCore.Validate(map, remove, rename, designator); return 0; });
            result.Add(new(path, JsonFields.String(value, "source_unique_id") ?? "", designator, map, remove, rename));
        }
        return [.. result];
    }
    private static SortedDictionary<string, string> StringMap(JsonElement value, string name)
    {
        var map = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!value.TryGetProperty(name, out var p))
            return map;
        if (p.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_FIELD_TYPE", name);
        foreach (var pair in p.EnumerateObject())
        {
            if (pair.Value.ValueKind != JsonValueKind.String)
                throw new ApiException(400, "INVALID_PARAMETER_VALUE", pair.Name);
            map[pair.Name] = pair.Value.GetString()!;
        }
        return map;
    }
    private static void ApplyVariantUpdates(JsonElement parameters, IProject project)
    {
        if (!parameters.TryGetProperty("variant_updates", out var values) || values.ValueKind != JsonValueKind.Array || values.GetArrayLength() == 0)
            return;
        var variant = JsonFields.String(parameters, "variant_name") ?? throw new ApiException(400, "VARIANT_NAME_REQUIRED", "");
        VariantActions.Apply(JsonSerializer.SerializeToElement(new
        {
            project_path = project.DM_ProjectFullPath(),
            expected_sha256 = Hash(project.DM_ProjectFullPath()),
            allow_replace = true,
            variants = new[] { new { name = variant, description = "Managed BOM variant", component_variations = values.Clone() } }
        }, JsonOptions.Default));
    }
    private static Part MergeMultipart(IGrouping<string, Part> group)
    {
        var first = group.First();
        var merged = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in group)
            foreach (var p in part.Parameters)
                merged[p.Key] = p.Value;
        return first with
        {
            Parameters = merged
        };
    }
    private static string GroupKey(Part p) => JsonSerializer.Serialize(new { p.LibraryReference, p.SourceLibrary, p.Footprint, p.Description, p.Fitted, p.Alternate, parameters = p.Parameters }, JsonOptions.Default);
    private static Dictionary<string, Variation> Variations(IProject project, string? name)
    {
        var result = new Dictionary<string, Variation>(StringComparer.OrdinalIgnoreCase);
        if (name is null)
            return result;
        var variant = Enumerable.Range(0, project.DM_ProjectVariantCount()).Select(i => IProjectHelper.DM_ProjectVariants(project, i)).SingleOrDefault(v => v is not null && string.Equals(v.DM_Description(), name, StringComparison.OrdinalIgnoreCase)) ?? throw new ApiException(404, "PROJECT_VARIANT_NOT_FOUND", name);
        for (var i = 0; i < variant.DM_VariationCount(); i++)
        {
            var v = IProjectVariantHelper.DM_Variations(variant, i);
            if (v is null)
                continue;
            result[v.DM_PhysicalDesignator()] = new(IComponentVariationHelper.DM_VariationKind(v) != AltiumEnum.Value<TVariationKind>("eVariation_NotFitted"), v.DM_AlternatePart() ?? "");
        }
        return result;
    }
    private static object[] ProjectHashes(IProject project) => Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(i => IProjectHelper.DM_LogicalDocuments(project, i)).Where(d => d is not null && File.Exists(d.DM_FullPath())).Select(d => new { path = d!.DM_FullPath(), sha256 = Hash(d.DM_FullPath()) }).OrderBy(d => d.path, StringComparer.OrdinalIgnoreCase).Cast<object>().ToArray();
    private static Dictionary<string, JsonElement> Parts(JsonElement root) => root.GetProperty("parts").EnumerateArray().ToDictionary(p => Get(p, "Designator"), p => p.Clone(), StringComparer.OrdinalIgnoreCase);
    private static (JsonElement Root, string FileSha256) Read(JsonElement p, string name)
    {
        var path = ServerConfig.Load().RequireAllowedPath(Required(p, name));
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        return BomFileHash.LoadJson(path);
    }
    private static JsonElement Remove(JsonElement source, string name)
    {
        var map = source.EnumerateObject().Where(p => p.Name != name).ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
        return JsonSerializer.SerializeToElement(map, JsonOptions.Default);
    }
    private static JsonElement InspectParams(string projectPath, string? variant, bool include)
    {
        var values = new Dictionary<string, object?> { { "project_path", projectPath }, { "grouped", false }, { "include_parameters", include } };
        if (variant is not null)
            values["variant_name"] = variant;
        return JsonSerializer.SerializeToElement(values, JsonOptions.Default);
    }
    private static JsonElement OutJobParams(JsonElement parameters, string format)
    {
        var values = new Dictionary<string, object?> { { "project_path", Required(parameters, "project_path") }, { "path", Required(parameters, "outjob_path") }, { "output_directory", Required(parameters, "output_directory") }, { "output_kind", JsonFields.String(parameters, "output_kind") ?? (format == "pdf" ? "pdf" : "folder") }, { "output_medium", Required(parameters, "output_medium") }, { "overwrite_existing", true }, { "open_output", false } };
        if (JsonFields.String(parameters, "variant_name") is string variant)
            values["variant_name"] = variant;
        return JsonSerializer.SerializeToElement(values, JsonOptions.Default);
    }
    private static void WriteCsv(string path, JsonElement root, bool grouped, bool jlc)
    {
        var rows = new List<string[]>();
        rows.Add(jlc ? new string[] { "Comment", "Designator", "Footprint", "LCSC Part #" } : new string[] { "Quantity", "Designator", "Comment", "Footprint", "Manufacturer", "Manufacturer Part Number", "Supplier", "Supplier Part Number", "Fitted" });
        var parts = root.GetProperty("parts").EnumerateArray().ToArray();
        IEnumerable<IGrouping<string, JsonElement>> groups = parts.GroupBy(p => grouped ? CanonicalJson.Hash(new { lib = Get(p, "LibraryReference"), fp = Get(p, "Footprint"), description = Get(p, "Description"), parameters = Property(p, "Parameters") }) : Get(p, "Designator"));
        foreach (var group in groups)
        {
            var p = group.First();
            var parameters = Property(p, "Parameters");
            string[] row = jlc ? new string[] { Get(p, "Description"), string.Join(",", group.Select(x => Get(x, "Designator"))), Get(p, "Footprint"), Alias(parameters, SupplierPartAliases) } : new string[] { group.Count().ToString(), string.Join(",", group.Select(x => Get(x, "Designator"))), Get(p, "Description"), Get(p, "Footprint"), Alias(parameters, ManufacturerAliases), Alias(parameters, MpnAliases), Alias(parameters, SupplierAliases), Alias(parameters, SupplierPartAliases), GetBool(p, "Fitted") ? "Fitted" : "DNP" };
            rows.Add(row);
        }
        File.WriteAllLines(path, rows.Select(r => string.Join(",", r.Select(Csv))), new UTF8Encoding(false));
    }
    private static JsonElement Property(JsonElement v, string name) => v.TryGetProperty(name, out var x) ? x : v.GetProperty(char.ToLowerInvariant(name[0]) + name[1..]); private static string Get(JsonElement v, string name) => Property(v, name).GetString() ?? ""; private static bool GetBool(JsonElement v, string name) => Property(v, name).GetBoolean(); private static string Alias(JsonElement p, string[] names)
    {
        foreach (var name in names)
            if (p.TryGetProperty(name, out var value))
                return value.GetString() ?? "";
        return "";
    }
    private static string Csv(string value) => value.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? '"' + value.Replace("\"", "\"\"") + '"' : value;
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name); private static string Hash(string path) => BomFileHash.Sha256(path);
    private static void RequireHash(string path, string expected)
    {
        var actual = Hash(path);
        if (!FileSha256.Matches(expected, actual))
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new
            {
                expected,
                actual
            });
    }
    private static bool Fixed(string a, string b) => a.Length == 64 && b.Length == 64 && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b)); private static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, Path.GetFileName(path) + $".{DateTime.UtcNow:yyyyMMddHHmmssfff}.bak");
        { File.Copy(path, target, false); Etch.ProviderData.RestartRollbackCore.Track(path, target); }
        return target;
    }
    private static void Close(IClient client, string path)
    {
        for (var i = 0; i < 3; i++)
        {
            var d = IClientHelper.GetDocumentByPath(client, path);
            if (d is null)
                return;
            IClientHelper.CloseDocument(client, d);
            Thread.Sleep(50);
        }
    }
    private sealed record Part(string Designator, string LogicalDesignator, string UniqueId, string UniqueIdPath, string SourcePath, string SourceUniqueId, string SourceDesignator, string LibraryReference, string SourceLibrary, string Footprint, string Description, bool Fitted, string Alternate, SortedDictionary<string, string> Parameters);
    private sealed record SourceParameterState(string UniqueId, string Designator, SortedDictionary<string, string> Parameters); private sealed record Variation(bool Fitted, string Alternate); private sealed record Planned(object Response, ParameterBulkCore.Edit[] Edits, ParameterBulkCore.Edit[] Requested, object Rows, string Hash, int ChangeCount);
}
