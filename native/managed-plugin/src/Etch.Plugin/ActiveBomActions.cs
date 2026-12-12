using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>ActiveBOM (BomDoc) document-level data through the typed SDK BOM manager: read the line items, columns, part
/// choices and options; plan and apply custom columns, per-line custom column values and line numbers from a desired
/// state. Supplier data is never requested (IBomManager.Update(false, false)); part choices are read-only here because
/// the only public part-choice writer is the managed workspace route.</summary>
internal static class ActiveBomActions
{

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "bom.activebom.inspect params", "project_path", "bom_path", "export_csv_path");
        var (project, bomPath) = Resolve(parameters);
        var exportPath = JsonFields.String(parameters, "export_csv_path") is { } requested ? ServerConfig.Load().RequireAllowedPath(requested) : null;
        if (exportPath is not null && !exportPath.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "EXPORT_CSV_EXTENSION_REQUIRED", exportPath);
        AutomationModule.LeaseDocumentPaths([bomPath]);
        var document = Open(client, bomPath);
        // Read-only guard (ReadOnlyDocumentGuard): a detected change (bytes or modified flag) fails the call; the flag is never reset.
        var guard = ReadOnlyDocumentGuard.Begin(document, bomPath, "bom.activebom.inspect", static (message, details) => new ApiException(500, "ACTIVEBOM_INSPECT_MUTATED_FILE", message, details));
        var state = Read(project, bomPath);
        object? export = exportPath is null ? null : ExportCsv(project, bomPath, exportPath);
        return guard.Seal(new
        {
            schema = "org.etch.activebom-state",
            version = "1.0.0",
            project_path = project.DM_ProjectFullPath(),
            bom_path = bomPath,
            bom_sha256 = guard.HashBefore,
            state.CustomColumns,
            state.VisibleOrder,
            state.CatalogIdParameter,
            lines = state.Lines,
            state.ParameterDefinitions,
            state.Options,
            export,
            authority = "EDP.IBomManagerFactory.GetManagerForDocument (typed SDK) -> IBomSchema components/parameters/part choices, IActiveBomManager options and catalog items; no supplier update"
        });
    }

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "bom.activebom.plan params", "project_path", "bom_path", "expected_bom_sha256", "desired");
        return PlanCore(client, parameters).Result;
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "bom.activebom.apply params", "project_path", "bom_path", "expected_bom_sha256", "desired", "expected_plan_hash");
        var expected = JsonFields.String(parameters, "expected_plan_hash") ?? throw new ApiException(400, "FIELD_REQUIRED", "expected_plan_hash");
        var planned = PlanCore(client, parameters);
        if (!FixedEquals(planned.PlanHash, expected))
            throw new ApiException(409, "ACTIVEBOM_PLAN_STALE", "ActiveBOM plan changed after review.", new { expected, actual = planned.PlanHash });
        if (planned.Changes.Count == 0)
            return new { status = "unchanged", plan_hash = planned.PlanHash, bom_path = planned.BomPath, bom_sha256 = planned.BomSha256, changes = 0 };
        var bomPath = planned.BomPath;
        var backup = bomPath + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".activebom.bak";
        { File.Copy(bomPath, backup, false); Etch.ProviderData.RestartRollbackCore.Track(bomPath, backup); }
        var phase = "begin";
        try
        {
            var project = planned.Project;
            phase = "open";
            AutomationModule.LeaseDocumentPaths([bomPath]);
            var document = Open(client, bomPath);
            var (manager, active) = Managers(project, bomPath);
            var desired = planned.Desired;
            phase = "custom-columns";
            var activeOptions = IActiveBomManagerHelper.GetOptions(active) ?? throw new ApiException(422, "ACTIVEBOM_OPTIONS_UNAVAILABLE", bomPath);
            if (desired.CustomColumns is { } columns)
            {
                if (planned.Changes.Any(c => c.Kind == "custom_columns"))
                {
                    activeOptions.SetCustomColumns(ActiveBomPlan.CustomColumnsOption(activeOptions.GetCustomColumns(), columns));
                    manager.UpdateSchema(false);
                }
            }
            phase = "lines";
            var catalog = IActiveBomManagerHelper.GetCatalog(active) ?? throw new ApiException(422, "ACTIVEBOM_CATALOG_UNAVAILABLE", bomPath);
            // Catalog ids are runtime ids (they change between BOM updates): map each line to its id on this manager now.
            var live = Read(project, bomPath, (manager, active)).Lines.Where(l => l.CatalogId is not null).GroupBy(l => ActiveBomPlan.LineKey(l.Designators)).ToDictionary(g => g.Key, g => g.First().CatalogId!, StringComparer.Ordinal);
            foreach (var change in planned.Changes.Where(c => c.Kind is "line_number" or "value"))
            {
                var catalogId = live.TryGetValue(change.Line, out var id) ? id : throw new ApiException(422, "ACTIVEBOM_LINE_NOT_FOUND", change.Line);
                var item = IActiveBomCatalogHelper.FindItem(catalog, catalogId) ?? throw new ApiException(422, "ACTIVEBOM_CATALOG_ITEM_NOT_FOUND", change.Line, new { catalogId });
                if (change.Kind == "line_number")
                    item.SetLineNumber(change.After ?? "");
                else
                {
                    var values = IActiveBomCatalogItemHelper.GetParameters(item) ?? throw new ApiException(422, "ACTIVEBOM_ITEM_PARAMETERS_UNAVAILABLE", change.Line);
                    if (change.After is null)
                        values.Remove(change.Column!);
                    else
                        values.SetStrValue(change.Column!, change.After);
                }
            }
            phase = "save";
            document.SetModified(true);
            PcbPreSave.Clear(document);
            if (!Etch.ProviderData.RestartRollbackCore.Sealed(document.DoSafeFileSave("")))
                throw new ApiException(422, "BOMDOC_SAVE_REJECTED", bomPath);
            phase = "reopen";
            CloseDocument(client, bomPath);
            var reopened = Open(client, bomPath);
            phase = "readback";
            var after = Read(project, bomPath);
            var mismatches = ActiveBomPlan.Mismatches(desired, after.CustomColumns, Native(after));
            var modifiedAfterReopen = reopened.GetModified();
            if (mismatches.Count > 0)
                throw new ApiException(422, "ACTIVEBOM_READBACK_MISMATCH", bomPath, new { mismatches, modified_after_reopen = modifiedAfterReopen });
            return new
            {
                status = "applied",
                plan_hash = planned.PlanHash,
                bom_path = bomPath,
                backup,
                input_bom_sha256 = planned.BomSha256,
                output_bom_sha256 = FileSha256(bomPath),
                changes = planned.Changes.Count,
                modified_after_reopen = modifiedAfterReopen,
                readback = new { after.CustomColumns, after.Lines },
                authority = "typed SDK IActiveBomManagerOptions.SetCustomColumns, IActiveBomCatalogItem.SetLineNumber and parameter values, IServerDocument.DoSafeFileSave, close/reopen readback; all-file rollback"
            };
        }
        catch (Exception error)
        {
            var rollbackVerified = false;   // CLOSEAUDIT7: restored BomDoc bytes = the planned (pre-apply) hash
            try { CloseDocument(client, bomPath); File.Copy(backup, bomPath, true); rollbackVerified = Etch.ProviderData.FileSha256.Matches(planned.BomSha256, FileSha256(bomPath)); }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "ActiveBOM apply and rollback failed.", new { error = error.Message, rollback = rollback.Message, backup }); }
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup); /* CLOSEAUDIT7 */
            throw new ApiException(422, "ACTIVEBOM_APPLY_ROLLED_BACK", "ActiveBOM apply failed; the BomDoc was restored.", new { backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup), rollback_verified = rollbackVerified, phase, error = error.Message, exception = error.GetType().FullName, code = (error as ApiException)?.Code, details = (error as ApiException)?.Details, backup });
        }
    }

    private static Planned PlanCore(IClient client, JsonElement parameters)
    {
        var (project, bomPath) = Resolve(parameters);
        var expected = JsonFields.String(parameters, "expected_bom_sha256") ?? throw new ApiException(400, "FIELD_REQUIRED", "expected_bom_sha256");
        var sha = FileSha256(bomPath);
        if (!FixedEquals(sha, expected))
            throw new ApiException(409, "NATIVE_STATE_STALE", bomPath, new { expected, actual = sha });
        var desired = ActiveBomPlan.ParseDesired(parameters);
        AutomationModule.LeaseDocumentPaths([bomPath]);
        var document = Open(client, bomPath);
        if (document.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "The BomDoc has unsaved changes; save or close it before planning.", new { bom_path = bomPath });
        var state = Read(project, bomPath);
        var changes = ActiveBomPlan.Diff(desired, state.CustomColumns, Native(state));
        var (plan, hash) = ActiveBomPlan.Document(project.DM_ProjectFullPath(), bomPath, sha, desired, changes);
        return new(project, bomPath, sha, desired, changes, hash, new
        {
            plan,
            plan_hash = hash,
            change_count = changes.Count,
            applicable = true,
            authority = "hash-bound ActiveBOM plan over the typed SDK BOM manager readback"
        });
    }

    private static State Read(IProject project, string bomPath, (IBomManager Manager, IActiveBomManager Active)? existing = null)
    {
        var (manager, active) = existing ?? Managers(project, bomPath);
        manager.Update(false, false);
        var options = IBomManagerHelper.GetOptions(manager);
        var activeOptions = IActiveBomManagerHelper.GetOptions(active);
        var catalog = IActiveBomManagerHelper.GetCatalog(active);
        var schema = IBomManagerHelper.GetSchema(manager) ?? throw new ApiException(422, "BOM_SCHEMA_UNAVAILABLE", bomPath);
        var definitions = new List<object>();
        var names = new List<string>();
        var definitionList = IBomSchemaHelper.GetParameterDefinitions(schema);
        for (var i = 0; definitionList is not null && i < definitionList.GetCount(); i++)
        {
            var d = IBomParameterDefinitionListHelper.GetItem(definitionList, i);
            if (d is not null)
                names.Add(d.GetName());
            if (d is not null)
                definitions.Add(new { name = d.GetName(), type = IBomParameterDefinitionHelper.GetType(d).ToString(), source = IBomParameterDefinitionHelper.GetSource(d).ToString(), system = d.GetIsSystem() });
        }
        var customColumnsRaw = activeOptions?.GetCustomColumns();
        var customColumns = ActiveBomPlan.Entries(customColumnsRaw).Select(e => e.Name).ToArray();
        // The runtime catalog id of each line (live 26.12: system parameter "%CATALOGID%", source psBOM; ids change on
        // every BOM update, so they are resolved per read and never stored in a plan).
        var catalogParameter = names.FirstOrDefault(n => n.Equals("%CATALOGID%", StringComparison.OrdinalIgnoreCase));
        var lines = new List<Line>();
        var components = IBomSchemaHelper.GetComponents(schema);
        for (var i = 0; components is not null && i < components.GetCount(); i++)
        {
            var component = IBomComponentListHelper.GetItem(components, i);
            if (component is null)
                continue;
            var parameters = IBomComponentHelper.GetParameters(component);
            var all = ActiveBomPlan.Pairs(parameters?.GetNameValuePairs(true));
            var designators = ActiveBomPlan.Designators(all.TryGetValue("Designator", out var d) ? d : null);
            string? catalogId = catalogParameter is not null && all.TryGetValue(catalogParameter, out var c) && c.Length > 0 ? c : null;
            var item = catalogId is not null && catalog is not null ? IActiveBomCatalogHelper.FindItem(catalog, catalogId) : null;
            var values = new SortedDictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var itemParameters = item is null ? null : IActiveBomCatalogItemHelper.GetParameters(item);
            foreach (var column in customColumns)
                values[column] = itemParameters is not null && itemParameters.Contains(column) ? itemParameters.GetStrValue(column) : all.TryGetValue(column, out var v) ? v : null;
            var choices = new List<object>();
            var choiceList = IBomComponentHelper.GetPartChoices(component);
            for (var k = 0; choiceList is not null && k < choiceList.GetCount(); k++)
            {
                var choice = IBomPartChoiceListHelper.GetItem(choiceList, k);
                if (choice is not null)
                    choices.Add(new { manufacturer = choice.GetManufacturer(), manufacturer_part_number = choice.GetManufacturerPartNo(), rank = choice.GetRank(), supplier = choice.GetSupplier(), lifecycle = choice.GetLifecycleStatus() });
            }
            lines.Add(new(designators, component.IsGroup(), component.GetQuantity(), catalogId, item?.GetLineNumber(), item?.GetComment(), item?.GetDescription(), values, choices, all));
        }
        return new(customColumns, options?.GetVisibleOrder(), catalogParameter, lines, definitions, new
        {
            custom_columns_raw = customColumnsRaw,
            sort_order = options?.GetSortOrder(),
            group_order = options?.GetGroupOrder(),
            group_parameters = options?.GetGroupParameters(),
            multi_variant = options?.GetMultiVariant(),
            columns_aliases = activeOptions?.GetColumnsAliases(),
            check_options = activeOptions?.GetCheckOptions(),
            designator_grouping = activeOptions is null ? null : IActiveBomManagerOptionsHelper.GetDesignatorGrouping(activeOptions).ToString(),
            catalog_available = catalog is not null
        });
    }

    /// <summary>The BOM document's own native export (IBomManager.ExportSchema, the generator behind the BOM report and
    /// OutJob BOM outputs) to a CSV file; the exporter name is tried from a short declared list.</summary>
    private static object ExportCsv(IProject project, string bomPath, string exportPath)
    {
        var (manager, active) = Managers(project, bomPath);
        var attempts = new List<object>();
        // Custom columns are not in the persisted report column set (ActiveBOM column visibility has no public setter and
        // IBomManagerOptions.SetVisibleOrder is not saved with the BomDoc, live 26.12). The export appends them on this
        // manager's own options for the export only and restores the previous order afterwards.
        var options = IBomManagerHelper.GetOptions(manager) ?? throw new ApiException(422, "BOM_OPTIONS_UNAVAILABLE", bomPath);
        var previous = options.GetVisibleOrder();
        var custom = ActiveBomPlan.Entries(IActiveBomManagerHelper.GetOptions(active)?.GetCustomColumns()).Select(e => e.Name).ToArray();
        var widened = ActiveBomPlan.VisibleWith(previous, custom);
        if (widened is not null)
            options.SetVisibleOrder(widened);
        try
        {
        foreach (var exporter in new[] { "CSV (Comma Delimited) (*.csv)", "CSV", "csv" })
        {
            try
            {
                if (File.Exists(exportPath))
                    File.Delete(exportPath);
                manager.ExportSchema(exporter, exportPath);
                if (File.Exists(exportPath) && new FileInfo(exportPath).Length > 0)
                    return new { path = exportPath, exporter, custom_columns_added = widened is not null, sha256 = FileSha256(exportPath), bytes = new FileInfo(exportPath).Length, attempts };
                attempts.Add(new { exporter, error = "no file" });
            }
            catch (Exception error) { attempts.Add(new { exporter, error = error.GetBaseException().Message }); }
        }
        throw new ApiException(422, "ACTIVEBOM_EXPORT_FAILED", exportPath, new { attempts });
        }
        finally
        {
            if (widened is not null)
                options.SetVisibleOrder(previous);
        }
    }

    private static (IBomManager Manager, IActiveBomManager Active) Managers(IProject project, string bomPath)
    {
        var logical = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(i => IProjectHelper.DM_LogicalDocuments(project, i)).SingleOrDefault(d => d is not null && string.Equals(d.DM_FullPath(), bomPath, StringComparison.OrdinalIgnoreCase))
            ?? throw new ApiException(404, "BOMDOC_NOT_PROJECT_MEMBER", bomPath);
        var factory = DXP.GlobalVars.Client.GetBomManagerFactory() ?? throw new ApiException(503, "BOM_MANAGER_FACTORY_UNAVAILABLE", "BomManagerFactory server module is unavailable.");
        var manager = IBomManagerFactoryHelper.GetManagerForDocument(factory, logical) ?? throw new ApiException(422, "BOM_MANAGER_UNAVAILABLE", bomPath);
        var active = manager as IActiveBomManager ?? throw new ApiException(422, "ACTIVEBOM_MANAGER_UNAVAILABLE", bomPath);
        return (manager, active);
    }

    private static (IProject Project, string BomPath) Resolve(JsonElement parameters)
    {
        var project = WorkspaceActions.ResolveProject(parameters);
        var bomPath = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "bom_path") ?? throw new ApiException(400, "FIELD_REQUIRED", "bom_path"));
        if (!bomPath.EndsWith(".BomDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "BOMDOC_EXTENSION_REQUIRED", bomPath);
        if (!File.Exists(bomPath))
            throw new ApiException(404, "FILE_NOT_FOUND", bomPath);
        return (project, bomPath);
    }

    private static IServerDocument Open(IClient client, string path) =>
        IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "BOM", path) ?? throw new ApiException(422, "BOMDOC_OPEN_FAILED", path);

    private static void CloseDocument(IClient client, string path)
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

    private static List<ActiveBomPlan.NativeLine> Native(State state) =>
        state.Lines.Select(l => new ActiveBomPlan.NativeLine(l.Designators, l.LineNumber, l.Values, l.CatalogId is not null)).ToList();

    private static string FileSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static bool FixedEquals(string a, string b) => a.Length == 64 && b.Length == 64 && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a.ToLowerInvariant()), Encoding.ASCII.GetBytes(b.ToLowerInvariant()));

    private sealed record Line(string[] Designators, bool Group, int Quantity, string? CatalogId, string? LineNumber, string? Comment, string? Description, SortedDictionary<string, string?> Values, List<object> PartChoices, SortedDictionary<string, string> Parameters);
    private sealed record State(string[] CustomColumns, string? VisibleOrder, string? CatalogIdParameter, List<Line> Lines, List<object> ParameterDefinitions, object Options);
    private sealed record Planned(IProject Project, string BomPath, string BomSha256, ActiveBomPlan.Desired Desired, List<ActiveBomPlan.Change> Changes, string PlanHash, object Result);
}
