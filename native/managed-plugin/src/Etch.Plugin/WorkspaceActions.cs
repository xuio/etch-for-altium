using System.Text.Json;
using System.IO;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Etch.ProviderData;
using EDP;
using DXP;

namespace Etch.Plugin;

internal static class WorkspaceActions
{
    internal static object SaveManuallyEditedSheet(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "workspace.save_manually_edited_sheet params", "path", "expected_disk_sha256");
        var supplied = JsonFields.String(parameters, "path");
        var expected = JsonFields.String(parameters, "expected_disk_sha256");
        if (string.IsNullOrWhiteSpace(supplied) || string.IsNullOrWhiteSpace(expected))
            throw new ApiException(400, "SAVE_GUARD_REQUIRED", "An exact candidate path and expected on-disk SHA-256 are required.");
        var path = ServerConfig.Load().RequireAllowedPath(supplied);
        var directory = Path.GetDirectoryName(path) ?? "";
        if (!string.Equals(Path.GetFileName(directory), "sheet-v2-harness-draw-order-20260924", StringComparison.OrdinalIgnoreCase) ||
           !string.Equals(Path.GetFileName(Path.GetDirectoryName(directory)), "canaries", StringComparison.OrdinalIgnoreCase) ||
           !(string.Equals(Path.GetFileName(path), "Top.SchDoc", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(Path.GetFileName(path), "Digital.SchDoc", StringComparison.OrdinalIgnoreCase)))
            throw new ApiException(403, "MANUAL_SHEET_RESCUE_SCOPE", "Only the two named candidate sheet-book documents may be saved by this rescue action.");
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        var before = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        if (!FileSha256.Matches(expected, before))
            throw new ApiException(409, "NATIVE_STATE_STALE", "The candidate sheet changed on disk.", new
            {
                expected,
                actual = before
            });
        var document = IClientHelper.GetDocumentByPath(client, path) ?? throw new ApiException(409, "SHEET_NOT_OPEN", "Refusing to open a disk copy in place of the operator's live edits.");
        if (!document.GetModified())
            return new
            {
                status = "already-saved",
                path,
                sha256 = before,
                document_modified = false
            };
        var backup = Path.Combine(directory, "manual-save-backups", Path.GetFileName(path) + "." + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        using (EtchSelfWriteGuard.BeginSelfSave())
        {
            PcbPreSave.Clear(document);
            if (!Etch.ProviderData.RestartRollbackCore.Sealed(document.DoSafeFileSave("")))
                throw new ApiException(422, "NATIVE_SHEET_SAVE_REJECTED", "Altium refused to save the live modified document; it remains open.", new
                {
                    path,
                    backup
                });
        }
        EtchSelfWriteGuard.Note(path);
        var after = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        if (document.GetModified())
            throw new ApiException(422, "NATIVE_SHEET_STILL_MODIFIED", "Altium saved but still marks the live sheet modified.", new
            {
                path,
                backup,
                before,
                after
            });
        return new
        {
            status = "saved",
            path,
            before_sha256 = before,
            after_sha256 = after,
            backup_path = backup,
            document_modified = false,
            authority = "open IServerDocument.DoSafeFileSave with exact pre-save disk hash and byte-exact backup"
        };
    }
    private static readonly DateTimeOffset NativeServerRegistryNotBeforeUtc = new DateTimeOffset(Process.GetCurrentProcess().StartTime.ToUniversalTime()).AddSeconds(120);
    private static readonly HashSet<string> NativeServerCommandAllowlist = new(["Client", "PCB", "SCH", "WorkspaceManager", "MultiBoardAssembly", "CAMtastic"], StringComparer.OrdinalIgnoreCase);
    internal static object CloseDocument(IClient client, JsonElement parameters)
    {
        using var profSpan = Prof.Span("document.close");
        JsonFields.Only(parameters, "workspace.close_document params", "path");
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("path", out var value) || value.ValueKind != JsonValueKind.String)
            throw new ApiException(400, "PATH_REQUIRED", "workspace.close_document requires params.path.");
        var path = ServerConfig.Load().RequireAllowedPath(value.GetString() ?? "");
        var document = IClientHelper.GetDocumentByPath(client, path);
        if (document is null)
            return new
            {
                status = "already-closed",
                path,
                resource_actuals = new
                {
                    document_paths = Array.Empty<string>()
                }
            };
        ForegroundLease.CloseDocument(client, document);
        if (IClientHelper.GetDocumentByPath(client, path) is not null)
            throw new ApiException(422, "DOCUMENT_CLOSE_FAILED", path);
        return new
        {
            status = "closed",
            path,
            resource_actuals = new
            {
                document_paths = new[] { path }
            }
        };
    }

    internal static object ShowDocument(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "workspace.show_document params", "path", "kind");
        var supplied = JsonFields.String(parameters, "path");
        if (string.IsNullOrWhiteSpace(supplied))
            throw new ApiException(400, "PATH_REQUIRED", "workspace.show_document requires params.path.");
        var path = ServerConfig.Load().RequireAllowedPath(supplied);
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        var kind = JsonFields.String(parameters, "kind") ?? DocumentKind(path);
        var document = OpenShownDocument(client, kind, path);
        var current = CurrentViewDocumentPath(client);
        if (string.IsNullOrWhiteSpace(current) || !string.Equals(Path.GetFullPath(current), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(422, "DOCUMENT_FOCUS_MISMATCH", path, new
            {
                current_view_document = current
            });
        return new
        {
            status = "shown",
            path,
            kind,
            current_view_document = current,
            authority = "explicit operator-visibility action through IClient.ShowDocument and typed current-view owner readback; never used by state-critical operations"
        };
    }

    /// <summary>
    /// Open a project the way an operator does and keep it open after the job: shown in the
    /// Projects panel, its schematic and PCB documents loaded, optionally compiled. Like
    /// workspace.show_document this is an explicit operator-visibility action; the project and its
    /// documents are retained as native dependencies, so later jobs see them as operator-inherited
    /// (for example altium.selection.get mapping schematic components to PCB footprints).
    /// </summary>
    internal static object OpenProject(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "workspace.open_project params", "project_path", "compile");
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "project_path") ?? throw new ApiException(400, "PROJECT_PATH_REQUIRED", "workspace.open_project requires project_path."));
        if (!File.Exists(path))
            throw new ApiException(404, "PROJECT_FILE_NOT_FOUND", path);
        var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", "Altium workspace is not available."));
        var wasOpen = Enumerable.Range(0, workspace.DM_ProjectCount()).Select(index => IWorkspaceHelper.DM_Projects(workspace, index))
            .Any(project => project is not null && string.Equals(project.DM_ProjectFullPath(), path, StringComparison.OrdinalIgnoreCase));
        var hashBeforeOpen = wasOpen ? null : DocumentLifecycleCore.TryFileSha256(path);
        // DRYRUN-CLEAN1: the documents open at job start, so only documents this job brought up are ever cleared.
        var openAtJobStart = new HashSet<string>(WorkActions.OpenDocumentPaths(client).Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
        var opened = workspace.DM_OpenProject(path, true) ?? throw new ApiException(422, "PROJECT_SHOWN_OPEN_FAILED", path);
        // B8: report (and, under DocumentLifecycleCore.ProjectLoadTransientRefusal, clear) the project-file modified flag
        // after each step of this open, so a later close_project does not meet a flag the open itself set.
        var loadTransient = new List<object>();
        void ProjectTransient(string stage)
        {
            if (ProjectLoadTransient.Clear(client, opened, path, wasOpen, hashBeforeOpen, stage) is { } step)
                loadTransient.Add(step);
        }
        // DRYRUN-CLEAN1 (eco-dirty pattern): loading a SCH/PCB document sets Altium's modified flag without any edit
        // (live par5: board apply --dry-run left MCU/POWER/TOP modified, close_project 409). For each document this
        // job brought up, the disk hash before its load and the in-memory fingerprint right after it are recorded;
        // the flag is cleared WITHOUT saving only when DocumentLifecycleCore.OpenedModifiedRefusal allows it. Any
        // other modified document is reported and left modified, so close_project still refuses real changes.
        var loadRecords = new Dictionary<string, (string? Hash, string? Fingerprint)>(StringComparer.OrdinalIgnoreCase);
        var documentTransient = new List<object>();
        void DocumentTransient(string stage)
        {
            foreach (var (recordPath, record) in loadRecords)
            {
                if (IClientHelper.GetDocumentByPath(client, recordPath) is not { } loaded || !loaded.GetModified())
                    continue;
                var hashNow = DocumentLifecycleCore.TryFileSha256(recordPath);
                var fingerprintNow = OpenedModifiedDocuments.InMemoryFingerprint(recordPath);
                var refusal = DocumentLifecycleCore.OpenedModifiedRefusal(false, false, record.Hash, hashNow, record.Fingerprint, fingerprintNow);
                if (refusal is null)
                    loaded.SetModified(false);
                var cleared = refusal is null && !loaded.GetModified();
                documentTransient.Add(new { stage, path = Path.GetFileName(recordPath), action = cleared ? "load-transient-cleared" : "kept-modified", reason = cleared ? null : refusal ?? "flag-not-cleared", disk_sha256_at_load = record.Hash, disk_sha256_now = hashNow, fingerprint_at_load = record.Fingerprint, fingerprint_now = fingerprintNow });
            }
        }
        ProjectTransient("open");
        var documents = new List<object>();
        var retained = new List<string> { path };
        var sheets = new List<string>();
        for (var index = 0; index < opened.DM_LogicalDocumentCount(); index++)
        {
            var document = IProjectHelper.DM_LogicalDocuments(opened, index);
            if (document is null)
                continue;
            var kind = document.DM_DocumentKind();
            var documentPath = document.DM_FullPath();
            if (!kind.Equals("SCH", StringComparison.OrdinalIgnoreCase) && !kind.Equals("PCB", StringComparison.OrdinalIgnoreCase))
                continue;
            var byThisJob = !openAtJobStart.Contains(Path.GetFullPath(documentPath));
            // Loaded by this job's own DM_OpenProject (project not open before): its disk bytes are still the pre-open ones.
            var hashBeforeLoad = byThisJob && (!wasOpen || !document.DM_DocumentIsLoaded()) ? DocumentLifecycleCore.TryFileSha256(documentPath) : null;
            if (!document.DM_DocumentIsLoaded() && !document.DM_LoadDocument())
                throw new ApiException(422, "PROJECT_DOCUMENT_LOAD_FAILED", documentPath);
            if (hashBeforeLoad is not null)
                loadRecords[Path.GetFullPath(documentPath)] = (hashBeforeLoad, OpenedModifiedDocuments.InMemoryFingerprint(documentPath));
            retained.Add(documentPath);
            if (kind.Equals("SCH", StringComparison.OrdinalIgnoreCase))
                sheets.Add(documentPath);
            documents.Add(new { path = documentPath, kind, loaded = document.DM_DocumentIsLoaded() });
        }
        ProjectTransient("load-documents");
        DocumentTransient("load-documents");
        bool? compiled = null;
        object[] compileTransient = [];
        string[] modifiedBeforeCompile = [];
        if (JsonFields.Bool(parameters, "compile", true))
        {
            // DM_Compile leaves a transient dirty flag on clean sheets (host 2026-10-04: an "Unsaved
            // Changes" prompt at shutdown). Clear it exactly as project.compile does: only when the
            // disk bytes are unchanged and only volatile compile parameters moved. Sheets the
            // operator had already modified are reported and left alone.
            modifiedBeforeCompile = sheets.Where(sheet => IClientHelper.GetDocumentByPath(client, sheet)?.GetModified() == true).ToArray();
            var guards = sheets.Except(modifiedBeforeCompile, StringComparer.OrdinalIgnoreCase).Select(sheet => CaptureCompileSource(client, sheet, false)).ToArray();
            compiled = opened.DM_Compile();
            compileTransient = guards.Select(guard => VerifyCompileTransient(client, guard)).ToArray();
            ProjectTransient("compile");
            DocumentTransient("compile");
        }
        // Altium may finish the project-file upgrade from its message queue after the calls above return.
        System.Windows.Forms.Application.DoEvents();
        ProjectTransient("idle");
        DocumentTransient("idle");
        AutomationModule.RetainNativeDependencyPaths([.. retained]);
        return new
        {
            status = "open",
            project_path = path,
            was_open = wasOpen,
            compiled,
            needs_compile = opened.DM_NeedsCompile(),
            documents,
            compile_transient_cleanup = compileTransient,
            modified_before_compile = modifiedBeforeCompile,
            project_load_transient = loadTransient,
            document_load_transient = documentTransient,
            project_modified = ProjectLoadTransient.Modified(client, opened, path),
            retained = retained.Count,
            authority = "IWorkspace.DM_OpenProject(shown) + IDocument.DM_LoadDocument + optional IProject.DM_Compile (transient sheet dirty flag cleared as project.compile does; load-only document flag cleared under DocumentLifecycleCore.OpenedModifiedRefusal, never saved); project and documents retained by the job lifecycle as native dependencies"
        };
    }

    /// <summary>Open (if needed), show and focus a document. <paramref name="hideOthers"/>: hide the
    /// current clean document first (render/state jobs); read-only operator-facing actions
    /// (<c>design.show</c>, queries) pass false so the operator's tabs stay as they are.</summary>
    internal static IServerDocument OpenShownDocument(IClient client, string kind, string path, bool hideOthers = true)
    {
        var nativeKind = client.GetDocumentKindFromDocumentPath(path);
        if (!string.IsNullOrWhiteSpace(nativeKind))
            kind = nativeKind;
        var currentView = IClientHelper.GetCurrentView(client);
        var currentOwner = currentView is null ? null : IServerDocumentViewHelper.GetOwnerDocument(currentView);
        if (hideOthers && currentOwner is not null && !currentOwner.GetModified() &&
            !string.Equals(currentOwner.GetFileName(), path, StringComparison.OrdinalIgnoreCase))
            IClientHelper.HideDocument(client, currentOwner);
        var document = IClientHelper.GetDocumentByPath(client, path);
        client.BeginDocumentLoad();
        try
        {
            if (document is null)
                using (Prof.Span("document.open_show_or_hide"))
                    document = IClientHelper.OpenDocumentShowOrHide(client, kind, path, true)
                        ?? throw new ApiException(422, "DOCUMENT_OPEN_FAILED", path, new
                        {
                            kind
                        });
            using (Prof.Span("document.set_shown"))
                document.SetIsShown(true);
            using (Prof.Span("document.foreground"))
                ForegroundLease.ShowDocument(client, document);
        }
        finally
        {
            using (Prof.Span("document.end_load"))
                client.EndDocumentLoad(true);
        }
        if (document.GetCount() > 0)
        {
            var view = IServerDocumentHelper.GetView(document, 0);
            if (view is not null)
                IClientHelper.SetCurrentView(client, view);
        }
        document.Focus();
        System.Windows.Forms.Application.DoEvents();
        return document;
    }

    /// <summary>Fail with DOCUMENT_FOCUS_MISMATCH unless the current view belongs to <paramref name="path"/>.</summary>
    internal static void RequireCurrentView(IClient client, string path)
    {
        var current = CurrentViewDocumentPath(client);
        if (string.IsNullOrWhiteSpace(current) || !string.Equals(Path.GetFullPath(current), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(422, "DOCUMENT_FOCUS_MISMATCH", path, new
            {
                current_view_document = current
            });
    }

    /// <summary>QFAULT2: make <paramref name="path"/>'s first view current again (a read that showed another document
    /// hands the focus back). Only a still-loaded document with a view; never opens, shows or hides anything.
    /// True = the current view belongs to <paramref name="path"/> afterwards.</summary>
    internal static bool RestoreCurrentView(IClient client, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var document = IClientHelper.GetDocumentByPath(client, path);
        if (document is null || document.GetCount() < 1)
            return false;
        var view = IServerDocumentHelper.GetView(document, 0);
        if (view is null)
            return false;
        IClientHelper.SetCurrentView(client, view);
        document.Focus();
        var current = CurrentViewDocumentPath(client);
        return !string.IsNullOrWhiteSpace(current) && string.Equals(Path.GetFullPath(current), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
    }

    internal static string? CurrentViewDocumentPath(IClient client)
    {
        var view = IClientHelper.GetCurrentView(client);
        var owner = view is null ? null : IServerDocumentViewHelper.GetOwnerDocument(view);
        return owner?.GetFileName();
    }

    // SHOWWIR1: workspace.show_document also opens a Harness wiring diagram (.WirDoc) by path; KnownDocumentKind stays
    // unchanged (PriorDocumentState/lifecycle callers), so only this explicit show route gains the kind.
    private static string DocumentKind(string path) => KnownDocumentKind(path) ?? ShowTargetKinds.ShowDocumentNativeKind(path) ?? throw new ApiException(409, "UNSUPPORTED_DOCUMENT_KIND", path);

    /// <summary>DIRTYFIX1: discard a document's in-memory state by reloading it from its file (the server keeps project
    /// documents loaded after a client close, so a close alone discards nothing; CLOSELIVE5 rs ebc2e9b6). Gets the loaded
    /// document or opens it, clears the flag (a reload of a modified document would prompt), DoFileLoad, then clears the
    /// load-time flag (memory equals the file now). False = no document, no file, the load failed or it stays modified.
    /// The caller decides about closing; this never saves.</summary>
    internal static bool ReloadFromDisk(IClient client, string kind, string path)
    {
        if (!File.Exists(path))
            return false;
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, kind, path);
        if (document is null)
            return false;
        document.SetModified(false);
        if (!document.DoFileLoad())
            return false;
        document.SetModified(false);
        return !document.GetModified();
    }

    /// <summary>DIRTYFIX2 (DIRTYFIXLIVE1: a rollback whose SchDoc was closed before left the project holding a modified
    /// copy; close_documents force_modified cleared it): the same discard for a document the job opened, with the file
    /// already restored. Up to 3 passes: the client copy and every modified copy the server modules hold at the path
    /// (the lifecycle probe's walk) are cleared, reloaded from the file, cleared again and closed (CloseDiscarding).
    /// True only when the client lists no document there and no held copy is modified; never saves.</summary>
    internal static bool DiscardHeldDocument(IClient client, string path) => DiscardHeldDocument(client, path, null, out _);

    /// <summary>DIRTYFIX3 (DIRTYFIXLIVE2: still dirty on the next job's open although client lookup and server-module walk
    /// were clean): the SCH actions edit and read back the SCH server's own sheet (ISch_ServerInterfaceHelper
    /// .GetSchDocumentByPath), which neither walk lists after the client close, and the next client open binds to it again.
    /// So after the discard passes the path is reopened exactly as the next job opens it: a clean reopen is closed and
    /// proves the discard (<paramref name="reopenModified"/> false); a modified one gets the force_modified steps (clear,
    /// reload from the restored file, clear, close) and is reopened again, up to 3 times. Never saves.
    /// <paramref name="trace"/> records each step for rollback_diag.</summary>
    internal static bool DiscardHeldDocument(IClient client, string path, List<string>? trace, out bool? reopenModified) =>
        DiscardHeldDocument(client, path, trace, out reopenModified, out _);

    /// <summary>DIRTYFIX4B (DIRTYDIAG1, ruling B): after the discard passes and BEFORE any reopen (a reopen blocks
    /// close_project until a force close), the open project holding the path is closed and reopened, which releases the
    /// SCH server's held sheet (nothing else does while the project stays open; ISch_ServerInterface has no release).
    /// LifecycleRecovery.HeldReleaseDecision: another modified member or a modified project file -> nothing is closed,
    /// not verified; else close, reopen (project-file load flag cleared as OpenProject does), the members that were
    /// open opened again, then one reopen probe. <paramref name="heldRelease"/> = rollback_diag.held_release. Never saves.</summary>
    internal static bool DiscardHeldDocument(IClient client, string path, List<string>? trace, out bool? reopenModified, out object? heldRelease)
    {
        reopenModified = null;
        heldRelease = null;
        if (!File.Exists(path))
            return false;
        var discarded = false;
        for (var pass = 0; pass < 3 && !discarded; pass++)
        {
            var visible = IClientHelper.GetDocumentByPath(client, path);
            var dirty = ServerModuleDocumentWalk.At(client, path).Where(held => held.GetModified()).ToList();
            trace?.Add($"discard pass {pass}: client={(visible is null ? "absent" : visible.GetModified() ? "modified" : "clean")} held_modified={dirty.Count}");
            if (visible is null && dirty.Count == 0)
            {
                discarded = true;
                break;
            }
            if (visible is not null)
                dirty.Insert(0, visible);
            foreach (var document in dirty)
            {
                document.SetModified(false);
                if (!document.DoFileLoad())
                    return false;
                document.SetModified(false);
                if (ProjectScaffoldActions.CloseDiscarding(client, document) is not null)
                    return false;
            }
            Thread.Sleep(50);
        }
        if (!discarded)
            return false;
        // DIRTYFIX4B: the held-sheet release before the probe reopens it; DIRTYFIX6: one check, else a pending ledger entry.
        var release = ReleaseHeldSheet(client, path, trace);
        heldRelease = release.Diag;
        if (release.Decision != "no-project" && release.Decision != "check-sheet" || release.Failed)
            return false;
        // DIRTYFIX4 (DIRTYFIXLIVE3: reopen 0/1/2 all modified=true; a close_documents force_modified close after the
        // reopen cleared it): a modified reopen is closed by that same routine (ForceModifiedClose on the document the
        // client lists at the path, as close_documents looks it up), then the path is reopened to verify.
        IServerDocument? reopened = null;
        var verified = LifecycleRecovery.ReopenProbe(
            probe =>
            {
                reopened = IClientHelper.OpenDocument(client, "SCH", path);
                return reopened?.GetModified();
            },
            probe =>
            {
                var listed = IClientHelper.GetDocumentByPath(client, path);
                trace?.Add($"force close {probe}: client lookup={(listed is null ? "absent" : ReferenceEquals(listed, reopened) ? "same" : "other")}");
                var failure = ForceModifiedClose(client, listed ?? reopened!, path);
                Thread.Sleep(50);
                return failure is null ? null : failure.Code + (failure.Note is null ? "" : ": " + failure.Note);
            },
            probe => ProjectScaffoldActions.CloseDiscarding(client, reopened!) is null && IClientHelper.GetDocumentByPath(client, path) is null,
            trace, out reopenModified, tries: release.Decision == "check-sheet" ? 1 : 3);
        return verified && !ServerModuleDocumentWalk.At(client, path).Any(held => held.GetModified());
    }

    /// <summary>DIRTYFIX4B: the held-sheet release of <see cref="DiscardHeldDocument(IClient, string, List{string}?, out bool?, out object?)"/>.
    /// DIRTYFIX6: no project cycle and no force close in the rollback job; Failed = the single sheet check did not show
    /// it clean (then a pending-release ledger entry when the restored file is readable); the reason is in Diag.
    /// Never saves, never throws.</summary>
    private static (string Decision, bool Failed, object Diag) ReleaseHeldSheet(IClient client, string path, List<string>? trace)
    {
        var decision = "no-project";
        string? projectPath = null;
        try
        {
            var full = Path.GetFullPath(path);
            var workspace = GetWorkspace();
            IProject? holder = null;
            for (var index = 0; holder is null && index < workspace.DM_ProjectCount(); index++)
            {
                var project = IWorkspaceHelper.DM_Projects(workspace, index);
                for (var documentIndex = 0; project is not null && documentIndex < project.DM_LogicalDocumentCount(); documentIndex++)
                {
                    var memberPath = IProjectHelper.DM_LogicalDocuments(project, documentIndex)?.DM_FullPath();
                    if (!string.IsNullOrWhiteSpace(memberPath) && string.Equals(Path.GetFullPath(memberPath), full, StringComparison.OrdinalIgnoreCase))
                    {
                        holder = project;
                        break;
                    }
                }
            }
            // The members open in the client before the cycle (as close_project reads them), with their shown state.
            var members = new List<(string Path, string Kind, bool Shown, bool Modified)>();
            for (var documentIndex = 0; holder is not null && documentIndex < holder.DM_LogicalDocumentCount(); documentIndex++)
            {
                var logical = IProjectHelper.DM_LogicalDocuments(holder, documentIndex);
                var memberPath = logical?.DM_FullPath();
                if (string.IsNullOrWhiteSpace(memberPath) || IClientHelper.GetDocumentByPath(client, memberPath) is not { } open)
                    continue;
                members.Add((memberPath, logical!.DM_DocumentKind(), open.GetIsShown(), open.GetModified()));
            }
            projectPath = holder?.DM_ProjectFullPath();
            var projectModified = projectPath is not null && IClientHelper.GetDocumentByPath(client, projectPath)?.GetModified() == true;
            decision = LifecycleRecovery.HeldReleaseDecision(false, holder is not null, projectModified, [.. members.Select(member => member.Modified)]);
            trace?.Add($"held release: {decision}");
            if (decision == "no-project")
                return (decision, false, new { action = decision });
            if (decision == "skip-other-modified")
                return (decision, false, new
                {
                    action = decision,
                    skipped = "other_modified",
                    project = projectPath,
                    documents = DocumentLifecycleCore.ProjectCloseModified(projectPath!, projectModified, members.Select(member => (member.Path, member.Modified))),
                    hint = LifecycleRecovery.HeldReleaseSkipHint
                });
            // DIRTYFIX6 (ruling 08:52, deferred release; DIRTYFIXLIVE6 39fe33bd: 3 project cycles + 2 force closes in the
            // rollback job left the sheet modified, while close_documents force_modified c8a7d4a1 + close_project 7b8d2a74
            // in later jobs released it): the rollback job runs NO project cycle and NO force close. It opens the sheet and
            // checks its raw flag ONCE (a held sheet's in-memory edits are exactly what this check must see, so no
            // load-transient clearing). Clean: closed again (nothing to lose) so the reopen probe opens it as before.
            // Still modified: a pending-release ledger entry (full path, restored disk sha256, job id, project) that the
            // next job's lifecycle preflight or workspace.close_project consumes (ConsumeHeldReleases).
            var lookup = new { path_form = string.Equals(path, full, StringComparison.Ordinal) ? "full" : "as-given", path, held = SchSheetHeld(path) };
            var sheetDocument = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCH", path);   // held-release check: deliberately unrecorded (LOADMOD1)
            bool? modified = sheetDocument?.GetModified();
            trace?.Add($"held release: sheet check: modified={modified?.ToString() ?? "null"}");
            if (modified == false)
                ProjectScaffoldActions.CloseDiscarding(client, sheetDocument!);
            var failed = LifecycleRecovery.HeldSheetCheck(modified);
            HeldReleaseEntry? pending = null;
            string? ledgerFile = null, ledgerError = null;
            if (modified == true && DocumentLifecycleCore.TryFileSha256(path) is { } restoredSha)
            {
                pending = new HeldReleaseEntry(full, restoredSha.ToLowerInvariant(), HeldReleaseLedger.CurrentJobId() ?? "unknown", projectPath);
                // DIRTYFIX6E (DIRTYFIXLIVE9: pending in the reply, no file on disk): the reply names the file written; a
                // write that did not land fails the rollback loudly.
                try { ledgerFile = HeldReleaseLedger.Shared.Record(pending); }
                catch (Exception error) { ledgerError = error.Message; }
                if (ledgerError is not null || ledgerFile is null)
                    failed = "HELD_RELEASE_LEDGER_WRITE_FAILED";
            }
            trace?.Add($"held release: sheet failed={failed ?? "null"} pending={pending is not null}");
            var sheetDiag = new
            {
                step = "single-check",
                check = modified,
                failed,
                pending = pending is not null,
                ledger = pending is null ? null : new { job_id = pending.JobId, sha256 = pending.Sha256, ledger_file = ledgerFile, write_error = ledgerError },
                ledger_file = ledgerFile,
                hint = pending is not null ? LifecycleRecovery.HeldReleasePendingHint : null,
                lookup
            };
            var diag = new { action = decision, project = projectPath, sheet = sheetDiag, pending = pending is not null, failed };
            return (decision, failed is not null, diag);
        }
        catch (Exception error)
        {
            trace?.Add($"held release: {error.GetType().Name}");
            return (decision, true, new { action = decision, project = projectPath, failed = "HELD_RELEASE_ERROR", detail = error.Message });
        }
    }

    /// <summary>DIRTYFIX6 (ruling 08:52, deferred release): the next job's lifecycle preflight and workspace.close_project
    /// consume the pending-release ledger a closed-case SCH rollback wrote. For each modified SchDoc in
    /// <paramref name="modifiedPaths"/>: LifecycleRecovery.HeldReleaseMatch; only "consume" (same full path AND the
    /// on-disk sha256 still equals the entry's) releases it, in the order DIRTYFIXLIVE6 proved across jobs: force close
    /// as close_documents force_modified does (ForceModifiedClose: reload from the file, discard, close), THEN
    /// DM_CloseProject on the project holding it, THEN (<paramref name="reopenProject"/>) DM_OpenProject + the members
    /// that were open. close_project passes false: its own close follows. Another modified member or a modified project
    /// file, a failed step, or a sheet still modified afterwards refuses and keeps the entry; so does any mismatch.
    /// The entry is removed only after a release whose sheet is no longer modified anywhere (completed = the rollback
    /// job id). Entries whose sheet is no longer modified are dropped (an old entry must never discard later edits).
    /// Ruling 08:57 (open point 4): with <paramref name="reopenProject"/> false (close_project) the entry is NOT removed
    /// here: its path goes to Deferred and the caller removes it only after its own project close succeeded; a refused
    /// or failed close keeps it (the stale sweep skips deferred paths).
    /// Never saves, never discards a sheet without a matching entry, never throws.</summary>
    internal static HeldReleaseWalk ConsumeHeldReleases(IClient client, IEnumerable<string> modifiedPaths, bool reopenProject, IEnumerable<string?>? scope = null)
    {
        var completed = new List<string>();
        var results = new List<object>();
        var deferred = new List<string>();
        var failed = new List<(string Path, string? Project)>();
        var mismatched = new List<(string Path, string? Project, string JobId, string? DiskSha)>();   // LOADMOD1
        // DIRTYFIX6C (DIRTYFIXLIVE7: the held sheet is census-unloaded/unmodified, so a census-modified walk never saw its
        // entry): the walk is over the LEDGER. Scope = the projects open in the workspace + the caller's paths (declared
        // job documents, the closing project) + the census-modified paths; every entry in those ledger files whose sheet
        // the SCH server/client still holds modified (checked directly by path, whatever the census says) is a candidate.
        var modifiedList = modifiedPaths.ToList();
        var ledgerScope = HeldReleaseScope(modifiedList, scope);
        var ledgerFiles = HeldReleaseLedger.ScopeFiles(ledgerScope).ToList();
        var ledgerEntries = HeldReleaseLedger.Shared.EntriesIn(ledgerScope);
        if (ledgerEntries.Count == 0)
            return new(completed, results, deferred, ledgerFiles, failed) { Mismatched = mismatched };
        // DIRTYFIX6E (ruling main 10:06, DIRTYFIXLIVE9: an inspect's pre-job probe loaded the held sheet, saw it clean and
        // dropped the entry silently; the next load showed it modified): load-then-check is not a reliable signal. Every
        // entry whose DISK sha256 equals the entry's is released UNCONDITIONALLY (force close -> project close -> reopen)
        // and removed only after that release succeeded; a failure keeps it (HeldCode). Only an entry whose sheet file
        // is gone is dropped. sha differs/unreadable: never discarded, entry kept (refused while the sheet is modified).
        var entryStates = new List<(string Path, bool Modified)>();
        foreach (var item in ledgerEntries)
        {
            var exists = File.Exists(item.SheetPath);
            var diskSha = exists ? DocumentLifecycleCore.TryFileSha256(item.SheetPath)?.ToLowerInvariant() : null;
            var looked = HeldSheetModified(client, item.SheetPath);
            switch (LifecycleRecovery.HeldReleaseEntryStep(item.Sha256, diskSha, looked, exists))
            {
                case "candidate" or "refuse":
                    entryStates.Add((item.SheetPath, true));
                    break;
                case "drop":
                    results.Add(new { path = item.SheetPath, rollback_job_id = item.JobId, outcome = "dropped-sheet-missing", removed = HeldReleaseLedger.Shared.Remove(item.SheetPath, ledgerScope) });
                    break;
                case "keep":
                {
                    // HELDREPLY1: "kept" + code + project, the same record wherever the entry is met
                    var reason = diskSha is null ? "hash-unreadable" : "hash-mismatch";
                    var (outcome, code) = LifecycleRecovery.HeldEntryKept(reason);
                    results.Add(new { path = item.SheetPath, rollback_job_id = item.JobId, outcome, code, reason, project = item.Project, sheet_modified = looked });
                    if (reason == "hash-mismatch")
                        mismatched.Add((item.SheetPath, item.Project, item.JobId, diskSha));   // LOADMOD1: drop candidates (close / saving write)
                    break;
                }
            }
        }
        var candidates = LifecycleRecovery.HeldReleaseCandidates(modifiedList, entryStates);
        foreach (var path in candidates)
        {
            var match = LifecycleRecovery.HeldReleaseMatch(ledgerEntries, path, DocumentLifecycleCore.TryFileSha256(path)?.ToLowerInvariant());
            if (match is "no-entry" or "path-mismatch")
                continue;
            var entry = ledgerEntries.First(item => LifecycleRecovery.SamePath(item.SheetPath, path));
            // HELDREPLY1 (DIRTYFIXLIVE10 Flag 5): an entry that stays is "kept" + code + project everywhere; whether a
            // job is refused is that job's own error (HeldReleaseTouches), not this outcome.
            object Refused(string reason, object? detail = null)
            {
                if (match == "consume")
                    failed.Add((path, entry.Project));   // DIRTYFIX6E: a sha-matching release failed: entry kept, HeldCode
                var (outcome, code) = LifecycleRecovery.HeldEntryKept(match == "consume" ? reason : match);
                return new { path, rollback_job_id = entry.JobId, outcome, code, reason, project = entry.Project, sheet_modified = true, detail };
            }
            if (match != "consume")
            {
                results.Add(Refused(match));
                continue;
            }
            try
            {
                var workspace = GetWorkspace();
                var full = Path.GetFullPath(path);
                IProject? holder = null;
                for (var index = 0; holder is null && index < workspace.DM_ProjectCount(); index++)
                {
                    var project = IWorkspaceHelper.DM_Projects(workspace, index);
                    for (var documentIndex = 0; project is not null && documentIndex < project.DM_LogicalDocumentCount(); documentIndex++)
                    {
                        var memberPath = IProjectHelper.DM_LogicalDocuments(project, documentIndex)?.DM_FullPath();
                        if (!string.IsNullOrWhiteSpace(memberPath) && string.Equals(Path.GetFullPath(memberPath), full, StringComparison.OrdinalIgnoreCase))
                        {
                            holder = project;
                            break;
                        }
                    }
                }
                var projectPath = holder?.DM_ProjectFullPath();
                var members = new List<(string Path, string Kind, bool Shown, bool Modified)>();
                for (var documentIndex = 0; holder is not null && documentIndex < holder.DM_LogicalDocumentCount(); documentIndex++)
                {
                    var logical = IProjectHelper.DM_LogicalDocuments(holder, documentIndex);
                    var memberPath = logical?.DM_FullPath();
                    if (string.IsNullOrWhiteSpace(memberPath) || string.Equals(Path.GetFullPath(memberPath), full, StringComparison.OrdinalIgnoreCase)
                        || IClientHelper.GetDocumentByPath(client, memberPath) is not { } open)
                        continue;
                    members.Add((memberPath, logical!.DM_DocumentKind(), open.GetIsShown(), open.GetModified()));
                }
                var projectModified = projectPath is not null && IClientHelper.GetDocumentByPath(client, projectPath)?.GetModified() == true;
                if (projectModified || members.Any(member => member.Modified))
                {
                    results.Add(Refused("other-modified", DocumentLifecycleCore.ProjectCloseModified(projectPath!, projectModified, members.Select(member => (member.Path, member.Modified)))));
                    continue;
                }
                // 1. force close (discard) the sheet, client copy first, then any modified copy a server module still holds.
                var sheet = IClientHelper.GetDocumentByPath(client, path) ?? ServerModuleDocumentWalk.At(client, path).FirstOrDefault(held => held.GetModified());
                if (sheet is not null && ForceModifiedClose(client, sheet, path) is { } failure)
                {
                    results.Add(Refused("force-close-failed", failure.Code + (failure.Note is null ? "" : ": " + failure.Note)));
                    continue;
                }
                // 2. project close, 3. reopen (as the old in-job cycle and OpenProject did; never saves).
                var steps = new List<string> { "force-close" };
                if (projectPath is not null && reopenProject)
                {
                    var projectHash = DocumentLifecycleCore.TryFileSha256(projectPath);
                    // DIRTYFIX6F: the members were all clean (else refused above); their disk sha256 right before the close.
                    var memberShas = members.ToDictionary(member => member.Path, member => DocumentLifecycleCore.TryFileSha256(member.Path), StringComparer.OrdinalIgnoreCase);
                    workspace.DM_CloseProject(projectPath);
                    for (var index = 0; index < workspace.DM_ProjectCount(); index++)
                        if (string.Equals(IWorkspaceHelper.DM_Projects(workspace, index)?.DM_ProjectFullPath(), projectPath, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("PROJECT_CLOSE_FAILED");
                    steps.Add("project-close");
                    var reopened = workspace.DM_OpenProject(projectPath, true) ?? throw new InvalidOperationException("PROJECT_REOPEN_FAILED");
                    ProjectLoadTransient.Clear(client, reopened, projectPath, false, projectHash, "held-release-consume-open");
                    foreach (var member in members)
                        if ((IClientHelper.GetDocumentByPath(client, member.Path)
                            ?? (member.Shown ? OpenShownDocument(client, member.Kind, member.Path, hideOthers: false) : IClientHelper.OpenDocument(client, member.Kind, member.Path))) is null)
                            throw new InvalidOperationException("MEMBER_REOPEN_FAILED: " + member.Path);
                    ProjectLoadTransient.Clear(client, reopened, projectPath, false, projectHash, "held-release-consume-members");
                    steps.Add("project-reopen");
                    // DIRTYFIX6F (DIRTYFIXLIVE9B): the reopen brings untouched members up with Altium's load-time modified
                    // flag; clear it only for a member that was clean, still has its pre-close disk sha256 (never saves),
                    // and remember it so the next lifecycle preflight re-checks it before building its snapshot.
                    var cleared = HeldReleaseReopened.Remember(client, memberShas);
                    if (cleared > 0)
                        steps.Add("member-load-flag-cleared:" + cleared);
                }
                var stillModified = IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true
                    || ServerModuleDocumentWalk.At(client, path).Any(held => held.GetModified());
                if (stillModified && reopenProject)
                {
                    results.Add(Refused("still-modified", steps));
                    continue;
                }
                if (reopenProject)
                    HeldReleaseLedger.Shared.Remove(path, ledgerScope);
                else
                    deferred.Add(path);   // ruling 08:57: removed by close_project only after its project close succeeded
                completed.Add(entry.JobId);
                results.Add(new { path, rollback_job_id = entry.JobId, outcome = reopenProject ? "completed" : "force-closed", project = projectPath, steps, held_copy_until_project_close = stillModified, entry_kept_until_project_close = !reopenProject });
            }
            catch (Exception error)
            {
                results.Add(Refused("error", error.Message));
            }
        }
        return new(completed, results, deferred, ledgerFiles, failed) { Mismatched = mismatched };
    }

    /// <summary>DIRTYFIX6E: the code a job or close is refused with when a sha-matching held release failed.</summary>
    internal const string HeldCode = "HELD_SHEET_RELEASE_REFUSED";

    /// <summary>DIRTYFIX6E: one pre-job / close_project ledger walk: rollback job ids released, per-entry outcomes, paths
    /// close_project removes after its own close, the ledger files read, and the sha-matching releases that failed.</summary>
    internal sealed record HeldReleaseWalk(List<string> Completed, List<object> Results, List<string> Deferred, List<string> LedgerFiles, List<(string Path, string? Project)> Failed)
    {
        public static HeldReleaseWalk Empty => new([], [], [], [], []);

        /// <summary>LOADMOD1: hash-mismatch entries this walk kept (path, project, rollback job id, disk sha256 then).</summary>
        public List<(string Path, string? Project, string JobId, string? DiskSha)> Mismatched { get; init; } = [];

        /// <summary>The held_release field of a job reply: null when no ledger file was read and nothing happened.</summary>
        public object? Reply() => LedgerFiles.Count == 0 && Results.Count == 0 ? null : new
        {
            ledger_files = LedgerFiles.ToArray(),
            completed = Completed.ToArray(),
            entries = Results.ToArray(),
            failed = Failed.Select(item => item.Path).ToArray()
        };
    }

    /// <summary>DIRTYFIX6C: the paths whose ledger files <see cref="ConsumeHeldReleases"/> reads: every project open in
    /// the workspace, the caller's scope and the census-modified paths. Never throws.</summary>
    private static List<string?> HeldReleaseScope(IEnumerable<string> modifiedPaths, IEnumerable<string?>? scope)
    {
        var all = new List<string?>(modifiedPaths);
        all.AddRange(scope ?? []);
        try
        {
            var workspace = GetWorkspace();
            for (var index = 0; index < workspace.DM_ProjectCount(); index++)
                all.Add(IWorkspaceHelper.DM_Projects(workspace, index)?.DM_ProjectFullPath());
        }
        catch (Exception) { }
        return all;
    }

    /// <summary>DIRTYFIX6C: the sheet's own modified state, read directly by path (client copy, then any copy a server
    /// module holds), independent of the lifecycle census. Unreadable = false (then nothing is discarded).</summary>
    private static bool HeldSheetModified(IClient client, string path)
    {
        try
        {
            return IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true
                || ServerModuleDocumentWalk.At(client, path).Any(held => held.GetModified());
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>DIRTYFIX5: whether the SCH server still returns a sheet for <paramref name="path"/>
    /// (ISch_ServerInterface.GetSchDocumentByPath, the lookup every SCH action edits through; null = not loaded).
    /// Polled 3 times, 50 ms apart with pending messages processed, so a release Altium defers to its message loop
    /// is seen. Read-only; an unreadable server counts as held.</summary>
    private static bool SchSheetHeld(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (SCH.GlobalVars.SchServer is not { } server)
                    return true;
                if (SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) is null)
                    return false;
            }
            catch (Exception)
            {
                return true;
            }
            if (attempt == 2)
                return true;
            System.Windows.Forms.Application.DoEvents();
            Thread.Sleep(50);
        }
    }

    /// <summary>Why <see cref="ForceModifiedClose"/> left a document open: SCHDOC_RELOAD_FAILED, DOCUMENT_DISCARD_FAILED
    /// (the flag did not clear; <see cref="Note"/>) or DOCUMENT_CLOSE_FAILED (still listed after the close).</summary>
    internal sealed record ForceCloseFailure(string Code, string? Note);

    /// <summary>DIRTYFIX4: workspace.close_documents force_modified for one modified document, shared with the rollback's
    /// reopen probe: a SchDoc is reloaded from its file first (ReloadFromDisk: clear, DoFileLoad, clear), then closed
    /// without saving (CloseDiscarding) and must be gone from the client list. Null = closed. Never saves.</summary>
    internal static ForceCloseFailure? ForceModifiedClose(IClient client, IServerDocument document, string path)
    {
        if (path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase) && !ReloadFromDisk(client, "SCH", path))
            return new ForceCloseFailure("SCHDOC_RELOAD_FAILED", null);
        if (ProjectScaffoldActions.CloseDiscarding(client, document) is { } note)
            return new ForceCloseFailure("DOCUMENT_DISCARD_FAILED", note);
        if (IClientHelper.GetDocumentByPath(client, path) is not null)
            return new ForceCloseFailure("DOCUMENT_CLOSE_FAILED", null);
        return null;
    }

    /// <summary>The Altium document kind for an extension, or null when etch does not open that kind by path
    /// (CLOSEAUDIT2: PriorDocumentState reopens an operator document as its own kind).</summary>
    internal static string? KnownDocumentKind(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".schdoc" => "SCH",
        ".schlib" => "SCHLIB",
        ".pcbdoc" => "PCB",
        ".pcblib" => "PCBLIB",
        ".outjob" => "OUTPUTJOB",
        _ => null
    };

    /// <summary>Open documents (every server module) whose file no longer exists on disk: the lifecycle's
    /// STALE_OPEN_DOCUMENTS finding, which a path-less close sweep clears.</summary>
    private static string[] StaleDocumentPaths(IClient client)
    {
        var stale = new List<string>();
        for (var moduleIndex = 0; moduleIndex < client.GetCount(); moduleIndex++)
        {
            var module = client.GetServerModule(moduleIndex);
            for (var documentIndex = 0; module is not null && documentIndex < module.GetDocumentCount(); documentIndex++)
            {
                var path = module.GetDocuments(documentIndex)?.GetFileName() ?? "";
                if (IsStale(path))
                    stale.Add(path);
            }
        }
        return [.. stale.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>An open document's file path that no longer exists on disk.</summary>
    private static bool IsStale(string path) => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && !File.Exists(path);

    internal static object CloseDocuments(IClient client, JsonElement parameters)
    {
        using var profSpan = Prof.Span("document.close");
        JsonFields.Only(parameters, "workspace.close_documents params", "paths", "include_loaded_project_documents", "include_focused_document", "force_modified");
        var requested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (parameters.TryGetProperty("paths", out var paths))
        {
            if (paths.ValueKind != JsonValueKind.Array)
                throw new ApiException(400, "PATHS_ARRAY_REQUIRED", "paths must be an array.");
            foreach (var value in paths.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
                    throw new ApiException(400, "PATH_REQUIRED", "paths entries must be strings.");
                requested.Add(ServerConfig.Load().RequireAllowedPath(value.GetString()!));
            }
        }
        // Explicit paths close only those paths unless the caller opts in: every loaded document of
        // every open project (other designs included) is closed only by an explicit flag or a path-less call.
        var sweepDefault = requested.Count == 0;
        var workspace = GetWorkspace();
        if (JsonFields.Bool(parameters, "include_loaded_project_documents", sweepDefault))
            for (var projectIndex = 0; projectIndex < workspace.DM_ProjectCount(); projectIndex++)
            {
                var project = IWorkspaceHelper.DM_Projects(workspace, projectIndex);
                if (project is null)
                    continue;
                for (var documentIndex = 0; documentIndex < project.DM_LogicalDocumentCount(); documentIndex++)
                {
                    var logical = IProjectHelper.DM_LogicalDocuments(project, documentIndex);
                    if (logical is null || !logical.DM_DocumentIsLoaded())
                        continue;
                    if (!string.IsNullOrWhiteSpace(logical.DM_FullPath()))
                        requested.Add(logical.DM_FullPath());
                }
            }
        if (JsonFields.Bool(parameters, "include_focused_document", sweepDefault) && IWorkspaceHelper.DM_FocusedDocument(workspace) is { } focused)
            if (!string.IsNullOrWhiteSpace(focused.DM_FullPath()))
                requested.Add(focused.DM_FullPath());
        // A path-less sweep also closes documents whose file was deleted on disk (stale: they block other jobs).
        var stale = sweepDefault ? StaleDocumentPaths(client) : [];
        foreach (var path in stale)
            requested.Add(path);
        var closed = new List<string>();
        var skippedModified = new List<string>();
        var skippedStaleModified = new List<object>();
        var alreadyClosed = new List<string>();
        var discardedModified = new List<string>();
        var forceModified = JsonFields.Bool(parameters, "force_modified", false);
        var discardWarnings = new List<object>();
        foreach (var path in requested.OrderBy(value => value, StringComparer.OrdinalIgnoreCase))
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            if (document is null)
            {
                alreadyClosed.Add(path);
                continue;
            }
            // A stale document with unsaved edits is never closed, not even with force_modified (LifecycleRecovery.CloseDecision).
            var decision = LifecycleRecovery.CloseDecision(document.GetModified(), IsStale(path), forceModified);
            if (decision == "skip-stale-modified")
            {
                skippedStaleModified.Add(new { path, reason = LifecycleRecovery.StaleModifiedReason });
                continue;
            }
            if (decision == "skip-modified")
            {
                skippedModified.Add(path);
                continue;
            }
            if (decision == "discard")
            {
                // SCH-RENDER-DIRTY (BENCH1-CLOSE job 4f180268): a plain CloseDocument on a modified document raises Altium's
                // save prompt, which the worker's modal monitor fails closed (E_UNEXPECTED). Discard instead: clear the flag
                // first, then close; nothing is saved. A flag that does not clear leaves the document open.
                // DIRTYFIX1 (CLOSELIVE5 rs ebc2e9b6): the server keeps a project SchDoc loaded after the close, so the edits
                // came back on the next show. A SchDoc is reloaded from its file first; one that stays modified (or whose
                // reload fails) is left open and reported in discard_warnings instead of closed.
                // DIRTYFIX4: the same routine the closed-case rollback probe runs on a reopened sheet (ForceModifiedClose).
                switch (ForceModifiedClose(client, document, path))
                {
                    case { Code: "SCHDOC_RELOAD_FAILED" }:
                        discardWarnings.Add(new { path, reason = "SCHDOC_RELOAD_FAILED", detail = File.Exists(path) ? "reload from file failed or the document stayed modified; left open, nothing discarded or saved" : "no file on disk to reload from; left open" });
                        continue;
                    case { Code: "DOCUMENT_DISCARD_FAILED" } failure:
                        throw new ApiException(422, "DOCUMENT_DISCARD_FAILED", path, new { path, note = failure.Note, closed });
                    case { } failure:
                        throw new ApiException(422, failure.Code, path);
                }
                closed.Add(path);
                discardedModified.Add(path);
                continue;
            }
            ForegroundLease.CloseDocument(client, document);
            if (IClientHelper.GetDocumentByPath(client, path) is not null)
                throw new ApiException(422, "DOCUMENT_CLOSE_FAILED", path);
            closed.Add(path);
        }
        return new
        {
            status = "completed",
            requested_count = requested.Count,
            closed_count = closed.Count,
            closed,
            skipped_modified = skippedModified,
            discarded_modified = discardedModified,
            discard_warnings = discardWarnings,
            skipped_stale_modified = skippedStaleModified,
            already_closed = alreadyClosed,
            stale_count = stale.Length,
            resource_actuals = new
            {
                document_paths = closed.ToArray()
            },
            authority = "typed Altium workspace logical-document inventory and IClient.CloseDocument; modified documents are preserved by default, force_modified discards them unsaved (flag cleared, then closed)"
        };
    }

    /// <summary>workspace.close_project. With a client (the action route) the closed member documents are reported as
    /// resource_actuals so the lifecycle treats them as an intentional release, and a modified member refuses first.</summary>
    internal static object CloseProject(IClient? client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "workspace.close_project params", "project_path", "project_handle");
        // BATCH-FIX4E: client canonical `project` (wire project_path, etch_naming.PARAM_RENAMES) or project_handle.
        var supplied = JsonFields.String(parameters, "project_path");
        var handle = JsonFields.String(parameters, "project_handle");
        if (string.IsNullOrWhiteSpace(supplied) && string.IsNullOrWhiteSpace(handle))
            throw new ApiException(400, "PROJECT_PATH_REQUIRED", "workspace.close_project requires project (project_path) or project_handle from workspace.inspect.");
        if (!string.IsNullOrWhiteSpace(handle))
        {
            if (!string.IsNullOrWhiteSpace(supplied))
                throw new ApiException(400, "PROJECT_PATH_AND_HANDLE", "workspace.close_project takes project (project_path) or project_handle, not both.");
            return CloseOutsideProject(client, handle);
        }
        // BATCH-FIX4E (D): a handle is not a path; one given as project would read as an NTFS stream (its colon).
        if (OutsideProjectHandle.TryParse(supplied!) is not null)
            throw new ApiException(400, "PROJECT_HANDLE_AS_PATH", "workspace.close_project: this is a project_handle from workspace.inspect, not a path; pass it as project_handle.", new { project = supplied });
        var path = ServerConfig.Load().RequireAllowedPath(supplied!);
        var workspace = GetWorkspace();
        IProject? loaded = null;
        for (var index = 0; index < workspace.DM_ProjectCount(); index++)
        {
            var project = IWorkspaceHelper.DM_Projects(workspace, index);
            if (project is not null && string.Equals(project.DM_ProjectFullPath(), path, StringComparison.OrdinalIgnoreCase))
            {
                loaded = project;
                break;
            }
        }
        if (loaded is null)
            return new
            {
                status = "already-closed",
                project_path = path,
                authority = "typed IWorkspace project inventory"
            };
        // The project's loaded documents close with it. Name them, so the job lifecycle sees an intentional
        // release instead of operator documents that closed unexpectedly (OPEN-CLOSE-RECON). A modified member
        // would raise Altium's save prompt (or lose edits), so refuse before closing anything.
        var members = new List<string>();
        var memberStates = new List<(string Path, bool Modified)>();
        for (var documentIndex = 0; client is not null && documentIndex < loaded.DM_LogicalDocumentCount(); documentIndex++)
        {
            var logical = IProjectHelper.DM_LogicalDocuments(loaded, documentIndex);
            var memberPath = logical?.DM_FullPath();
            if (string.IsNullOrWhiteSpace(memberPath) || IClientHelper.GetDocumentByPath(client, memberPath) is not { } open)
                continue;
            members.Add(memberPath);
            memberStates.Add((memberPath, open.GetModified()));
        }
        // DIRTYFIX6: a member a closed-case rollback left held (pending-release ledger entry, same path, unchanged disk
        // sha256) is force-closed here; this close then releases it. No entry or any mismatch: refused as before.
        var heldRelease = client is null ? HeldReleaseWalk.Empty
            : ConsumeHeldReleases(client, memberStates.Where(member => member.Modified).Select(member => member.Path), reopenProject: false, scope: [path]);
        if (heldRelease.Completed.Count > 0)
            for (var index = 0; index < memberStates.Count; index++)
                memberStates[index] = (memberStates[index].Path, IClientHelper.GetDocumentByPath(client!, memberStates[index].Path)?.GetModified() == true);
        // DIRTYFIX6E (ruling 10:06): a sha-matching held release that failed keeps its entry and refuses with the held code.
        if (heldRelease.Failed.Count > 0)
            throw new ApiException(409, HeldCode, "A held sheet this project's ledger names could not be released; its entry is kept. Nothing was closed.", new
            {
                project_path = path,
                held_release = heldRelease.Reply()
            });
        // The project document itself is not a logical document: a modified .PrjPcb refuses too (review M2).
        var projectModified = client is not null && IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true;
        var modified = DocumentLifecycleCore.ProjectCloseModified(path, projectModified, memberStates);
        if (modified.Length > 0)
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "The project has modified open documents; save or close them first. Nothing was closed.", new
            {
                project_path = path,
                modified,
                held_release = heldRelease.Reply(),
                held_release_entries = heldRelease.Results,
                // B8: only the project file is modified. etch clears the flag Altium's own load sets (see
                // ProjectLoadTransient); a flag that survives came from an open outside etch or a real edit.
                hint = modified.Length == 1 && projectModified
                    ? "Only the project file is modified. If it was opened in Altium (an older project is marked modified when Altium loads it) or edited there, save or close it in Altium."
                    : null
            });
        workspace.DM_CloseProject(path);
        for (var index = 0; index < workspace.DM_ProjectCount(); index++)
        {
            var project = IWorkspaceHelper.DM_Projects(workspace, index);
            if (project is not null && string.Equals(project.DM_ProjectFullPath(), path, StringComparison.OrdinalIgnoreCase))
                throw new ApiException(422, "PROJECT_CLOSE_FAILED", path);
        }
        // DIRTYFIX6 (ruling 08:57): the pending-release entries this close consumed are removed only now, after the
        // project close succeeded; a refused (409) or failed (422) close above keeps them.
        foreach (var released in heldRelease.Deferred)
            HeldReleaseLedger.Shared.Remove(released, [path]);
        // LOADMOD1 (ruling main 11:19, DIRTYFIXLIVE13 f8/g2): a hash-mismatch entry of the project just closed guards no
        // memory residue any more; it is dropped now (only after the close succeeded) and listed with its reason.
        foreach (var stale in heldRelease.Mismatched.Where(item => LifecycleRecovery.MismatchDropOnClose(item.Path, item.Project, path, members)).ToList())
            heldRelease.Results.Add(new { path = stale.Path, rollback_job_id = stale.JobId, outcome = LifecycleRecovery.DroppedProjectClosed, reason = "hash-mismatch", project = stale.Project, removed = HeldReleaseLedger.Shared.Remove(stale.Path, [path]) });
        var closed = members.Where(member => IClientHelper.GetDocumentByPath(client!, member) is null).OrderBy(member => member, StringComparer.OrdinalIgnoreCase).ToArray();
        return new
        {
            status = "closed",
            project_path = path,
            closed_document_count = closed.Length,
            held_release_completed = heldRelease.Completed.ToArray(),   // DIRTYFIX6: rollback job ids whose held sheet this close released
            held_release = heldRelease.Reply(),
            held_release_entries = heldRelease.Results.ToArray(),
            resource_actuals = new
            {
                document_paths = closed
            },
            authority = "typed IWorkspace.DM_CloseProject with immediate native project-inventory readback; closed member documents reported as an intentional release"
        };
    }

    /// <summary>Per-process salt of the outside-root project handles: a handle cannot be matched against a guessed path from
    /// outside this worker and expires with it (re-run workspace.inspect after a reload or restart).</summary>
    private static readonly byte[] OutsideHandleSalt = RandomNumberGenerator.GetBytes(32);

    /// <summary>OUTSIDE-ROOT-NO-CLOSE: close a project outside the granted work roots by its workspace.inspect handle. The
    /// project is not etch's: it is never saved (a modified project or member refuses, so no save prompt can appear), and
    /// its path, file name and member paths appear nowhere in the result or an error. The released member documents are
    /// reported to the lifecycle by resource hash only.</summary>
    private static object CloseOutsideProject(IClient? client, string handle)
    {
        var hash = OutsideProjectHandle.TryParse(handle)
            ?? throw new ApiException(400, "PROJECT_HANDLE_INVALID", "project_handle must be an outside:<n>-<hash> handle from workspace.inspect.");
        ServerConfig.Load();
        var workspace = GetWorkspace();
        IProject? loaded = null;
        for (var index = 0; index < workspace.DM_ProjectCount(); index++)
        {
            var project = IWorkspaceHelper.DM_Projects(workspace, index);
            var candidate = project?.DM_ProjectFullPath();
            if (project is not null && !EtchPaths.IsInWorkRoot(candidate) && OutsideProjectHandle.Hash(candidate ?? "", OutsideHandleSalt) == hash)
            {
                loaded = project;
                break;
            }
        }
        if (loaded is null)
            throw new ApiException(404, "PROJECT_HANDLE_NOT_FOUND", "No loaded project outside the work roots has this handle (closed already, or the worker restarted: run workspace.inspect again). A project inside the work root has no handle: close it with project (its path).", new { project_handle = handle });
        var target = loaded.DM_ProjectFullPath();
        var members = new List<string>();
        var memberStates = new List<(string Path, bool Modified)>();
        for (var documentIndex = 0; client is not null && documentIndex < loaded.DM_LogicalDocumentCount(); documentIndex++)
        {
            var memberPath = IProjectHelper.DM_LogicalDocuments(loaded, documentIndex)?.DM_FullPath();
            if (string.IsNullOrWhiteSpace(memberPath) || IClientHelper.GetDocumentByPath(client, memberPath) is not { } open)
                continue;
            members.Add(memberPath);
            memberStates.Add((memberPath, open.GetModified()));
        }
        // The project document itself is not a logical document: when it is open it closes too and is released as well
        // (live OUTSIDE-CLOSE1: without it the lifecycle saw OPERATOR_DOCUMENT_UNEXPECTEDLY_CLOSED).
        var projectDocument = client is null ? null : IClientHelper.GetDocumentByPath(client, target);
        if (projectDocument is not null)
            members.Add(target);
        var projectModified = projectDocument?.GetModified() == true;
        var modifiedCount = DocumentLifecycleCore.ProjectCloseModified(target, projectModified, memberStates).Length;
        if (modifiedCount > 0)
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "The outside project has modified documents; etch never saves it; save or close it in Altium. Nothing was closed.", new
            {
                project_handle = handle,
                modified_count = modifiedCount
            });
        // Hashes before the close: the lifecycle compares them with its own pre-job hashes of the same documents.
        var memberHashes = members.ToDictionary(member => member, member => OutsideProjectHandle.ReleaseHash(member, Path.GetExtension(member).TrimStart('.')), StringComparer.OrdinalIgnoreCase);
        workspace.DM_CloseProject(target);
        for (var index = 0; index < workspace.DM_ProjectCount(); index++)
        {
            var project = IWorkspaceHelper.DM_Projects(workspace, index);
            if (project is not null && string.Equals(project.DM_ProjectFullPath(), target, StringComparison.OrdinalIgnoreCase))
                throw new ApiException(422, "PROJECT_CLOSE_FAILED", "The outside project is still loaded after the native close.", new { project_handle = handle });
        }
        var closedMembers = members.Where(member => IClientHelper.GetDocumentByPath(client!, member) is null).ToArray();
        var released = closedMembers.Select(member => memberHashes[member]).Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToArray();
        return new
        {
            status = "closed",
            project_handle = handle,
            closed_document_count = closedMembers.Length,
            saved = false,
            resource_actuals = new
            {
                released_resource_hashes = released
            },
            authority = "typed IWorkspace.DM_CloseProject of an outside-work-root project resolved by its salted handle, immediate native project-inventory readback; never saved; no path reported"
        };
    }

    /// <summary>Internal callers (rollback, re-resolve) keep the historical behaviour: no member report, no modified refusal.</summary>
    internal static object CloseProject(JsonElement parameters) => CloseProject(null, parameters);

    internal static object InspectServerCommands(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "system.server_commands params", "server_name");
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("server_name", out var value) || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new ApiException(400, "SERVER_NAME_REQUIRED", "system.server_commands requires params.server_name.");
        var requested = value.GetString()!;
        if (!NativeServerCommandAllowlist.Contains(requested))
            throw new ApiException(403, "SERVER_REGISTRY_NAME_NOT_ALLOWED", "Native server-command lookup is restricted to the canary-validated built-in server allowlist.", new
            {
                requested,
                allowed = NativeServerCommandAllowlist.OrderBy(item => item, StringComparer.OrdinalIgnoreCase).ToArray()
            });
        var remaining = NativeServerRegistryNotBeforeUtc - DateTimeOffset.UtcNow;
        if (remaining > TimeSpan.Zero)
            throw new ApiException(503, "SERVER_REGISTRY_WARMUP", "Altium's native server registry is not safe to dereference during cold initialization.", new
            {
                retry_after_seconds = (int)Math.Ceiling(remaining.TotalSeconds),
                not_before_utc = NativeServerRegistryNotBeforeUtc
            });
        var server = IClientHelper.GetServerRecordByName(client, requested)
            ?? throw new ApiException(404, "SERVER_NOT_FOUND", requested);
        var commands = new List<object>();
        for (var index = 0; index < server.GetCommandCount(); index++)
        {
            var command = IServerRecordHelper.GetCommand(server, index);
            if (command is null)
                continue;
            var commandParameters = new List<object>();
            for (var parameterIndex = 0; parameterIndex < command.GetParameterCount(); parameterIndex++)
            {
                var parameter = command.GetParameter(parameterIndex);
                if (parameter is not null)
                    commandParameters.Add(new
                    {
                        index = parameterIndex,
                        value = parameter.ToString()
                    });
            }
            commands.Add(new
            {
                index,
                name = command.GetOriginalId(),
                summary = command.GetLongSummary(),
                parameters = commandParameters
            });
        }
        return new
        {
            server = server.GetName(),
            version = server.GetVersion(),
            executable = server.GetExePath(),
            command_count = commands.Count,
            commands,
            authority = "AD26 IClient.GetServerRecordByName/IServerRecord typed registration readback"
        };
    }

    internal static object InspectServers(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "system.servers params", "names");
        var names = new List<string>();
        if (parameters.TryGetProperty("names", out var requested))
        {
            if (requested.ValueKind != JsonValueKind.Array)
                throw new ApiException(400, "SERVER_NAMES_ARRAY_REQUIRED", "names must be an array.");
            foreach (var value in requested.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
                    throw new ApiException(400, "SERVER_NAME_REQUIRED", "names entries must be non-empty strings.");
                names.Add(value.GetString()!);
            }
        }
        else
            names.AddRange(["Client", "PCB", "SCH", "WorkspaceManager", "MultiBoardAssembly", "CAMtastic"]);
        if (names.Count is 0 or > 64)
            throw new ApiException(400, "INVALID_SERVER_NAME_COUNT", "names must contain 1..64 entries.");
        var system = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "System");
        var modules = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "Client", Environment.ProcessPath! }, { "PCB", Path.Combine(system, "ADVPCB.DLL") }, { "SCH", Path.Combine(system, "AdvSch.dll") }, { "WorkspaceManager", Path.Combine(system, "WorkspaceManager.DLL") }, { "MultiBoardAssembly", Path.Combine(system, "MultiBoardAssembly.dll") }, { "CAMtastic", Path.Combine(system, "CAMTASTIC.DLL") } };
        var servers = new List<object>();
        var unavailable = new List<string>();
        // A name with no known module file was not checked at all; it is "not probed", not "unavailable" (SI-SIM).
        var notProbed = new List<string>();
        foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!modules.TryGetValue(name, out var path))
            {
                notProbed.Add(name);
                continue;
            }
            if (!File.Exists(path))
            {
                unavailable.Add(name);
                continue;
            }
            servers.Add(new
            {
                name,
                available = true,
                module_path = path
            });
        }
        return new
        {
            requested_count = names.Count,
            count = servers.Count,
            servers,
            unavailable,
            not_probed = notProbed,
            not_probed_reason = notProbed.Count == 0 ? null : "no installed module file is known for these names, so they were not checked; system.server_commands probes any server natively",
            authority = "cold-start-safe installed Altium server-module verification; native server-registry enumeration and lookup are excluded after reproducible host access violations; system.server_commands remains the explicit post-initialization native detail path"
        };
    }

    internal static IWorkspace GetWorkspace()
    {
        var dxpWorkspace = DXP.GlobalVars.DXPWorkSpace;
        if (dxpWorkspace is null)
            throw new ApiException(503, "WORKSPACE_UNAVAILABLE", "Altium workspace is not available.");
        return (IWorkspace)(object)dxpWorkspace;
    }

    /// <summary>True when a project with this full path is registered in the workspace (ECO-DIRTY1C job-start record).</summary>
    internal static bool ProjectRegistered(string path)
    {
        var workspace = GetWorkspace();
        for (var index = 0; index < workspace.DM_ProjectCount(); index++)
            if (IWorkspaceHelper.DM_Projects(workspace, index) is { } candidate && string.Equals(candidate.DM_ProjectFullPath(), path, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    internal static IProject ResolveProject(JsonElement parameters)
    {
        var workspace = GetWorkspace();
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_PARAMS", "Project parameters must be an object.");
        if (ProjectLookupCore.MisnamedProjectField(parameters) is { } misnamed)
            throw new ApiException(400, "UNKNOWN_FIELD",
                $"params.{misnamed} is not a project parameter; pass the project file as params.{ProjectLookupCore.ProjectField}.");
        var requested = JsonFields.String(parameters, "project_path");
        if (!string.IsNullOrWhiteSpace(requested))
            requested = ServerConfig.Load().RequireAllowedPath(requested);
        if (!string.IsNullOrWhiteSpace(requested))
            for (var index = 0; index < workspace.DM_ProjectCount(); index++)
            {
                var candidate = IWorkspaceHelper.DM_Projects(workspace, index);
                if (candidate is not null && string.Equals(candidate.DM_ProjectFullPath(), requested, StringComparison.OrdinalIgnoreCase))
                {
                    // ECO apply: a project left registered by an earlier job, with its .PrjPcb document closed, gets that
                    // document reopened by the action, and an older project file comes up modified (B8).
                    if (DXP.GlobalVars.Client is { } client && IClientHelper.GetDocumentByPath(client, requested) is null)
                        ProjectLoadTransient.Record(candidate, requested, DocumentLifecycleCore.TryFileSha256(requested));
                    return candidate;
                }
            }
        if (!string.IsNullOrWhiteSpace(requested))
        {
            if (!File.Exists(requested))
                throw new ApiException(404, "PROJECT_FILE_NOT_FOUND", requested);
            var hashBeforeLoad = DocumentLifecycleCore.TryFileSha256(requested);
            var loaded = IWorkspaceHelper.DM_LoadProjectHidden(workspace, requested);
            if (loaded is not null)
            {
                // B8 / ECO apply: an older .PrjPcb comes up modified from the load alone; without the record the job
                // lifecycle finds a modified job-opened project (MODIFIED_JOB_DOCUMENT_NOT_CLOSED) after a successful action.
                ProjectLoadTransient.Record(loaded, requested, hashBeforeLoad);
                return loaded;
            }
            throw new ApiException(422, "PROJECT_LOAD_FAILED", requested);
        }
        return FocusedProject(workspace)
            ?? throw new ApiException(404, "PROJECT_NOT_FOUND",
                "No matching or focused project is available (Altium's Free Documents container is not a project); pass params.project_path.");
    }

    /// <summary>The focused project, or null when Altium focuses no real project file (for example the "Free Documents"
    /// container). BATCH-FIX12 S1: the fallback never returns a non-project.</summary>
    internal static IProject? FocusedProject(IWorkspace workspace)
    {
        var focused = IWorkspaceHelper.DM_FocusedProject(workspace);
        return focused is not null && ProjectLookupCore.IsProjectFile(focused.DM_ProjectFullPath()) ? focused : null;
    }

    /// <summary>RULESFOCUS1: the operator's focused document (the path workspace.inspect reports as focused_document),
    /// or null when nothing is focused or the workspace is unavailable.</summary>
    internal static string? FocusedDocumentPath() =>
        DXP.GlobalVars.DXPWorkSpace is { } live ? IWorkspaceHelper.DM_FocusedDocument((IWorkspace)(object)live)?.DM_FullPath() : null;

    internal static object Inspect()
    {
        var dxpWorkspace = DXP.GlobalVars.DXPWorkSpace;
        if (dxpWorkspace is null)
            throw new ApiException(503, "WORKSPACE_UNAVAILABLE", "Altium workspace is not available.");
        var workspace = (IWorkspace)(object)dxpWorkspace;
        // Only projects below a granted work root are listed: a project the operator opened elsewhere is private to them
        // and only counted (outside_work_root_project_count). ServerConfig.Load refreshes the additional work roots.
        ServerConfig.Load();
        var projects = new List<object>();
        var outsideWorkRoot = 0;
        var outsideHandles = new List<object>();
        for (var index = 0; index < workspace.DM_ProjectCount(); index++)
        {
            var project = IWorkspaceHelper.DM_Projects(workspace, index);
            if (project is null)
                continue;
            if (!EtchPaths.IsInWorkRoot(project.DM_ProjectFullPath()))
            {
                outsideWorkRoot++;
                // Only an opaque handle (no path, no file name): workspace.close_project { project_handle } closes it.
                outsideHandles.Add(new { handle = OutsideProjectHandle.Of(outsideWorkRoot, project.DM_ProjectFullPath(), OutsideHandleSalt) });
                continue;
            }
            var documents = new List<object>();
            var variants = new List<object>();
            for (var variantIndex = 0; variantIndex < project.DM_ProjectVariantCount(); variantIndex++)
            {
                var variant = IProjectHelper.DM_ProjectVariants(project, variantIndex);
                if (variant is null)
                    continue;
                variants.Add(new
                {
                    name = variant.DM_Description(),
                    internal_name = variant.DM_Name(),
                    unique_id = variant.DM_UniqueId(),
                    variation_count = variant.DM_VariationCount(),
                    overwrites_pcb_footprint = variant.DM_OverwritePCBFootprint()
                });
            }
            for (var docIndex = 0; docIndex < project.DM_LogicalDocumentCount(); docIndex++)
            {
                var document = IProjectHelper.DM_LogicalDocuments(project, docIndex);
                if (document is null)
                    continue;
                documents.Add(new
                {
                    path = document.DM_FullPath(),
                    file_name = document.DM_FileName(),
                    kind = document.DM_DocumentKind(),
                    loaded = document.DM_DocumentIsLoaded(),
                    primary_implementation = NotImplementedField(document.DM_IsPrimaryImplementationDocument),
                    component_count = document.DM_ComponentCount(),
                    net_count = document.DM_NetCount(),
                    port_count = document.DM_PortCount(),
                    harness_connector_count = NotImplementedField(document.DM_HarnessConnectorCount)
                });
            }
            projects.Add(new
            {
                path = project.DM_ProjectFullPath(),
                file_name = project.DM_ProjectFileName(),
                needs_compile = project.DM_NeedsCompile(),
                compiling = project.DM_InCompilation(),
                variant_count = project.DM_ProjectVariantCount(),
                violation_count = project.DM_ViolationCount(),
                variants,
                documents
            });
        }
        var focusedProject = IWorkspaceHelper.DM_FocusedProject(workspace);
        var focusedDocument = IWorkspaceHelper.DM_FocusedDocument(workspace);
        var focusedProjectPath = focusedProject?.DM_ProjectFullPath();
        var focusedDocumentPath = focusedDocument?.DM_FullPath();
        // Altium's current workspace (DsnWrk): its path only below a granted work root (an operator workspace elsewhere
        // stays private, like outside projects), so a job artefact left as the current workspace is visible.
        var workspacePath = ((WS_Interfaces.IWSM_Workspace)(object)dxpWorkspace).DM_WorkspaceFullPath();
        return new
        {
            workspace_path = EtchPaths.IsInWorkRoot(workspacePath) ? workspacePath : null,
            workspace_in_work_root = EtchPaths.IsInWorkRoot(workspacePath),
            project_count = projects.Count,
            outside_work_root_project_count = outsideWorkRoot,
            outside_work_root_projects = outsideHandles,
            focused_project = EtchPaths.IsInWorkRoot(focusedProjectPath) ? focusedProjectPath : null,
            focused_document = EtchPaths.IsInWorkRoot(focusedDocumentPath) ? focusedDocumentPath : null,
            projects
        };
    }

    /// <summary>PRJHAR-INSPECT-NIE: documents of an open harness project (.PrjHar) come from Altium's Har.Core
    /// DocumentAdapterBase, which throws NotImplementedException for DM_IsPrimaryImplementationDocument and
    /// DM_HarnessConnectorCount. Such a field reads null instead of failing the whole inventory with a 500.</summary>
    private static T? NotImplementedField<T>(Func<T> read) where T : struct
    {
        try
        {
            return read();
        }
        catch (NotImplementedException)
        {
            return null;
        }
    }

    private sealed record CompileSourceGuard(string Path, string DiskSha256, JsonArray Primitives, bool OpenBeforeCompile, bool ModifiedBeforeNativeCompile);

    private static bool IsCandidateSchDoc(string path) =>
        ServerConfig.IsCandidateOrDaily(path) && path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase);

    private static string ExactSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static JsonArray NativeCompilePrimitives(IClient client, string path)
    {
        // Paged: a sheet with more primitives than one inspection page (about 8k on a large
        // board) is still one complete census; anything short of that is still refused.
        var census = SchematicActions.InspectAllPrimitives(client, path);
        if (!census.Complete)
            throw new ApiException(422, "COMPILE_TRANSIENT_INSPECTION_INCOMPLETE", "Candidate compile cleanup requires a complete native primitive census.", new
            {
                path,
                total = census.Total,
                captured = census.Captured,
                reason = census.Reason
            });
        return census.Primitives!;
    }

    private static CompileSourceGuard CaptureCompileSource(IClient client, string path, bool openBeforeCompile)
    {
        var document = IClientHelper.GetDocumentByPath(client, path)
            ?? throw new ApiException(422, "COMPILE_SOURCE_NOT_OPEN", "The candidate source is not present in the native document registry: " + path);
        // F7 (BATCH-FIX14): only a sheet open at invocation is user-open. A sheet this call's own
        // project open or source load registered (openBeforeCompile = registry presence) can carry
        // Altium's load-time modified flag; that is a refresh, recorded and cleared after the
        // transient check (disk hash + primitive census), never refused.
        if (AutomationModule.WasDocumentOpenAtInvocation(path) && document.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "An already-open candidate sheet is modified before compile; no transient cleanup is permitted.", new
            {
                path
            });
        var hash = ExactSha256(path);
        var modified = document.GetModified();
        return new(path, hash, NativeCompilePrimitives(client, path), openBeforeCompile, modified);
    }

    private static object VerifyCompileTransient(IClient client, CompileSourceGuard guard)
    {
        var document = IClientHelper.GetDocumentByPath(client, guard.Path)
            ?? throw new ApiException(422, "COMPILE_SOURCE_DISAPPEARED", guard.Path);
        var after = NativeCompilePrimitives(client, guard.Path);
        if (after.Count != guard.Primitives.Count)
            throw new ApiException(422, "COMPILE_TRANSIENT_NATIVE_DRIFT", "Native compile changed the candidate primitive census; modified state will not be cleared.", new
            {
                guard.Path,
                before = guard.Primitives.Count,
                after = after.Count
            });
        var permitted = new List<object>();
        for (var index = 0; index < after.Count; index++)
        {
            var beforeObject = guard.Primitives[index] as JsonObject;
            var afterObject = after[index] as JsonObject;
            if (JsonNode.DeepEquals(beforeObject, afterObject))
                continue;
            if (beforeObject is null || afterObject is null || !PermittedCompileParameterChange(beforeObject, afterObject))
                throw new ApiException(422, "COMPILE_TRANSIENT_NATIVE_DRIFT", "Native compile changed a non-volatile candidate primitive; modified state will not be cleared.", new
                {
                    guard.Path,
                    index,
                    before = beforeObject,
                    after = afterObject
                });
            permitted.Add(new
            {
                unique_id = beforeObject["unique_id"]?.GetValue<string>(),
                before = beforeObject["identifier"]?.GetValue<string>(),
                after = afterObject["identifier"]?.GetValue<string>()
            });
        }
        var afterHash = ExactSha256(guard.Path);
        if (!string.Equals(afterHash, guard.DiskSha256, StringComparison.Ordinal))
            throw new ApiException(409, "COMPILE_SOURCE_DISK_CHANGED", "Candidate source bytes changed during read-only native compilation; modified state will not be cleared.", new
            {
                guard.Path,
                before = guard.DiskSha256,
                after = afterHash
            });
        var wasModified = document.GetModified();
        if (wasModified)
        {
            document.SetModified(false);
            if (document.GetModified())
                throw new ApiException(422, "COMPILE_TRANSIENT_DIRTY_REMAINS", guard.Path);
        }
        return new
        {
            path = guard.Path,
            disk_sha256 = afterHash,
            opened_before_compile = guard.OpenBeforeCompile,
            modified_after_load = guard.ModifiedBeforeNativeCompile,
            modified_after_native_compile = wasModified,
            cleared_transient_modified = wasModified,
            permitted_generated_parameter_changes = permitted,
            native_primitive_count = after.Count,
            authority = "candidate-only newly job-owned SchDoc; exact disk hash and full native primitive comparison; no initially open document is eligible"
        };
    }

    private static bool PermittedCompileParameterChange(JsonObject before, JsonObject after) => CompileTransientRules.PermittedChange(before, after);

    internal static object Compile(IClient client, JsonElement parameters, bool includeDiagnostics)
    {
        using var profCompile = Prof.Span("project.compile");
        JsonFields.Only(parameters, includeDiagnostics ? "project.compile_diagnostics params" : "project.compile params",
            includeDiagnostics ? ["project_path", "page_offset", "page_limit", "max_diagnostics", "artifact_path", "load_mode", "require_nonvacuous", "include_connectivity", "include_harness_definitions"] : ["project_path", "artifact_path", "load_mode", "require_nonvacuous", "include_connectivity", "include_harness_definitions"]);
        var page = InspectionArtifacts.Page(parameters, 500, 5000);
        // max_diagnostics caps violations + messages together inside the page (violations first); 0 = no cap.
        var maxDiagnostics = JsonFields.Int(parameters, "max_diagnostics", 0);
        if (maxDiagnostics < 0 || maxDiagnostics > 5000)
            throw new ApiException(400, "INVALID_MAX_DIAGNOSTICS", "max_diagnostics must be between 0 (no cap) and 5000.");
        var diagnosticsCap = maxDiagnostics == 0 ? int.MaxValue : maxDiagnostics;
        var dxpWorkspace = DXP.GlobalVars.DXPWorkSpace;
        if (dxpWorkspace is null)
            throw new ApiException(503, "WORKSPACE_UNAVAILABLE", "Altium workspace is not available.");
        var workspace = (IWorkspace)(object)dxpWorkspace;
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_PARAMS", "Compile parameters must be an object.");
        var requestedPath = JsonFields.String(parameters, "project_path");
        if (!string.IsNullOrWhiteSpace(requestedPath))
            requestedPath = ServerConfig.Load().RequireAllowedPath(requestedPath);
        var loadMode = JsonFields.String(parameters, "load_mode") ?? "hidden";
        if (loadMode is not ("hidden" or "registered" or "loaded" or "shown" or "shown_loaded"))
            throw new ApiException(400, "PROJECT_LOAD_MODE_INVALID", "load_mode must be hidden, registered, loaded, shown or shown_loaded.");
        if (loadMode != "hidden" && string.IsNullOrWhiteSpace(requestedPath))
            throw new ApiException(400, "PROJECT_PATH_REQUIRED", "Non-hidden load_mode requires project_path.");
        var includeConnectivity = JsonFields.Bool(parameters, "include_connectivity", false);
        var includeHarnessDefinitions = JsonFields.Bool(parameters, "include_harness_definitions", false);
        if ((includeConnectivity || includeHarnessDefinitions) && (loadMode != "shown_loaded" || !JsonFields.Bool(parameters, "require_nonvacuous", false)))
            throw new ApiException(400, "COMPILED_CONNECTIVITY_PRECONDITION", "Compiled connectivity and harness-definition capture require shown_loaded and require_nonvacuous so the returned graph cannot be an unobserved hidden-project compile.");
        IProject? project = null;
        if (!string.IsNullOrWhiteSpace(requestedPath))
            for (var index = 0; index < workspace.DM_ProjectCount(); index++)
            {
                var candidate = IWorkspaceHelper.DM_Projects(workspace, index);
                if (candidate is not null && string.Equals(candidate.DM_ProjectFullPath(), requestedPath, StringComparison.OrdinalIgnoreCase))
                {
                    project = candidate;
                    break;
                }
            }
        string? hashBeforeLoad = null;
        if (project is null && !string.IsNullOrWhiteSpace(requestedPath))
        {
            if (!File.Exists(requestedPath))
                throw new ApiException(404, "PROJECT_FILE_NOT_FOUND", requestedPath);
            hashBeforeLoad = DocumentLifecycleCore.TryFileSha256(requestedPath);
            project = loadMode == "hidden"
                ? IWorkspaceHelper.DM_LoadProjectHidden(workspace, requestedPath)
                : workspace.DM_OpenProject(requestedPath, loadMode is "shown" or "shown_loaded");
            if (project is null)
                throw new ApiException(422, "PROJECT_LOAD_FAILED", requestedPath);
            ProjectLoadTransient.Record(project, requestedPath, hashBeforeLoad);
        }
        else if (project is not null && !string.IsNullOrWhiteSpace(requestedPath) && (loadMode is "shown" or "shown_loaded"))
        {
            // Scaffolding can leave a registered *hidden* project in the
            // workspace. Reusing that handle and merely DM_LoadDocument-ing
            // its SchDocs produced a vacuous compiler graph in the v2 probe.
            // Explicitly enter Altium's shown-project path even when a hidden
            // registration already exists, then compile this returned handle.
            project = workspace.DM_OpenProject(requestedPath, true)
                ?? throw new ApiException(422, "PROJECT_SHOWN_OPEN_FAILED", requestedPath);
        }
        if (string.IsNullOrWhiteSpace(requestedPath))
            project ??= FocusedProject(workspace);
        if (project is null)
            throw new ApiException(404, "PROJECT_NOT_FOUND",
                "No matching or focused project is available (Altium's Free Documents container is not a project); pass params.project_path.");
        var candidateSourceOpenedAtCompile = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (loadMode is "loaded" or "shown_loaded")
            for (var index = 0; index < project.DM_LogicalDocumentCount(); index++)
            {
                var source = IProjectHelper.DM_LogicalDocuments(project, index);
                if (source is null || !source.DM_DocumentKind().Equals("SCH", StringComparison.OrdinalIgnoreCase))
                    continue;
                var sourcePath = source.DM_FullPath();
                AutomationModule.LeaseDocumentPaths([sourcePath]);
                if (IsCandidateSchDoc(sourcePath) && !AutomationModule.WasDocumentOpenAtInvocation(sourcePath))
                    candidateSourceOpenedAtCompile[sourcePath] = IClientHelper.GetDocumentByPath(client, sourcePath) is not null;
                if (!source.DM_DocumentIsLoaded() && !source.DM_LoadDocument())
                    throw new ApiException(422, "PROJECT_SOURCE_LOAD_FAILED", source.DM_FullPath());
            }
        var compileSourceGuards = candidateSourceOpenedAtCompile.Select(pair => CaptureCompileSource(client, pair.Key, pair.Value)).ToArray();
        project.DM_ClearViolations();
        var messages = IWorkspaceHelper.DM_MessagesManager(workspace);
        messages?.ClearMessages();
        var started = DateTimeOffset.UtcNow;
        bool success;
        using (Prof.Span("project.dm_compile"))
            success = project.DM_Compile();
        var compileTransientCleanup = compileSourceGuards.Select(guard => VerifyCompileTransient(client, guard)).ToArray();
        object? nativeCensus = null;
        var censusValid = true;
        var profCensus = Prof.Span("project.compile.census");
        if (loadMode != "hidden")
        {
            var sourceDocuments = new List<object>();
            var sourceComponentCount = 0;
            var sourceNetCount = 0;
            var sourceLoadedCount = 0;
            for (var index = 0; index < project.DM_LogicalDocumentCount(); index++)
            {
                var source = IProjectHelper.DM_LogicalDocuments(project, index);
                if (source is null || !source.DM_DocumentKind().Equals("SCH", StringComparison.OrdinalIgnoreCase))
                    continue;
                var count = source.DM_ComponentCount();
                var nets = source.DM_NetCount();
                var loaded = source.DM_DocumentIsLoaded();
                sourceComponentCount += count;
                sourceNetCount += nets;
                if (loaded)
                    sourceLoadedCount++;
                sourceDocuments.Add(new
                {
                    path = source.DM_FullPath(),
                    loaded,
                    component_count = count,
                    net_count = nets,
                    port_count = source.DM_PortCount(),
                    harness_connector_count = source.DM_HarnessConnectorCount()
                });
            }
            var flattened = IProjectHelper.DM_DocumentFlattened(project);
            var compiledPartCount = flattened?.DM_PartCount() ?? 0;
            var compiledNetCount = flattened?.DM_NetCount() ?? 0;
            censusValid = (sourceComponentCount == 0 || compiledPartCount > 0) &&
                          (sourceNetCount == 0 || compiledNetCount > 0);
            nativeCensus = new
            {
                source_document_count = sourceDocuments.Count,
                source_loaded_count = sourceLoadedCount,
                source_component_count = sourceComponentCount,
                source_net_count = sourceNetCount,
                source_documents = sourceDocuments,
                flattened_available = flattened is not null,
                compiled_part_count = compiledPartCount,
                compiled_net_count = compiledNetCount,
                nonvacuous = censusValid
            };
        }
        if (JsonFields.Bool(parameters, "require_nonvacuous", false) && (loadMode == "hidden" || !censusValid))
            throw new ApiException(422, "PROJECT_COMPILE_CENSUS_MISMATCH",
                "The native source documents were not represented in the same-invocation flattened project graph.", nativeCensus);
        if ((includeConnectivity || includeHarnessDefinitions) && !success)
            throw new ApiException(422, "PROJECT_COMPILE_FAILED", "Native compilation failed before same-project connectivity could be captured.", new
            {
                violation_count = project.DM_ViolationCount()
            });
        // Keep the exact caller-owned IProject. Resolving by path in a second
        // action can select a newly loaded hidden project and silently return
        // zero nets even though this shown/loaded compile was nonvacuous.
        var connectivity = includeConnectivity ? ConnectivityActions.BuildCompiledSchematic(project, compiled: true) : null;
        profCensus.Dispose();
        var profDiagnostics = Prof.Span("project.compile.diagnostics");
        var harnessDefinitions = includeHarnessDefinitions ? BuildHarnessInspection(project, null) : null;
        var violations = new List<object>();
        var compilerMessages = new List<object>();
        var violationTotal = project.DM_ViolationCount();
        var messageTotal = messages?.MessagesCount() ?? 0;
        if (includeDiagnostics)
        {
            for (var index = page.Offset; index < violationTotal && violations.Count < Math.Min(page.Limit, diagnosticsCap); index++)
            {
                var violation = IProjectHelper.DM_Violations(project, index);
                if (violation is not null)
                    violations.Add(new
                    {
                        index,
                        error_kind = (int)violation.Internal_DM_ErrorKind(),
                        error_kind_name = ProjectOptionsActions.ErrorKindName((int)violation.Internal_DM_ErrorKind()),
                        error_level = (int)violation.Internal_DM_ErrorLevel(),
                        compilation_stage = (int)violation.Internal_DM_CompilationStage(),
                        descriptor = violation.DM_DescriptorString(),
                        detail = violation.DM_DetailString(),
                        suppressed = violation.DM_IsSuppressed(),
                        related_object_count = violation.DM_RelatedObjectCount()
                    });
            }
            if (messages is not null)
                for (var index = page.Offset; index < messageTotal && compilerMessages.Count < Math.Min(page.Limit, diagnosticsCap - violations.Count); index++)
                {
                    var message = DXP.IDXPMessagesManagerHelper.Messages(messages, index);
                    if (message is null)
                        continue;
                    compilerMessages.Add(new
                    {
                        index,
                        message_class = message.GetMsgClass(),
                        text = message.GetText(),
                        source = message.GetSource(),
                        document = message.GetDocument(),
                        image_index = message.GetImageIndex(),
                        callback_process = message.GetCallBackProcess(),
                        callback_parameters = message.GetCallBackParameters()
                    });
                }
        }
        var result = new
        {
            project = project.DM_ProjectFullPath(),
            load_mode = loadMode,
            native_census = nativeCensus,
            connectivity,
            harness_definitions = harnessDefinitions,
            candidate_compile_transient_cleanup = compileTransientCleanup,
            success,
            started_utc = started,
            completed_utc = DateTimeOffset.UtcNow,
            violation_count = violationTotal,
            message_count = messageTotal,
            diagnostics_page = includeDiagnostics ? new
            {
                offset = page.Offset,
                limit = page.Limit,
                violations_returned = violations.Count,
                violations_next_offset = page.Offset + violations.Count < violationTotal ? page.Offset + violations.Count : (int?)null,
                messages_returned = compilerMessages.Count,
                messages_next_offset = page.Offset + compilerMessages.Count < messageTotal ? page.Offset + compilerMessages.Count : (int?)null,
                max_diagnostics = maxDiagnostics == 0 ? (int?)null : maxDiagnostics,
                // Entries of this page left out by max_diagnostics (the *_next_offset fields resume after them).
                diagnostics_cut = Math.Max(0, Math.Min(page.Limit, Math.Max(0, violationTotal - page.Offset)) + (messages is null ? 0 : Math.Min(page.Limit, Math.Max(0, messageTotal - page.Offset))) - violations.Count - compilerMessages.Count)
            } : null,
            violations = includeDiagnostics ? violations : null,
            messages = includeDiagnostics ? compilerMessages : null
        };
        return InspectionArtifacts.Complete(parameters, result);
    }

    internal static object InspectMessages(JsonElement parameters)
    {
        JsonFields.Only(parameters, "workspace.messages params", "message_class", "document", "text_contains", "severity", "errors_only", "page_offset", "page_limit", "artifact_path");
        var page = InspectionArtifacts.Page(parameters, 500, 5000);
        var workspace = GetWorkspace();
        var manager = IWorkspaceHelper.DM_MessagesManager(workspace) ?? throw new ApiException(503, "MESSAGES_MANAGER_UNAVAILABLE", "Altium Messages manager is unavailable.");
        var messageClass = JsonFields.String(parameters, "message_class");
        var document = JsonFields.String(parameters, "document");
        if (document is not null)
            document = ServerConfig.Load().RequireAllowedPath(document);
        var contains = JsonFields.String(parameters, "text_contains");
        var severity = JsonFields.String(parameters, "severity")?.ToLowerInvariant();
        var errorsOnly = JsonFields.Bool(parameters, "errors_only", false);
        if (errorsOnly && severity is not null)
            throw new ApiException(400, "MESSAGE_FILTER_CONFLICT", "Use either errors_only or severity.");
        if (severity is not null && severity is not ("error" or "warning" or "info" or "unknown"))
            throw new ApiException(400, "MESSAGE_SEVERITY_INVALID", severity);
        var matches = new List<object>();
        var matched = 0;
        for (var index = 0; index < manager.MessagesCount(); index++)
        {
            var message = IDXPMessagesManagerHelper.Messages(manager, index);
            if (message is null)
                continue;
            var parsedSeverity = AltiumMessageCapture.Severity(message.GetMsgClass() ?? "", message.GetText() ?? "", message.GetImageIndex());
            if (messageClass is not null && !message.GetMsgClass().Equals(messageClass, StringComparison.OrdinalIgnoreCase))
                continue;
            if (document is not null && !Path.GetFullPath(message.GetDocument() ?? "").Equals(Path.GetFullPath(document), StringComparison.OrdinalIgnoreCase))
                continue;
            if (contains is not null && !(message.GetText() ?? "").Contains(contains, StringComparison.OrdinalIgnoreCase))
                continue;
            if (errorsOnly && parsedSeverity.Value != "error" || severity is not null && parsedSeverity.Value != severity)
                continue;
            if (matched++ < page.Offset)
                continue;
            if (matches.Count >= page.Limit)
                continue;
            matches.Add(new
            {
                index,
                severity = parsedSeverity.Value,
                severity_source = parsedSeverity.Source,
                message_class = message.GetMsgClass(),
                text = message.GetText(),
                source = message.GetSource(),
                document = message.GetDocument(),
                image_index = message.GetImageIndex(),
                callback_process = message.GetCallBackProcess(),
                callback_parameters = message.GetCallBackParameters(),
                parsed_callback_parameters = AltiumMessageCapture.ParseParameters(message.GetCallBackParameters() ?? "")
            });
        }
        var result = new
        {
            status = "succeeded",
            total_count = manager.MessagesCount(),
            matched_count = matched,
            max_error_level = (int)IDXPMessagesManagerHelper.GetMaxErrorLevel(manager),
            page = new
            {
                offset = page.Offset,
                limit = page.Limit,
                returned = matches.Count,
                next_offset = page.Offset + matches.Count < matched ? page.Offset + matches.Count : (int?)null
            },
            messages = matches,
            authority = "AD26 typed IDXPMessagesManager panel readback"
        };
        return InspectionArtifacts.Complete(parameters, result);
    }

    internal static object ClearMessages(JsonElement parameters)
    {
        JsonFields.Only(parameters, "workspace.messages.clear params");
        var workspace = GetWorkspace();
        var manager = IWorkspaceHelper.DM_MessagesManager(workspace) ?? throw new ApiException(503, "MESSAGES_MANAGER_UNAVAILABLE", "Altium Messages manager is unavailable.");
        var before = manager.MessagesCount();
        manager.ClearMessages();
        var after = manager.MessagesCount();
        if (after != 0)
            throw new ApiException(422, "MESSAGES_CLEAR_INCOMPLETE", "Native Messages manager retained entries after ClearMessages.", new
            {
                before,
                after
            });
        return new
        {
            status = "cleared",
            before_count = before,
            after_count = after,
            authority = "typed IDXPMessagesManager.ClearMessages with immediate native count readback"
        };
    }

    internal static object MessagesCanary(JsonElement parameters)
    {
        JsonFields.Only(parameters, "system.messages_canary params", "count");
        var count = JsonFields.Int(parameters, "count", 100);
        if (count < 17 || count > 256)
            throw new ApiException(400, "INVALID_MESSAGE_CANARY_COUNT", "count must be between 17 and 256.");
        var manager = IWorkspaceHelper.DM_MessagesManager(GetWorkspace()) ?? throw new ApiException(503, "MESSAGES_MANAGER_UNAVAILABLE", "Altium Messages manager is unavailable.");
        manager.ClearMessages();
        for (var index = 0; index < count; index++)
            manager.AddMessage("[Info]", $"Automation bounded-message canary {index + 1}/{count}", "etch", "", "", "", -1, false, "", "");
        return new
        {
            status = "emitted",
            count,
            native_count = manager.MessagesCount(),
            authority = "typed IDXPMessagesManager.ClearMessages/AddMessage; synthetic release canary rows"
        };
    }

    internal static object InspectVariants(JsonElement parameters)
    {
        JsonFields.Only(parameters, "variant.inspect params", "project_path");
        var project = ResolveProject(parameters);
        var variants = new List<object>();
        for (var index = 0; index < project.DM_ProjectVariantCount(); index++)
        {
            var variant = IProjectHelper.DM_ProjectVariants(project, index);
            if (variant is null)
                continue;
            variants.Add(new
            {
                name = variant.DM_Description(),
                internal_name = variant.DM_Name(),
                unique_id = variant.DM_UniqueId(),
                variation_count = variant.DM_VariationCount(),
                overwrites_pcb_footprint = variant.DM_OverwritePCBFootprint(),
                variations = Enumerable.Range(0, variant.DM_VariationCount())
                    .Select(i => IProjectVariantHelper.DM_Variations(variant, i))
                    .Where(v => v is not null)
                    .Select(v => new
                    {
                        designator = v!.DM_PhysicalDesignator(),
                        kind = IComponentVariationHelper.DM_VariationKind(v).ToString(),
                        alternate_part = v.DM_AlternatePart() ?? ""
                    })
                    .OrderBy(v => v.designator, StringComparer.Ordinal)
                    .ToArray()
            });
        }
        return new
        {
            project = project.DM_ProjectFullPath(),
            count = variants.Count,
            variants
        };
    }

    /// <summary>COMPILE-UNLEASED (COMPILEX2): the one shared full compile for actions that resolve a project which may
    /// be hidden (ResolveProject loads it hidden, sheets unloaded). Leases the project and its logical documents and runs
    /// the guarded project.compile route (load_mode loaded: SCH sources loaded, compile-transient edits verified), never a
    /// bare DM_Compile on a hidden project (vacuous graph, UNEXPECTED_DOCUMENT_OPENED).</summary>
    internal static bool CompileLeased(IProject project, IClient? client = null)
    {
        client ??= DXP.GlobalVars.Client ?? throw new ApiException(503, "CLIENT_UNAVAILABLE", "Altium client is not available.");
        var projectPath = project.DM_ProjectFullPath();
        AutomationModule.LeaseDocumentPaths(Enumerable.Range(0, project.DM_LogicalDocumentCount())
            .Select(index => IProjectHelper.DM_LogicalDocuments(project, index))
            .Where(document => document is not null && !document.DM_IsVirtualDocument())
            .Select(document => document!.DM_FullPath())
            .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
            .Append(projectPath)
            .ToArray());
        var compiled = JsonSerializer.SerializeToElement(Compile(client,
            JsonSerializer.SerializeToElement(new { project_path = projectPath, load_mode = "loaded" }, JsonOptions.Default),
            includeDiagnostics: false), JsonOptions.Default);
        return compiled.GetProperty("success").GetBoolean();
    }

    internal static object InspectHarnesses(JsonElement parameters)
    {
        JsonFields.Only(parameters, "harness.inspect params", "project_path");
        var project = ResolveProject(parameters);
        // Loading a PrjMbd can materialize its MbsDoc as a native server
        // document even though this action is read-only. Declare the project
        // and all resolved logical documents so lifecycle reconciliation can
        // close action-owned opens instead of reporting them as leaks.
        AutomationModule.LeaseDocumentPaths(Enumerable.Range(0, project.DM_LogicalDocumentCount())
            .Select(index => IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath())
            .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path!))
            .Select(path => path!)
            .Append(project.DM_ProjectFullPath())
            .ToArray());
        return BuildHarnessInspection(project, null);
    }

    /// <summary>"wiring-diagram" / "layout-drawing" for a Harness Design document (by extension or native kind), else null.</summary>
    internal static string? HarnessDesignKind(string? path, string? nativeKind)
    {
        var extension = Path.GetExtension(path ?? "");
        if (extension.Equals(".WirDoc", StringComparison.OrdinalIgnoreCase) || string.Equals(nativeKind, "HarnessWiringDiagram", StringComparison.OrdinalIgnoreCase))
            return "wiring-diagram";
        if (extension.Equals(".LdrDoc", StringComparison.OrdinalIgnoreCase) || string.Equals(nativeKind, "HarnessLayoutDrawing", StringComparison.OrdinalIgnoreCase))
            return "layout-drawing";
        return null;
    }

    /// <summary>Projects harness state from an existing project and optional caller-owned logical-document pass.</summary>
    internal static object BuildHarnessInspection(IProject project, IReadOnlyList<IDocument>? logicalDocuments)
    {
        var documents = new List<object>();
        var source = logicalDocuments ?? Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)).Where(value => value is not null).Cast<IDocument>().ToArray();
        // Harness Design documents (wiring diagrams, layout drawings) carry no schematic harness connectors or nets,
        // so the count filter below never lists them; they get their own census so a project holding one does not
        // read as harness-free.
        var harnessDocuments = new List<object>();
        foreach (var document in source)
        {
            var designKind = HarnessDesignKind(document.DM_FullPath(), document.DM_DocumentKind());
            if (designKind is not null)
                harnessDocuments.Add(new
                {
                    path = document.DM_FullPath(),
                    kind = designKind,
                    native_kind = document.DM_DocumentKind()
                });
            // Har.Core's DocumentAdapterBase (.WirDoc/.LdrDoc, F20) throws NotImplementedException for these counts:
            // read them as null (not implemented) instead of failing the inspection.
            var connectorCount = NotImplementedField(document.DM_HarnessConnectorCount);
            var netCount = NotImplementedField(document.DM_HarnessNetCount);
            if ((connectorCount ?? 0) == 0 && (netCount ?? 0) == 0)
                continue;
            documents.Add(new
            {
                path = document.DM_FullPath(),
                kind = document.DM_DocumentKind(),
                harness_connector_count = connectorCount,
                harness_net_count = netCount
            });
        }
        var definitions = new List<object>();
        string? definitionError = null;
        try
        {
            var native = (RT_Workspace.IBoardProject)(object)project;
            var list = native.DM_GetHarnessDefinitionList();
            if (list is not null)
            {
                list.DM_LoadHarnessDefinitions();
                for (var index = 0; index < list.DM_GetState_HarnessDefinitionCount(); index++)
                {
                    var definition = list.DM_GetState_HarnessDefinition_ByIndex(index);
                    if (definition is null)
                        continue;
                    var entries = Enumerable.Range(0, definition.DM_GetState_EntryCount()).Select(definition.DM_GetState_Entry).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToArray();
                    definitions.Add(new
                    {
                        harness_id = definition.DM_GetState_HarnessID(),
                        entries
                    });
                }
            }
        }
        catch (Exception error) { definitionError = error.GetType().Name + ": " + error.Message; }
        return new
        {
            project = project.DM_ProjectFullPath(),
            document_count = documents.Count,
            documents = documents.OrderBy(value => JsonSerializer.Serialize(value, JsonOptions.Default), StringComparer.Ordinal).ToArray(),
            harness_document_count = harnessDocuments.Count,
            harness_documents = harnessDocuments.OrderBy(value => JsonSerializer.Serialize(value, JsonOptions.Default), StringComparer.Ordinal).ToArray(),
            definition_count = definitions.Count,
            definitions = definitions.OrderBy(value => JsonSerializer.Serialize(value, JsonOptions.Default), StringComparer.Ordinal).ToArray(),
            definitions_available = definitionError is null,
            definition_error = definitionError,
            authority = "AD26 EDP logical-document harness counts plus RT_Workspace IBoardProject/IHarnessDefinitionList typed definitions"
        };
    }
}

/// <summary>B8: the project-file modified flag that loading an older .PrjPcb sets by itself (Altium's project-file
/// upgrade on load). <see cref="Clear"/> clears it WITHOUT saving only under
/// DocumentLifecycleCore.ProjectLoadTransientRefusal; it never saves and never touches a project that was already
/// loaded when the job's load call began.</summary>
/// <summary>DIRTYFIX6F (DIRTYFIXLIVE9B): members a completed held release re-opened, with the disk sha256 read right
/// before its project close. Their load-time modified flag (no edit: the member was clean before the release) is
/// cleared under LifecycleRecovery.HeldReleaseReopenTransient right after the reopen and once more by the next job's
/// lifecycle preflight (DocumentLifecycle.Begin), which then rebuilds its document snapshot from scratch. Never saves.</summary>
internal static class HeldReleaseReopened
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> Members = new(StringComparer.OrdinalIgnoreCase);

    internal static int Remember(IClient client, IReadOnlyDictionary<string, string?> shaBeforeClose)
    {
        foreach (var (path, sha) in shaBeforeClose)
            Members[Path.GetFullPath(path)] = sha;
        return Clear(client, shaBeforeClose);
    }

    /// <summary>Preflight: clear the remembered members once more, then forget them (one job only).</summary>
    internal static int Settle(IClient client)
    {
        if (Members.IsEmpty)
            return 0;
        var snapshot = Members.ToArray();
        foreach (var item in snapshot)
            Members.TryRemove(item.Key, out _);
        return Clear(client, snapshot.ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase));
    }

    private static int Clear(IClient client, IReadOnlyDictionary<string, string?> shaBeforeClose)
    {
        var cleared = 0;
        foreach (var (path, sha) in shaBeforeClose)
        {
            var documents = ServerModuleDocumentWalk.At(client, path).ToList();
            if (IClientHelper.GetDocumentByPath(client, path) is { } visible && !documents.Any(document => ReferenceEquals(document, visible)))
                documents.Insert(0, visible);
            var modified = documents.Where(document => document.GetModified()).ToList();
            if (!LifecycleRecovery.HeldReleaseReopenTransient(modified.Count > 0, true, sha, DocumentLifecycleCore.TryFileSha256(path)))
                continue;
            foreach (var document in modified)
                document.SetModified(false);
            cleared++;
        }
        return cleared;
    }
}

internal static class ProjectLoadTransient
{
    internal static bool Modified(IClient? client, IProject project, string path) =>
        Documents(client, project, path).Any(document => document.GetModified());

    /// <summary>Null when the project document is not modified after <paramref name="stage"/>; otherwise the step record
    /// (stage, cleared, refusal) for the job result.</summary>
    internal static object? Clear(IClient? client, IProject project, string path, bool loadedBeforeJob, string? hashBeforeLoad, string stage)
    {
        var documents = Documents(client, project, path);
        var modified = documents.Where(document => document.GetModified()).ToArray();
        if (modified.Length == 0)
            return null;
        var refusal = DocumentLifecycleCore.ProjectLoadTransientRefusal(loadedBeforeJob, true, hashBeforeLoad, DocumentLifecycleCore.TryFileSha256(path));
        if (refusal is null)
        {
            foreach (var document in modified)
                document.SetModified(false);
            if (documents.Any(document => document.GetModified()))
                refusal = "flag-not-cleared";
        }
        return new
        {
            stage,
            cleared = refusal is null,
            refusal,
            handles = modified.Length
        };
    }

    /// <summary>Record a project whose document this job is about to bring up (a fresh load, or a registered project
    /// whose .PrjPcb document is not open), with the disk hash and in-memory fingerprint taken now. Altium may set
    /// the project-file flag later, from its message queue; the job lifecycle then closes the document unsaved only
    /// under DocumentLifecycleCore.ProjectOpenedModifiedRefusal (same hash, same fingerprint).</summary>
    internal static void Record(IProject project, string path, string? hashBeforeLoad)
    {
        if (hashBeforeLoad is not null)
            OpenedModifiedDocuments.Record(path, hashBeforeLoad, Fingerprint(project));
    }

    /// <summary>Read-only fingerprint of what a user or an action can change in a loaded project without touching the
    /// file: logical documents, project parameters, variants, net-identifier scope and output path. Null when it
    /// cannot be read (the lifecycle then refuses to discard).</summary>
    internal static string? Fingerprint(IProject project)
    {
        try
        {
            // Document SET, not order: Altium may reorder the project's documents on compile. The in-memory
            // "ActiveBOM.VirtualBOM" document that Altium adds to an older project after loading it (live B8 evidence:
            // 33 -> 34 documents, the file lists 33) is that upgrade itself, not an edit, so VirtualBOM is left out.
            var documentPaths = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index))
                .Where(document => document is null || !string.Equals(document.DM_DocumentKind(), "VirtualBOM", StringComparison.OrdinalIgnoreCase))
                .Select(document => document?.DM_FullPath() ?? "").Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var documents = string.Join("\n", documentPaths);
            var parameters = new System.Text.StringBuilder();
            for (var index = 0; index < project.DM_ParameterCount(); index++)
                if (project.DM_Parameters(index) is { } parameter)
                    parameters.Append(parameter.DM_Name()).Append('=').Append(parameter.DM_RawText()).Append('\n');
            var variants = new System.Text.StringBuilder();
            for (var index = 0; index < project.DM_ProjectVariantCount(); index++)
                if (IProjectHelper.DM_ProjectVariants(project, index) is { } variant)
                    variants.Append(variant.DM_Description()).Append('|').Append(variant.DM_VariationCount()).Append('\n');
            var options = project is RT_Workspace.IProject native ? native.DM_HierarchyMode() + "|" + native.DM_GetOutputPath() : "";
            // One short hash per part, so a refusal names what changed (DocumentLifecycleCore.FingerprintChangedParts).
            return "docn=" + documentPaths.Length + ";" + string.Join(";", new[] { ("doc", documents), ("par", parameters.ToString()), ("var", variants.ToString()), ("opt", options) }
                .Select(part => part.Item1 + "=" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(part.Item2))).ToLowerInvariant()[..16]));
        }
        catch (Exception error) when (error is not ApiException) { return null; }
    }

    /// <summary>Host side: the fingerprint of the loaded project at <paramref name="path"/>, or null.</summary>
    internal static string? Fingerprint(string path)
    {
        if (DXP.GlobalVars.DXPWorkSpace is not { } dxp)
            return null;
        var workspace = (IWorkspace)(object)dxp;
        for (var index = 0; index < workspace.DM_ProjectCount(); index++)
            if (IWorkspaceHelper.DM_Projects(workspace, index) is { } project && string.Equals(project.DM_ProjectFullPath(), path, StringComparison.OrdinalIgnoreCase))
                return Fingerprint(project);
        return null;
    }

    /// <summary>The project's server document as the project reports it and as the client finds it by path (the handle
    /// workspace.close_project reads); both are checked because they are not guaranteed to be the same object.</summary>
    private static IServerDocument[] Documents(IClient? client, IProject project, string path) =>
        new[] { IProjectHelper.DM_ServerDocument(project), client is null ? null : IClientHelper.GetDocumentByPath(client, path) }
            .OfType<IServerDocument>().Distinct().ToArray();
}

/// <summary>DIRTYFIX2B: the server-module document walk shared by Etch.Plugin and Etch.Worker (this file is linked
/// by both; DocumentLifecycle.cs is Plugin-only). DocumentLifecycleSession forwards here, so the probe walk and the
/// rollback walk stay one code path.</summary>
internal static class ServerModuleDocumentWalk
{
    /// <summary>Every document Altium's server modules hold, with its module name (also a project-held document
    /// the client no longer shows).</summary>
    internal static IEnumerable<(IServerDocument Document, string Server)> All(IClient client)
    {
        for (var moduleIndex = 0; moduleIndex < client.GetCount(); moduleIndex++)
        {
            var module = client.GetServerModule(moduleIndex);
            if (module is null)
                continue;
            var server = module.GetModuleName() ?? "unknown";
            for (var documentIndex = 0; documentIndex < module.GetDocumentCount(); documentIndex++)
                if (module.GetDocuments(documentIndex) is { } document)
                    yield return (document, server);
        }
    }

    /// <summary>The server-module documents at one file path, keyed as the lifecycle probe keys them (full path,
    /// case-insensitive).</summary>
    internal static List<IServerDocument> At(IClient client, string path)
    {
        var full = Path.GetFullPath(path);
        return All(client).Select(row => row.Document)
            .Where(document => document.GetFileName() is { } name && IsFileBackedPath(name)
                && string.Equals(Path.GetFullPath(name), full, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    internal static bool IsFileBackedPath(string path) => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path);
}
