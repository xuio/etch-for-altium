using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using DXP;
using EDP;
using Etch.ProviderData;
#if ETCH_DRAFTSMAN_TYPED
using Altium.Designer.PcbDrawing;
using Altium.Designer.PcbDrawing.Contracts;
using Altium.Designer.PcbDrawing.Interfaces.Data.Document.Page.Items.Dimensions.Ordinate;
using Altium.Designer.PcbDrawing.Interfaces.Data.Document.Page.Items.Board.BillOfMaterials;
using Altium.Designer.PcbDrawing.Interfaces.Data.Document.Page.Items.Board.Table;
#endif

namespace Etch.Plugin;

/// <summary>
/// Draftsman assembly and fabrication drawings from a small desired drawing spec (pages of typed items: assembly and
/// fabrication views, BOM table, notes, drill table, drill view, layer-stack legend), through typed calls to the
/// metadata-public Draftsman document model only: the editor view's public <c>UI</c> (found among the server document's
/// views, never through the focused view), the public item constructors, <c>Pages</c>/<c>Items</c> collections and
/// <c>IDrawingDocumentActions.UpdateBoard</c>. No template item, no clone, no UI clicks, no focus. The plan is hash-bound
/// to the desired spec and the native file; apply keeps a byte backup and journal, saves through the server document,
/// closes, reopens, reads back and requires an empty second plan, else restores the bytes. Items are matched by page,
/// kind and occurrence; items the spec does not name stay as they are.
/// </summary>
internal static class DraftsmanDrawingActions
{
    internal const string PlanAction = "design.draftsman.drawing.plan";
    internal const string ApplyAction = "design.draftsman.drawing.apply";
    internal const string ExportAction = "design.draftsman.drawing.export";
    private const string Version = DraftsmanDrawingCore.Version;

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, PlanAction + " params", "path", "desired", "project_path", "pcb_path", "plan_path");
        RequireTypedRoute();
        EnsureDraftsmanAssembly(client);
        var input = Inputs(parameters);
        // The planner refuses a detail or section view whose source is not a placed assembly or fabrication view the page
        // keeps; named here so the action catalogue lists the code (the generator does not see planner refusal codes).
        JsonObject plan;
        try { plan = BuildPlan(client, input); }
        catch (ApiException refused) when (refused.Code == "DRAFTSMAN_SOURCE_VIEW_MISSING")
            { throw new ApiException(409, "DRAFTSMAN_SOURCE_VIEW_MISSING", refused.Message, null, refused); }
        if (JsonFields.String(parameters, "plan_path") is { } planPath)
        {
            var target = ServerConfig.Load().RequireAllowedPath(planPath);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            DesignMerkle.WriteBomFree(target, plan, true);
        }
        // plan_hash names the value apply takes as expected_plan_hash, as in the other plan/apply pairs; it equals
        // content_hash (kept). Only the reply carries it: the saved plan file and its content hash are unchanged.
        var reply = plan.DeepClone().AsObject();
        reply["plan_hash"] = plan["content_hash"]?.DeepClone();
        return reply;
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, ApplyAction + " params", "path", "desired", "project_path", "pcb_path", "expected_plan_hash", "journal_path", "receipt_path", "approval_path", "attribution_ledger_path", "fault_after");
        RequireTypedRoute();
        EnsureDraftsmanAssembly(client);
        var input = Inputs(parameters);
        var config = ServerConfig.Load();
        var expected = JsonFields.String(parameters, "expected_plan_hash") ?? throw new ApiException(400, "FIELD_REQUIRED", "expected_plan_hash");
        var journalPath = config.RequireAllowedPath(JsonFields.String(parameters, "journal_path") ?? throw new ApiException(400, "FIELD_REQUIRED", "journal_path"));
        var receiptPath = config.RequireAllowedPath(JsonFields.String(parameters, "receipt_path") ?? throw new ApiException(400, "FIELD_REQUIRED", "receipt_path"));
        // Candidate-target rule as design.pcb.apply: below a candidate or daily work root and without an approval the
        // apply needs no sealed approval; anywhere else the generic single-use approval channel applies.
        var candidate = !ApprovalAttributionActions.InComposite && !parameters.TryGetProperty("approval_path", out _) && ServerConfig.IsCandidateOrDaily(input.Path);
        if (!candidate)
            ApprovalAttributionActions.Preflight(parameters);
        OutputFolders.Prepare(parameters, config, "journal_path", "receipt_path", "attribution_ledger_path");
        AutomationModule.LeaseDocumentPaths([input.Path]);
        using var stateLock = ProviderStateLock.Acquire(input.Path, ApplyAction);
        // The planner refuses a detail or section view whose source is not a placed assembly or fabrication view the page
        // keeps; named here so the action catalogue lists the code (the generator does not see planner refusal codes).
        JsonObject plan;
        try { plan = BuildPlan(client, input); }
        catch (ApiException refused) when (refused.Code == "DRAFTSMAN_SOURCE_VIEW_MISSING")
            { throw new ApiException(409, "DRAFTSMAN_SOURCE_VIEW_MISSING", refused.Message, null, refused); }
        if (!FileSha256.Matches(expected, plan["content_hash"]!.GetValue<string>()))
            throw new ApiException(409, "DRAFTSMAN_DRAWING_PLAN_STALE", "The freshly reproduced plan differs from expected_plan_hash.", new { expected, actual = plan["content_hash"]!.GetValue<string>() });
        var attribution = candidate ? null : ApprovalAttributionActions.Require(parameters, plan);
        var operations = plan["operations"]!.AsArray();
        if (operations.Count == 0)
            return new { status = "unchanged", path = input.Path, plan_hash = expected, second_plan_empty = true, operations = 0 };
        var creating = !File.Exists(input.Path);
        var nativeBefore = creating ? null : QualifiedHash(input.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);
        // The rollback deletes only entries that appear next to the project or the drawing during the apply
        // (project.documents.add's .PrjPcb.<ts>.bak, a new .PrjPcbStructure): snapshot both folders first.
        var watched = WatchedFolders(input);
        var listingBefore = FolderListing(watched);
        // Altium writes a .PrjPcbStructure when it unloads a project: a rollback closes a project this apply loaded
        // (project.documents.add loads it hidden; an update opens it) BEFORE the sweep (DRAFT-ROLLBACK-CLOSE).
        var projectLoadedBefore = input.ProjectPath is null || ProjectLoaded(input.ProjectPath);
        var backup = creating ? null : journalPath + ".native.bak";
        if (backup is not null)
            { File.Copy(input.Path, backup, true); Etch.ProviderData.RestartRollbackCore.Track(input.Path, backup); }
        // A new drawing is registered in its project (project.documents.add): back the project file up so the rollback
        // can prove it byte-exact (DRAFT-ROLLBACK-PRJ).
        var projectBefore = creating && input.ProjectPath is not null ? FileSha256.Hex(input.ProjectPath) : null;
        var projectBackup = projectBefore is null ? null : journalPath + ".project.bak";
        if (projectBackup is not null)
            { File.Copy(input.ProjectPath!, projectBackup, true); Etch.ProviderData.RestartRollbackCore.Track(input.ProjectPath!, projectBackup); }
        var journal = new JsonObject { { "schema", "org.etch.draftsman-drawing-journal" }, { "version", Version }, { "status", "prepared" }, { "path", input.Path }, { "plan_hash", expected }, { "native_sha256_before", nativeBefore }, { "backup_path", backup }, { "project_sha256_before", projectBefore }, { "project_backup_path", projectBackup }, { "started_unix_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
        Stamp(journalPath, journal);
        var sourceHash = input.PcbPath is not null && File.Exists(input.PcbPath) ? QualifiedHash(input.PcbPath) : null;
        // Draftsman resolves the bound board through the drawing's project: with the project closed, UpdateBoard on an
        // existing drawing fails "Board ... is not available". Open the given project for the update and close it again
        // afterwards (success or rollback) when this apply opened it.
        if (!creating && input.ProjectPath is not null)
            Step("open_project", "opening the project for the update");
        var projectOpenedHere = !creating && input.ProjectPath is not null && OpenProjectForUpdate(client, input.ProjectPath);
        try
        {
        try
        {
            journal["status"] = "mutating";
            Stamp(journalPath, journal);
            var applied = Mutate(client, input, operations, JsonFields.Int(parameters, "fault_after", -1));
            Step("readback", "reopening the drawing: readback and second plan");
            // The idempotence check is the spec without its removals: the removed ids are gone and the native hash moved.
            var converged = DraftsmanDrawingCore.Converged(input.Desired);
            var second = BuildPlan(client, input with { Desired = converged, DesiredHash = ProviderDocuments.QualifiedHash(converged) });
            if (second["operations"]!.AsArray().Count != 0)
                throw new ApiException(422, "DRAFTSMAN_DRAWING_CONVERGENCE_FAILED", "Save, reopen and readback did not give an empty second plan.", new { operations = second["operations"]!.DeepClone(), readback = second["observed"]!.DeepClone() });
            if (sourceHash is not null && QualifiedHash(input.PcbPath!) != sourceHash)
                throw new ApiException(422, "DRAFTSMAN_SOURCE_CHURN", input.PcbPath!);
            var receipt = new JsonObject { { "schema", "org.etch.draftsman-drawing-receipt" }, { "version", Version }, { "status", "converged" }, { "path", input.Path }, { "plan_hash", expected }, { "native_sha256_before", nativeBefore }, { "native_sha256_after", QualifiedHash(input.Path) }, { "second_plan_hash", second["content_hash"]!.DeepClone() }, { "second_plan_empty", true }, { "source_document_churn", false }, { "approval", candidate ? "candidate-target" : "sealed" }, { "readback", second["observed"]!.DeepClone() }, { "applied", applied.DeepClone() }, { "completed_unix_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
            if (attribution is not null)
                ApprovalAttributionActions.Attach(receipt, attribution);
            Step("receipt", "writing the receipt");
            Stamp(receiptPath, receipt);
            journal["status"] = "complete";
            journal["receipt_path"] = receiptPath;
            journal["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Stamp(journalPath, journal);
            if (attribution is not null)
                ApprovalAttributionActions.Commit(attribution, receiptPath, receipt["content_hash"]!.GetValue<string>());
            return new
            {
                status = "converged",
                path = input.Path,
                plan_hash = expected,
                native_sha256 = QualifiedHash(input.Path),
                second_plan_hash = second["content_hash"]!.GetValue<string>(),
                second_plan_empty = true,
                applied,
                readback = second["observed"],
                journal_path = journalPath,
                receipt_path = receiptPath,
                authority = "typed metadata-public Draftsman model (editor view UI, public item constructors, Pages/Items, UpdateBoard), native safe-save, close/reopen readback, empty second plan"
            };
        }
        catch (Exception error)
        {
            var rollbackPath = "backup_restore";
            var removed = new JsonArray();
            var projectClose = "was-open";
            try
            {
                Close(client, input.Path);
                if (backup is not null)
                {
                    File.Copy(backup, input.Path, true);
                    if (QualifiedHash(input.Path) != nativeBefore)
                        throw new IOException("Restored Draftsman hash mismatch.");
                }
                if (backup is null)
                    rollbackPath = RemoveCreated(client, input, projectBefore, projectBackup);
                // rollback_verified covers every file the apply touched: drawing (above), project (RemoveCreated), board.
                if (sourceHash is not null && QualifiedHash(input.PcbPath!) != sourceHash)
                    throw new IOException("Board hash changed during the apply.");
                // Close the project this apply loaded first (0 modified documents only), so its unload writes land before the sweep.
                if (!projectLoadedBefore)
                    projectClose = CloseProjectLoadedHere(client, input.ProjectPath!);
                // Hashes verified: the backups are spent. Remove them and every entry the apply created; the journal stays.
                foreach (var spent in new[] { backup, projectBackup })
                    if (spent is not null && File.Exists(spent))
                    {
                        File.Delete(spent);
                        removed.Add(Path.GetFullPath(spent));
                    }
                foreach (var entry in RemoveNewEntries(watched, listingBefore, journalPath, receiptPath, JsonFields.String(parameters, "attribution_ledger_path")).ToArray())
                    removed.Add(entry!.DeepClone());
                journal["status"] = "rolled-back";
                journal["rollback_path"] = rollbackPath;
                journal["rollback_removed"] = removed.DeepClone();
                journal["rollback_project_close"] = projectClose;
                journal["rollback_verified"] = true;
                journal["error"] = error.Message;
                journal["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Stamp(journalPath, journal);
            }
            catch (Exception rollback) { throw new ApiException(500, "DRAFTSMAN_ROLLBACK_FAILED", "Draftsman drawing apply and its rollback both failed.", new { apply_error = error.Message, rollback_error = rollback.Message, journal_path = journalPath }); }
            throw new ApiException(422, "DRAFTSMAN_DRAWING_APPLY_ROLLED_BACK", "Draftsman drawing apply failed; the document was restored.", new { error = error.Message, exception = error.GetType().FullName, at = error.StackTrace?.Split('\n').Take(3).Select(line => line.Trim()).ToArray(), code = (error as ApiException)?.Code, details = (error as ApiException)?.Details, journal_path = journalPath, rollback_verified = true, rollback_path = rollbackPath, rollback_removed = removed, rollback_project_close = projectClose });
        }
        }
        finally
        {
            if (projectOpenedHere)
            {
                Step("close_project", "closing the project opened for the update");
                CloseProjectOpenedHere(client, input.ProjectPath!);
            }
        }
    }

    /// <summary>Folders a rollback sweeps: those of the project and the drawing that exist now (never a shared journal folder).</summary>
    private static string[] WatchedFolders(Input input) =>
        new[] { input.ProjectPath, input.Path }.Where(p => p is not null).Select(p => Path.GetDirectoryName(Path.GetFullPath(p!))!)
            .Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Deletes the top-level entries of <paramref name="folders"/> that were absent from <paramref name="before"/>
    /// (never a pre-existing one, never a kept path); fails when any new entry is left.</summary>
    private static JsonArray RemoveNewEntries(string[] folders, HashSet<string> before, params string?[] keep)
    {
        var kept = new HashSet<string>(keep.Where(k => k is not null).Select(k => Path.GetFullPath(k!)), StringComparer.OrdinalIgnoreCase);
        var removed = new JsonArray();
        foreach (var entry in FolderListing(folders).Where(entry => !before.Contains(entry) && !kept.Contains(entry)).OrderBy(e => e, StringComparer.OrdinalIgnoreCase))
        {
            if (Directory.Exists(entry))
                Directory.Delete(entry, true);
            else
                File.Delete(entry);
            removed.Add(entry);
        }
        // A deferred native write (project unload) can land just after the deletes: settle, then list again.
        for (var waited = 0; waited < SettleMs; waited += 250)
        {
            System.Windows.Forms.Application.DoEvents();
            Thread.Sleep(250);
        }
        var left = FolderListing(folders).Where(entry => !before.Contains(entry) && !kept.Contains(entry)).ToArray();
        if (left.Length > 0)
            throw new IOException("Rollback left new files next to the project: " + string.Join(", ", left));
        return removed;
    }

    private static HashSet<string> FolderListing(IEnumerable<string> folders) =>
        new(folders.Where(Directory.Exists).SelectMany(Directory.EnumerateFileSystemEntries).Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);

    /// <summary>One step of apply after (or around) the per-operation loop, as job progress, so a slow step names
    /// itself in the progress line and in the job's activity trail (draftsman.&lt;step&gt;).</summary>
    private static void Step(string step, string message) => AutomationModule.ReportActivity("draftsman." + step, "Draftsman: " + message);

    /// <summary>Opens the drawing's project for an update; true when it was not open before (the caller closes it again).</summary>
    private static bool OpenProjectForUpdate(IClient client, string projectPath)
    {
        var opened = WorkspaceActions.OpenProject(client, JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
        return !JsonSerializer.SerializeToElement(opened, JsonOptions.Default).GetProperty("was_open").GetBoolean();
    }

    private const int SettleMs = 2000;

    private static bool ProjectLoaded(string projectPath)
    {
        var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", "Altium workspace is not available."));
        var full = Path.GetFullPath(projectPath);
        return Enumerable.Range(0, workspace.DM_ProjectCount()).Select(index => IWorkspaceHelper.DM_Projects(workspace, index))
            .Any(project => project is not null && string.Equals(project.DM_ProjectFullPath(), full, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Closes a project the apply loaded, through the client route that refuses (409 UNSAVED_DOCUMENT_CHANGES)
    /// when any document is modified: then the project stays open and the reason is returned (closed | not-loaded | left-open: ...).</summary>
    private static string CloseProjectLoadedHere(IClient client, string projectPath)
    {
        if (!ProjectLoaded(projectPath))
            return "not-loaded";
        try
        {
            _ = WorkspaceActions.CloseProject(client, JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
            return "closed";
        }
        catch (ApiException refused) when (refused.Code == "UNSAVED_DOCUMENT_CHANGES")
        {
            return "left-open: " + refused.Message;
        }
    }

    private static void CloseProjectOpenedHere(IClient client, string projectPath)
    {
        try { WorkspaceActions.CloseProject(client, JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default)); }
        catch (Exception error) { AutomationModule.ReportActivity("draftsman.close-project", "Closing the project opened for the update failed: " + error.GetBaseException().Message); }
    }

    /// <summary>All sheets of a saved drawing to one PDF through the typed <c>IDrawingDocumentActions.ExportDocumentToPdfSilent</c>
    /// (no output dialog, no OutJob). The drawing is read-only here: its bytes and dirty flag must be unchanged, and a
    /// document this export opened is closed again.</summary>
    internal static object Export(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, ExportAction + " params", "path", "pdf_path");
        RequireTypedRoute();
        EnsureDraftsmanAssembly(client);
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "FIELD_REQUIRED", "path"));
        if (!path.EndsWith(".PcbDwf", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new ApiException(404, "DRAFTSMAN_DOCUMENT_NOT_FOUND", path);
        var pdfPath = config.RequireAllowedPath(JsonFields.String(parameters, "pdf_path") ?? throw new ApiException(400, "FIELD_REQUIRED", "pdf_path"));
        if (!pdfPath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "DRAFTSMAN_PDF_EXTENSION_REQUIRED", pdfPath);
        OutputFolders.Prepare(parameters, config, "pdf_path");
        AutomationModule.LeaseDocumentPaths([path]);
        if (File.Exists(pdfPath))
            File.Delete(pdfPath);
        var before = QualifiedHash(path);
        var pages = ExportPdf(client, path, pdfPath);
        if (QualifiedHash(path) != before)
            throw new ApiException(422, "DRAFTSMAN_EXPORT_CHANGED_DOCUMENT", path);
        if (!File.Exists(pdfPath) || new FileInfo(pdfPath).Length == 0)
            throw new ApiException(422, "DRAFTSMAN_PDF_NOT_WRITTEN", pdfPath);
        return new { status = "exported", path, native_sha256 = before, pdf_path = pdfPath, pdf_sha256 = QualifiedHash(pdfPath), pdf_bytes = new FileInfo(pdfPath).Length, pages, authority = "typed IDrawingDocumentActions.ExportDocumentToPdfSilent; drawing bytes unchanged" };
    }

    // ---- desired spec -------------------------------------------------------------------------------------------

    internal sealed record Input(string Path, JsonObject Desired, string DesiredHash, string? ProjectPath, string? PcbPath);

    private static void RequireTypedRoute()
    {
#if !ETCH_DRAFTSMAN_TYPED
        throw NotInBuild();
#endif
    }

    private static int _resolverInstalled;

    /// <summary>The Draftsman assembly is an Altium extension: Altium loads it when its server starts, outside the
    /// reloadable worker's load context. Start the server, then let this worker's context resolve the reference to the
    /// assembly Altium already loaded (never a second copy). Runs before any method that names a Draftsman type.</summary>
    private static void EnsureDraftsmanAssembly(IClient client)
    {
        try { client.StartServer("PcbDrawing"); } catch (Exception) { /* already running; the resolve below reports a real failure */ }
        if (Interlocked.Exchange(ref _resolverInstalled, 1) == 1)
            return;
        var context = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(typeof(DraftsmanDrawingActions).Assembly);
        if (context is not null)
            context.Resolving += (_, name) => name.Name is "Altium.Designer.PcbDrawing" or "Altium.Designer.PcbDrawing.Importers"
                ? AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(assembly => assembly.GetName().Name == name.Name)
                : null;
    }

    private static Input Inputs(JsonElement parameters)
    {
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "FIELD_REQUIRED", "path"));
        if (!path.EndsWith(".PcbDwf", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "DRAFTSMAN_EXTENSION_REQUIRED", "A Draftsman document is a .PcbDwf file.", new { path });
        if (!parameters.TryGetProperty("desired", out var desiredElement) || desiredElement.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "FIELD_REQUIRED", "desired");
        JsonObject desired;
        try { desired = DraftsmanDrawingCore.Normalize(JsonNode.Parse(desiredElement.GetRawText())!.AsObject()); }
        catch (DraftsmanDrawingRefusal refusal) { throw new ApiException(422, refusal.Code, refusal.Message); }
        catch (InvalidDataException error) { throw new ApiException(400, "DRAFTSMAN_DRAWING_SPEC_INVALID", error.Message); }
        var project = JsonFields.String(parameters, "project_path") is { } projectPath ? config.RequireAllowedPath(projectPath) : null;
        var pcb = JsonFields.String(parameters, "pcb_path") is { } pcbPath ? config.RequireAllowedPath(pcbPath) : null;
        if (!File.Exists(path) && (project is null || pcb is null))
            throw new ApiException(400, "DRAFTSMAN_CREATE_INPUTS_REQUIRED", "A new Draftsman document needs project_path and pcb_path.", new { path });
        if (pcb is not null && (!File.Exists(pcb) || !pcb.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase)))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", pcb);
        if (project is not null && !File.Exists(project))
            throw new ApiException(404, "PROJECT_NOT_FOUND", project);
        return new(path, desired, ProviderDocuments.QualifiedHash(desired), project, pcb);
    }

    private static JsonObject BuildPlan(IClient client, Input input)
    {
        var exists = File.Exists(input.Path);
        var observed = exists ? Read(client, input.Path) : null;
        // A stale if_hash, a missing id or a wrong kind in a remove list refuses the whole plan: nothing is applied.
        try { return DraftsmanDrawingCore.Plan(input.Path, input.Desired, input.DesiredHash, exists ? QualifiedHash(input.Path) : null, observed, input.ProjectPath, input.PcbPath); }
        catch (DraftsmanDrawingRefusal refusal) { throw new ApiException(409, refusal.Code, refusal.Message); }
    }

    // ---- typed model --------------------------------------------------------------------------------------------

#if ETCH_DRAFTSMAN_TYPED
    private sealed record Model(IServerDocument ServerDocument, IDrawingDocumentUI Ui, DrawingDocument Document, IDrawingDocumentActions Actions, bool OpenedHere);

    // Item kinds by the runtime name of their DrawingDocumentItemType (names, never baked enum numbers).
    private static readonly (string Kind, string Type)[] Kinds =
    [
        ("assembly-view", "BoardAssemblyView"),
        ("fabrication-view", "BoardFabricationView"),
        ("bom", "BillOfMaterials"),
        ("note", "Note"),
        ("drill-table", "DrillTable"),
        ("drill-view", "BoardDrillView"),
        ("layer-stack-legend", "LayerStackLegend"),
        ("transmission-line-table", "TransmissionLineTable"),
        ("wiring-list", "WiringList"),
        ("connection-table", "ConnectionTable"),
        ("table", "Table"),
        ("realistic-view", "BoardRealisticView"),
        ("projection-view", "BoardProjectionView"),
        ("component-view", "ComponentView"),
        ("detail-view", "BoardDetailView"),
        ("section-view", "BoardSectionView"),
        ("linear-dimension", "LinearDimension"),
        ("ordinate-dimension", "OrdinateDimensions"),
        ("radial-dimension", "RadialDimension"),
        ("angular-dimension", "AngularDimension"),
        ("center-mark", "CenterMark"),
        ("datum-feature", "DatumFeature"),
        ("surface-finish", "SurfaceFinish"),
        ("callout", "Callout"),
        ("fcf", "FeatureControlFrame"),
    ];

    /// <summary>The spec kind of an item as the readback names it (other:&lt;type&gt; for unmanaged types).</summary>
    private static string KindOf(DrawingDocumentItem item)
    {
        var type = item.ItemType.ToString();
        return Kinds.FirstOrDefault(value => value.Type == type).Kind ?? "other:" + type;
    }

    /// <summary>The live model through the server document's own editor view: no focus, no current view. A document
    /// without a view yet is shown without focus once (Altium builds the editor view on show).</summary>
    private static Model Open(IClient client, string path)
    {
        var existing = IClientHelper.GetDocumentByPath(client, path);
        var document = existing ?? IClientHelper.OpenDocument(client, "PcbDrawing", path) ?? throw new ApiException(422, "DRAFTSMAN_OPEN_FAILED", path);
        var view = EditorView(document);
        if (view is null)
        {
            client.ShowDocumentDontFocus(document);
            System.Windows.Forms.Application.DoEvents();
            view = EditorView(document);
        }
        if (view is null)
            throw new ApiException(422, "DRAFTSMAN_EDITOR_VIEW_UNAVAILABLE", "The Draftsman server document has no editor view.", new { path, views = document.GetCount() });
        var ui = view.UI ?? throw new ApiException(422, "DRAFTSMAN_UI_UNAVAILABLE", path);
        var model = ui.Document ?? throw new ApiException(422, "DRAFTSMAN_MODEL_UNAVAILABLE", path);
        return new(document, ui, model, ui.Actions ?? throw new ApiException(422, "DRAFTSMAN_ACTIONS_UNAVAILABLE", path), existing is null);
    }

    private static MainServerDocumentEditorView? EditorView(IServerDocument document)
    {
        for (var index = 0; index < document.GetCount(); index++)
            if (document.Internal_GetView(index) is MainServerDocumentEditorView view)
                return view;
        return null;
    }

    private static JsonObject Read(IClient client, string path)
    {
        var model = Open(client, path);
        var wasModified = model.ServerDocument.GetModified();
        try
        {
            var pages = new JsonArray();
            var index = 0;
            foreach (var page in model.Document.Pages)
            {
                index++;
                var items = new JsonArray();
                var fromTemplate = 0;
                foreach (var item in page.Items)
                {
                    // Title block items a sheet template brings are part of the template, not managed items.
                    if (item.OriginatedFromTemplate)
                    {
                        fromTemplate++;
                        continue;
                    }
                    var type = item.ItemType.ToString();
                    var kind = Kinds.FirstOrDefault(value => value.Type == type).Kind;
                    var row = new JsonObject { { "id", item.Id }, { "kind", kind ?? "other:" + type }, { "at_mm", Mm(item.Location.X, item.Location.Y) }, { "size_mm", Mm(item.Size.Width, item.Size.Height) } };
                    if (Side(item) is { } side)
                        row["side"] = side;
                    if (item is NoteDocumentItem note)
                        row["width_mm"] = Math.Round(note.Width * 25.4d / 96d, 3);
                    Annotation(item, row, model.Ui, page);
                    if (item is NoteDocumentItem noteLines)
                        row["lines"] = new JsonArray(noteLines.Elements.Select(element => (JsonNode?)JsonValue.Create(element.Text ?? "")).ToArray());
                    if (item is TableItem table && table.Rows is { } tableRows)
                        row["rows"] = new JsonArray(tableRows.Select(cells => (JsonNode?)new JsonArray(cells.Select(cell => (JsonNode?)JsonValue.Create(cell?.Text ?? "")).ToArray())).ToArray());
                    items.Add(row);
                }
                pages.Add(new JsonObject { { "index", index }, { "caption", page.GetCaption() }, { "sheet_template", page.SheetProperties.TemplateFileName is { Length: > 0 } sheetTemplate ? sheetTemplate : null }, { "sheet_size_mm", Mm(page.SheetProperties.Size.Width, page.SheetProperties.Size.Height) }, { "template_items", fromTemplate }, { "items", items } });
            }
            return new JsonObject { { "source_pcb", model.Document.SourceDocumentName }, { "max_item_id", model.Document.MaxItemId }, { "pages", pages }, { "modified_by_read", !wasModified && model.ServerDocument.GetModified() } };
        }
        finally
        {
            // A read never saves and never clears a dirty flag; a document this read opened is closed again.
            if (model.OpenedHere)
                Close(client, path);
        }
    }

    private static string? Side(DrawingDocumentItem item) => item switch
    {
        BoardAssemblyView view => view.ViewSide.ToString().ToLowerInvariant(),
        BoardFabricationView view => view.ViewSide.ToString().ToLowerInvariant(),
        BillOfMaterialsView view => view.ViewSide.ToString().ToLowerInvariant(),
        BoardRealisticView view => view.ViewSide.ToString().ToLowerInvariant(),
        BoardProjectionView view => view.ViewSide.ToString().ToLowerInvariant(),
        _ => null
    };

    /// <summary>The placed board view a detail or section view takes as its source: an assembly or fabrication view on the
    /// same page with the readback id the plan checked.</summary>
    private static BoardViewBase SourceView(DrawingDocumentPage page, int id)
        => page.Items.FirstOrDefault(value => value.Id == id && value is BoardAssemblyView or BoardFabricationView) as BoardViewBase
            ?? throw new ApiException(409, "DRAFTSMAN_SOURCE_VIEW_MISSING", "The source view is not a placed assembly-view or fabrication-view on this page.", new { source = id });

    /// <summary>The source area of a detail view and the cutting line of a section view, as Altium's own creators set them
    /// once the source view draws its board: page millimetres go through the source view's renderer into its content
    /// frame (BoardDetailViewCreator: ContentHitTest(page point).ContentPoint), then SourceAreaInitialized.</summary>
    [AltiumSurface("BoardDetailViewShape", "Circle")]
    private static void Sourced(Model model, DrawingDocumentPage page, DrawingDocumentItem item, JsonObject values)
    {
        var sourceId = item switch { BoardDetailView detail => detail.SourceViewId, SectionViewBase section => section.SourceViewId, _ => null }
            ?? throw new ApiException(409, "DRAFTSMAN_SOURCE_VIEW_MISSING", "The view has no source view id.", new { item = item.Id });
        var source = SourceView(page, sourceId);
        var renderer = model.Ui.GetPageRenderer(page)?.GetItemRenderer(source)
            ?? throw new ApiException(422, "DRAFTSMAN_PAGE_RENDERER_UNAVAILABLE", "Draftsman has no renderer for the source view.", new { item = item.Id, source = sourceId });
        switch (item)
        {
            case BoardDetailView detail when values["center_mm"] is not null || values["radius_mm"] is not null || values["source"] is not null:
                if (values["center_mm"] is JsonArray center)
                    detail.SourceAreaCenter = renderer.PointOnPageToItemContent(new System.Windows.Point(Dip(center[0]!), Dip(center[1]!)));
                if (values["radius_mm"] is JsonValue radius)
                    detail.SourceAreaRadius = renderer.DistanceOnPageToItemContent(Dip(radius));
                detail.Shape = AltiumEnum.Value<BoardDetailViewShape>("Circle");
                detail.SourceAreaInitialized = true;
                break;
            case SectionViewBase section when values["offset_mm"] is JsonValue offset:
                var page_mm = offset.GetValue<double>();
                section.CuttingLineOffset = Math.Sign(page_mm) * renderer.DistanceOnPageToItemContent(Math.Abs(page_mm) * 96d / 25.4d);
                break;
        }
    }

    /// <summary>Binds a new or re-sourced detail or section view to its source before it joins the page, as Altium's
    /// creators do: SourceViewId = source.Id and a copy of source.Scale (a detail view at twice the numerator).</summary>
    private static void Bind(DrawingDocumentPage page, DrawingDocumentItem item, JsonObject values)
    {
        if (values["source"] is not JsonValue sourceValue)
            return;
        var source = SourceView(page, sourceValue.GetValue<int>());
        var scale = source.Scale is { } sourceScale ? new Scale { Numenator = sourceScale.Numenator, Denominator = sourceScale.Denominator } : throw new ApiException(422, "DRAFTSMAN_SOURCE_VIEW_MISSING", "The source view has no scale.", new { source = source.Id });
        switch (item)
        {
            case BoardDetailView detail:
                detail.SourceViewId = source.Id;
                scale.Numenator *= 2;
                detail.Scale = scale;
                break;
            case SectionViewBase section:
                section.SourceViewId = source.Id;
                section.Scale = scale;
                break;
        }
    }

    /// <summary>Readback of the fields the planner manages for component views and annotations. An annotation's at_mm is
    /// its target anchor (a linear dimension: its dimension-line text point on the page, which Altium stores as an offset
    /// from the end anchor's page point), not its frame origin.</summary>
    [AltiumSurface("RadialDimensionValueMode", "Diameter")]
    private static void Annotation(DrawingDocumentItem item, JsonObject row, IDrawingDocumentUI ui, DrawingDocumentPage page)
    {
        switch (item)
        {
            case ComponentView view:
                row["designator"] = view.ComponentDesignator;
                break;
            case BoardDetailView detail when detail.SourceViewId is { } detailSource:
                row["source"] = detailSource;
                if (detail.SourceAreaInitialized && page.Items.FirstOrDefault(value => value.Id == detailSource) is { } detailView && ui.GetPageRenderer(page)?.GetItemRenderer(detailView) is { } detailRenderer)
                {
                    var center = detailRenderer.ItemContentToPointOnPage(detail.SourceAreaCenter);
                    row["center_mm"] = Mm(center.X, center.Y);
                    row["radius_mm"] = Math.Round(detailRenderer.ItemContentDistanceToPage(detail.SourceAreaRadius) * 25.4d / 96d, 3);
                }
                break;
            case SectionViewBase section when section.SourceViewId is { } sectionSource:
                row["source"] = sectionSource;
                row["orientation"] = section.PositioningMode.ToString().ToLowerInvariant();
                if (page.Items.FirstOrDefault(value => value.Id == sectionSource) is { } sectionView && ui.GetPageRenderer(page)?.GetItemRenderer(sectionView) is { } sectionRenderer)
                    row["offset_mm"] = Math.Round(Math.Sign(section.CuttingLineOffset) * sectionRenderer.ItemContentDistanceToPage(Math.Abs(section.CuttingLineOffset)) * 25.4d / 96d, 3);
                break;
            case LinearDimensionDocumentItem dimension:
                var reference = dimension.DimensionReferencePoint;
                var origin = dimension.EndAnchor is { } endAnchor ? AnchorPointOnPage(ui, page, endAnchor) : default;
                row["at_mm"] = Mm(origin.X + reference.X, origin.Y + reference.Y);
                if (dimension.StartAnchor is { } start)
                    row["start_mm"] = AnchorOnPage(ui, page, start);
                if (dimension.EndAnchor is { } end)
                    row["end_mm"] = AnchorOnPage(ui, page, end);
                break;
            case OrdinateDimensionsItem ordinate when ordinate.ZeroDimensionAnchor is { } zeroAnchor:
                // The text line runs through origin + ZeroLineDirection * ZeroLineLength (Altium's ordinate placement).
                var zero = AnchorPointOnPage(ui, page, zeroAnchor);
                row["origin_mm"] = Mm(zero.X, zero.Y);
                row["at_mm"] = Mm(zero.X + ordinate.ZeroLineDirection.X * ordinate.ZeroLineLength, zero.Y + ordinate.ZeroLineDirection.Y * ordinate.ZeroLineLength);
                row["points_mm"] = new JsonArray(ordinate.DimensionAnchors.Select(anchor => (JsonNode?)AnchorOnPage(ui, page, anchor)).ToArray());
                break;
            case RadialDimensionDocumentItem radial when radial.TargetAnchor is { } radialAnchor:
                // target_mm is the requested point on the arc; the leader runs from the arc centre to at_mm (Altium's placement).
                row["target_mm"] = Mm(radialAnchor.AnchorPoint.X, radialAnchor.AnchorPoint.Y);
                if (ArcOnPage(ui, page, radialAnchor) is { } arc)
                    row["at_mm"] = Mm(arc.Center.X + radial.Leader.X, arc.Center.Y + radial.Leader.Y);
                row["value"] = radial.ValueMode == AltiumEnum.Value<RadialDimensionValueMode>("Diameter") ? "diameter" : "radius";
                break;
            case AngularDimensionDocumentItem angular when angular.LineAnchor1 is { } line1Anchor && angular.LineAnchor2 is { } line2Anchor:
                // line1_mm/line2_mm are the requested points on the lines; the text point is an offset from their intersection.
                row["line1_mm"] = Mm(line1Anchor.AnchorPoint.X, line1Anchor.AnchorPoint.Y);
                row["line2_mm"] = Mm(line2Anchor.AnchorPoint.X, line2Anchor.AnchorPoint.Y);
                if (LineOnPage(ui, page, line1Anchor) is { } line1 && LineOnPage(ui, page, line2Anchor) is { } line2 && Intersection(line1, line2) is { } corner)
                    row["at_mm"] = Mm(corner.X + angular.TextLocation.X, corner.Y + angular.TextLocation.Y);
                break;
            case CenterMarkDocumentItem mark when mark.TargetAnchor is { } anchor:
                row["at_mm"] = Mm(anchor.AnchorPoint.X, anchor.AnchorPoint.Y);
                break;
            case DatumFeatureDocumentItem datum:
                if (datum.TargetAnchor is { } datumAnchor)
                    row["at_mm"] = Mm(datumAnchor.AnchorPoint.X, datumAnchor.AnchorPoint.Y);
                row["label"] = datum.Label ?? "";
                break;
            case SurfaceFinishDocumentItem finish:
                // Altium keeps a free-standing finish's position in FreePoint; the target anchor may not survive a reopen.
                var finishAt = finish.TargetAnchor is { } finishAnchor ? finishAnchor.AnchorPoint : finish.FreePoint;
                row["at_mm"] = Mm(finishAt.X, finishAt.Y);
                row["label"] = finish.FirstRequirement ?? "";
                break;
            case CalloutDocumentItem callout when callout.TargetAnchors is { Count: > 0 } calloutTargets:
                // The tag sits at the target's point plus the leader (Altium's CalloutDrawingItemCreator).
                var calloutTarget = calloutTargets.GetAnchor(0).AnchorPoint;
                row["target_mm"] = Mm(calloutTarget.X, calloutTarget.Y);
                row["at_mm"] = Mm(calloutTarget.X + callout.Leader.X, calloutTarget.Y + callout.Leader.Y);
                row["text"] = calloutTargets.GetSource(0)?.CustomText ?? "";
                break;
            case FeatureControlFrameDocumentItem frame:
                // The frame sits at the target's point (FreePoint when the anchor is gone) shifted by FrameShift.
                var frameTarget = frame.TargetAnchor is { } frameAnchor ? frameAnchor.AnchorPoint : frame.FreePoint;
                row["target_mm"] = Mm(frameTarget.X, frameTarget.Y);
                row["at_mm"] = Mm(frameTarget.X + frame.FrameShift.X, frameTarget.Y + frame.FrameShift.Y);
                row["rows"] = new JsonArray(frame.Rows.Select(frameRow => (JsonNode?)new JsonObject
                {
                    ["symbol"] = FcfSymbolName(frameRow.Symbol),
                    ["tolerance"] = frameRow.Tolerance ?? "",
                    ["datum1"] = frameRow.Datum1 ?? "",
                    ["datum2"] = frameRow.Datum2 ?? "",
                    ["datum3"] = frameRow.Datum3 ?? "",
                }).ToArray());
                break;
        }
    }

    /// <summary>A feature control frame symbol's spec name (DraftsmanDrawingCore.FcfSymbols), else Altium's name.</summary>
    private static string FcfSymbolName(ControlFrameSymbol symbol)
    {
        var name = symbol.ToString();
        return DraftsmanDrawingCore.FcfSymbols.FirstOrDefault(entry => entry.Altium == name).Name ?? name;
    }

    /// <summary>An anchor's page point: a snapped anchor through its target view's renderer (the point follows the view),
    /// else the stored point.</summary>
    private static JsonArray AnchorOnPage(IDrawingDocumentUI ui, DrawingDocumentPage page, SnapAnchor anchor)
    {
        var point = AnchorPointOnPage(ui, page, anchor);
        return Mm(point.X, point.Y);
    }

    [AltiumSurface("SnapAnchorType", "Snap")]
    private static System.Windows.Point AnchorPointOnPage(IDrawingDocumentUI ui, DrawingDocumentPage page, SnapAnchor anchor)
    {
        if (anchor.AnchorType == AltiumEnum.Value<SnapAnchorType>("Snap") && page.Items.FirstOrDefault(value => value.Id == anchor.SnapTargetItemId) is { } target
            && ui.GetPageRenderer(page)?.GetItemRenderer(target)?.GetTransformedSnapToPage(anchor) is { Points: { Length: > 0 } points })
            return new System.Windows.Point(points[0].X + anchor.SnapPointOffset.X, points[0].Y + anchor.SnapPointOffset.Y);
        return anchor.AnchorPoint;
    }

    /// <summary>Binds a linear dimension's page-point anchors to the closest point snap of a board view on its page, the
    /// way Altium's own placement does (snap primitive in the view's content space, target item id, legacy snap id).
    /// Altium renders and exports a dimension only between snapped anchors.
    /// A requested text point (page frame) is stored the way Altium keeps it: as an offset from the end anchor's page point.</summary>
    private static void SnapDimension(Model model, DrawingDocumentPage page, LinearDimensionDocumentItem dimension, System.Windows.Point? at)
    {
        var renderer = model.Ui.GetPageRenderer(page) ?? throw new ApiException(422, "DRAFTSMAN_PAGE_RENDERER_UNAVAILABLE", "Draftsman has no renderer for the dimension's sheet.", new { dimension = dimension.Id });
        dimension.StartAnchor = Snapped(renderer, dimension.Id, dimension.StartAnchor, "start_mm");
        dimension.EndAnchor = Snapped(renderer, dimension.Id, dimension.EndAnchor, "end_mm");
        if (at is { } text && dimension.EndAnchor is { } end)
        {
            var origin = AnchorPointOnPage(model.Ui, page, end);
            dimension.DimensionReferencePoint = new System.Windows.Point(text.X - origin.X, text.Y - origin.Y);
        }
    }

    /// <summary>Binds an ordinate's origin and points to board-view point snaps (as <see cref="SnapDimension"/>) and lays
    /// its zero line the way Altium's placement does: a unit direction from the origin and a length to the text line.</summary>
    private static void SnapOrdinate(Model model, DrawingDocumentPage page, OrdinateDimensionsItem ordinate, System.Windows.Point? at, System.Windows.Point? requestedOrigin)
    {
        var renderer = model.Ui.GetPageRenderer(page) ?? throw new ApiException(422, "DRAFTSMAN_PAGE_RENDERER_UNAVAILABLE", "Draftsman has no renderer for the dimension's sheet.", new { dimension = ordinate.Id });
        ordinate.ZeroDimensionAnchor = Snapped(renderer, ordinate.Id, ordinate.ZeroDimensionAnchor, "origin_mm");
        var anchors = ordinate.DimensionAnchors.ToList();
        // Snapped() returns an anchor that is already a snap unchanged, so a changed reference means a fresh page point.
        var snapped = new List<SnapAnchor>(anchors.Count);
        var changed = false;
        for (var k = 0; k < anchors.Count; k++)
        {
            snapped.Add(Snapped(renderer, ordinate.Id, anchors[k], $"points_mm[{k}]"));
            changed |= !ReferenceEquals(snapped[k], anchors[k]);
        }
        if (changed)
        {
            ClearAnchors(ordinate);
            foreach (var anchor in snapped)
                ordinate.AddAnchor(anchor);
        }
        var origin = AnchorPointOnPage(model.Ui, page, ordinate.ZeroDimensionAnchor);
        if (at is { } text)
        {
            var from = requestedOrigin ?? origin;
            var direction = new System.Windows.Vector(text.X - from.X, text.Y - from.Y);
            if (direction.Length < 1e-9)
                direction = ordinate.ZeroLineDirection.Length > 1e-9 ? ordinate.ZeroLineDirection : new System.Windows.Vector(1, 0);
            direction.Normalize();
            ordinate.ZeroLineDirection = direction;
            ordinate.ZeroLineLength = (text.X - origin.X) * direction.X + (text.Y - origin.Y) * direction.Y;
        }
        else if (ordinate.ZeroLineDirection.Length < 1e-9)
            ordinate.ZeroLineDirection = new System.Windows.Vector(1, 0);
    }

    /// <summary>Binds a radial dimension's target to the closest arc or circle snap (hole, round pad, arc edge) of a board
    /// view, as Altium's RadialDimensionDrawingItemCreator does, and lays its leader from the arc centre (the anchor's
    /// middle point in Altium's SnapAnchorService) to the requested text point, elbow on the side the leader points to.</summary>
    [AltiumSurface("RadialDimensionElbowPosition", "Right")]
    [AltiumSurface("RadialDimensionElbowPosition", "Left")]
    private static void SnapRadial(Model model, DrawingDocumentPage page, RadialDimensionDocumentItem radial, System.Windows.Point? at)
    {
        var renderer = model.Ui.GetPageRenderer(page) ?? throw new ApiException(422, "DRAFTSMAN_PAGE_RENDERER_UNAVAILABLE", "Draftsman has no renderer for the dimension's sheet.", new { dimension = radial.Id });
        radial.TargetAnchor = Snapped(renderer, radial.Id, radial.TargetAnchor, "target_mm", "Arc");
        if (at is not { } text)
            return;
        var arc = ArcOnPage(model.Ui, page, radial.TargetAnchor) ?? throw new ApiException(422, "DRAFTSMAN_ANCHOR_NOT_FOUND", "The radial dimension's arc snap has no arc on the page.", new { item = radial.Id });
        var leader = new System.Windows.Vector(text.X - arc.Center.X, text.Y - arc.Center.Y);
        radial.Leader = leader;
        radial.ElbowPosition = (leader.X >= 0 ? AltiumEnum.Value<RadialDimensionElbowPosition>("Right") : AltiumEnum.Value<RadialDimensionElbowPosition>("Left"));
    }

    /// <summary>Binds an angular dimension's two anchors to line snaps (outline or cutout edges) of a board view, as
    /// Altium's AngularDimensionDrawingItemCreator does, and lays its text point as an offset from the lines' intersection.
    /// As in Altium's AngularDimensionsService, a sector is the sign pair of a point in the basis of the two line
    /// directions at the intersection: the target sector (the measured angle) is the one holding the text point, the
    /// selection sector the one holding the midpoint of the two picked points.</summary>
    private static void SnapAngular(Model model, DrawingDocumentPage page, AngularDimensionDocumentItem angular, System.Windows.Point? at)
    {
        var renderer = model.Ui.GetPageRenderer(page) ?? throw new ApiException(422, "DRAFTSMAN_PAGE_RENDERER_UNAVAILABLE", "Draftsman has no renderer for the dimension's sheet.", new { dimension = angular.Id });
        angular.LineAnchor1 = Snapped(renderer, angular.Id, angular.LineAnchor1, "line1_mm", "Line");
        angular.LineAnchor2 = Snapped(renderer, angular.Id, angular.LineAnchor2, "line2_mm", "Line");
        if (at is not { } text)
            return;
        var line1 = LineOnPage(model.Ui, page, angular.LineAnchor1) ?? throw new ApiException(422, "DRAFTSMAN_ANCHOR_NOT_FOUND", "The angular dimension's line1_mm snap has no line on the page.", new { item = angular.Id });
        var line2 = LineOnPage(model.Ui, page, angular.LineAnchor2) ?? throw new ApiException(422, "DRAFTSMAN_ANCHOR_NOT_FOUND", "The angular dimension's line2_mm snap has no line on the page.", new { item = angular.Id });
        var corner = Intersection(line1, line2) ?? throw new ApiException(422, "DRAFTSMAN_ANGULAR_LINES_PARALLEL", "The angular dimension's two lines are parallel; pick two lines that meet.",
            new { item = angular.Id, line1_mm = new[] { Mm(line1[0].X, line1[0].Y), Mm(line1[1].X, line1[1].Y) }, line2_mm = new[] { Mm(line2[0].X, line2[0].Y), Mm(line2[1].X, line2[1].Y) } });
        var picked = new System.Windows.Point((angular.LineAnchor1.AnchorPoint.X + angular.LineAnchor2.AnchorPoint.X) / 2, (angular.LineAnchor1.AnchorPoint.Y + angular.LineAnchor2.AnchorPoint.Y) / 2);
        angular.SelectionSector = Sector(picked, line1, line2, corner);
        angular.TextLocation = new System.Windows.Vector(text.X - corner.X, text.Y - corner.Y);
        angular.TargetSector = Sector(text, line1, line2, corner);
    }

    /// <summary>The two page points of a line-snapped anchor (through its target view's renderer), else null.</summary>
    [AltiumSurface("SnapAnchorType", "Snap")]
    private static System.Windows.Point[]? LineOnPage(IDrawingDocumentUI ui, DrawingDocumentPage page, SnapAnchor anchor)
    {
        if (anchor.AnchorType != AltiumEnum.Value<SnapAnchorType>("Snap") || page.Items.FirstOrDefault(value => value.Id == anchor.SnapTargetItemId) is not { } target)
            return null;
        return ui.GetPageRenderer(page)?.GetItemRenderer(target)?.GetTransformedSnapToPage(anchor)?.Points is { Length: 2 } points ? points : null;
    }

    /// <summary>The intersection of two infinite lines, null when they are parallel.</summary>
    private static System.Windows.Point? Intersection(System.Windows.Point[] line1, System.Windows.Point[] line2)
    {
        var d1 = line1[1] - line1[0];
        var d2 = line2[1] - line2[0];
        var det = d1.X * d2.Y - d1.Y * d2.X;
        if (Math.Abs(det) < 1e-9 * Math.Max(1, d1.Length * d2.Length))
            return null;
        var w = line2[0] - line1[0];
        var t = (w.X * d2.Y - w.Y * d2.X) / det;
        return line1[0] + t * d1;
    }

    /// <summary>Altium's sector of a point: the signs of its coordinates in the basis of the two unit line directions at
    /// the intersection (a zero coordinate counts as negative, as in AngularDimensionsService.GetSectorForPoint).</summary>
    private static AngularDimensionSector Sector(System.Windows.Point point, System.Windows.Point[] line1, System.Windows.Point[] line2, System.Windows.Point corner)
    {
        var u1 = line1[1] - line1[0];
        u1.Normalize();
        var u2 = line2[1] - line2[0];
        u2.Normalize();
        var d = point - corner;
        var det = u1.X * u2.Y - u1.Y * u2.X;
        var a = (d.X * u2.Y - d.Y * u2.X) / det;
        var b = (u1.X * d.Y - u1.Y * d.X) / det;
        return new AngularDimensionSector { XSign = a > 0 ? 1 : -1, YSign = b > 0 ? 1 : -1 };
    }

    /// <summary>The page arc of an arc-snapped anchor (through its target view's renderer), else null.</summary>
    [AltiumSurface("SnapAnchorType", "Snap")]
    private static DrawingSnapPrimitiveArc? ArcOnPage(IDrawingDocumentUI ui, DrawingDocumentPage page, SnapAnchor anchor)
    {
        if (anchor.AnchorType != AltiumEnum.Value<SnapAnchorType>("Snap") || page.Items.FirstOrDefault(value => value.Id == anchor.SnapTargetItemId) is not { } target)
            return null;
        return ui.GetPageRenderer(page)?.GetItemRenderer(target)?.GetTransformedSnapToPage(anchor)?.Arc;
    }

    /// <summary>Altium's RemoveAnchor never removes the first anchor (index > 0 check); RemoveDuplicatedAnchors drops every
    /// anchor equal to the zero anchor at any index, so each anchor is cleared through it and the zero anchor restored.</summary>
    private static void ClearAnchors(OrdinateDimensionsItem ordinate)
    {
        var zero = ordinate.ZeroDimensionAnchor;
        foreach (var anchor in ordinate.DimensionAnchors.ToList())
        {
            ordinate.ZeroDimensionAnchor = anchor;
            ordinate.RemoveDuplicatedAnchors();
        }
        ordinate.ZeroDimensionAnchor = zero;
    }

    [AltiumSurface("SnapAnchorType", "Snap")]
    [AltiumSurface("DrawingSnapType", "Point")]
    [AltiumSurface("DrawingSnapType", "Arc")]
    [AltiumSurface("DrawingSnapType", "Line")]
    private static SnapAnchor Snapped(IDrawingPageRenderer renderer, int id, SnapAnchor? anchor, string field, string snapType = "Point")
    {
        if (anchor is null || anchor.AnchorType == AltiumEnum.Value<SnapAnchorType>("Snap"))
            return anchor!;
        var pointType = snapType switch { "Arc" => AltiumEnum.Value<DrawingSnapType>("Arc"), "Line" => AltiumEnum.Value<DrawingSnapType>("Line"), _ => AltiumEnum.Value<DrawingSnapType>("Point") };
        var isPoint = snapType == "Point";
        var at = anchor.AnchorPoint;
        var snap = renderer.GetClosestSnap(at, Dip(JsonValue.Create(DraftsmanDrawingCore.SnapDistanceMm)!), item => item is BoardViewBase, (_, value) => value.SnapType == pointType, _ => 0, out var target, out var result);
        var onPage = result?.ExtendedResult ?? snap;
        if (onPage is null || (isPoint && onPage.Points is not { Length: > 0 }) || target?.DrawingItem is null)
        {
            // The closest point snap anywhere on the sheet, so the caller can correct the point in one step.
            var nearest = renderer.GetClosestSnap(at, Dip(JsonValue.Create(1000d)!), item => item is BoardViewBase, (_, value) => value.SnapType == pointType, _ => 0, out _, out var nearestResult);
            var nearestOnPage = nearestResult?.ExtendedResult ?? nearest;
            var what = isPoint ? "snap point (outline vertex, pad or hole centre)" : snapType == "Line" ? "line (straight outline or cutout edge)" : "arc or circle edge (hole, round pad, arc outline)";
            throw new ApiException(422, "DRAFTSMAN_ANCHOR_NOT_FOUND", $"No board-view {what} within {DraftsmanDrawingCore.SnapDistanceMm} mm of the dimension's {field}; place it on a board view on the same sheet.",
                new { item = id, field, at_mm = Mm(at.X, at.Y), nearest_mm = nearestOnPage is { Points.Length: > 0 } ? Mm(nearestOnPage.Points[0].X, nearestOnPage.Points[0].Y) : null });
        }
        var content = target.GetTransformedSnapToItemContent(onPage);
        return new SnapAnchor
        {
            AnchorType = AltiumEnum.Value<SnapAnchorType>("Snap"),
            Snap = content,
            SnapTargetItemId = target.DrawingItem.Id,
            UnparsedSnapId = target.GetOldSnapId(content),
            // An arc or line anchor keeps the requested point on the arc or line (Altium measures from the arc, not from this point).
            AnchorPoint = isPoint ? onPage.Points[0] : at,
        };
    }

    [AltiumSurface("SnapAnchorType", "PointOnPage")]
    private static SnapAnchor PagePoint(JsonNode at) => new() { AnchorType = AltiumEnum.Value<SnapAnchorType>("PointOnPage"), AnchorPoint = new System.Windows.Point(Dip(at[0]!), Dip(at[1]!)) };

    private static JsonArray Mutate(IClient client, Input input, JsonArray operations, int faultAfter)
    {
        var applied = new JsonArray();
        var count = 0;
        foreach (var operation in operations.OfType<JsonObject>().Where(value => value["op"]!.GetValue<string>() == "create_document"))
        {
            ProjectScaffoldActions.CreateNativeDocument(client, "PcbDrawing", "PcbDrawing", input.Path);
            var projectPath = operation["project_path"]!.GetValue<string>();
            OutJobActions.AddDocuments(client, JsonSerializer.SerializeToElement(new { project_path = projectPath, paths = new[] { input.Path }, expected_project_sha256 = FileSha256.Hex(projectPath) }, JsonOptions.Default));
            applied.Add(new JsonObject { { "op", "create_document" } });
            Fault(++count, faultAfter);
        }
        Step("open", "opening the drawing");
        var model = Open(client, input.Path);
        var added = new List<(DrawingDocumentItem Item, JsonObject Entry)>();
        var dimensions = new List<(DrawingDocumentPage Page, LinearDimensionDocumentItem Item, System.Windows.Point? At)>();
        var sourced = new List<(DrawingDocumentPage Page, DrawingDocumentItem Item, JsonObject Values)>();
        var ordinates = new List<(DrawingDocumentPage Page, OrdinateDimensionsItem Item, System.Windows.Point? At, System.Windows.Point? Origin)>();
        var radials = new List<(DrawingDocumentPage Page, RadialDimensionDocumentItem Item, System.Windows.Point? At)>();
        var angulars = new List<(DrawingDocumentPage Page, AngularDimensionDocumentItem Item, System.Windows.Point? At)>();
        foreach (var operation in operations.OfType<JsonObject>())
        {
            var op = operation["op"]!.GetValue<string>();
            AutomationModule.ReportActivity("draftsman." + op, $"Draftsman drawing operation {count + 1}/{operations.Count}: {op}", count, operations.Count, new { native_api = "metadata-public PcbDrawing model", path = input.Path });
            switch (op)
            {
                case "create_document":
                    continue;
                case "bind_source":
                {
                    var pcb = operation["pcb_path"]!.GetValue<string>();
                    _ = IClientHelper.GetDocumentByPath(client, pcb) ?? IClientHelper.OpenDocument(client, "PCB", pcb) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", pcb);
                    model.Document.SourceDocumentName = pcb;
                    model.Actions.UpdateBoard();
                    if (model.Document.BoardReference is null)
                        throw new ApiException(422, "DRAFTSMAN_BOARD_REFERENCE_UNAVAILABLE", "UpdateBoard left no board reference.", new { pcb });
                    break;
                }
                case "add_page":
                    // A new document already carries Altium's first sheet: add pages only up to the wanted count, through
                    // Altium's own Add Sheet (it gives the sheet its size; a bare DrawingDocumentPage has none, and generated
                    // tables on it then fail with "Width and Height must be non-negative"). It inserts after the current sheet.
                    while (model.Document.Pages.Count < operation["page"]!.GetValue<int>())
                    {
                        Current(model, model.Document.Pages[^1]);
                        model.Actions.AddPage();
                    }
                    break;
                case "set_sheet_template":
                    SheetTemplate(client, model, Page(model, operation), operation["template"]!.GetValue<string>());
                    break;
                case "add_item":
                {
                    var page = Page(model, operation);
                    var item = Construct(model.Document, operation["kind"]!.GetValue<string>());
                    Set(item, operation);
                    if (item is BoardDetailView or SectionViewBase)
                    {
                        Bind(page, item, operation);
                        sourced.Add((page, item, operation));
                    }
                    var unset = Unset(item);
                    if (item is BoardViewBase boardView)
                        // A projection view has no ProjectionInfo before UpdateBoard: never read its bounds directly here.
                        unset.Add(Frame(boardView) is { } frame ? $"frame: {frame} size {item.Size}" : $"frame: set after UpdateBoard, size {item.Size}");
                    page.Items.Add(item);
                    if (item is LinearDimensionDocumentItem addedDimension)
                        dimensions.Add((page, addedDimension, TextPoint(operation)));
                    if (item is OrdinateDimensionsItem addedOrdinate)
                        ordinates.Add((page, addedOrdinate, TextPoint(operation), OriginPoint(operation)));
                    if (item is RadialDimensionDocumentItem addedRadial)
                        radials.Add((page, addedRadial, TextPoint(operation)));
                    if (item is AngularDimensionDocumentItem addedAngular)
                        angulars.Add((page, addedAngular, TextPoint(operation)));
                    var entry = operation.DeepClone().AsObject();
                    entry["unset_public_properties"] = unset;
                    applied.Add(entry);
                    added.Add((item, entry));
                    Fault(++count, faultAfter);
                    continue;
                }
                case "update_item":
                {
                    var page = Page(model, operation);
                    var id = operation["id"]!.GetValue<int>();
                    var item = page.Items.FirstOrDefault(value => value.Id == id) ?? throw new ApiException(409, "DRAFTSMAN_ITEM_NOT_FOUND", id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    Set(item, operation["set"]!.AsObject());
                    if (item is BoardDetailView or SectionViewBase)
                    {
                        Bind(page, item, operation["set"]!.AsObject());
                        sourced.Add((page, item, operation["set"]!.AsObject()));
                    }
                    if (item is LinearDimensionDocumentItem updatedDimension && (operation["set"]!["start_mm"] is not null || operation["set"]!["end_mm"] is not null || operation["set"]!["at_mm"] is not null))
                        dimensions.Add((page, updatedDimension, TextPoint(operation["set"]!.AsObject())));
                    if (item is OrdinateDimensionsItem updatedOrdinate)
                        ordinates.Add((page, updatedOrdinate, TextPoint(operation["set"]!.AsObject()), OriginPoint(operation["set"]!.AsObject())));
                    if (item is RadialDimensionDocumentItem updatedRadial)
                        radials.Add((page, updatedRadial, TextPoint(operation["set"]!.AsObject())));
                    if (item is AngularDimensionDocumentItem updatedAngular)
                        angulars.Add((page, updatedAngular, TextPoint(operation["set"]!.AsObject())));
                    break;
                }
                case "remove_item":
                {
                    // Explicit removal by readback id through the native page model (the item's own page collection);
                    // the plan checked id, kind and if_hash, apply checks them again against the open document.
                    var page = Page(model, operation);
                    var id = operation["id"]!.GetValue<int>();
                    var removed = page.Items.FirstOrDefault(value => value.Id == id) ?? throw new ApiException(409, "DRAFTSMAN_ITEM_NOT_FOUND", id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    var kind = operation["kind"]!.GetValue<string>();
                    if (removed.OriginatedFromTemplate || KindOf(removed) != kind)
                        throw new ApiException(409, "DRAFTSMAN_REMOVE_KIND_MISMATCH", "The item with this id is not of the planned kind.", new { id, kind, actual = KindOf(removed) });
                    if (!page.Items.Remove(removed))
                        throw new ApiException(422, "DRAFTSMAN_REMOVE_FAILED", "The page kept the item.", new { id, kind });
                    break;
                }
                default:
                    throw new ApiException(422, "DRAFTSMAN_DRAWING_OPERATION_UNKNOWN", op);
            }
            applied.Add(operation.DeepClone());
            Fault(++count, faultAfter);
        }
        // UpdateBoard reads the bound board from its open PCB document.
        Step("open_pcb", "opening the bound PCB");
        if (model.Document.SourceDocumentName is { Length: > 0 } source && File.Exists(source))
            _ = IClientHelper.GetDocumentByPath(client, source) ?? IClientHelper.OpenDocument(client, "PCB", source) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", source);
        Step("update_board", "UpdateBoard");
        try { model.Actions.UpdateBoard(); }
        catch (Exception error) when (error.GetType().Name == "InformationMessageException" && error.Message.Contains("is not available", StringComparison.OrdinalIgnoreCase))
        {
            throw new ApiException(409, "DRAFTSMAN_BOARD_PROJECT_NOT_OPEN", "Draftsman cannot reach the bound board because the drawing's project is not open; pass project_path (apply opens it) or call workspace.open_project first.",
                new { source = model.Document.SourceDocumentName, native = error.Message });
        }
        // DRAFT-TABLE-EMPTY: a transmission-line table lists the layer stack's impedance profiles; on a board without
        // any it places a 0 x 0 item that draws nothing, so apply refuses it (and rolls back) instead.
        // Load path (Altium.Designer.PcbDrawing 26.12): UpdateBoard runs the board retrieval synchronously inside a modal
        // progress form and sets Document.BoardData.LayerStack (always non-null, Lines from the layer-stack manager); the
        // item's BoardData is the same repository entry (GetBoardData(item.BoardReference ?? Document.BoardReference)).
        // A null LayerStack therefore means "not loaded", never "no profiles": refuse that separately, never as "none".
        foreach (var (item, _) in added)
            if (item is TransmissionLineTable lineTable)
            {
                if (lineTable.BoardData?.LayerStack is not { } stack)
                    throw new ApiException(422, "DRAFTSMAN_BOARD_DATA_UNAVAILABLE", "UpdateBoard left no layer-stack data for the transmission-line table, so its rows cannot be verified.",
                        new { source = model.Document.SourceDocumentName });
                if ((stack.TransmissionLines?.Lines?.Length ?? 0) == 0)
                    throw new ApiException(422, "DRAFTSMAN_TRANSMISSION_LINES_NONE", "The bound board's layer stack has no impedance profiles, so a transmission-line table has no rows; add an impedance profile to the board first.",
                        new { source = model.Document.SourceDocumentName });
            }
        if (added.Count > 0)
            Step("finish_items", $"finishing {added.Count} new item(s)");
        foreach (var (item, entry) in added)
        {
            Finish(model.Document, item, entry);
            // Altium's own placement gives a new component view its display settings (shown, colour, geometry source,
            // reference marker) from the Draftsman preferences once the view knows its component; without them it draws nothing.
            if (item is ComponentView component)
                component.InitializeComponentSettings(DraftsmanServices(client).Resolve<IPreferencesService>());
        }
        if (sourced.Count > 0)
        {
            // The source views draw their board (and so their content frame) once the board is loaded and laid out.
            Step("source_areas", "placing detail areas and cutting lines");
            System.Windows.Forms.Application.DoEvents();
            foreach (var (page, item, values) in sourced)
                Sourced(model, page, item, values);
        }
        if (dimensions.Count > 0 || ordinates.Count > 0 || radials.Count > 0 || angulars.Count > 0)
        {
            // Board views draw their geometry (and so their snap points) once the board is loaded and laid out.
            Step("snap_dimensions", "snapping dimensions");
            System.Windows.Forms.Application.DoEvents();
            foreach (var (page, dimension, at) in dimensions)
                SnapDimension(model, page, dimension, at);
            foreach (var (page, ordinate, at, origin) in ordinates)
                SnapOrdinate(model, page, ordinate, at, origin);
            foreach (var (page, radial, at) in radials)
                SnapRadial(model, page, radial, at);
            foreach (var (page, angular, at) in angulars)
                SnapAngular(model, page, angular, at);
        }
        // The document opens on its first sheet again.
        Current(model, model.Document.Pages[0]);
        model.Document.IsModified = true;
        model.ServerDocument.SetModified(true);
        Step("save", "saving the drawing");
        if (!Etch.ProviderData.RestartRollbackCore.Sealed(model.ServerDocument.DoSafeFileSave("")))
            throw new ApiException(422, "DRAFTSMAN_SAVE_REJECTED", input.Path);
        Step("close", "closing the drawing");
        Close(client, input.Path);
        return applied;
    }

    /// <summary>Public properties of a constructed item that are still unset (null references, empty or non-finite
    /// geometry) before it is added: the state Altium's own placement would have filled. Read through public getters
    /// only; a getter that throws is reported as such.</summary>
    private static JsonArray Unset(DrawingDocumentItem item)
    {
        var unset = new JsonArray();
        foreach (var property in item.GetType().GetProperties().OrderBy(value => value.Name, StringComparer.Ordinal))
        {
            if (!property.CanRead || property.GetIndexParameters().Length != 0 || property.GetMethod is not { IsPublic: true, IsStatic: false })
                continue;
            object? value;
            try { value = property.GetValue(item); }
            catch (Exception error) { unset.Add($"{property.Name}: throws {(error.InnerException ?? error).GetType().Name}"); continue; }
            var problem = value switch
            {
                null when !property.PropertyType.IsValueType => "null",
                double number when double.IsNaN(number) || double.IsInfinity(number) || number < 0 => number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                System.Windows.Size size when size.IsEmpty || size.Width <= 0 || size.Height <= 0 => size.IsEmpty ? "empty" : $"{size.Width}x{size.Height}",
                System.Collections.IEnumerable sequence and not string when !sequence.Cast<object?>().Any() => "empty",
                _ => null
            };
            if (problem is not null)
                unset.Add($"{property.Name}: {problem}");
        }
        return unset;
    }

    private static int ExportPdf(IClient client, string path, string pdfPath)
    {
        var phase = "open";
        Model? model = null;
        string? pcbOpenedHere = null;
        try
        {
            model = Open(client, path);
            var wasModified = model.ServerDocument.GetModified();
            // Board views draw from the bound board: its PCB is opened for the export and closed again.
            phase = "open-source-pcb";
            if (model.Document.SourceDocumentName is { Length: > 0 } source && File.Exists(source) && IClientHelper.GetDocumentByPath(client, source) is null)
            {
                _ = IClientHelper.OpenDocument(client, "PCB", source);
                pcbOpenedHere = source;
            }
            // A drawing this export opened is refreshed from its board (in memory only: it is closed unsaved below and its
            // bytes are hash-checked by the caller), so its views are not drawn from an empty board cache.
            var refreshed = false;
            if (model.OpenedHere && model.Document.SourceDocumentName is { Length: > 0 })
            {
                phase = "update-board";
                try { model.Actions.UpdateBoard(); }
                catch (Exception error) when (error.GetType().Name == "InformationMessageException" && error.Message.Contains("is not available", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ApiException(409, "DRAFTSMAN_BOARD_PROJECT_NOT_OPEN", "Draftsman cannot reach the bound board because the drawing's project is not open; open it (workspace.open_project) before the export.",
                        new { source = model.Document.SourceDocumentName, native = error.Message });
                }
                refreshed = true;
            }
            // Altium's dimension renderer dereferences the snap target of both anchors: a dimension between free sheet
            // points throws during the export. Refuse such a drawing before anything is written.
            phase = "precheck";
            var unanchored = model.Document.Pages.SelectMany(page => page.Items.OfType<LinearDimensionDocumentItem>())
                .Where(dimension => dimension.StartAnchor?.Snap is null || dimension.EndAnchor?.Snap is null).Select(dimension => dimension.Id).ToArray();
            if (unanchored.Length > 0)
                throw new ApiException(422, "DRAFTSMAN_EXPORT_UNANCHORED_DIMENSION", "The drawing has linear dimensions between free sheet points; Altium cannot render them, so nothing is exported.", new { path, item_ids = unanchored });
            phase = "export-pdf";
            model.Actions.ExportDocumentToPdfSilent(pdfPath);
            if (!refreshed && !wasModified && model.ServerDocument.GetModified())
                throw new ApiException(422, "DRAFTSMAN_EXPORT_DIRTIED_DOCUMENT", path);
            return model.Document.Pages.Count;
        }
        catch (Exception error) when (error is not ApiException)
        {
            // Never leave a half-written PDF behind a failed export.
            try { if (File.Exists(pdfPath)) File.Delete(pdfPath); } catch (IOException) { }
            var root = error.GetBaseException();
            throw new ApiException(422, "DRAFTSMAN_EXPORT_FAILED", "Draftsman PDF export failed; no PDF was kept.", new
            {
                phase,
                error = root.Message,
                exception = root.GetType().FullName,
                at = (root.StackTrace ?? error.StackTrace)?.Split('\n').Take(8).Select(line => line.Trim()).ToArray()
            });
        }
        finally
        {
            if (model is { OpenedHere: true })
                Close(client, path);
            if (pcbOpenedHere is not null)
                Close(client, pcbOpenedHere);
        }
    }

    /// <summary>Applies a Draftsman sheet template (*.DwsDot) to one sheet the way the sheet Properties panel does: the
    /// template's sheet properties (size, margins, zones, template name), then its title block items and parameters,
    /// through Altium's own template and sheet services.</summary>
    private static void SheetTemplate(IClient client, Model model, DrawingDocumentPage page, string template)
    {
        if (!File.Exists(template))
            throw new ApiException(422, "DRAFTSMAN_TEMPLATE_NOT_FOUND", "The sheet template file does not exist on the Altium host.", new { template });
        var services = DraftsmanServices(client);
        var templates = services.Resolve<ITemplateService>();
        var properties = templates.GetSheetPropertiesFromTemplate(template)
            ?? throw new ApiException(422, "DRAFTSMAN_TEMPLATE_INVALID", "Altium could not read a sheet from the template.", new { template });
        services.Resolve<ISheetPropertiesService>().ApplySheetPropertiesToPage(properties, page);
        templates.ApplySheetTemplateToPage(page, template, true);
        if (!string.Equals(page.SheetProperties.TemplateFileName, template, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(422, "DRAFTSMAN_TEMPLATE_NOT_APPLIED", "The sheet does not report the template after applying it.", new { template, reported = page.SheetProperties.TemplateFileName });
    }

    /// <summary>The sheet an operation works on, made the document's current sheet first as Altium's own placement does.</summary>
    private static DrawingDocumentPage Page(Model model, JsonObject operation)
    {
        var index = operation["page"]!.GetValue<int>();
        var page = index >= 1 && index <= model.Document.Pages.Count ? model.Document.Pages[index - 1] : throw new ApiException(422, "DRAFTSMAN_PAGE_OUT_OF_RANGE", index.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Current(model, page);
        return page;
    }

    private static void Current(Model model, DrawingDocumentPage page)
    {
        if (ReferenceEquals(model.Document.CurrentPage, page))
            return;
        model.Document.CurrentPage = page;
        System.Windows.Forms.Application.DoEvents();
    }

    private static DrawingDocumentItem Construct(DrawingDocument document, string kind)
    {
        var board = document.BoardReference;
        if (kind is not ("note" or "table") && !DraftsmanDrawingCore.Annotations.Contains(kind) && board is null)
            throw new ApiException(422, "DRAFTSMAN_BOARD_REFERENCE_UNAVAILABLE", "A board view needs a bound source PCB.", new { kind });
        DrawingDocumentItem item = kind switch
        {
            "assembly-view" => new BoardAssemblyView(document, board!),
            "fabrication-view" => new BoardFabricationView(document, board!),
            "bom" => new BillOfMaterialsView(document, board!),
            "note" => NewNote(document),
            "drill-table" => new DrillTableBoardView(document, board!),
            "drill-view" => new DrillViewView(document, board!),
            "layer-stack-legend" => new LayerStackLegendView(document, board!),
            "transmission-line-table" => new TransmissionLineTable(document, board!),
            "wiring-list" => new WiringList(document, board!),
            "connection-table" => new ConnectionTable(document, board!),
            "table" => new TableItem(document),
            "realistic-view" => new BoardRealisticView(document, board!),
            "projection-view" => new BoardProjectionView(document, board!),
            "component-view" => new ComponentView(document, board!),
            "detail-view" => new BoardDetailView(document, board!),
            "section-view" => new BoardSectionView(document, board!),
            "linear-dimension" => new LinearDimensionDocumentItem(document),
            "ordinate-dimension" => new OrdinateDimensionsItem(document),
            "radial-dimension" => new RadialDimensionDocumentItem(document),
            "angular-dimension" => new AngularDimensionDocumentItem(document),
            "center-mark" => new CenterMarkDocumentItem(document),
            "datum-feature" => new DatumFeatureDocumentItem(document),
            "surface-finish" => new SurfaceFinishDocumentItem(document),
            "callout" => new CalloutDocumentItem(document),
            "fcf" => new FeatureControlFrameDocumentItem(document),
            _ => throw new ApiException(422, "DRAFTSMAN_ITEM_KIND_UNSUPPORTED", kind)
        };
        Defaults(document, item);
        return item;
    }

    /// <summary>The style state Altium's own placement gives a new item and the public constructors leave unset (seen live
    /// as null public properties): line styles from the document's line presets, the document scale, component display
    /// defaults from the document font, and a frame measured from the board side the view shows. Without them the
    /// board views raise Altium error dialogs when they render.</summary>
    private static void Defaults(DrawingDocument document, DrawingDocumentItem item)
    {
        if (item is BoardViewBase view && view.Scale is null)
            view.Scale = document.DocumentOptions.Scale;
        switch (item)
        {
            case BoardAssemblyView assembly:
                assembly.BoardShapeLineStyle ??= DefaultLine(document);
                assembly.ComponentLineStyle ??= DefaultLine(document);
                assembly.Variant ??= document.DocumentOptions.AssemblyVariant ?? "";
                assembly.DefaultComponentDispalySettings ??= new ComponentDisplaySettings("", "")
                {
                    ShowComponent = true,
                    ShowDesignator = true,
                    // Designators inside small parts: a reduced document font, not the full sheet text size.
                    FontStyle = new Altium.Designer.PcbDrawing.Contracts.FontStyle(document.DocumentOptions.FontStyle, 0.4),
                    Color = System.Windows.Media.Colors.Black,
                    DesignatorColor = System.Windows.Media.Colors.Black
                };
                break;
            case TableItem table when table.TextColor == default:
                table.TextColor = System.Windows.Media.Colors.Black;
                break;
            case NoteDocumentItem note when note.Width <= 0:
                // A note wraps its lines at its width; Altium's placement starts it at a readable width.
                note.Width = 120d * 96d / 25.4d;
                break;
            case DrillTableBoardView drillTable:
                drillTable.UpdateColumns();
                break;
            case BoardProjectionView projection:
                projection.BoardShapeLineStyle ??= DefaultLine(document);
                projection.Variant ??= document.DocumentOptions.AssemblyVariant ?? "";
                break;
            case ComponentView component:
                component.BoardShapeLineStyle ??= DefaultLine(document);
                component.ComponentLineStyle ??= DefaultLine(document);
                component.DesignatorFontStyle ??= new Altium.Designer.PcbDrawing.Contracts.FontStyle(document.DocumentOptions.FontStyle, 0.4);
                break;
            case BoardRealisticView realistic:
                realistic.Variant ??= document.DocumentOptions.AssemblyVariant ?? "";
                break;
            case DimensionDocumentItemBase dimension:
                dimension.DimensionLineStyle ??= DefaultLine(document);
                dimension.ExtensionLineStyle ??= DefaultLine(document);
                // Altium's renderer dereferences the arrow style: an item without one throws on page add.
                dimension.ArrowStyle ??= DefaultArrow();
                dimension.FontStyle ??= document.DocumentOptions.FontStyle;
                dimension.UseDocumentFont = true;
                if (dimension.TextColor == default)
                    dimension.TextColor = System.Windows.Media.Colors.Black;
                // The ordinate renderer measures every value's tolerance text with the tolerance font: none throws on apply.
                dimension.ToleranceFontStyle ??= document.DocumentOptions.FontStyle;
                dimension.ToleranceUseDocumentFont = true;
                if (dimension.ToleranceTextColor == default)
                    dimension.ToleranceTextColor = System.Windows.Media.Colors.Black;
                break;
            case CenterMarkDocumentItem mark:
                mark.LineStyle ??= DefaultLine(document);
                break;
            case DatumFeatureDocumentItem datum:
                datum.SymbolLineStyle ??= DefaultLine(document);
                datum.ExtensionLineStyle ??= DefaultLine(document);
                datum.ArrowStyle ??= DefaultArrow();
                datum.Font ??= document.DocumentOptions.FontStyle;
                datum.UseDocumentFontForText = true;
                if (datum.TextColor == default)
                    datum.TextColor = System.Windows.Media.Colors.Black;
                break;
            case SurfaceFinishDocumentItem finish:
                finish.SymbolLineStyle ??= DefaultLine(document);
                finish.ExtensionLineStyle ??= DefaultLine(document);
                finish.ArrowStyle ??= DefaultArrow();
                finish.Font ??= document.DocumentOptions.FontStyle;
                finish.UseDocumentFontForText = true;
                if (finish.TextColor == default)
                    finish.TextColor = System.Windows.Media.Colors.Black;
                break;
            case CalloutDocumentItem callout:
                callout.LineStyle ??= DefaultLine(document);
                callout.BorderLineStyle ??= DefaultLine(document);
                callout.ArrowStyle ??= DefaultArrow();
                callout.FontStyle ??= document.DocumentOptions.FontStyle;
                callout.UseDocumentFont = true;
                if (callout.TextColor == default)
                    callout.TextColor = System.Windows.Media.Colors.Black;
                break;
            case FeatureControlFrameDocumentItem frame:
                frame.SymbolLineStyle ??= DefaultLine(document);
                frame.ExtensionLineStyle ??= DefaultLine(document);
                frame.ArrowStyle ??= DefaultArrow();
                frame.Font ??= document.DocumentOptions.FontStyle;
                frame.UseDocumentFontForText = true;
                if (frame.TextColor == default)
                    frame.TextColor = System.Windows.Media.Colors.Black;
                break;
            case BoardFabricationView fabrication:
                fabrication.BoardShapeLineStyle ??= DefaultLine(document);
                fabrication.SimplifiedDrawingLineStyle ??= DefaultLine(document);
                // A fabrication view draws the layers of its active layer: with none set it shows the board outline only.
                // Altium's own placement starts it on the top layer.
                if (fabrication.LayerV7Id == 0)
                {
                    var top = AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer");
                    fabrication.LayerV6Id = (int)top;
                    fabrication.LayerV7Id = new PCB.V7_Layer(top).ID;
                }
                break;
        }
        if (item is not NoteDocumentItem && (item.Size.IsEmpty || item.Size.Width <= 0 || item.Size.Height <= 0))
            item.Size = item is BoardViewBase board && Frame(board) is { } frame ? frame : new System.Windows.Size(80d * 96d / 25.4d, 60d * 96d / 25.4d);
    }

    /// <summary>The Draftsman server's composition service (template and preference services).</summary>
    private static IComponentCompositionService DraftsmanServices(IClient client)
    {
        var module = client.GetServerModuleByName("PcbDrawing") as DrawingServerModule
            ?? throw new ApiException(422, "DRAFTSMAN_SERVER_UNAVAILABLE", "The Draftsman server module is not loaded.");
        return module.ComponentCompositionService ?? throw new ApiException(422, "DRAFTSMAN_SERVER_UNAVAILABLE", "The Draftsman server has no composition service.");
    }

    /// <summary>After UpdateBoard has measured the board: a new board view without a spec size takes the frame of the
    /// board side it shows.</summary>
    private static void Finish(DrawingDocument document, DrawingDocumentItem item, JsonObject entry)
    {
        if (item is BoardViewBase view && entry["size_mm"] is null && Frame(view) is { } frame)
        {
            view.Size = frame;
            entry["frame_mm"] = Mm(frame.Width, frame.Height);
        }
    }

    /// <summary>The view frame at the view's scale, when finite: a component view's own part extent (as Altium's
    /// component view renderer measures it), every other board view the bounds of the board side it shows.</summary>
    private static System.Windows.Size? Frame(BoardViewBase view)
    {
        try
        {
            var bounds = view is ComponentView component ? ComponentExtent(component) : view.GetViewSideBounds();
            var scale = view.EffectiveScaleValue;
            if (bounds.IsEmpty || !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height) || !double.IsFinite(scale) || scale <= 0)
                return null;
            var size = new System.Windows.Size(bounds.Width * scale, bounds.Height * scale);
            var mm = 96d / 25.4d;
            // Small parts (0402, SOT) are below 1 mm on a side: a component view only needs a positive extent.
            var least = view is ComponentView ? 0.01 * mm : mm;
            return size.Width >= least && size.Height >= least && size.Width <= 2000 * mm && size.Height <= 2000 * mm ? size : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>A component view's extent as Altium's ComponentViewRenderer measures it: the component projection's
    /// bound, else (top/bottom views) the bounds of the assembly's designated component; empty when unknown.</summary>
    private static System.Windows.Rect ComponentExtent(ComponentView view)
    {
        if (view.ProjectionData?.Bound is { } projected)
            return projected;
        if (string.IsNullOrWhiteSpace(view.ComponentDesignator) || view.ComponentInfo?.GetVariantDecoratedDesignator() is not { } designator)
            return System.Windows.Rect.Empty;
        return view.BoardData?.Assembly?.DesignatedComponents is { } parts && parts.TryGetValue(designator, out var part) && part is not null ? part.Bounds : System.Windows.Rect.Empty;
    }

    /// <summary>A new arrow style with the values of Altium's own rendering default.</summary>
    private static Altium.Designer.PcbDrawing.Contracts.ArrowStyle DefaultArrow()
    {
        var value = Altium.Designer.PcbDrawing.RenderingDefaults.DefaultArrowStyle;
        return new Altium.Designer.PcbDrawing.Contracts.ArrowStyle { HeadStyle = value.HeadStyle, FullLength = value.FullLength, Length = value.Length, Width = value.Width };
    }

    /// <summary>A solid line of the document's thinnest thickness preset, black (Altium's drawing default colour).</summary>
    private static LineStyle DefaultLine(DrawingDocument document)
    {
        var settings = document.DocumentOptions.LineStyleSettings;
        var thickness = settings?.ThicknessPresets?.Where(preset => preset.Thickness > 0).OrderBy(preset => preset.Thickness).ThenBy(preset => preset.Id).FirstOrDefault();
        var dash = settings?.DashPatternPresets?.OrderBy(preset => preset.Id).FirstOrDefault(preset => preset.DashPattern is null || preset.DashPattern.Length == 0);
        var line = new LineStyle { Color = System.Windows.Media.Colors.Black, Thickness = thickness?.Thickness ?? 1d, DashPattern = dash?.DashPattern ?? [] };
        if (thickness is not null)
            line.ThicknessPresetId = thickness.Id;
        if (dash is not null)
            line.DashPatternPresetId = dash.Id;
        return line;
    }

    /// <summary>A constructed note has no text style yet (Altium's own placement fills it from the document): take the
    /// document font, as the Properties panel default "use document font" does, and black text.</summary>
    private static NoteDocumentItem NewNote(DrawingDocument document)
    {
        var note = new NoteDocumentItem(document)
        {
            ElementFont = document.DocumentOptions.FontStyle,
            UseDocumentFontForElements = true
        };
        if (note.ElementTextColor == default)
            note.ElementTextColor = System.Windows.Media.Colors.Black;
        return note;
    }

    [AltiumSurface("RadialDimensionValueMode", "Diameter")]
    [AltiumSurface("RadialDimensionValueMode", "Radius")]
    private static void Set(DrawingDocumentItem item, JsonObject values)
    {
        if (values["side"]?.GetValue<string>() is { } side)
        {
            switch (item)
            {
                case BoardAssemblyView view: view.ViewSide = Enum.Parse<BoardAssemblyViewSide>(side, true); break;
                case BoardFabricationView view: view.ViewSide = Enum.Parse<BoardFabricationViewSide>(side, true); break;
                case BillOfMaterialsView view: view.ViewSide = Enum.Parse<BomViewSide>(side, true); break;
                case BoardRealisticView view: view.ViewSide = Enum.Parse<BoardRealisticViewSide>(side, true); break;
                case BoardProjectionView view: view.ViewSide = Enum.Parse<BoardAssemblyProjectionSide>(side, true); break;
                default: throw new ApiException(422, "DRAFTSMAN_SIDE_UNSUPPORTED", item.ItemType.ToString());
            }
        }
        if (values["lines"] is JsonArray lines)
        {
            if (item is not NoteDocumentItem note)
                throw new ApiException(422, "DRAFTSMAN_LINES_UNSUPPORTED", item.ItemType.ToString());
            note.Elements.Clear();
            var index = 0;
            foreach (var line in lines)
                note.Elements.Add(new NoteElementItem { Id = (++index).ToString(System.Globalization.CultureInfo.InvariantCulture), Text = line!.GetValue<string>() });
        }
        if (values["rows"] is JsonArray frameRows && item is FeatureControlFrameDocumentItem frame)
        {
            frame.Rows.Clear();
            foreach (var frameRow in frameRows.OfType<JsonObject>())
                frame.Rows.Add(new FeatureControlFrameRow(frame)
                {
                    Symbol = FcfSymbol(frameRow["symbol"]!.GetValue<string>()),
                    Tolerance = frameRow["tolerance"]!.GetValue<string>(),
                    Datum1 = frameRow["datum1"]?.GetValue<string>() ?? "",
                    Datum2 = frameRow["datum2"]?.GetValue<string>() ?? "",
                    Datum3 = frameRow["datum3"]?.GetValue<string>() ?? "",
                });
        }
        else if (values["rows"] is JsonArray rows)
        {
            if (item is not TableItem table)
                throw new ApiException(422, "DRAFTSMAN_ROWS_UNSUPPORTED", item.ItemType.ToString());
            // Each cell takes the table's style (colour, font, column width) from its constructor; Altium's renderer
            // sizes the table frame from the cells' column widths and text heights.
            table.Rows = rows.Select(cells => cells!.AsArray().Select(cell => new TableItemCell(table) { Text = cell!.GetValue<string>() }).ToArray()).ToArray();
        }
        if (values["orientation"]?.GetValue<string>() is { } orientation)
        {
            if (item is not SectionViewBase section)
                throw new ApiException(422, "DRAFTSMAN_ORIENTATION_UNSUPPORTED", item.ItemType.ToString());
            section.PositioningMode = Enum.Parse<BoardSectionPositioningMode>(orientation, true);
        }
        if (values["width_mm"] is JsonValue width)
        {
            if (item is not NoteDocumentItem widthNote)
                throw new ApiException(422, "DRAFTSMAN_WIDTH_UNSUPPORTED", item.ItemType.ToString());
            widthNote.Width = Dip(width);
        }
        if (values["designator"]?.GetValue<string>() is { } designator)
            ((ComponentView)item).ComponentDesignator = designator;
        if (values["label"]?.GetValue<string>() is { } label)
        {
            if (item is DatumFeatureDocumentItem datum)
                datum.Label = label;
            else
                ((SurfaceFinishDocumentItem)item).FirstRequirement = label;
        }
        if (values["start_mm"] is JsonArray start)
            ((LinearDimensionDocumentItem)item).StartAnchor = PagePoint(start);
        if (values["end_mm"] is JsonArray end)
            ((LinearDimensionDocumentItem)item).EndAnchor = PagePoint(end);
        if (values["origin_mm"] is JsonArray zeroAt)
            ((OrdinateDimensionsItem)item).ZeroDimensionAnchor = PagePoint(zeroAt);
        if (values["points_mm"] is JsonArray points)
        {
            var ordinate = (OrdinateDimensionsItem)item;
            ClearAnchors(ordinate);
            foreach (var point in points.OfType<JsonArray>())
                ordinate.AddAnchor(PagePoint(point));
        }
        if (item is CalloutDocumentItem callout && (values["target_mm"] is not null || values["text"] is not null))
        {
            // Altium's callout keeps target anchors with their text sources; a new one-target set is assigned so the item
            // notices (the drawing places one custom-text target per callout).
            var existing = callout.TargetAnchors is { Count: > 0 } current ? current : null;
            var anchor = values["target_mm"] is JsonArray calloutAt ? PagePoint(calloutAt) : existing?.GetAnchor(0)
                ?? throw new ApiException(422, "DRAFTSMAN_ANCHOR_NOT_FOUND", "A callout needs target_mm.", new { item = item.Id });
            var source = new CalloutSource
            {
                SourceType = AltiumEnum.Value<CalloutSourceType>("CustomText"),
                CustomText = values["text"]?.GetValue<string>() ?? existing?.GetSource(0)?.CustomText ?? "",
            };
            var targets = new CalloutTargets();
            targets.AddAnchor(anchor, source);
            callout.TargetAnchors = targets;
        }
        else if (item is FeatureControlFrameDocumentItem targetFrame && values["target_mm"] is JsonArray frameAt)
        {
            targetFrame.TargetAnchor = PagePoint(frameAt);
            targetFrame.FreePoint = targetFrame.TargetAnchor.AnchorPoint;
        }
        else if (values["target_mm"] is JsonArray targetAt)
            ((RadialDimensionDocumentItem)item).TargetAnchor = PagePoint(targetAt);
        if (values["line1_mm"] is JsonArray line1At)
            ((AngularDimensionDocumentItem)item).LineAnchor1 = PagePoint(line1At);
        if (values["line2_mm"] is JsonArray line2At)
            ((AngularDimensionDocumentItem)item).LineAnchor2 = PagePoint(line2At);
        if (values["value"]?.GetValue<string>() is { } valueMode)
            ((RadialDimensionDocumentItem)item).ValueMode = (valueMode == "diameter" ? AltiumEnum.Value<RadialDimensionValueMode>("Diameter") : AltiumEnum.Value<RadialDimensionValueMode>("Radius"));
        if (values["at_mm"] is JsonArray anchorAt)
        {
            // An annotation is placed by its anchor; Altium derives its frame from it.
            switch (item)
            {
                // Its text point is an offset from the snapped end anchor: written after snapping (SnapDimension).
                case LinearDimensionDocumentItem: return;
                // Its zero line (direction + length from the snapped origin) is laid after snapping (SnapOrdinate).
                case OrdinateDimensionsItem: return;
                // Its leader runs from the snapped arc's centre: laid after snapping (SnapRadial).
                case RadialDimensionDocumentItem: return;
                // Its text point is an offset from the snapped lines' intersection: laid after snapping (SnapAngular).
                case AngularDimensionDocumentItem: return;
                case CenterMarkDocumentItem mark: mark.TargetAnchor = PagePoint(anchorAt); return;
                case DatumFeatureDocumentItem datumAt: datumAt.TargetAnchor = PagePoint(anchorAt); datumAt.FreePoint = datumAt.TargetAnchor.AnchorPoint; return;
                case SurfaceFinishDocumentItem finishAt: finishAt.TargetAnchor = PagePoint(anchorAt); finishAt.FreePoint = finishAt.TargetAnchor.AnchorPoint; return;
                case CalloutDocumentItem calloutAt when calloutAt.TargetAnchors is { Count: > 0 } calloutTargets:
                {
                    // Altium's CalloutDrawingItemCreator: leader = tag point - anchor point, elbow on the side it points to.
                    var calloutTarget = calloutTargets.GetAnchor(0).AnchorPoint;
                    calloutAt.Leader = new System.Windows.Vector(Dip(anchorAt[0]!) - calloutTarget.X, Dip(anchorAt[1]!) - calloutTarget.Y);
                    calloutAt.ElbowPosition = calloutAt.Leader.X < 0 ? AltiumEnum.Value<CalloutElbowPosition>("Left") : AltiumEnum.Value<CalloutElbowPosition>("Right");
                    return;
                }
                case FeatureControlFrameDocumentItem frameAtItem:
                {
                    var frameTarget = frameAtItem.TargetAnchor is { } frameAnchor ? frameAnchor.AnchorPoint : frameAtItem.FreePoint;
                    frameAtItem.FrameShift = new System.Windows.Vector(Dip(anchorAt[0]!) - frameTarget.X, Dip(anchorAt[1]!) - frameTarget.Y);
                    return;
                }
            }
        }
        if (values["size_mm"] is JsonArray size)
            item.Size = new System.Windows.Size(Dip(size[0]!), Dip(size[1]!));
        if (values["at_mm"] is JsonArray at)
            item.Location = new System.Windows.Point(Dip(at[0]!), Dip(at[1]!));
    }

    /// <summary>Altium's ControlFrameSymbol for a spec name (DraftsmanDrawingCore.FcfSymbols).</summary>
    [AltiumSurface("ControlFrameSymbol", "Straightness")]
    [AltiumSurface("ControlFrameSymbol", "Flatness")]
    [AltiumSurface("ControlFrameSymbol", "CircularityRoundness")]
    [AltiumSurface("ControlFrameSymbol", "Cylindricity")]
    [AltiumSurface("ControlFrameSymbol", "ProfileOfALine")]
    [AltiumSurface("ControlFrameSymbol", "ProfileOfASurface")]
    [AltiumSurface("ControlFrameSymbol", "Angularity")]
    [AltiumSurface("ControlFrameSymbol", "Perpendicularity")]
    [AltiumSurface("ControlFrameSymbol", "Parallelism")]
    [AltiumSurface("ControlFrameSymbol", "Position")]
    [AltiumSurface("ControlFrameSymbol", "Concentricity")]
    [AltiumSurface("ControlFrameSymbol", "Symmetry")]
    [AltiumSurface("ControlFrameSymbol", "CircularRunout")]
    [AltiumSurface("ControlFrameSymbol", "TotalRunout")]
    [AltiumSurface("CalloutSourceType", "CustomText")]
    [AltiumSurface("CalloutElbowPosition", "Left")]
    [AltiumSurface("CalloutElbowPosition", "Right")]
    private static ControlFrameSymbol FcfSymbol(string name) =>
        AltiumEnum.Value<ControlFrameSymbol>(DraftsmanDrawingCore.FcfSymbols.First(entry => entry.Name == name).Altium);

    /// <summary>Undoes a created drawing; returns the rollback path that restored the project:
    /// native_remove (DM_RemoveSourceDocument + save reproduced the bytes) or backup_restore (byte-exact copy).</summary>
    private static string RemoveCreated(IClient client, Input input, string? projectBefore, string? projectBackup)
    {
        var path = "native_remove";
        // project.documents.add loads the project hidden (DM_LoadProjectHidden): its .PrjPcb has no client document, so
        // the project is resolved through the workspace, never gated on IClientHelper.GetDocumentByPath (DRAFT-ROLLBACK-PRJ).
        if (input.ProjectPath is not null)
        {
            var projectParams = JsonSerializer.SerializeToElement(new { project_path = input.ProjectPath }, JsonOptions.Default);
            var project = WorkspaceActions.ResolveProject(projectParams);
            if (project.DM_IndexOfSourceDocument(input.Path) >= 0)
            {
                project.DM_RemoveSourceDocument(input.Path);
                var server = IProjectHelper.DM_ServerDocument(project) ?? throw new IOException("Project server document unavailable for the rollback.");
                server.SetModified(true);
                { server.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            }
            if (projectBefore is not null && FileSha256.Hex(input.ProjectPath) != projectBefore)
            {
                // The native save need not reproduce the original bytes: restore the backup byte-exact the way
                // project.documents.add rolls back (close, copy, reload).
                WorkspaceActions.CloseProject(projectParams);
                File.Copy(projectBackup!, input.ProjectPath, true);
                _ = WorkspaceActions.ResolveProject(projectParams);
                if (FileSha256.Hex(input.ProjectPath) != projectBefore)
                    throw new IOException("Restored project hash mismatch.");
                path = "backup_restore";
            }
        }
        if (File.Exists(input.Path))
            File.Delete(input.Path);
        if (File.Exists(input.Path))
            throw new IOException("Created Draftsman document still present after the rollback.");
        return path;
    }

    private static System.Windows.Point? OriginPoint(JsonObject values) => values["origin_mm"] is JsonArray at ? new System.Windows.Point(Dip(at[0]!), Dip(at[1]!)) : null;
    private static System.Windows.Point? TextPoint(JsonObject values) => values["at_mm"] is JsonArray at ? new System.Windows.Point(Dip(at[0]!), Dip(at[1]!)) : null;

    private static double Dip(JsonNode mm) => mm.GetValue<double>() * 96d / 25.4d;
    private static JsonArray Mm(double x, double y) => new(JsonValue.Create(Math.Round(x * 25.4d / 96d, 3)), JsonValue.Create(Math.Round(y * 25.4d / 96d, 3)));
#else
    private static JsonObject Read(IClient client, string path) => throw NotInBuild();
    private static JsonArray Mutate(IClient client, Input input, JsonArray operations, int faultAfter) => throw NotInBuild();
    private static int ExportPdf(IClient client, string path, string pdfPath) => throw NotInBuild();
    private static string RemoveCreated(IClient client, Input input, string? projectBefore, string? projectBackup) => throw NotInBuild();
    private static ApiException NotInBuild() => new(501, "DRAFTSMAN_TYPED_ROUTE_NOT_IN_BUILD", "This build was compiled without the Draftsman extension reference.");
#endif

    private static void Fault(int operations, int requested)
    {
        if (requested > 0 && operations >= requested)
            throw new ApiException(500, "DRAFTSMAN_INJECTED_FAULT", $"Injected fault after {operations} operation(s).");
    }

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
        throw new ApiException(422, "DRAFTSMAN_CLOSE_FAILED", path);
    }

    private static string QualifiedHash(string path)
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
}
