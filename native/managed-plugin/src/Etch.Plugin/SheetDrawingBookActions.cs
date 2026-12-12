using System.Security.Cryptography;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using DXP;
using EDP;
using Altium.Sch.Core.Model.Harness;
using Altium.Sch.Data.Project.Harness;

namespace Etch.Plugin;

/// <summary>
/// Candidate book coordinator. Planning is read-only and binds every known
/// source file; native mutation remains unpromoted until the full transaction
/// and project-level readback are implemented and tested.
/// </summary>
internal static class SheetDrawingBookActions
{
    internal static object Plan(JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.sheet_book.plan params", "plan_path", "target_path", "project_path", "library_path", "library_hashes_path", "library_key", "schlib_bundle_path", "state_path", "plan_artifact_path", "template_path", "emit_change_set");
        JsonFields.Require(parameters, "plan_path", "target_path", "project_path", "library_path");
        var planPath = Allowed(Required(parameters, "plan_path"));
        var targetPath = Allowed(Required(parameters, "target_path"));
        var projectPath = Allowed(Required(parameters, "project_path"));
        var libraryPath = Allowed(Required(parameters, "library_path"));
        var statePath = Allowed(JsonFields.String(parameters, "state_path") ?? targetPath + ".etch-book-state.json");
        if (!File.Exists(planPath))
            throw new ApiException(404, "PLAN_NOT_FOUND", planPath);
        var desired = ProviderDocuments.Read(planPath);
        var publicationPath = JsonFields.String(parameters, "library_hashes_path");
        var publication = publicationPath is null ? null : ProviderDocuments.Read(Allowed(publicationPath));
        var bundlePath = JsonFields.String(parameters, "schlib_bundle_path");
        var bundle = bundlePath is null ? null : ProviderDocuments.Read(Allowed(bundlePath));
        // F30: a relocated SchLib (path not in the ledger) is matched by its bytes; see ResolvePublicationKey.
        var explicitKey = JsonFields.String(parameters, "library_key");
        var (libraryKey, libraryMatchedBy) = SheetDrawingPlanCore.ResolvePublicationKey(publication, libraryPath, explicitKey,
            explicitKey is null && publication is not null && File.Exists(libraryPath) ? Etch.ProviderData.FileSha256.Hex(libraryPath) : null);
        var validation = SheetDrawingPlanCore.Validate(desired, publication, libraryKey, bundle);
        if (validation["violation_count"]!.GetValue<int>() != 0)
            throw new ApiException(400, "PLAN_INVALID", "Book validation failed.", validation);
        var directory = Path.GetDirectoryName(targetPath)!;
        var top = desired["project"]!.AsObject();
        if (!Path.GetFileName(targetPath).Equals(top["doc_name"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase) ||
            !Path.GetDirectoryName(projectPath)!.Equals(directory, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "BOOK_TARGET_MISMATCH", "Declared top SchDoc and project must share one directory and match target_path.");
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            [top["page_key"]!.GetValue<string>()] = targetPath
        };
        foreach (var child in desired["children"]?.AsArray().OfType<JsonObject>() ?? [])
            files.Add(child["page_key"]!.GetValue<string>(), Allowed(Path.Combine(directory, child["doc_name"]!.GetValue<string>())));
        var harnessFiles = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var definition in desired["harness_definitions"]?.AsArray().OfType<JsonObject>() ?? [])
            harnessFiles.Add(definition["name"]!.GetValue<string>(), Allowed(Path.Combine(directory, definition["file_name"]!.GetValue<string>())));
        var blockers = new JsonArray();
        // Per-sheet title-block values are written as document parameters of
        // each SchDoc (SchematicDocumentActions.ApplyTitleBlock), never as project globals.
        if (!File.Exists(libraryPath))
            blockers.Add(Blocker("LIBRARY_BLOCKER", "Bound SchLib file is absent."));
        else if (publication is null)
            blockers.Add(Blocker("PLAN_STALE", "Published library identity is required."));
        else if (SheetDrawingPlanCore.Publication(publication, libraryKey) is JsonObject published)
        {
            if (published["native_sha256"]?.GetValue<string>() != HashFile(libraryPath))
                blockers.Add(Blocker("PLAN_STALE", "Published SchLib bytes differ from the bound file."));
        }
        else
            blockers.Add(Blocker("PLAN_STALE", "Bound SchLib is absent from publication."));
        if (!IsCandidate(targetPath) || !IsCandidate(projectPath) || !IsCandidate(statePath) || files.Values.Any(path => !IsCandidate(path)) || harnessFiles.Values.Any(path => !IsCandidate(path)))
            blockers.Add(Blocker("CANDIDATE_REQUIRED", "Book apply runs on candidate (canaries) or daily work-root projects; release roots require an operator-gated promotion."));

        var bindings = desired["bindings"]!.AsObject();
        var projectBinding = bindings["prior_project_state"]!.GetValue<string>();
        var topBinding = bindings["prior_sheet_state"]!.GetValue<string>();
        var childBindings = bindings["prior_children"]!.AsObject();
        var newBook = projectBinding == "new" && topBinding == "new" && childBindings.All(pair => pair.Value?.GetValue<string>() == "new");
        var existingBook = projectBinding != "new" && topBinding != "new";
        if (!newBook && !existingBook)
            blockers.Add(Blocker("PLAN_STALE", "Project and top-page new/existing bindings must agree."));
        var newChildren = desired["children"]!.AsArray().OfType<JsonObject>()
            .Where(child => childBindings[child["id"]!.GetValue<string>()]?.GetValue<string>() == "new").ToArray();
        JsonObject? prior = null;
        if (newBook && (File.Exists(projectPath) || File.Exists(statePath) || files.Values.Any(File.Exists) || harnessFiles.Values.Any(File.Exists)))
            blockers.Add(Blocker("PLAN_STALE", "New-book binding conflicts with native project, SchDoc or managed state."));
        string? templatePath = null;
        string? templateHash = null;
        if (!Path.GetDirectoryName(statePath)!.Equals(directory, StringComparison.OrdinalIgnoreCase))
            blockers.Add(Blocker("BOOK_STATE_OUTSIDE_TARGET", "Book state must reside beside its candidate SchDocs for all-file rollback."));
        if (newBook || newChildren.Length > 0)
        {
            // No template: Altium creates each new page itself (OpenNewDocument + native save-as), as project.scaffold
            // does; template_path and template_sha256 stay null in the hash-bound plan.
            var template = JsonFields.String(parameters, "template_path");
            if (!string.IsNullOrWhiteSpace(template))
            {
                // Same resolver as project.scaffold: relative -> etch template root, outside the allowed roots -> refused here.
                templatePath = ProjectScaffoldActions.ResolveTemplate(template)!;
                // The template is copied as each new sheet document, so it must be a blank .SchDoc; a .SchDot sheet
                // template (title block) is a different file kind and is not accepted here.
                if (!templatePath.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
                    blockers.Add(Blocker("TEMPLATE_NOT_FOUND", "template_path must be a blank .SchDoc (got " + (Path.GetExtension(templatePath) is { Length: > 0 } ext ? ext : "no extension") + "); a .SchDot sheet template is not accepted."));
                else if (!File.Exists(templatePath))
                    blockers.Add(Blocker("TEMPLATE_NOT_FOUND", "template_path must be a blank .SchDoc that exists on the Altium host; not found: " + templatePath + "."));
                else
                {
                    templateHash = HashFile(templatePath);
                    foreach (var templateBlocker in TemplateBlockers(templatePath))
                        blockers.Add(templateBlocker);
                }
            }
            if (newBook && Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
                blockers.Add(Blocker("DESTINATION_NOT_EMPTY", "A new-book scaffold requires an empty target directory."));
        }
        if (existingBook && File.Exists(projectPath) && EntrylessHierarchy(desired) &&
            HierarchyScopeMessage(ProjectHierarchyMode(projectPath)) is { } scopeMessage)
            blockers.Add(Blocker("BOOK_HIERARCHY_COMPILES_FLAT", scopeMessage));
        if (existingBook)
        {
            if (!File.Exists(projectPath) || !File.Exists(statePath))
                blockers.Add(Blocker("PLAN_STALE", "Managed book file set is incomplete."));
            else
            {
                var state = ProviderDocuments.Read(statePath);
                if (state["schema"]?.GetValue<string>() != "org.etch.sheet-drawing-book-state" || state["version"]?.GetValue<string>() != "0.2.0")
                    blockers.Add(Blocker("PLAN_STALE", "Managed state has the wrong schema/version."));
                else
                {
                    prior = JsonNode.Parse(Convert.FromBase64String(state["source_plan_base64"]!.GetValue<string>()))!.AsObject();
                    var pageHashes = SheetDrawingBookPlanCore.PageStateHashes(prior);
                    var priorFiles = BookPagePaths(prior, directory);
                    var priorChildren = prior["children"]!.AsArray().OfType<JsonObject>()
                        .ToDictionary(child => child["id"]!.GetValue<string>(), StringComparer.Ordinal);
                    if (prior["project"]!["doc_name"]!.GetValue<string>() != top["doc_name"]!.GetValue<string>())
                        blockers.Add(Blocker("BOOK_DOCUMENT_RENAME_NOT_PROMOTED", "Renaming the managed top SchDoc needs a native project-source rename transaction."));
                    if (projectBinding != SheetDrawingBookPlanCore.ProjectStateHash(prior) || !pageHashes.TryGetValue(top["page_key"]!.GetValue<string>(), out var priorTop) || topBinding != priorTop)
                        blockers.Add(Blocker("PLAN_STALE", "Prior project/top-page state binding differs."));
                    foreach (var child in desired["children"]?.AsArray().OfType<JsonObject>() ?? [])
                    {
                        var id = child["id"]!.GetValue<string>();
                        var page = child["page_key"]!.GetValue<string>();
                        if (priorChildren.TryGetValue(id, out var priorChild) &&
                            (priorChild["page_key"]!.GetValue<string>() != page || priorChild["doc_name"]!.GetValue<string>() != child["doc_name"]!.GetValue<string>()))
                            blockers.Add(Blocker("BOOK_DOCUMENT_RENAME_NOT_PROMOTED", "Renaming or rebinding an existing child SchDoc needs a native project-source rename transaction: " + id + "."));
                        if (!priorChildren.ContainsKey(id) && pageHashes.ContainsKey(page))
                            blockers.Add(Blocker("BOOK_CHILD_IDENTITY_REBIND_NOT_PROMOTED", "A new child id cannot claim an existing page key: " + page + "."));
                        if (pageHashes.TryGetValue(page, out var hash) ? childBindings[id]?.GetValue<string>() != hash : childBindings[id]?.GetValue<string>() != "new")
                            blockers.Add(Blocker("PLAN_STALE", "Prior child state binding differs for " + id + "."));
                    }
                    if (state["project_sha256"]?.GetValue<string>() != HashFile(projectPath))
                        blockers.Add(Blocker("PLAN_STALE", "Native PrjPcb changed after managed apply."));
                    var native = state["document_sha256"] as JsonObject;
                    foreach (var pair in priorFiles)
                        if (!File.Exists(pair.Value) || native?[pair.Key]?.GetValue<string>() != HashFile(pair.Value))
                            blockers.Add(Blocker("PLAN_STALE", "Native SchDoc changed after managed apply: " + pair.Key + "."));
                    foreach (var pair in files.Where(pair => !priorFiles.ContainsKey(pair.Key)))
                        if (File.Exists(pair.Value))
                            blockers.Add(Blocker("PLAN_STALE", "New child SchDoc already exists: " + pair.Key + "."));
                    var harnessState = state["harness_sha256"] as JsonObject;
                    var priorHarnessNames = prior["harness_definitions"]!.AsArray().OfType<JsonObject>().Select(value => value["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
                    foreach (var pair in harnessFiles)
                        if (priorHarnessNames.Contains(pair.Key) ? !File.Exists(pair.Value) || harnessState?[pair.Key]?.GetValue<string>() != HashFile(pair.Value) : File.Exists(pair.Value))
                            blockers.Add(Blocker("PLAN_STALE", "Native Harness changed or new Harness already exists: " + pair.Key + "."));
                    if (priorHarnessNames.Except(harnessFiles.Keys, StringComparer.Ordinal).Any())
                        blockers.Add(Blocker("HARNESS_RETIREMENT_NOT_PROMOTED", "Harness-definition removal needs explicit native project-source retirement."));
                }
            }
        }
        var book = SheetDrawingBookPlanCore.Build(desired, prior);
        book["native_pages"] = ProjectNativePages(desired, book["operations"]!.AsArray(), book["documents"]!.AsArray(), libraryPath,
            (publication is null ? null : SheetDrawingPlanCore.Publication(publication, libraryKey))?["native_sha256"]?.GetValue<string>() ?? "", blockers);
        var nativeInputs = new JsonObject();
        foreach (var pair in files)
            nativeInputs[pair.Key] = File.Exists(pair.Value) ? HashFile(pair.Value) : null;
        var harnessInputs = new JsonObject();
        foreach (var pair in harnessFiles)
            harnessInputs[pair.Key] = File.Exists(pair.Value) ? HashFile(pair.Value) : null;
        book["target_path"] = targetPath;
        book["project_path"] = projectPath;
        book["state_path"] = statePath;
        book["library_path"] = libraryPath;
        book["template_path"] = templatePath;
        book["template_sha256"] = templateHash;
        book["new_book"] = newBook;
        book["new_page_keys"] = new JsonArray(newChildren.Select(value => (JsonNode?)JsonValue.Create(value["page_key"]!.GetValue<string>())).ToArray());
        book["project_input_sha256"] = File.Exists(projectPath) ? HashFile(projectPath) : null;
        book["document_input_sha256"] = nativeInputs;
        book["harness_input_sha256"] = harnessInputs;
        book["blockers"] = blockers;
        book["candidate_only"] = true;
        book.Remove("content_hash");
        book["content_hash"] = ProviderDocuments.QualifiedHash(book);
        if (JsonFields.String(parameters, "plan_artifact_path") is { } artifact)
            ProviderDocuments.Write(Allowed(artifact), book);
        return new
        {
            producer = JsonFields.Bool(parameters, "emit_change_set", false) ? BookChangeSet(book, files, newBook, blockers.Count) : null,
            // F30: advisory only (outside the plan hash).
            warnings = SheetDrawingPlanCore.RelocatedLibraryWarning(libraryPath, libraryKey, libraryMatchedBy) is { } relocated ? new JsonArray(relocated) : new JsonArray(),
            status = blockers.Count == 0 ? "planned" : "blocked",
            plan = book,
            plan_hash = book["content_hash"]!.GetValue<string>(),
            operation_count = book["operations"]!.AsArray().Count,
            change_count = book["summary"]!["change_count"]!.GetValue<int>(),
            empty = book["summary"]!["empty"]!.GetValue<bool>(),
            side_effect_free = true,
            altium_object_model_access = false,
            native_apply_promoted = false
        };
    }

    /// <summary>
    /// Candidate-only book transaction. Native promotion requires both
    /// first-book and incremental-update round-trip/rollback canaries.
    /// </summary>
    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.sheet_book.apply params", "plan_path", "target_path", "project_path", "library_path", "library_hashes_path", "library_key", "schlib_bundle_path", "state_path", "plan_artifact_path", "template_path", "expected_plan_hash", "receipt_path", "fault_after_page", "allowed_compile_warnings");
        var planInput = JsonNode.Parse(parameters.GetRawText())!.AsObject();
        planInput.Remove("expected_plan_hash");
        planInput.Remove("receipt_path");
        planInput.Remove("fault_after_page");
        planInput.Remove("allowed_compile_warnings");   // apply-only: Plan refuses it (UNKNOWN_FIELD)
        var planned = JsonSerializer.SerializeToNode(Plan(JsonSerializer.SerializeToElement(planInput, JsonOptions.Default)), JsonOptions.Default)!.AsObject();
        var book = planned["plan"]!.AsObject();
        var actualPlanHash = book["content_hash"]!.GetValue<string>();
        var expectedPlanHash = Required(parameters, "expected_plan_hash");
        if (expectedPlanHash.Length != actualPlanHash.Length ||
            !CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(FileSha256.Bare(expectedPlanHash)), System.Text.Encoding.ASCII.GetBytes(FileSha256.Bare(actualPlanHash))))
            throw new ApiException(409, "PLAN_STALE", "Book apply no longer matches its saved plan hash.", new
            {
                expected = expectedPlanHash,
                actual = actualPlanHash
            });
        if (book["blockers"]!.AsArray().Count > 0)
            throw new ApiException(409, "PLAN_INVALID", "Book has native preflight blockers.", book["blockers"]);
        var newBook = book["new_book"]?.GetValue<bool>() == true;
        var destination = Path.GetDirectoryName(book["target_path"]!.GetValue<string>())!;
        var destinationExisted = Directory.Exists(destination);
        if (!IsCandidate(destination + Path.DirectorySeparatorChar + "book.SchDoc"))
            throw new ApiException(403, "CANDIDATE_REQUIRED", destination);
        var receiptPath = JsonFields.String(parameters, "receipt_path") is { } receipt ? Allowed(receipt) : null;
        if (receiptPath is not null && !IsCandidate(receiptPath))
            throw new ApiException(403, "CANDIDATE_RECEIPT_REQUIRED", "Candidate book apply may write its receipt only under the candidate host.");
        if (receiptPath is not null && File.Exists(receiptPath))
            throw new ApiException(409, "BOOK_RECEIPT_EXISTS", "A candidate book receipt must be written to a new path.");
        if (receiptPath is not null && Path.GetFullPath(receiptPath).StartsWith(Path.GetFullPath(destination) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "BOOK_RECEIPT_INSIDE_ROLLBACK_SCOPE", "Receipt must survive candidate-directory rollback.");
        var allowedWarnings = AllowedWarningKinds(parameters);
        var faultAfterPage = JsonFields.String(parameters, "fault_after_page");
        if (faultAfterPage is not null && !book["apply_order"]!.AsArray().Any(value => value?.GetValue<string>() == faultAfterPage))
            throw new ApiException(400, "BOOK_FAULT_PAGE_UNKNOWN", faultAfterPage);
        if (NativeUnits.CoordToNanometers(1_000_000) != 2_540_000)
            throw new ApiException(409, "BOOK_UNIT_CONTRACT_MISMATCH", "Altium's native coordinate converter differs from the 100-mil book-plan grid.");
        var desired = ProviderDocuments.Read(Allowed(Required(parameters, "plan_path")));
        if (ProviderDocuments.QualifiedHash(desired) != book["source_plan_hash"]!.GetValue<string>())
            throw new ApiException(409, "PLAN_STALE", "Book source changed after the hash-bound plan was built.");
        if (receiptPath is not null)
            OutputFolders.PrepareFolder(ServerConfig.Load(), receiptPath);
        var needsTemplate = newBook || book["new_page_keys"]!.AsArray().Count > 0;
        // Null template_path: the new pages come from Altium's new-document route (no file to hash).
        var templatePath = needsTemplate ? book["template_path"]?.GetValue<string>() : null;
        var templateHash = templatePath is null ? null : book["template_sha256"]!.GetValue<string>();
        if (templatePath is not null && HashFile(templatePath) != templateHash)
            throw new ApiException(409, "TEMPLATE_STALE", "Blank SchDoc template changed after planning.");
        var projectPath = book["project_path"]!.GetValue<string>();
        var statePath = book["state_path"]!.GetValue<string>();
        var pagePaths = BookPagePaths(desired, destination);
        if (book["summary"]!["empty"]?.GetValue<bool>() == true)
        {
            var unchanged = new JsonObject { ["schema"] = "org.etch.sheet-drawing-book-apply-receipt", ["version"] = "0.2.0", ["status"] = "no-op", ["plan_hash"] = actualPlanHash, ["candidate_only"] = true, ["project_sha256"] = HashFile(projectPath), ["provisional"] = ProvisionalReport(desired) };
            if (receiptPath is not null)
                ProviderDocuments.Write(receiptPath, unchanged);
            return unchanged;
        }
        // BOOKFIX2 (BOOKLIVE3): an open + modified target page or PrjPcb refuses the whole apply before the first
        // write, naming every such document; a page writer's later refusal would roll back and discard the edit.
        var unsaved = UnsavedTargets(client, pagePaths.Values, projectPath);
        if (unsaved.Count > 0)
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Save or discard unsaved changes first: " + string.Join(", ", unsaved), new
            {
                documents = unsaved
            });
        // BOOKFIX2 backstop: pages modified at job start (none after the preflight unless one is edited concurrently
        // before capture) are never cleared, closed or reloaded by the rollback.
        var priorModified = new HashSet<string>(pagePaths.Values.Where(path => IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true),
            StringComparer.OrdinalIgnoreCase);
        // BOOKFIX1: the folders this apply may create (destination and missing ancestors; the backups folder) are
        // recorded before anything is created, so a verified rollback removes exactly those that are left empty.
        var createdDirectories = MissingDirectories(destination);
        var backupsExisted = Directory.Exists(Path.Combine(Path.GetDirectoryName(destination)!, ".etch-book-backups"));
        var snapshot = newBook ? null : SnapshotCandidateDirectory(destination);
        var journal = new JsonObject
        {
            ["schema"] = "org.etch.sheet-drawing-book-apply-receipt",
            ["version"] = "0.2.0",
            ["plan_hash"] = actualPlanHash,
            ["candidate_only"] = true,
            ["template_sha256"] = book["template_sha256"]?.DeepClone(),
            ["backup_root"] = snapshot?.Root,
            ["phase"] = "preflight",
            ["pages"] = new JsonArray(),
            ["provisional"] = ProvisionalReport(desired)
        };
        // CLOSEAUDIT4B: every page's open state and the operator's focus, captured before the job opens a page; the
        // rollback gives each back after the restore (an operator page reopens, a job-opened page stays closed).
        var priorDocs = pagePaths.Values.Select(path => PcbRuleActions.PriorDocumentState.Capture(client, path, "SCH")).ToList();
        // BOOKFIX1 (BOOKLIVE2 flag 1): whether the operator had the project open; the rollback closes it and must give it back.
        var priorProject = PriorProjectState.Capture(projectPath);
        try
        {
            if (newBook)
            {
                var scaffold = ScaffoldDesired(desired, templatePath, projectPath);
                var scaffoldPlan = JsonSerializer.SerializeToElement(ProjectScaffoldActions.Plan(JsonSerializer.SerializeToElement(new
                {
                    destination,
                    desired = scaffold
                }, JsonOptions.Default)), JsonOptions.Default);
                journal["phase"] = "scaffold";
                var scaffoldResult = ProjectScaffoldActions.Apply(client, JsonSerializer.SerializeToElement(new
                {
                    destination,
                    desired = scaffold,
                    expected_desired_hash = scaffoldPlan.GetProperty("desired_hash").GetString()
                }, JsonOptions.Default));
                journal["scaffold"] = JsonSerializer.SerializeToNode(scaffoldResult, JsonOptions.Default);
                if (templatePath is not null && HashFile(templatePath) != templateHash)
                    throw new ApiException(409, "TEMPLATE_STALE", "Blank SchDoc template changed during scaffolding.");
                if (EntrylessHierarchy(desired))
                {
                    journal["phase"] = "net-identifier-scope";
                    journal["net_identifier_scope"] = SetHierarchicalScope(projectPath);
                }
            }
            else if (book["new_page_keys"]!.AsArray().Count > 0)
            {
                journal["phase"] = "add-child-sheets";
                journal["new_pages"] = AddChildSheets(client, book, pagePaths, projectPath, templatePath, templateHash);
            }
            AutomationModule.LeaseDocumentPaths(pagePaths.Values.Append(projectPath).ToArray());
            foreach (var page in book["native_pages"]!.AsArray().OfType<JsonObject>())
            {
                var key = page["page_key"]!.GetValue<string>();
                var path = pagePaths[key];
                var pageReceipt = new JsonObject { ["page_key"] = key, ["path"] = path, ["before_sha256"] = HashFile(path) };
                journal["phase"] = "apply:" + key;
                if (!newBook && page["set_sheet"]!.GetValue<bool>())
                {
                    var options = page["sheet_options"]!.AsObject();
                    var format = options["format"]!.GetValue<string>();
                    var custom = format == "Custom";
                    pageReceipt["sheet_options"] = JsonSerializer.SerializeToNode(SchematicDocumentActions.SetSheet(client, JsonSerializer.SerializeToElement(new
                    {
                        path,
                        expected_sha256 = HashFile(path),
                        style = custom ? "custom" : format,
                        orientation = options["orientation"]!.GetValue<string>(),
                        use_custom = custom,
                        custom_width_nm = custom ? NativeUnits.CoordToNanometers(options["custom_size"]!["w"]!.GetValue<int>()) : (long?)null,
                        custom_height_nm = custom ? NativeUnits.CoordToNanometers(options["custom_size"]!["h"]!.GetValue<int>()) : (long?)null
                    }, JsonOptions.Default)), JsonOptions.Default);
                }
                var primitives = page["schematic_operations"]!.AsArray();
                if (primitives.Count > 0)
                    pageReceipt["primitives"] = JsonSerializer.SerializeToNode(SchematicActions.Apply(client, JsonSerializer.SerializeToElement(new
                    {
                        path,
                        expected_sha256 = HashFile(path),
                        allow_delete = primitives.OfType<JsonObject>().Any(row => row["action"]!.GetValue<string>() == "delete"),
                        operations = primitives
                    }, JsonOptions.Default)), JsonOptions.Default);
                var blocks = page["block_instances"]!.AsArray();
                var blockDeletions = page["block_deletions"]!.AsArray();
                if (blocks.Count > 0 || blockDeletions.Count > 0)
                    pageReceipt["blocks"] = JsonSerializer.SerializeToNode(ReusableBlockActions.Apply(client, JsonSerializer.SerializeToElement(new
                    {
                        path,
                        expected_sha256 = HashFile(path),
                        instances = blocks,
                        allow_update = !newBook,
                        delete_stable_ids = blockDeletions,
                        allow_delete = blockDeletions.Count > 0
                    }, JsonOptions.Default)), JsonOptions.Default);
                if (page["title_block"] is JsonObject titleBlock && titleBlock.Count > 0 && page["set_title_block"]!.GetValue<bool>())
                    pageReceipt["title_block"] = JsonSerializer.SerializeToNode(SchematicDocumentActions.ApplyTitleBlock(client, path, HashFile(path),
                        titleBlock.ToDictionary(pair => pair.Key, pair => pair.Value!.GetValue<string>(), StringComparer.Ordinal)), JsonOptions.Default);
                pageReceipt["after_sha256"] = HashFile(path);
                VerifyPageSaved(client, key, path, pageReceipt);
                journal["pages"]!.AsArray().Add(pageReceipt);
                if (key == faultAfterPage)
                    throw new ApiException(422, "BOOK_FORCED_FAILURE", "Candidate rollback canary after " + key);
            }
            // A fresh book has no .Harness file until we derive it from the
            // just-saved native connector. Compile only after Altium has
            // registered that definition: otherwise unlabeled harness-entry
            // wires receive temporary NetR*_2 names and the first netlist
            // comparison rejects a book that a cold compile would resolve.
            journal["phase"] = "harness-definitions";
            var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath
            }, JsonOptions.Default));
            journal["harness_generation"] = GenerateHarnessDefinitionsFromNativeConnectors(client, desired, project, pagePaths, destination);
            ((RT_Workspace.IBoardProject)(object)project).DM_RefreshHarnessDefinitions();
            var nativeHarnesses = JsonSerializer.SerializeToNode(WorkspaceActions.BuildHarnessInspection(project, null), JsonOptions.Default)!.AsObject();
            journal["harness_definitions"] = nativeHarnesses.DeepClone();
            VerifyHarnessDefinitions(desired, nativeHarnesses, destination);
            journal["phase"] = "compile";
            var compile = JsonSerializer.SerializeToNode(WorkspaceActions.Compile(client, JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath,
                load_mode = "shown_loaded",
                require_nonvacuous = true,
                include_connectivity = true,
                include_harness_definitions = true,
                page_offset = 0,
                page_limit = 5000
            }, JsonOptions.Default), includeDiagnostics: true), JsonOptions.Default)!.AsObject();
            if (compile["success"]?.GetValue<bool>() != true)
                throw new ApiException(422, "PROJECT_COMPILE_FAILED", "Native project compile returned false.", compile);
            var sourceCensus = VerifyCompiledSources(compile, pagePaths);
            journal["source_census"] = sourceCensus;
            var total = compile["violation_count"]!.GetValue<int>();
            var violations = compile["violations"]!.AsArray();
            if (violations.Count != total)
                throw new ApiException(422, "PROJECT_DIAGNOSTICS_TRUNCATED", "Full native violation set was not captured.", new
                {
                    total,
                    captured = violations.Count
                });
            if (violations.OfType<JsonObject>().Any(row => row["suppressed"]?.GetValue<bool>() != true && row["error_level"]!.GetValue<int>() >= 2))
                throw new ApiException(422, "PROJECT_ERC_ERRORS", "The candidate book has native compile errors.", violations);
            journal["compile"] = compile.DeepClone();
            journal["phase"] = "netlist";
            var verification = SheetDrawingBookNetlistCore.Verify(desired, compile["connectivity"]!.AsObject());
            journal["netlist"] = verification.DeepClone();
            if (verification["match"]?.GetValue<bool>() != true)
                throw new ApiException(422, "NETLIST_MISMATCH", "Project-level compiled pin-net graph differs from the book plan.", verification);
            // AD can retain pre-save entry hotspots in the live document. A
            // second compile on that handle passed while a later standalone
            // compile of the same saved bytes reported unconnected entries.
            // Close every saved candidate page and the project, then reopen
            // through the native shown-loaded compile path before committing.
            journal["phase"] = "cold-reopen";
            foreach (var path in pagePaths.Values)
            {
                var open = IClientHelper.GetDocumentByPath(client, path);
                if (open is null)
                    continue;
                if (open.GetModified())
                    throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Cold compile cannot close an unsaved candidate page: " + path);
                IClientHelper.CloseDocument(client, open);
                if (IClientHelper.GetDocumentByPath(client, path) is not null)
                    throw new ApiException(422, "DOCUMENT_CLOSE_FAILED", path);
            }
            WorkspaceActions.CloseProject(JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath
            }, JsonOptions.Default));
            journal["phase"] = "post-harness-cold-compile";
            var finalCompile = JsonSerializer.SerializeToNode(WorkspaceActions.Compile(client, JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath,
                load_mode = "shown_loaded",
                require_nonvacuous = true,
                include_connectivity = true,
                include_harness_definitions = true,
                page_offset = 0,
                page_limit = 5000
            }, JsonOptions.Default), includeDiagnostics: true), JsonOptions.Default)!.AsObject();
            if (finalCompile["success"]?.GetValue<bool>() != true)
                throw new ApiException(422, "PROJECT_COMPILE_FAILED", "Native post-harness project compile returned false.", finalCompile);
            journal["source_census"] = VerifyCompiledSources(finalCompile, pagePaths);
            if (journal["net_identifier_scope"] is JsonObject scope)
            {
                // The scope must survive the close and reopen; otherwise the saved project compiles flat again.
                scope["after_reopen"] = ProjectHierarchyMode(projectPath);
                if (scope["after_reopen"]?.GetValue<string>() != HierarchicalScope)
                    throw new ApiException(422, "PROJECT_SCOPE_READBACK_MISMATCH", "The saved project's net identifier scope did not persist.", scope.DeepClone());
            }
            var finalTotal = finalCompile["violation_count"]!.GetValue<int>();
            var finalViolations = finalCompile["violations"]!.AsArray();
            if (finalViolations.Count != finalTotal)
                throw new ApiException(422, "PROJECT_DIAGNOSTICS_TRUNCATED", "Full post-harness native violation set was not captured.", new
                {
                    total = finalTotal,
                    captured = finalViolations.Count
                });
            var activeDiagnostics = finalViolations.OfType<JsonObject>()
                .Where(row => row["suppressed"]?.GetValue<bool>() != true).ToArray();
            if (activeDiagnostics.Any(row => row["error_level"]!.GetValue<int>() >= 2))
                throw new ApiException(422, "PROJECT_ERC_ERRORS", "The saved candidate book has native compile errors.", activeDiagnostics);
            // Unconnected Harness Entry and wire-ending-inside-connector are
            // native warning-level diagnostics. They must not be certified as
            // a valid harness merely because DM_Compile returned success.
            if (activeDiagnostics.Any(row =>
                    (row["descriptor"]?.GetValue<string>() ?? "").Contains("Harness", StringComparison.OrdinalIgnoreCase) ||
                    (row["detail"]?.GetValue<string>() ?? "").Contains("Harness", StringComparison.OrdinalIgnoreCase)))
                throw new ApiException(422, "BOOK_HARNESS_TOPOLOGY_INCOMPLETE", "The saved candidate book has native harness-connectivity diagnostics.", activeDiagnostics);
            // Warning kinds the caller allowed for this book (never errors, which are refused above) are recorded in
            // the receipt; every other diagnostic still blocks, and the error names exactly those.
            var (allowedDiagnostics, blockingDiagnostics) = SplitAllowedWarnings(activeDiagnostics, allowedWarnings);
            journal["allowed_compile_warnings"] = new JsonObject
            {
                ["kinds"] = new JsonArray(allowedWarnings.Order(StringComparer.Ordinal).Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
                ["matched"] = new JsonArray(allowedDiagnostics.Select(row => (JsonNode?)row.DeepClone()).ToArray())
            };
            if (journal["provisional"]?["count"]?.GetValue<int>() == 0 && blockingDiagnostics.Length > 0)
                throw new ApiException(422, "PROJECT_COMPILE_DIAGNOSTICS", BlockingDiagnosticsMessage(blockingDiagnostics), new
                {
                    blocking = blockingDiagnostics,
                    blocking_kinds = blockingDiagnostics.Select(row => row["error_kind_name"]?.GetValue<string>() ?? "unknown").Distinct().Order(StringComparer.Ordinal).ToArray(),
                    allowed_kinds = allowedWarnings.Order(StringComparer.Ordinal).ToArray(),
                    allowed_matched = allowedDiagnostics.Length
                });
            journal["post_harness_compile"] = finalCompile.DeepClone();
            var finalNetlist = SheetDrawingBookNetlistCore.Verify(desired, finalCompile["connectivity"]!.AsObject());
            journal["post_harness_netlist"] = finalNetlist.DeepClone();
            if (finalNetlist["match"]?.GetValue<bool>() != true)
                throw new ApiException(422, "NETLIST_MISMATCH", "Post-harness compiled pin-net graph differs from the book plan.", finalNetlist);
            // The scaffold seeds the PrjPcb as a plain document list. Altium's shown compile above resolves the sheet
            // hierarchy from it, but its background (hidden) project load, which every later read uses, does not:
            // "Missing child-sheet ... in Symbol ...", unmatched sheet entries, no cross-sheet nets. Let Altium save
            // the verified project itself once, after the netlist check and before the state records its hash.
            journal["phase"] = "project-save";
            journal["project_save"] = SaveProjectNatively(projectPath);
            journal["phase"] = "state";
            // The state records page hashes as applied: write it only when every page is saved (none left modified).
            var documents = new JsonObject();
            foreach (var pair in pagePaths.OrderBy(value => value.Key, StringComparer.Ordinal))
            {
                VerifyPageSaved(client, pair.Key, pair.Value, null);
                documents[pair.Key] = HashFile(pair.Value);
            }
            var harnesses = new JsonObject();
            foreach (var definition in desired["harness_definitions"]!.AsArray().OfType<JsonObject>().OrderBy(value => value["name"]!.GetValue<string>(), StringComparer.Ordinal))
                harnesses[definition["name"]!.GetValue<string>()] = HashFile(Path.Combine(destination, definition["file_name"]!.GetValue<string>()));
            var state = new JsonObject
            {
                ["schema"] = "org.etch.sheet-drawing-book-state",
                ["version"] = "0.2.0",
                ["source_plan_base64"] = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(desired, JsonOptions.Default)),
                ["project_sha256"] = HashFile(projectPath),
                ["document_sha256"] = documents,
                ["harness_sha256"] = harnesses,
                ["plan_hash"] = actualPlanHash
            };
            ProviderDocuments.Write(statePath, state);
            journal["phase"] = "completed";
            journal["status"] = "applied";
            journal["project_sha256"] = HashFile(projectPath);
            journal["state_sha256"] = HashFile(statePath);
            journal["document_sha256"] = documents.DeepClone();
            journal["harness_sha256"] = harnesses.DeepClone();
            if (receiptPath is not null)
                ProviderDocuments.Write(receiptPath, journal);
            return journal;
        }
        catch (Exception error)
        {
            var rollbackErrors = new List<string>();
            foreach (var path in pagePaths.Values)
            {
                // BOOKFIX2: the operator's unsaved edit stays open + modified (never cleared or closed).
                if (priorModified.Contains(path))
                    continue;
                try
                {
                    if (IClientHelper.GetDocumentByPath(client, path) is { } open)
                    {
                        // An unsaved edit (failed save) of the job is discarded, never saved over the restore.
                        open.SetModified(false);
                        IClientHelper.CloseDocument(client, open);
                    }
                }
                catch (Exception closeError) { rollbackErrors.Add(path + ": " + closeError.Message); }
            }
            // BOOKFIX2: closing the project would close (or refuse on) a kept modified page; it stays open then.
            if (priorModified.Count == 0)
            {
                try
                {
                    WorkspaceActions.CloseProject(JsonSerializer.SerializeToElement(new
                    {
                        project_path = projectPath
                    }, JsonOptions.Default));
                }
                catch (Exception closeError) { rollbackErrors.Add(projectPath + ": " + closeError.Message); }
            }
            else
                journal["modified_kept"] = new JsonArray(priorModified.Select(path => (JsonNode?)JsonValue.Create(path)).ToArray());
            if (snapshot is not null)
            {
                try
                {
                    RestoreCandidateDirectory(destination, snapshot);
                }
                catch (Exception restoreError) { rollbackErrors.Add(destination + ": " + restoreError.Message); }
            }
            else
            {
                try
                {
                    if (Directory.Exists(destination))
                        Directory.Delete(destination, recursive: true);
                }
                catch (Exception deleteError) { rollbackErrors.Add(destination + ": " + deleteError.Message); }
                if (destinationExisted && !Directory.Exists(destination))
                {
                    try
                    {
                        Directory.CreateDirectory(destination);
                    }
                    catch (Exception createError) { rollbackErrors.Add(destination + ": " + createError.Message); }
                }
                if (!destinationExisted && Directory.Exists(destination) || destinationExisted && (!Directory.Exists(destination) || Directory.EnumerateFileSystemEntries(destination).Any()))
                    rollbackErrors.Add("candidate directory differs from its pre-apply empty/absent state");
            }
            // BOOKFIX1: the project first, so the operator's pages reopen inside it (not as free documents).
            try
            {
                priorProject.Reopen(client);
            }
            catch (Exception reopenError) { rollbackErrors.Add(projectPath + ": " + reopenError.Message); }
            var rollbackVerified = true;
            foreach (var priorDoc in priorDocs)
            {
                // BOOKFIX2: a kept page is not reloaded from the restored file (that would drop the edit); verified only
                // when it is still open + modified.
                if (priorModified.Contains(priorDoc.Path))
                {
                    rollbackVerified &= IClientHelper.GetDocumentByPath(client, priorDoc.Path)?.GetModified() == true;
                    continue;
                }
                try
                {
                    var reloaded = IClientHelper.GetDocumentByPath(client, priorDoc.Path) is null || priorDoc.ReloadRestored(client);
                    priorDoc.Settle(client);
                    rollbackVerified &= priorDoc.RollbackVerified(client, reloaded);
                }
                catch (Exception settleError) { rollbackVerified = false; rollbackErrors.Add(priorDoc.Path + ": " + settleError.Message); }
            }
            var projectOpenAfter = PriorProjectState.IsOpen(projectPath);
            journal["rollback_project"] = new JsonObject { ["was_open"] = priorProject.WasOpen, ["open_after"] = projectOpenAfter };
            rollbackVerified &= priorProject.RollbackVerified();
            journal["rollback_verified"] = rollbackVerified && rollbackErrors.Count == 0;
            // BOOKFIX1: a verified rollback removes its snapshot and the now-empty folders apply created; anything
            // short of verified keeps them all, and the reply names the backup.
            if (journal["rollback_verified"]!.GetValue<bool>())
                journal["cleanup"] = CleanupAfterVerifiedRollback(snapshot?.Root, destination, createdDirectories, backupsExisted);
            else
                journal["backup_kept"] = snapshot?.Root;
            journal["phase"] = "rolled-back";
            journal["status"] = rollbackErrors.Count == 0 ? "rolled-back" : "rollback-failed";
            journal["error"] = new JsonObject
            {
                ["type"] = error.GetType().Name,
                ["message"] = error.Message,
                ["code"] = (error as ApiException)?.Code,
                ["details"] = error is ApiException api && api.Details is not null
                    ? JsonSerializer.SerializeToNode(api.Details, JsonOptions.Default)
                    : null
            };
            journal["rollback_errors"] = new JsonArray(rollbackErrors.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
            // A rolled-back apply keeps its journal for the record, but never at receipt_path: that path names the
            // receipt of a completed apply, and a file there would block a retry (BOOK_RECEIPT_EXISTS).
            if (receiptPath is not null)
            {
                var rolledBack = RolledBackReceiptPath(receiptPath, DateTimeOffset.UtcNow);
                journal["rolled_back_receipt_path"] = rolledBack;
                ProviderDocuments.Write(rolledBack, journal);
            }
            throw new ApiException(rollbackErrors.Count == 0 ? 422 : 500, rollbackErrors.Count == 0 ? "BOOK_APPLY_ROLLED_BACK" : "BOOK_ROLLBACK_FAILED",
                (rollbackErrors.Count == 0 ? "Candidate book apply failed; the target directory was restored byte-exactly." : "Candidate book apply and rollback failed.")
                + (journal["backup_kept"]?.GetValue<string>() is { } kept ? " Rollback not verified; backup kept at " + kept + "." : ""), journal);
        }
    }

    // Per-book allowlist of compile WARNING kinds (Altium TErrorKind member names, for example
    // eError_NetsWithNoDrivingSource). Errors are never allowed: they are refused before this list is read.
    internal static HashSet<string> AllowedWarningKinds(JsonElement parameters)
    {
        var kinds = new HashSet<string>(StringComparer.Ordinal);
        if (!parameters.TryGetProperty("allowed_compile_warnings", out var value) || value.ValueKind == JsonValueKind.Null)
            return kinds;
        if (value.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "ALLOWED_WARNINGS_INVALID", "allowed_compile_warnings must be an array of Altium error-kind names.");
        foreach (var item in value.EnumerateArray())
        {
            var name = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) || !name.StartsWith("e", StringComparison.Ordinal))
                throw new ApiException(400, "ALLOWED_WARNINGS_INVALID", "Each allowed warning is an Altium error-kind name such as eError_NetsWithNoDrivingSource; the compile error names them in blocking_kinds.");
            kinds.Add(name);
        }
        return kinds;
    }

    internal static (JsonObject[] Allowed, JsonObject[] Blocking) SplitAllowedWarnings(IReadOnlyList<JsonObject> diagnostics, IReadOnlySet<string> allowed)
    {
        bool IsAllowed(JsonObject row) =>
            (row["error_level"]?.GetValue<int>() ?? 2) < 2 && row["error_kind_name"]?.GetValue<string>() is { } kind && allowed.Contains(kind);
        return (diagnostics.Where(IsAllowed).ToArray(), diagnostics.Where(row => !IsAllowed(row)).ToArray());
    }

    internal static string BlockingDiagnosticsMessage(IReadOnlyList<JsonObject> blocking) =>
        "The non-provisional candidate book has native compile diagnostics that block the apply: " +
        string.Join("; ", blocking.GroupBy(row => (Kind: row["error_kind_name"]?.GetValue<string>() ?? "unknown", Text: row["descriptor"]?.GetValue<string>() ?? ""))
            .Select(group => group.Key.Kind + " (" + group.Key.Text + ") x" + group.Count().ToString(System.Globalization.CultureInfo.InvariantCulture))) +
        ". Fix them, or allow warning kinds for this book with allowed_compile_warnings (errors are never allowed).";

    private static JsonObject Blocker(string code, string message) => new() { ["code"] = code, ["message"] = message };

    // Altium's Automatic net identifier scope compiles a project hierarchically only when some sheet symbol has a sheet
    // entry; with none it compiles the project flat, so every child part loses its sheet-symbol path (\C1) and the
    // netlist check keys it to the top page. A book with sheet symbols but no entries therefore needs the explicit
    // Hierarchical scope (power ports stay global). A new book gets it at scaffold time; an existing project in
    // another scope is refused in the plan.
    internal const string HierarchicalScope = "eFlatten_Hierarchical_GlobalPorts";

    internal static bool EntrylessHierarchy(JsonObject desired)
    {
        var symbols = new List<JsonObject>();
        void Collect(JsonArray? objects)
        {
            foreach (var row in objects?.OfType<JsonObject>() ?? [])
                if (row["kind"]?.GetValue<string>() == "sheet_symbol")
                    symbols.Add(row);
        }
        Collect(desired["objects"] as JsonArray);
        foreach (var child in desired["children"]?.AsArray().OfType<JsonObject>() ?? [])
            Collect(child["objects"] as JsonArray);
        return symbols.Count > 0 && symbols.All(symbol => (symbol["entries"] as JsonArray)?.Count is null or 0);
    }

    internal static string? HierarchyScopeMessage(string? mode) =>
        mode is HierarchicalScope or "eFlatten_Hierarchical_Strict"
            ? null
            : "The book's sheet symbols have no sheet entries and the project's net identifier scope is " + (mode ?? "unknown") +
              ". Altium then compiles the project flat: child-sheet parts lose their sheet path and the netlist check cannot " +
              "place them on their pages. Add a sheet entry, or set the project's net identifier scope to Hierarchical " +
              "(project options, net_identifier scope " + HierarchicalScope + ") and plan again.";

    private static string? ProjectHierarchyMode(string projectPath)
    {
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
        return ProjectOptionsActions.HierarchyModeName(project);
    }

    private static JsonObject SetHierarchicalScope(string projectPath)
    {
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
        var before = ProjectOptionsActions.HierarchyModeName(project);
        var beforeSha256 = HashFile(projectPath);
        if (!ProjectOptionsActions.SetHierarchicalScope(project))
            throw new ApiException(422, "PROJECT_OPTIONS_UNAVAILABLE", projectPath);
        var after = ProjectOptionsActions.HierarchyModeName(project);
        if (after != HierarchicalScope)
            throw new ApiException(422, "PROJECT_SCOPE_READBACK_MISMATCH", "The project's net identifier scope did not read back as " + HierarchicalScope + ".", new { before, after });
        var save = new JsonObject { ["before_sha256"] = beforeSha256, ["after_sha256"] = HashFile(projectPath) };
        save["before"] = before;
        save["after"] = after;
        save["reason"] = "sheet symbols without sheet entries";
        return save;
    }

    private static void VerifyPageSaved(IClient client, string key, string path, JsonObject? pageReceipt)
    {
        var unsaved = IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true;
        var wrote = pageReceipt is not null && new[] { "sheet_options", "primitives", "blocks", "title_block" }.Any(pageReceipt.ContainsKey);
        var unchanged = wrote && pageReceipt!["before_sha256"]!.GetValue<string>() == pageReceipt["after_sha256"]!.GetValue<string>();
        if (unsaved || unchanged)
            throw new ApiException(422, "BOOK_PAGE_NOT_SAVED", "Book page " + key + " was not saved to disk; the apply rolls back.", new
            {
                page_key = key,
                path,
                unsaved_in_altium = unsaved,
                unchanged_on_disk = unchanged,
                read_only = File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0
            });
    }

    private static JsonObject SaveProjectNatively(string projectPath)
    {
        var before = HashFile(projectPath);
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        var serverDocument = IProjectHelper.DM_ServerDocument(project) ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", projectPath);
        serverDocument.SetModified(true);
        PcbPreSave.Clear(serverDocument);
        if (!Etch.ProviderData.RestartRollbackCore.Sealed(serverDocument.DoSafeFileSave("")))
            throw new ApiException(422, "PROJECT_SAVE_REJECTED", projectPath);
        return new JsonObject { ["before_sha256"] = before, ["after_sha256"] = HashFile(projectPath) };
    }

    internal static string RolledBackReceiptPath(string receiptPath, DateTimeOffset utc)
    {
        var directory = Path.GetDirectoryName(receiptPath)!;
        var stem = Path.GetFileNameWithoutExtension(receiptPath) + ".rolled-back-" + utc.UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var extension = Path.GetExtension(receiptPath);
        var candidate = Path.Combine(directory, stem + extension);
        for (var index = 2; File.Exists(candidate); index++)
            candidate = Path.Combine(directory, stem + "-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture) + extension);
        return candidate;
    }

    // The book places every part, port and label hotspot on Altium's 100-mil grid (see BOOK_UNIT_CONTRACT_MISMATCH).
    // A template whose snap grid does not divide 100 mil (a metric template such as ISO A3 Landscape) makes Altium's
    // compile report every placed object "Off grid", and the apply rolls back only after all its work. Read the
    // template's snap grid natively in the plan and refuse it there, before any change.
    internal const long BookGridCoord = 1_000_000;

    internal static string? TemplateGridMessage(long snapGridCoord) =>
        snapGridCoord > 0 && BookGridCoord % snapGridCoord == 0
            ? null
            : "The sheet template's snap grid is " + (snapGridCoord / 10_000.0).ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) +
              " mil (" + (snapGridCoord * 0.00000254).ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) + " mm). " +
              "The book places parts and labels on a 100 mil grid, so Altium would report them off grid and the apply would roll back. " +
              "Use a template whose snap grid divides 100 mil (for example ANSI B Landscape), or set the template's snap grid to 100 mil.";

    // A sheet template is copied byte for byte into every new page. Design objects in it (parts, sheet symbols,
    // ports, wires, buses, labels, power objects, harness objects, directives) would land on every page and join the
    // compiled netlist, so the plan refuses such a template instead of guessing what to clear. Title-block graphics
    // (lines, text, rectangles, images) and sheet parameters stay allowed.
    internal static readonly string[] TemplateDesignObjectKinds =
    [
        "eSchComponent", "eSheetSymbol", "eReuseSheetSymbol", "eSheetEntry", "ePort", "eWire", "eBus", "eBusEntry",
        "eNetLabel", "ePowerObject", "eJunction", "eHarnessConnector", "eHarnessEntry", "eSignalHarness", "eBlanket",
        "eParameterSet", "eNoERC"
    ];

    internal static string? TemplateDesignObjectMessage(IReadOnlyDictionary<string, int> counts)
    {
        var found = TemplateDesignObjectKinds.Where(kind => counts.GetValueOrDefault(kind) > 0)
            .Select(kind => kind[1..] + " x" + counts[kind].ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        return found.Length == 0
            ? null
            : "The sheet template holds design objects (" + string.Join(", ", found) + "). A template is copied into every new " +
              "page, so these would appear on each page and join the netlist. Use a blank template that holds only the sheet " +
              "border and title block (graphics, text and sheet parameters).";
    }

    private static List<JsonObject> TemplateBlockers(string templatePath)
    {
        var blockers = new List<JsonObject>();
        var client = DXP.GlobalVars.Client ?? throw new ApiException(503, "CLIENT_UNAVAILABLE", "Altium client is unavailable.");
        var wasOpen = IClientHelper.GetDocumentByPath(client, templatePath) is not null;
        try
        {
            _ = IClientHelper.OpenDocument(client, "SCH", templatePath) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", templatePath);
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
            var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, templatePath) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", templatePath);
            if (TemplateGridMessage(schematic.GetState_SnapGridSize()) is { } gridMessage)
                blockers.Add(Blocker("TEMPLATE_GRID_INCOMPATIBLE", gridMessage));
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", templatePath);
            try
            {
                for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                    if (AltiumEnum.NameOf((SCH.TObjectId)value.Internal_GetState_ObjectId()) is { } name)
                        counts[name] = counts.GetValueOrDefault(name) + 1;
            }
            finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
            if (TemplateDesignObjectMessage(counts) is { } objectMessage)
                blockers.Add(Blocker("TEMPLATE_NOT_BLANK", objectMessage));
            return blockers;
        }
        finally
        {
            if (!wasOpen && IClientHelper.GetDocumentByPath(client, templatePath) is { } open)
                IClientHelper.CloseDocument(client, open);
        }
    }
    private static JsonObject VerifyCompiledSources(JsonObject compile, IReadOnlyDictionary<string, string> pagePaths)
    {
        var census = compile["native_census"] as JsonObject ?? throw new ApiException(422, "BOOK_COMPILE_CENSUS_MISSING", "Native project compile did not return its source-document census.");
        var sources = census["source_documents"] as JsonArray ?? throw new ApiException(422, "BOOK_COMPILE_CENSUS_MISSING", "Native project compile did not enumerate source documents.");
        var expected = pagePaths.Values.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var observed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unloaded = new JsonArray();
        foreach (var source in sources.OfType<JsonObject>())
        {
            var path = source["path"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(path))
                throw new ApiException(422, "BOOK_COMPILE_SOURCE_IDENTITY_MISSING", "Compiled source has no path.", census);
            if (!observed.Add(Path.GetFullPath(path)))
                throw new ApiException(422, "BOOK_COMPILE_SOURCE_DUPLICATE", "Compiled project enumerated one SchDoc twice: " + path, census);
            if (source["loaded"]?.GetValue<bool>() != true)
                unloaded.Add(path);
        }
        var missing = expected.Except(observed, StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray();
        var unexpected = observed.Except(expected, StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray();
        var result = new JsonObject
        {
            ["expected_count"] = expected.Count,
            ["observed_count"] = observed.Count,
            ["missing"] = new JsonArray(missing.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
            ["unexpected"] = new JsonArray(unexpected.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
            ["unloaded"] = unloaded
        };
        if (missing.Length > 0 || unexpected.Length > 0 || unloaded.Count > 0 || sources.Count != expected.Count ||
            census["source_document_count"]?.GetValue<int>() != expected.Count || census["source_loaded_count"]?.GetValue<int>() != expected.Count)
            throw new ApiException(422, "BOOK_COMPILE_SOURCE_SET_MISMATCH", "Native compile did not load exactly the planned SchDoc set.", result);
        result["match"] = true;
        return result;
    }
    private static JsonObject ProvisionalReport(JsonObject desired)
    {
        var rows = new JsonArray();
        void Add(string page, JsonArray? markers)
        {
            foreach (var marker in markers?.OfType<JsonObject>() ?? [])
                rows.Add(new JsonObject
                {
                    ["page_key"] = page,
                    ["id"] = marker["id"]?.DeepClone(),
                    ["reason"] = marker["reason"]?.DeepClone(),
                    ["owner"] = marker["owner"]?.DeepClone(),
                    ["replacement_key"] = marker["replacement_key"]?.DeepClone(),
                    ["object_ids"] = marker["object_ids"]?.DeepClone(),
                    ["region"] = marker["region"]?.DeepClone()
                });
        }
        Add(desired["project"]!["page_key"]!.GetValue<string>(), desired["provisional"] as JsonArray);
        foreach (var child in desired["children"]!.AsArray().OfType<JsonObject>())
            Add(child["page_key"]!.GetValue<string>(), child["provisional"] as JsonArray);
        return new JsonObject { ["count"] = rows.Count, ["markers"] = rows, ["blocking"] = false };
    }
    private sealed record CandidateSnapshot(string Root, string[] Inventory);

    /// <summary>BOOKFIX1: <paramref name="destination"/> and each missing ancestor, deepest first (empty when it exists).</summary>
    private static List<string> MissingDirectories(string destination)
    {
        var missing = new List<string>();
        for (var directory = Path.GetFullPath(destination); !string.IsNullOrEmpty(directory) && !Directory.Exists(directory); directory = Path.GetDirectoryName(directory))
            missing.Add(directory);
        return missing;
    }

    /// <summary>BOOKFIX1: after a verified rollback, delete the snapshot, the backups folder when this apply created it
    /// and is now empty, and each folder apply created that is now empty (deepest first, never recursive). A failure
    /// here does not undo the verified rollback; it is listed in cleanup_errors.</summary>
    private static JsonObject CleanupAfterVerifiedRollback(string? snapshotRoot, string destination, List<string> createdDirectories, bool backupsExisted)
    {
        var removed = new JsonArray();
        var errors = new JsonArray();
        var candidates = new List<string>();
        if (snapshotRoot is not null)
        {
            try
            {
                if (Directory.Exists(snapshotRoot))
                    Directory.Delete(snapshotRoot, recursive: true);
                removed.Add(snapshotRoot);
            }
            catch (Exception error) { errors.Add(snapshotRoot + ": " + error.Message); }
        }
        if (!backupsExisted)
            candidates.Add(Path.Combine(Path.GetDirectoryName(destination)!, ".etch-book-backups"));
        candidates.AddRange(createdDirectories);
        foreach (var directory in candidates)
        {
            try
            {
                if (!Directory.Exists(directory) || Directory.EnumerateFileSystemEntries(directory).Any())
                    continue;
                Directory.Delete(directory, recursive: false);
                removed.Add(directory);
            }
            catch (Exception error) { errors.Add(directory + ": " + error.Message); }
        }
        return new JsonObject { ["removed"] = removed, ["cleanup_errors"] = errors };
    }

    /// <summary>BOOKFIX2: the target pages and the PrjPcb that are open + modified now (lookup only, nothing opened).
    /// A page not open, or a project not open, is never unsaved.</summary>
    internal static List<string> UnsavedTargets(IClient client, IEnumerable<string> pagePaths, string projectPath)
    {
        var unsaved = pagePaths.Where(path => IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true).ToList();
        if (ProjectModified(client, projectPath))
            unsaved.Add(projectPath);
        return unsaved;
    }

    /// <summary>BOOKFIX2: the PrjPcb as a client document or as the open project's server document is modified.</summary>
    private static bool ProjectModified(IClient client, string projectPath)
    {
        if (IClientHelper.GetDocumentByPath(client, projectPath)?.GetModified() == true)
            return true;
        return PriorProjectState.Find(projectPath) is { } project && IProjectHelper.DM_ServerDocument(project)?.GetModified() == true;
    }

    /// <summary>BOOKFIX1 (BOOKLIVE2 flag 1): the open state of the book's project before apply. The rollback closes the
    /// project (and its pages); Reopen shows it again when the operator had it open, before the pages settle, so they
    /// reopen inside it. RollbackVerified = the open state after the rollback equals the state before apply.</summary>
    private sealed record PriorProjectState(string Path, bool WasOpen)
    {
        internal static PriorProjectState Capture(string path) => new(path, IsOpen(path));

        /// <summary>The open project with this path, or null; a lookup only (never opens it).</summary>
        internal static IProject? Find(string path)
        {
            if (DXP.GlobalVars.DXPWorkSpace is not { } raw)
                return null;
            var workspace = (IWorkspace)(object)raw;
            return Enumerable.Range(0, workspace.DM_ProjectCount()).Select(index => IWorkspaceHelper.DM_Projects(workspace, index))
                .FirstOrDefault(project => project is not null && string.Equals(project.DM_ProjectFullPath(), path, StringComparison.OrdinalIgnoreCase));
        }

        internal static bool IsOpen(string path) => Find(path) is not null;

        internal void Reopen(IClient client)
        {
            if (!WasOpen || IsOpen(Path))
                return;
            var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new IOException("Altium workspace is not available."));
            var hashBeforeOpen = DocumentLifecycleCore.TryFileSha256(Path);
            var opened = workspace.DM_OpenProject(Path, true) ?? throw new IOException("operator project did not reopen: " + Path);
            // The open itself may flag the project file modified; cleared only under the B8 refusal rule, never saved.
            _ = ProjectLoadTransient.Clear(client, opened, Path, false, hashBeforeOpen, "rollback-reopen");
        }

        internal bool RollbackVerified() => IsOpen(Path) == WasOpen;
    }

    private static CandidateSnapshot SnapshotCandidateDirectory(string destination)
    {
        if (!Directory.Exists(destination))
            throw new ApiException(409, "BOOK_CANDIDATE_MISSING", destination);
        if (!IsCandidate(Path.Combine(destination, "book.SchDoc")))
            throw new ApiException(403, "CANDIDATE_REQUIRED", destination);
        var inventory = TreeInventory(destination);
        var root = Path.Combine(Path.GetDirectoryName(destination)!, ".etch-book-backups", Guid.NewGuid().ToString("N"));
        var original = Path.Combine(root, "original");
        CopyTree(destination, original);
        if (!inventory.SequenceEqual(TreeInventory(original), StringComparer.Ordinal))
            throw new ApiException(500, "BOOK_BACKUP_MISMATCH", "Candidate snapshot differs from its source; no native mutation started.", new
            {
                destination,
                backup_root = root
            });
        return new CandidateSnapshot(root, inventory);
    }

    private static void RestoreCandidateDirectory(string destination, CandidateSnapshot snapshot)
    {
        var failed = Path.Combine(snapshot.Root, "failed-applied");
        if (Directory.Exists(failed))
            throw new IOException("rollback quarantine already exists: " + failed);
        if (Directory.Exists(destination))
            Directory.Move(destination, failed);
        CopyTree(Path.Combine(snapshot.Root, "original"), destination);
        if (!snapshot.Inventory.SequenceEqual(TreeInventory(destination), StringComparer.Ordinal))
            throw new IOException("restored candidate file/directory inventory or SHA-256 differs from the pre-apply snapshot");
    }

    private static void CopyTree(string source, string destination)
    {
        void Walk(string from, string to)
        {
            if ((File.GetAttributes(from) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("candidate directory contains a reparse point: " + from);
            Directory.CreateDirectory(to);
            foreach (var entry in Directory.EnumerateFileSystemEntries(from).OrderBy(value => value, StringComparer.Ordinal))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("candidate directory contains a reparse point: " + entry);
                var output = Path.Combine(to, Path.GetFileName(entry));
                if ((attributes & FileAttributes.Directory) != 0)
                    Walk(entry, output);
                else
                    File.Copy(entry, output, overwrite: false);
            }
        }
        Walk(source, destination);
    }

    private static string[] TreeInventory(string root)
    {
        var rows = new List<string>();
        void Walk(string directory)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory).OrderBy(value => value, StringComparer.Ordinal))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("candidate directory contains a reparse point: " + entry);
                var relative = Path.GetRelativePath(root, entry).Replace('\\', '/');
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    rows.Add("D:" + relative);
                    Walk(entry);
                }
                else
                    rows.Add("F:" + relative + ":" + HashFile(entry));
            }
        }
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("candidate directory contains a reparse point: " + root);
        Walk(root);
        return [.. rows.OrderBy(value => value, StringComparer.Ordinal)];
    }
    /// <summary>Operator keep: re-baseline the book state to the current native bytes of named pages
    /// and/or the project file, so an accepted hand edit (or a project completed with its PcbDoc)
    /// no longer blocks as PLAN_STALE. Later book applies still update generator-owned objects.</summary>
    internal static object Accept(JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.sheet_book.accept params", "target_path", "project_path", "state_path", "pages", "project", "expected_state_sha256");
        var targetPath = Allowed(Required(parameters, "target_path"));
        var projectPath = Allowed(Required(parameters, "project_path"));
        var statePath = Allowed(JsonFields.String(parameters, "state_path") ?? targetPath + ".etch-book-state.json");
        if (!IsCandidate(statePath) || !IsCandidate(projectPath))
            throw new ApiException(403, "CANDIDATE_REQUIRED", "Accept runs on candidate or daily work-root books only; release roots require an operator-gated promotion.");
        if (!File.Exists(statePath))
            throw new ApiException(404, "BOOK_STATE_NOT_FOUND", statePath);
        var before = HashFile(statePath);
        var expected = JsonFields.String(parameters, "expected_state_sha256");
        if (expected is not null && !FileSha256.Matches(expected, before))
            throw new ApiException(409, "NATIVE_STATE_STALE", "Book state changed after inspection.", new
            {
                expected,
                actual = before
            });
        var state = ProviderDocuments.Read(statePath);
        if (state["schema"]?.GetValue<string>() != "org.etch.sheet-drawing-book-state" || state["version"]?.GetValue<string>() != "0.2.0")
            throw new ApiException(422, "BOOK_STATE_INVALID", "Managed state has the wrong schema/version.");
        var prior = JsonNode.Parse(Convert.FromBase64String(state["source_plan_base64"]!.GetValue<string>()))!.AsObject();
        var paths = BookPagePaths(prior, Path.GetDirectoryName(statePath)!);
        var documents = state["document_sha256"] as JsonObject ?? throw new ApiException(422, "BOOK_STATE_INVALID", "Managed state has no document hashes.");
        var accepted = new JsonArray();
        foreach (var page in (parameters.TryGetProperty("pages", out _) ? JsonFields.Strings(parameters, "pages") : []).Distinct(StringComparer.Ordinal))
        {
            if (!paths.TryGetValue(page, out var path))
                throw new ApiException(404, "BOOK_PAGE_NOT_FOUND", page);
            if (!File.Exists(path))
                throw new ApiException(404, "BOOK_PAGE_FILE_NOT_FOUND", path);
            var now = HashFile(path);
            accepted.Add(new JsonObject { ["page_key"] = page, ["before"] = documents[page]?.GetValue<string>(), ["after"] = now });
            documents[page] = now;
        }
        if (JsonFields.Bool(parameters, "project", false))
        {
            var now = HashFile(projectPath);
            accepted.Add(new JsonObject { ["page_key"] = null, ["project"] = true, ["before"] = state["project_sha256"]?.GetValue<string>(), ["after"] = now });
            state["project_sha256"] = now;
        }
        if (accepted.Count == 0)
            throw new ApiException(400, "NOTHING_TO_ACCEPT", "Name pages and/or set project=true.");
        var backup = statePath + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak";
        { File.Copy(statePath, backup, false); Etch.ProviderData.RestartRollbackCore.Track(statePath, backup); }
        ProviderDocuments.Write(statePath, state);
        return new
        {
            status = "accepted",
            state_path = statePath,
            accepted,
            backup,
            state_sha256_before = before,
            state_sha256_after = HashFile(statePath),
            authority = "book state re-baselined to the current native bytes of the named pages/project (operator keep); generator-owned objects are still updated by later applies"
        };
    }

    private static Dictionary<string, string> BookPagePaths(JsonObject desired, string destination)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var top = desired["project"]!.AsObject();
        result.Add(top["page_key"]!.GetValue<string>(), Path.Combine(destination, top["doc_name"]!.GetValue<string>()));
        foreach (var child in desired["children"]!.AsArray().OfType<JsonObject>())
            result.Add(child["page_key"]!.GetValue<string>(), Path.Combine(destination, child["doc_name"]!.GetValue<string>()));
        return result;
    }

    private static JsonObject ScaffoldDesired(JsonObject desired, string? templatePath, string projectPath)
    {
        var project = desired["project"]!.AsObject();
        var documents = new JsonArray();
        void Add(string key, string file, JsonObject sheet)
        {
            var document = new JsonObject
            {
                ["id"] = key,
                ["kind"] = "schdoc",
                ["file"] = file,
                ["document_options"] = SheetOptions(sheet)
            };
            // Without a template key project.scaffold lets Altium create the SchDoc (source altium-new-document).
            if (templatePath is not null)
                document["template"] = templatePath;
            documents.Add(document);
        }
        Add(project["page_key"]!.GetValue<string>(), project["doc_name"]!.GetValue<string>(), desired["sheet"]!.AsObject());
        foreach (var child in desired["children"]!.AsArray().OfType<JsonObject>())
            Add(child["page_key"]!.GetValue<string>(), child["doc_name"]!.GetValue<string>(), child["sheet"]!.AsObject());
        return new JsonObject
        {
            ["project"] = new JsonObject { ["name"] = Path.GetFileNameWithoutExtension(projectPath) },
            ["documents"] = documents
        };
    }

    private static JsonObject SheetOptions(JsonObject sheet)
    {
        var format = sheet["format"]!.GetValue<string>();
        var options = new JsonObject
        {
            ["sheet_style"] = format == "Custom" ? "custom" : format,
            ["orientation"] = sheet["orientation"]!.GetValue<string>()
        };
        if (format == "Custom")
        {
            options["use_custom"] = true;
            options["custom_width_nm"] = NativeUnits.CoordToNanometers(sheet["custom_size"]!["w"]!.GetValue<int>());
            options["custom_height_nm"] = NativeUnits.CoordToNanometers(sheet["custom_size"]!["h"]!.GetValue<int>());
        }
        return options;
    }

    private static JsonArray AddChildSheets(IClient client, JsonObject book, Dictionary<string, string> pagePaths, string projectPath, string? templatePath, string? templateHash)
    {
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        var serverDocument = IProjectHelper.DM_ServerDocument(project) ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", projectPath);
        if (serverDocument.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Candidate PrjPcb has unsaved changes; child-sheet addition refused.");
        var added = new JsonArray();
        foreach (var key in book["new_page_keys"]!.AsArray().Select(value => value!.GetValue<string>()))
        {
            if (templatePath is not null && HashFile(templatePath) != templateHash)
                throw new ApiException(409, "TEMPLATE_STALE", "Blank SchDoc template changed during child-sheet addition.");
            var page = book["native_pages"]!.AsArray().OfType<JsonObject>().Single(value => value["page_key"]!.GetValue<string>() == key);
            var path = pagePaths[key];
            ProjectScaffoldActions.CreateBlankSchDoc(client, path, templatePath, JsonSerializer.SerializeToElement(SheetOptions(page["sheet_options"]!.AsObject()), JsonOptions.Default));
            if (project.DM_IndexOfSourceDocument(path) >= 0)
                throw new ApiException(409, "BOOK_CHILD_ALREADY_ATTACHED", path);
            project.DM_AddSourceDocument(path);
            if (project.DM_IndexOfSourceDocument(path) < 0)
                throw new ApiException(422, "BOOK_CHILD_ATTACH_READBACK_MISMATCH", path);
            added.Add(new JsonObject { ["page_key"] = key, ["path"] = path, ["native_sha256"] = HashFile(path) });
        }
        serverDocument.SetModified(true);
        PcbPreSave.Clear(serverDocument);
        if (!Etch.ProviderData.RestartRollbackCore.Sealed(serverDocument.DoSafeFileSave("")))
            throw new ApiException(422, "PROJECT_SAVE_REJECTED", projectPath);
        WorkspaceActions.CloseProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        var reopened = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        foreach (var key in book["new_page_keys"]!.AsArray().Select(value => value!.GetValue<string>()))
            if (reopened.DM_IndexOfSourceDocument(pagePaths[key]) < 0)
                throw new ApiException(422, "BOOK_CHILD_PROJECT_READBACK_MISMATCH", pagePaths[key]);
        return added;
    }

    private static void VerifyHarnessDefinitions(JsonObject desired, JsonObject native, string destination)
    {
        if (native["definitions_available"]?.GetValue<bool>() != true)
            throw new ApiException(422, "HARNESS_DEFINITION_READBACK_UNAVAILABLE", "Native harness-definition list could not be read.", native);
        var actual = native["definitions"]!.AsArray().OfType<JsonObject>()
            .ToDictionary(value => value["harness_id"]!.GetValue<string>(), StringComparer.Ordinal);
        var expected = desired["harness_definitions"]!.AsArray().OfType<JsonObject>().ToArray();
        foreach (var definition in expected)
        {
            var name = definition["name"]!.GetValue<string>();
            var path = Path.Combine(destination, definition["file_name"]!.GetValue<string>());
            if (!File.Exists(path))
                throw new ApiException(422, "HARNESS_DEFINITION_FILE_MISSING", path);
            if (!actual.TryGetValue(name, out var readback))
                throw new ApiException(422, "HARNESS_DEFINITION_NATIVE_MISSING", name);
            var wanted = definition["entries"]!.AsArray().Select(value => value!.GetValue<string>()).OrderBy(value => value, StringComparer.Ordinal).ToArray();
            var observed = readback["entries"]!.AsArray().Select(value => value!.GetValue<string>()).OrderBy(value => value, StringComparer.Ordinal).ToArray();
            if (!wanted.SequenceEqual(observed, StringComparer.Ordinal))
                throw new ApiException(422, "HARNESS_DEFINITION_MISMATCH", name, new
                {
                    expected = wanted,
                    actual = observed
                });
        }
        if (actual.Count != expected.Length)
            throw new ApiException(422, "HARNESS_DEFINITION_EXTRA", "The native project contains undeclared harness definitions.", new
            {
                expected = expected.Length,
                actual = actual.Count
            });
    }
    private static JsonArray GenerateHarnessDefinitionsFromNativeConnectors(IClient client, JsonObject desired, IProject project,
        IReadOnlyDictionary<string, string> pagePaths, string destination)
    {
        var results = new JsonArray();
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "Native schematic server is unavailable.");
        var definitions = desired["harness_definitions"]!.AsArray().OfType<JsonObject>().ToArray();
        foreach (var byFile in definitions.GroupBy(value => value["file_name"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase))
        {
            var fileName = byFile.Key;
            var sheetName = Path.ChangeExtension(fileName, ".SchDoc");
            var sheetPath = pagePaths.Values.SingleOrDefault(path => Path.GetFileName(path).Equals(sheetName, StringComparison.OrdinalIgnoreCase))
                ?? throw new ApiException(422, "HARNESS_SOURCE_SHEET_MISSING", "Harness file must be named for a source sheet: " + fileName);
            var document = IClientHelper.GetDocumentByPath(client, sheetPath) ?? IClientHelper.OpenDocument(client, "SCH", sheetPath)
                ?? throw new ApiException(422, "HARNESS_SOURCE_OPEN_FAILED", sheetPath);
            if (document.GetModified())
                throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", sheetPath);
            var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, sheetPath)
                ?? throw new ApiException(422, "HARNESS_SOURCE_NATIVE_UNAVAILABLE", sheetPath);
            var native = new SortedDictionary<string, HarnessConnectorDef>(StringComparer.Ordinal);
            var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic)
                ?? throw new ApiException(422, "HARNESS_SOURCE_ITERATOR_UNAVAILABLE", sheetPath);
            try
            {
                for (var primitive = SCH.ISch_IteratorHelper.FirstSchObject(iterator); primitive is not null; primitive = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                {
                    if (primitive.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eHarnessConnector"))
                        continue;
                    var connector = (SCH.ISch_HarnessConnector)primitive;
                    var type = SCH.ISch_HarnessConnectorHelper.GetState_SchHarnessConnectorType(connector).GetState_Text();
                    if (string.IsNullOrWhiteSpace(type))
                        throw new ApiException(422, "HARNESS_NATIVE_TYPE_MISSING", sheetPath);
                    var definition = new HarnessConnectorDef(type, false);
                    var entries = SCH.ISch_BasicContainerHelper.SchIterator_Create(connector)
                        ?? throw new ApiException(422, "HARNESS_ENTRY_ITERATOR_UNAVAILABLE", type);
                    try
                    {
                        for (var child = SCH.ISch_IteratorHelper.FirstSchObject(entries); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(entries))
                            if (child.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eHarnessEntry"))
                                definition.AddEntry(((SCH.ISch_HarnessEntry)child).GetState_Name());
                    }
                    finally { var owned = entries; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(connector, ref owned); }
                    if (definition.Entries.Count == 0)
                        throw new ApiException(422, "HARNESS_NATIVE_ENTRIES_MISSING", type);
                    if (native.TryGetValue(type, out var prior))
                    {
                        if (!prior.Entries.OrderBy(value => value, StringComparer.Ordinal).SequenceEqual(definition.Entries.OrderBy(value => value, StringComparer.Ordinal), StringComparer.Ordinal))
                            throw new ApiException(422, "HARNESS_NATIVE_CONFLICT", type);
                    }
                    else
                        native.Add(type, definition);
                }
            }
            finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
            var wanted = byFile.ToDictionary(value => value["name"]!.GetValue<string>(), StringComparer.Ordinal);
            if (!native.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(wanted.Keys))
                throw new ApiException(422, "HARNESS_NATIVE_SET_MISMATCH", fileName,
                    new
                    {
                        native = native.Keys.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                        expected = wanted.Keys.OrderBy(value => value, StringComparer.Ordinal).ToArray()
                    });
            foreach (var pair in native)
            {
                var expected = wanted[pair.Key]["entries"]!.AsArray().Select(value => value!.GetValue<string>()).OrderBy(value => value, StringComparer.Ordinal).ToArray();
                var actual = pair.Value.Entries.OrderBy(value => value, StringComparer.Ordinal).ToArray();
                if (!expected.SequenceEqual(actual, StringComparer.Ordinal))
                    throw new ApiException(422, "HARNESS_NATIVE_ENTRIES_MISMATCH", pair.Key, new
                    {
                        expected,
                        actual
                    });
            }
            var output = Path.Combine(destination, fileName);
            var storage = new SchematicHarnessDefinitionsStorageManager(() => output);
            storage.StoreHarnessDefinitions(native);
            if (!File.Exists(output))
                throw new ApiException(422, "HARNESS_NATIVE_WRITE_MISSING", output);
            if (project.DM_IndexOfSourceDocument(output) < 0)
            {
                project.DM_AddSourceDocument(output);
                var projectDocument = IProjectHelper.DM_ServerDocument(project)
                    ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", project.DM_ProjectFullPath());
                projectDocument.SetModified(true);
                PcbPreSave.Clear(projectDocument);
                { projectDocument.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            }
            results.Add(new JsonObject
            {
                ["source_sheet"] = sheetPath,
                ["file_path"] = output,
                ["native_sha256"] = HashFile(output),
                ["definition_count"] = native.Count,
                ["authority"] = "Altium SCH connector/entry readback → Altium.Sch.Core native harness storage manager"
            });
        }
        return results;
    }
    private static JsonArray ProjectNativePages(JsonObject desired, JsonArray operations, JsonArray documents, string libraryPath, string librarySha256, JsonArray blockers)
    {
        var result = new JsonArray();
        foreach (var pageNode in desired["apply_order"]!.AsArray())
        {
            var page = pageNode!.GetValue<string>();
            var primitives = new JsonArray();
            var blocks = new JsonArray();
            var blockDeletions = new JsonArray();
            var sheet = page == desired["project"]!["page_key"]!.GetValue<string>() ? desired["sheet"]!.AsObject() : desired["children"]!.AsArray().OfType<JsonObject>().Single(value => value["page_key"]!.GetValue<string>() == page)["sheet"]!.AsObject();
            var document = documents.OfType<JsonObject>().Single(value => value["page_key"]!.GetValue<string>() == page);
            foreach (var operation in operations.OfType<JsonObject>().Where(row => row["page_key"]!.GetValue<string>() == page && row["action"]!.GetValue<string>() != "no-op"))
            {
                var kind = operation["kind"]!.GetValue<string>();
                var action = operation["action"]!.GetValue<string>();
                var address = operation["address"]!.GetValue<string>();
                if (kind == "sheet_symbol")
                {
                    if (action == "delete")
                    {
                        blockDeletions.Add(address);
                        continue;
                    }
                    try
                    {
                        blocks.Add(ProjectSheetSymbol(operation["after"]!.AsObject()));
                    }
                    catch (ApiException error) { blockers.Add(Blocker(error.Code, $"{page}/{address}: {error.Message}")); }
                    continue;
                }
                // A differential pair directive lowers to native parameter sets (schematic.apply
                // differential-pair rows, DifferentialPair=True) through NativeOperations below.
                if (kind == "net_class_directive")
                {
                    blockers.Add(Blocker("DIRECTIVE_NATIVE_NOT_PROMOTED", $"Native directive round-trip is not proven: {page}/{address}."));
                    continue;
                }
                try
                {
                    var projected = SheetDrawingPlanActions.NativeOperations(new JsonArray(operation.DeepClone()), libraryPath, librarySha256);
                    foreach (var row in projected)
                        primitives.Add(row);
                }
                catch (ApiException error) { blockers.Add(Blocker(error.Code, $"{page}/{address}: {error.Message}")); }
            }
            result.Add(new JsonObject
            {
                ["page_key"] = page,
                ["schematic_operations"] = primitives,
                ["block_instances"] = blocks,
                ["block_deletions"] = blockDeletions,
                ["set_sheet"] = document["sheet_options_changed"]!.GetValue<bool>(),
                ["sheet_options"] = sheet.DeepClone(),
                ["title_block"] = sheet["title_block"]?.DeepClone(),
                ["set_title_block"] = document["created"]!.GetValue<bool>() || document["sheet_options_changed"]!.GetValue<bool>()
            });
        }
        return result;
    }

    /// <summary>
    /// SCHIR: the book's per-page primitive edits as one change set (SheetDrawingPlanActions.ChangeSetProducer).
    /// Sheet-symbol instances, sheet options/title blocks, new pages and a new book are not schematic.apply rows:
    /// any of them withholds the change set (schematic.sheet_book.apply stays the route for those).
    /// </summary>
    private static JsonObject BookChangeSet(JsonObject book, IReadOnlyDictionary<string, string> files, bool newBook, int blockerCount)
    {
        var gaps = new List<string>();
        if (blockerCount > 0)
            gaps.Add("plan has blockers");
        if (newBook)
            gaps.Add("new book (scaffold)");
        foreach (var key in book["new_page_keys"]!.AsArray())
            gaps.Add($"{key}: new page (scaffold)");
        var pages = new List<(string Id, string Path, List<JsonObject> Operations)>();
        foreach (var page in book["native_pages"]!.AsArray().OfType<JsonObject>())
        {
            var key = page["page_key"]!.GetValue<string>();
            if (page["block_instances"]!.AsArray().Count > 0 || page["block_deletions"]!.AsArray().Count > 0)
                gaps.Add($"{key}: sheet-symbol instances (schematic.block.apply)");
            if (page["set_sheet"]!.GetValue<bool>() || page["set_title_block"]!.GetValue<bool>())
                gaps.Add($"{key}: sheet options / title block");
            if (!files.TryGetValue(key, out var path))
            {
                gaps.Add($"{key}: no document path");
                continue;
            }
            pages.Add(("page-" + SheetDrawingPlanCoreSlug(key), path, page["schematic_operations"]!.AsArray().OfType<JsonObject>().Select(row => (JsonObject)row.DeepClone()).ToList()));
        }
        return SheetDrawingPlanActions.ChangeSetProducer("schematic.sheet_book.plan", book["content_hash"]!.GetValue<string>(), pages, gaps);
    }

    private static string SheetDrawingPlanCoreSlug(string key) =>
        new string(key.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');

    private static JsonObject ProjectSheetSymbol(JsonObject symbol)
    {
        static int Coord(JsonNode? value) => value is JsonValue scalar && scalar.TryGetValue<int>(out var number) ? number : throw new ApiException(400, "INVALID_SHEET_COORDINATE", "Sheet-symbol coordinates must fit Altium's signed 32-bit range.");
        static long Nm(int coordinate)
        {
            // The sheet-plan grid defines 1,000,000 internal units as 100 mil
            // (2,540,000 nm). Keep planning AD-free; native apply must still
            // compare this exact contract against Altium's unit converter.
            var scaled = checked((long)coordinate * 127);
            if (scaled % 50 != 0)
                throw new ApiException(400, "SHEET_COORDINATE_NOT_NM_EXACT", coordinate.ToString());
            return scaled / 50;
        }
        var at = symbol["at"]!.AsObject();
        var size = symbol["size"]!.AsObject();
        var x = Coord(at["x"]);
        var y = Coord(at["y"]);
        var width = Coord(size["w"]);
        var height = Coord(size["h"]);
        var entries = new JsonArray();
        foreach (var entry in symbol["entries"]!.AsArray().OfType<JsonObject>())
        {
            var side = entry["side"]!.GetValue<string>();
            if (side is not ("left" or "right"))
                throw new ApiException(409, "SHEET_ENTRY_SIDE_NOT_PROMOTED", $"Native top/bottom sheet-entry persistence is unproven: {symbol["id"]}/{entry["id"]}.");
            var offset = Coord(entry["offset"]);
            var ioType = entry["io_type"]!.GetValue<string>() switch
            {
                "output" => 1,
                "input" => 2,
                "bidirectional" => 3,
                _ => 0
            };
            var projected = new JsonObject
            {
                ["stable_id"] = entry["id"]!.GetValue<string>(),
                ["name"] = entry["name"]!.GetValue<string>(),
                ["side"] = side,
                ["io_type"] = ioType,
                ["at_nm"] = new JsonArray(Nm(checked(x + (side == "right" ? width : 0))), Nm(checked(y + height - offset)))
            };
            if (entry["harness_type"] is JsonValue harness)
                projected["harness_type"] = harness.GetValue<string>();
            entries.Add(projected);
        }
        return new JsonObject
        {
            ["stable_id"] = symbol["id"]!.GetValue<string>(),
            ["mode"] = "explicit-instance",
            ["name"] = symbol["designator"]!.GetValue<string>(),
            ["file_name"] = symbol["file_name"]!.GetValue<string>(),
            // Book plans use a bottom-left anchor. Altium's sheet-symbol
            // Location is its top-left corner, so project the top edge.
            ["at_nm"] = new JsonArray(Nm(x), Nm(checked(y + height))),
            ["size_nm"] = new JsonArray(Nm(width), Nm(height)),
            ["entries"] = entries
        };
    }
    private static string Required(JsonElement value, string name) => JsonFields.String(value, name) is { Length: > 0 } text ? text : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Allowed(string path) => ServerConfig.Load().RequireAllowedPath(path);
    // Owner decision 2026-09-26: the daily work root is as eligible as canaries; release roots are not.
    private static bool IsCandidate(string path) => ServerConfig.IsCandidateOrDaily(path);
    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);
}
