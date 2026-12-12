using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>
/// Local Altium snippets: a snippet is an ordinary SchDoc or PcbDoc in a local snippet folder. Create uses the SDK
/// IServerDocumentHelper.CreateSnippetFile on an explicit component selection; place copies the snippet document's
/// top-level objects into a target document with native Replicate + add + MoveByXY at a given point (the SDK PlaceSnippet
/// is cursor-interactive). Workspace snippets are never touched.
/// </summary>
internal static class SnippetActions
{
    const string CreateAuthority = "AD26 SDK IServerDocumentHelper.CanCreateSnippet/CreateSnippetFile (eSnippetCreationBySelection, not context-sensitive) on an explicit native selection; selection restored, source hash verified unchanged; snippet opened natively for readback";
    const string PlaceAuthority = "AD26 native object copy from the snippet document: SCH ISch_BasicContainerHelper.Replicate + RegisterSchObjectInContainer + MoveByXY, PCB IPCB_Primitive.Replicate + IPCB_Board.AddPCBObject + MoveByXY with pad/primitive nets rebound by name; safe-save, close/reopen readback, byte-exact rollback";

    const string PcbCreateWarning = "Altium's snippet writer refused PcbDoc sources in the AD26 live test (CanCreateSnippet false, apply fails closed with SNIPPET_CREATE_UNSUPPORTED); schematic snippets are the proven create path.";

    // ---------------------------------------------------------------- list

    internal static object List(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.snippet.inspect params", "snippet_dir");
        var folder = Folder(parameters);
        var files = Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories)
            .Where(value => Kind(value) is not null && !value.Contains(Path.DirectorySeparatorChar + EtchSidecars.Backups + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .Select(value => new { name = Path.GetFileNameWithoutExtension(value), kind = Kind(value), path = value, bytes = new FileInfo(value).Length, sha256 = Hash(value) })
            .ToArray();
        return new { schema = "org.etch.snippet-list", version = "1.0.0", folder, count = files.Length, snippets = files, authority = "local snippet folder listing (a local snippet is a SchDoc/PcbDoc file); no document opened" };
    }

    // ---------------------------------------------------------------- create

    internal static object CreatePlan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.snippet.create.plan params", "path", "designators", "snippet_dir", "name", "include_copper");
        var request = CreateRequest(parameters);
        var document = Open(client, request.Kind, request.Source);
        var guard = ReadOnlyDocumentGuard.Begin(document, request.Source, "design.snippet.create.plan", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        var selection = Resolve(request);
        var blockers = new List<string>();
        blockers.AddRange(selection.Missing.Select(value => "designator not found: " + value));
        if (File.Exists(request.Target))
            blockers.Add("snippet file exists: " + request.Target);
        var warnings = request.Kind == "pcb" ? new[] { PcbCreateWarning } : [];
        return guard.Seal(new
        {
            schema = "org.etch.snippet-create-plan",
            version = "1.0.0",
            path = request.Source,
            sha256 = Hash(request.Source),
            kind = request.Kind,
            target = request.Target,
            status = blockers.Count > 0 ? "blocked" : "planned",
            designators = selection.Designators,
            object_count = selection.Count,
            blockers,
            warnings
        });
    }

    internal static object CreateApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.snippet.create.apply params", "path", "designators", "snippet_dir", "name", "include_copper", "expected_sha256");
        var request = CreateRequest(parameters);
        var expected = Required(parameters, "expected_sha256");
        RequireHash(request.Source, expected);
        if (File.Exists(request.Target))
            throw new ApiException(409, "SNIPPET_EXISTS", request.Target);
        var document = Open(client, request.Kind, request.Source);
        if (document.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", request.Source);
        var selection = Resolve(request);
        if (selection.Missing.Length > 0)
            throw new ApiException(409, "SNIPPET_CREATE_PLAN_BLOCKED", "Designators not found; nothing was created.", new { missing = selection.Missing });
        var phase = "view";
        var focus = "current";
        try
        {
            var view = (document.GetCount() > 0 ? IServerDocumentHelper.GetView(document, 0) : null) ?? throw new ApiException(422, "SNIPPET_VIEW_UNAVAILABLE", request.Source);
            // The snippet writer works on the current view (the PCB editor answers CanCreateSnippet=false otherwise).
            phase = "focus";
            focus = FocusView(client, document, view, request.Source);
            phase = "select";
            selection.Select(true);
            System.Windows.Forms.Application.DoEvents();
            var mode = AltiumEnum.Value<TSnippetCreationMode>("eSnippetCreationBySelection");
            phase = "can-create";
            var canPlain = IServerDocumentHelper.CanCreateSnippet(document, view, mode, false);
            var canContext = !canPlain && IServerDocumentHelper.CanCreateSnippet(document, view, mode, true);
            phase = "create";
            Directory.CreateDirectory(Path.GetDirectoryName(request.Target)!);
            // The pre-check is advisory: the writer's own result and the file on disk decide.
            var written = IServerDocumentHelper.CreateSnippetFile(document, view, request.Target, mode, canContext);
            if (!written || !File.Exists(request.Target))
                throw new ApiException(422, canPlain || canContext ? "SNIPPET_CREATE_FAILED" : "SNIPPET_CREATE_UNSUPPORTED", "Altium's snippet writer did not create the file.",
                    new { request.Source, can_create = canPlain, can_create_context = canContext, written, selected = selection.Count, selected_native = selection.NativeCount() });
        }
        catch (Exception error)
        {
            try { if (File.Exists(request.Target)) File.Delete(request.Target); } catch (IOException) { }
            throw error as ApiException ?? new ApiException(422, "SNIPPET_CREATE_FAILED", error.Message, new { phase });
        }
        finally
        {
            selection.Select(false);
            document.SetModified(false);
        }
        var sourceAfter = Hash(request.Source);
        if (!FileSha256.Matches(expected, sourceAfter))
            throw new ApiException(500, "SNIPPET_SOURCE_MUTATED", request.Source, new { expected, actual = sourceAfter });
        var readback = Readback(client, request.Kind, request.Target, true);
        return new
        {
            status = "created",
            path = request.Source,
            input_sha256 = expected,
            source_sha256_after = sourceAfter,
            snippet = request.Target,
            snippet_sha256 = Hash(request.Target),
            kind = request.Kind,
            designators = selection.Designators,
            selected_object_count = selection.Count,
            readback,
            focus,
            authority = CreateAuthority
        };
    }

    // ---------------------------------------------------------------- place

    internal static object PlacePlan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.snippet.place.plan params", "path", "snippet", "at_mm", "designators");
        var request = PlaceRequest(parameters);
        var target = Open(client, request.Kind, request.Path);
        var guard = ReadOnlyDocumentGuard.Begin(target, request.Path, "design.snippet.place.plan", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        var plan = ComputePlace(client, request);
        return guard.Seal(new
        {
            schema = "org.etch.snippet-place-plan",
            version = "1.0.0",
            path = request.Path,
            sha256 = Hash(request.Path),
            snippet = request.Snippet,
            snippet_sha256 = Hash(request.Snippet),
            kind = request.Kind,
            at_mm = request.AtMm,
            status = plan.Blockers.Count > 0 ? "blocked" : plan.AlreadyPlaced ? "noop" : "planned",
            object_count = plan.Objects,
            components = plan.Components,
            nets = request.Kind == "pcb" ? new { matched = plan.NetsMatched, unmatched = plan.NetsUnmatched } : null,
            designator_mode = request.Designators,
            blockers = plan.Blockers
        });
    }

    internal static object PlaceApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.snippet.place.apply params", "path", "snippet", "at_mm", "designators", "show_designators", "expected_sha256", "fault_after");
        var request = PlaceRequest(parameters);
        var showDesignators = PcbDesignatorVisibility.ShowParameter(parameters);   // H187
        // Test-only: fail after this many copied objects so the rollback path can be proven live on a canary copy.
        var faultAfter = JsonFields.Int(parameters, "fault_after", 0);
        var expected = Required(parameters, "expected_sha256");
        RequireHash(request.Path, expected);
        var snippetSha = Hash(request.Snippet);
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, request.Path);   // CLOSEAUDIT2: a rollback reopens/re-shows an operator-open document
        var snippetWasOpen = IClientHelper.GetDocumentByPath(client, request.Snippet) is not null;
        // DIRTYFIX1 (CLOSELIVE5 132e1709): check the operator's loaded document before the job opens it; opening a closed
        // SchDoc sets Altium's load-time modified flag, so the former check after Open refused a clean document.
        if (IClientHelper.GetDocumentByPath(client, request.Path) is { } preexisting && preexisting.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", request.Path);
        var target = Open(client, request.Kind, request.Path);
        // A refusal before any change closes a document the job opened, without its load-time flag (nothing to save).
        void ReleaseJobOpened() { if (!priorDoc.WasOpen) CloseUnmodified(client, request.Path); }
        var plan = ComputePlace(client, request);
        if (plan.Blockers.Count > 0)
        {
            ReleaseJobOpened();
            throw new ApiException(409, "SNIPPET_PLACE_PLAN_BLOCKED", "The plan has blockers; nothing was changed.", new { blockers = plan.Blockers });
        }
        if (plan.AlreadyPlaced)
        {
            ReleaseJobOpened();
            return new { status = "noop", path = request.Path, output_sha256 = expected, change_count = 0 };
        }
        var backup = Backup(request.Path);
        var phase = "copy";
        int copied;
        var added = new List<object>();
        var countBefore = request.Kind == "sch" ? SchTopLevel(SchDocument(request.Path)).Count() : -1;
        try
        {
            _ = Open(client, request.Kind, request.Snippet);
            copied = request.Kind == "sch" ? CopySch(request, added, faultAfter) : CopyPcb(request, added, faultAfter);
            if (request.Kind != "sch")   // H187: placed components get hidden designators unless show_designators
                _ = PcbDesignatorVisibility.Apply(added.OfType<PCB.IPCB_Primitive>().Where(value => AltiumCast.IsPcb(value, "eComponentObject")).Cast<PCB.IPCB_Component>(),
                    DesignatorVisibilityCore.PlacedVisible(showDesignators));
            phase = "save";
            target = Open(client, request.Kind, request.Path);
            target.SetModified(true);
            PcbPreSave.Clear(target);
            { target.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            phase = "close";
            Close(client, request.Path);
            phase = "reopen";
            _ = Open(client, request.Path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase) ? "sch" : "pcb", request.Path);
            phase = "readback";
            var after = ComputePlace(client, request);
            if (!after.AlreadyPlaced)
                throw new ApiException(422, "SNIPPET_PLACE_READBACK_MISMATCH", "The placed snippet was not found at the requested point after save/reopen.", new { after.Missing });
        }
        catch (Exception error)
        {
            int unplaced;
            bool reloaded, verified;
            try
            {
                // The server keeps a project document loaded after its client close, so restoring the bytes alone leaves the
                // copies in memory and the next apply saves them (three "U?" owners for one U1, live on par6). Remove them first.
                unplaced = Unplace(request, added, countBefore);
                IClientHelper.GetDocumentByPath(client, request.Path)?.SetModified(false);
                Close(client, request.Path);
                File.Copy(backup, request.Path, true);
                if (!FileSha256.Matches(expected, Hash(request.Path)))
                    throw new IOException("restored hash mismatch");
                reloaded = priorDoc.ReloadRestored(client);   // DIRTYFIX1: SCH memory = restored file (CLOSELIVE5 0157059e)
                priorDoc.Settle(client);
                verified = priorDoc.RollbackVerified(client, reloaded);
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "Snippet place failed and rollback could not be verified.", new { phase, apply_error = error.Message, rollback_error = rollback.Message, backup, copies_added = added.Count }); }
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(verified, backup);   // LINKSBAK2 (CLOSEAUDIT6D pattern)
            throw new ApiException(422, "SNIPPET_PLACE_ROLLED_BACK", "Snippet place failed; the original document was restored.", new { backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup), phase, error = error.Message, code = (error as ApiException)?.Code, details = (error as ApiException)?.Details, backup, copies_removed = unplaced, rollback_verified = verified, reloaded, rollback_diag = priorDoc.RollbackDiag(client) });
        }
        finally
        {
            // The copy reopens the snippet; close it again unless the caller had it open before.
            if (!snippetWasOpen)
                CloseUnmodified(client, request.Snippet);
        }
        return new
        {
            status = "applied",
            path = request.Path,
            backup,
            input_sha256 = expected,
            output_sha256 = Hash(request.Path),
            snippet = request.Snippet,
            snippet_sha256 = snippetSha,
            snippet_unchanged = Hash(request.Snippet).Equals(snippetSha, StringComparison.OrdinalIgnoreCase),
            at_mm = request.AtMm,
            copied_object_count = copied,
            components = plan.Components,
            nets = request.Kind == "pcb" ? new { matched = plan.NetsMatched, unmatched = plan.NetsUnmatched } : null,
            designator_mode = request.Designators,
            replan = "noop",
            authority = PlaceAuthority
        };
    }

    // ---------------------------------------------------------------- create internals

    sealed record CreateReq(string Source, string Kind, string Target, string[] Designators, bool IncludeCopper);
    sealed record Selection(string[] Designators, string[] Missing, int Count, Action<bool> Select, Func<int> NativeCount);

    static CreateReq CreateRequest(JsonElement parameters)
    {
        var source = ServerConfig.Load().RequireAllowedPath(Required(parameters, "path"));
        var kind = Kind(source) ?? throw new ApiException(400, "SNIPPET_SOURCE_KIND", "path must be a .SchDoc or .PcbDoc");
        if (!File.Exists(source))
            throw new ApiException(404, "DOCUMENT_NOT_FOUND", source);
        var name = Required(parameters, "name");
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains(".."))
            throw new ApiException(400, "SNIPPET_NAME_INVALID", name);
        var folder = Folder(parameters);
        var designators = parameters.TryGetProperty("designators", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(value => value.GetString() ?? "").Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : [];
        if (designators.Length == 0)
            throw new ApiException(400, "SNIPPET_DESIGNATORS_REQUIRED", "Give designators: [\"R1\", ...] (the components that become the snippet).");
        var includeCopper = parameters.TryGetProperty("include_copper", out var copper) && copper.ValueKind == JsonValueKind.True;
        if (includeCopper && kind != "pcb")
            throw new ApiException(400, "SNIPPET_INCLUDE_COPPER_PCB_ONLY", "include_copper applies to PcbDoc sources only.");
        return new(source, kind, Path.Combine(folder, name + Path.GetExtension(source)), designators, includeCopper);
    }

    static Selection Resolve(CreateReq request)
    {
        if (request.Kind == "sch")
        {
            var schematic = SchDocument(request.Source);
            var components = SchParts(SchTopLevel(schematic)).ToArray();
            var chosen = components.Where(value => request.Designators.Contains(SchDesignator(value), StringComparer.OrdinalIgnoreCase)).ToArray();
            var missing = request.Designators.Where(value => !chosen.Any(item => SchDesignator(item).Equals(value, StringComparison.OrdinalIgnoreCase))).ToArray();
            return new([.. chosen.Select(SchDesignator).OrderBy(value => value, StringComparer.OrdinalIgnoreCase)], missing, chosen.Length, selected =>
            {
                foreach (var value in SchTopLevel(schematic).Cast<SCH.ISch_GraphicalObject>())
                    try { value.SetState_Selection(false); } catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidCastException) { }
                if (selected)
                    foreach (var value in chosen)
                        value.SetState_Selection(true);
                schematic.GraphicallyInvalidate();
            }, () => SchTopLevel(schematic).Count(value => ((SCH.ISch_GraphicalObject)value).GetState_Selection()));
        }
        var board = PcbBoard(request.Source);
        var primitives = PcbTopologyActions.Objects(board);
        var pcbComponents = PcbParts(primitives).ToArray();
        var picked = pcbComponents.Where(value => request.Designators.Contains(PcbDesignator(value), StringComparer.OrdinalIgnoreCase)).ToArray();
        var lost = request.Designators.Where(value => !picked.Any(item => PcbDesignator(item).Equals(value, StringComparison.OrdinalIgnoreCase))).ToArray();
        var copperItems = Array.Empty<PCB.IPCB_Primitive>();
        if (request.IncludeCopper && picked.Length > 0)
        {
            // Free copper (tracks, arcs, vias) lying entirely inside the bounding box of the chosen components.
            var boxes = picked.Select(value => PCB.IPCB_PrimitiveHelper.BoundingRectangle(value)).ToArray();
            int left = boxes.Min(value => value.Left), bottom = boxes.Min(value => value.Bottom), right = boxes.Max(value => value.Right), top = boxes.Max(value => value.Top);
            copperItems = primitives.Where(value => IsFreeCopper(value)).Where(value =>
            {
                var box = PCB.IPCB_PrimitiveHelper.BoundingRectangle(value);
                return box.Left >= left && box.Right <= right && box.Bottom >= bottom && box.Top <= top;
            }).ToArray();
        }
        var all = picked.Cast<PCB.IPCB_Primitive>().Concat(copperItems).ToArray();
        return new([.. picked.Select(PcbDesignator).OrderBy(value => value, StringComparer.OrdinalIgnoreCase)], lost, all.Length, selected =>
        {
            foreach (var value in primitives)
                if (value.GetState_Selected())
                    value.SetState_Selected(false);
            if (selected)
                foreach (var value in all)
                    value.SetState_Selected(true);
            board.ViewManager_FullUpdate();
        }, () => board.GetState_SelectecObjectCount());
    }

    static object Readback(IClient client, string kind, string path, bool close)
    {
        var wasOpen = IClientHelper.GetDocumentByPath(client, path) is not null;
        _ = Open(client, kind, path);
        try
        {
            if (kind == "sch")
            {
                var objects = SchTopLevel(SchDocument(path)).ToArray();
                return new { object_count = objects.Length, components = SchParts(objects).Select(SchDesignator).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray() };
            }
            var placed = PcbPlaceable(PcbBoard(path));
            return new { object_count = placed.Length, components = PcbParts(placed).Select(PcbDesignator).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray() };
        }
        finally
        {
            if (close && !wasOpen)
            {
                IClientHelper.GetDocumentByPath(client, path)?.SetModified(false);
                Close(client, path);
            }
        }
    }

    // ---------------------------------------------------------------- place internals

    sealed record PlaceReq(string Path, string Snippet, string Kind, double[] AtMm, int Dx, int Dy, string Designators);
    sealed class PlacePlanData
    {
        internal readonly List<string> Blockers = [];
        internal readonly List<object> Components = [];
        internal readonly List<string> Missing = [];
        internal string[] NetsMatched = [];
        internal string[] NetsUnmatched = [];
        internal int Objects;
        internal bool AlreadyPlaced;
    }

    static PlaceReq PlaceRequest(JsonElement parameters)
    {
        var path = ServerConfig.Load().RequireAllowedPath(Required(parameters, "path"));
        var snippet = ServerConfig.Load().RequireAllowedPath(Required(parameters, "snippet"));
        var kind = Kind(path) ?? throw new ApiException(400, "SNIPPET_TARGET_KIND", "path must be a .SchDoc or .PcbDoc");
        if (Kind(snippet) != kind)
            throw new ApiException(400, "SNIPPET_KIND_MISMATCH", "A schematic snippet goes onto a SchDoc, a PCB snippet onto a PcbDoc.", new { path, snippet });
        if (!File.Exists(path) || !File.Exists(snippet))
            throw new ApiException(404, "DOCUMENT_NOT_FOUND", File.Exists(path) ? snippet : path);
        if (!parameters.TryGetProperty("at_mm", out var at) || at.ValueKind != JsonValueKind.Array || at.GetArrayLength() != 2)
            throw new ApiException(400, "SNIPPET_AT_REQUIRED", "Give at_mm [x, y]: where the snippet anchor (lower-left of its component locations) goes, in document millimetres.");
        var point = at.EnumerateArray().Select(value => value.GetDouble()).ToArray();
        var designators = parameters.TryGetProperty("designators", out var mode) && mode.ValueKind == JsonValueKind.String ? mode.GetString()! : "keep";
        if (designators is not ("keep" or "reset"))
            throw new ApiException(400, "SNIPPET_DESIGNATOR_MODE", "designators: keep | reset");
        if (designators == "reset" && kind == "pcb")
            throw new ApiException(400, "SNIPPET_DESIGNATOR_MODE", "designators=reset is schematic-only (PCB designators follow the schematic through the ECO).");
        return new(path, snippet, kind, point, 0, 0, designators);
    }

    static int Coord(double mm) => NativeUnits.NanometersToCoord(checked((long)Math.Round(mm * 1_000_000.0)));

    // Plans and readbacks must not leave the snippet open (the lifecycle guard fails UNEXPECTED_DOCUMENT_OPENED), also
    // when the computation throws: the snippet is closed in finally unless the caller had it open before.
    static PlacePlanData ComputePlace(IClient client, PlaceReq request)
    {
        var snippetWasOpen = IClientHelper.GetDocumentByPath(client, request.Snippet) is not null;
        _ = Open(client, request.Kind, request.Snippet);
        try { return ComputePlaceOpen(client, request); }
        finally
        {
            if (!snippetWasOpen)
                CloseUnmodified(client, request.Snippet);
        }
    }

    static PlacePlanData ComputePlaceOpen(IClient client, PlaceReq request)
    {
        var plan = new PlacePlanData();
        var dx = 0; var dy = 0;
        if (request.Kind == "sch")
        {
            var snippetObjects = SchTopLevel(SchDocument(request.Snippet)).ToArray();
            var parts = SchParts(snippetObjects).ToArray();
            plan.Objects = snippetObjects.Length;
            if (parts.Length == 0) { plan.Blockers.Add("snippet has no components (anchor undefined)"); return plan; }
            var anchorX = parts.Min(value => Loc(value).X); var anchorY = parts.Min(value => Loc(value).Y);
            dx = Coord(request.AtMm[0]) - anchorX; dy = Coord(request.AtMm[1]) - anchorY;
            var existing = SchParts(SchTopLevel(SchDocument(request.Path))).ToArray();
            var found = 0;
            foreach (var part in parts)
            {
                var location = Loc(part);
                var designator = SchDesignator(part);
                var match = existing.FirstOrDefault(value => Loc(value).X == location.X + dx && Loc(value).Y == location.Y + dy
                    && value.GetState_LibReference() == part.GetState_LibReference());
                if (match is not null) found++; else plan.Missing.Add(designator);
                if (request.Designators == "keep" && match is null && existing.Any(value => SchDesignator(value).Equals(designator, StringComparison.OrdinalIgnoreCase) && !designator.EndsWith('?')))
                    plan.Blockers.Add($"designator {designator} already used in the target (use designators=reset)");
                plan.Components.Add(new { designator, lib_reference = part.GetState_LibReference(), at_mm = new[] { Mm(location.X + dx), Mm(location.Y + dy) } });
            }
            plan.AlreadyPlaced = found == parts.Length;
        }
        else
        {
            var snippetBoard = PcbBoard(request.Snippet);
            var objects = PcbPlaceable(snippetBoard);
            var parts = PcbParts(objects).ToArray();
            plan.Objects = objects.Length;
            if (parts.Length == 0) { plan.Blockers.Add("snippet has no components (anchor undefined)"); return plan; }
            var anchorX = parts.Min(value => value.GetState_XLocation()); var anchorY = parts.Min(value => value.GetState_YLocation());
            var targetBoard = PcbBoard(request.Path);
            dx = Coord(request.AtMm[0]) + targetBoard.GetState_XOrigin() - anchorX; dy = Coord(request.AtMm[1]) + targetBoard.GetState_YOrigin() - anchorY;
            var existing = PcbParts(PcbTopologyActions.Objects(targetBoard)).ToArray();
            var found = 0;
            foreach (var part in parts)
            {
                var designator = PcbDesignator(part);
                var match = existing.FirstOrDefault(value => PcbDesignator(value).Equals(designator, StringComparison.OrdinalIgnoreCase));
                if (match is not null && match.GetState_XLocation() == part.GetState_XLocation() + dx && match.GetState_YLocation() == part.GetState_YLocation() + dy) found++;
                else
                {
                    plan.Missing.Add(designator);
                    if (match is not null)
                        plan.Blockers.Add($"designator {designator} already used in the target board");
                }
                plan.Components.Add(new { designator, footprint = part.GetState_Pattern(), at_mm = new[] { Mm(part.GetState_XLocation() + dx - targetBoard.GetState_XOrigin()), Mm(part.GetState_YLocation() + dy - targetBoard.GetState_YOrigin()) } });
            }
            var snippetNets = objects.SelectMany(NetNames).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray();
            var targetNets = PcbTopologyActions.Nets(targetBoard);
            plan.NetsMatched = [.. snippetNets.Where(targetNets.ContainsKey)];
            plan.NetsUnmatched = [.. snippetNets.Where(value => !targetNets.ContainsKey(value))];
            plan.AlreadyPlaced = found == parts.Length;
        }
        lastDelta = (dx, dy);
        return plan;
    }

    [ThreadStatic] static (int X, int Y) lastDelta;

    /// <summary>Removes the copies a failed place registered in the target's in-memory document; throws when one stays.</summary>
    static int Unplace(PlaceReq request, List<object> added, int countBefore)
    {
        var removed = 0;
        if (request.Kind == "sch")
        {
            var target = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(SCH.GlobalVars.SchServer, request.Path);
            foreach (var copy in Enumerable.Reverse(added).Cast<SCH.ISch_BasicContainer>())
            {
                target?.RemoveSchObject(copy);
                removed++;
            }
            if (target is not null && countBefore >= 0 && SchTopLevel(target).Count() != countBefore)
                throw new IOException("snippet copies still in the in-memory document");
            target?.GraphicallyInvalidate();
            return removed;
        }
        var board = PCB.GlobalVars.PCBServer is { } server ? PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, request.Path) : null;
        foreach (var copy in Enumerable.Reverse(added).Cast<PCB.IPCB_Primitive>())
        {
            board?.RemovePCBObject(copy);
            removed++;
        }
        return removed;
    }

    /// <summary>Makes the source view current for the snippet writer. Skipped when it already is; otherwise one guarded
    /// retry. The document is shown through the foreground lease (the plugin's route after OpenDocument): SetCurrentView on a
    /// freshly opened, never shown document raised an access violation in the host after an instance restart (3 of 3 live).</summary>
    static string FocusView(IClient client, IServerDocument document, IServerDocumentView view, string path)
    {
        if (CurrentViewPath(client) is { } current && current.Equals(path, StringComparison.OrdinalIgnoreCase))
            return "current";
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                ForegroundLease.ShowDocument(client, document);
                document.Focus();
                System.Windows.Forms.Application.DoEvents();
                return attempt == 0 ? "set" : "retried";
            }
            catch (Exception error) when (attempt == 0 && error is not ApiException)
            {
                AutomationModule.WriteDiagnostic("snippet-focus-retry", error.Message);
                System.Windows.Forms.Application.DoEvents();
                System.Threading.Thread.Sleep(500);
            }
        }
    }

    static string? CurrentViewPath(IClient client)
    {
        try
        {
            var view = IClientHelper.GetCurrentView(client);
            return view is null ? null : IServerDocumentViewHelper.GetOwnerDocument(view)?.GetFileName();
        }
        catch (Exception error) when (error is not ApiException) { return null; }
    }

    static int CopySch(PlaceReq request, List<object> added, int faultAfter)
    {
        var (dx, dy) = lastDelta;
        var target = SchDocument(request.Path);
        var copied = 0;
        foreach (var source in SchTopLevel(SchDocument(request.Snippet)).ToArray())
        {
            // The sheet's own template/title objects stay with the target sheet. Model links (implementations, maps) are
            // listed at top level by the iterator but belong to their component and travel with its replicate; they are
            // not graphical (MoveByXY fails "Interface not supported", live on par6).
            if (AltiumCast.IsSch(source, "eTemplate", "eImplementation", "eImplementationMap", "eImplementationsList", "eMapDefiner"))
                continue;
            var kind = AltiumCast.SchKind(source);
            var component = AltiumCast.IsSch(source, "eSchComponent");
            var step = "replicate";
            try
            {
                var copy = SCH.ISch_BasicContainerHelper.Replicate(source) ?? throw new ApiException(422, "SNIPPET_REPLICATE_FAILED", source.GetState_UniqueId());
                step = "register";
                target.RegisterSchObjectInContainer(copy);
                added.Add(copy);
                if (component)
                {
                    // Register can keep the replicated owner but drop its symbol children (pins); rehydrate them before the move,
                    // as the schematic component copy does.
                    step = "rehydrate-children";
                    SchematicActions.ReplicateMissingSymbolChildren((SCH.ISch_Component)source, (SCH.ISch_Component)copy);
                }
                step = "move";
                ((SCH.ISch_GraphicalObject)copy).MoveByXY(dx, dy);
                if (request.Designators == "reset" && component)
                {
                    step = "designator";
                    var text = SCH.ISch_ComponentHelper.GetState_SchDesignator((SCH.ISch_Component)copy);
                    var current = text?.GetState_Text() ?? "";
                    var prefix = new string(current.TakeWhile(char.IsLetter).ToArray());
                    text?.SetState_Text((prefix.Length > 0 ? prefix : current.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9')) + "?");
                }
            }
            catch (Exception error) when (error is not ApiException)
            {
                throw new ApiException(422, "SNIPPET_COPY_OBJECT_FAILED", kind ?? "unknown", new { kind, step, index = copied, error = error.Message, hresult = error.HResult });
            }
            copied++;
            FaultAfter(copied, faultAfter);
        }
        target.GraphicallyInvalidate();
        return copied;
    }

    static int CopyPcb(PlaceReq request, List<object> added, int faultAfter)
    {
        var (dx, dy) = lastDelta;
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var target = PcbBoard(request.Path);
        var nets = PcbTopologyActions.Nets(target);
        var copied = 0;
        server.PreProcess();
        try
        {
            foreach (var source in PcbPlaceable(PcbBoard(request.Snippet)))
            {
                var copy = PCB.IPCB_PrimitiveHelper.Replicate(source) ?? throw new ApiException(422, "SNIPPET_REPLICATE_FAILED", source.Internal_GetState_ObjectID().ToString());
                copy.MoveByXY(dx, dy);
                target.AddPCBObject(copy);
                added.Add(copy);
                foreach (var item in WithChildren(copy))
                {
                    var name = NetName(item);
                    if (name is null)
                        continue;
                    item.SetState_Net(nets.TryGetValue(name, out var net) ? net : null);
                }
                copied++;
                FaultAfter(copied, faultAfter);
            }
        }
        finally { server.PostProcess(); }
        target.ViewManager_FullUpdate();
        return copied;
    }

    // ---------------------------------------------------------------- shared

    static void FaultAfter(int copied, int faultAfter)
    {
        if (faultAfter > 0 && copied == faultAfter)
            throw new ApiException(422, "SNIPPET_PLACE_FAULT_INJECTED", "Test-only failure after a partial copy.", new { copied });
    }

    static PCB.IPCB_Primitive[] PcbPlaceable(PCB.IPCB_Board board)
    {
        var ids = new HashSet<int>
        {
            (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject"), (int)AltiumEnum.Value<PCB.TObjectId>("eTrackObject"), (int)AltiumEnum.Value<PCB.TObjectId>("eArcObject"),
            (int)AltiumEnum.Value<PCB.TObjectId>("eViaObject"), (int)AltiumEnum.Value<PCB.TObjectId>("eFillObject"), (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject"),
            (int)AltiumEnum.Value<PCB.TObjectId>("eTextObject"), (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject")
        };
        return PcbTopologyActions.Objects(board).Where(value => ids.Contains(value.Internal_GetState_ObjectID()) && PCB.IPCB_PrimitiveHelper.GetState_Component(value) is null && !value.GetState_InPolygon()).ToArray();
    }

    static bool IsFreeCopper(PCB.IPCB_Primitive value)
    {
        var id = value.Internal_GetState_ObjectID();
        return (id == (int)AltiumEnum.Value<PCB.TObjectId>("eTrackObject") || id == (int)AltiumEnum.Value<PCB.TObjectId>("eArcObject") || id == (int)AltiumEnum.Value<PCB.TObjectId>("eViaObject"))
            && PCB.IPCB_PrimitiveHelper.GetState_Component(value) is null && !value.GetState_InPolygon() && value.Internal_GetState_Net() is not null;
    }

    static IEnumerable<PCB.IPCB_Primitive> WithChildren(PCB.IPCB_Primitive value)
    {
        yield return value;
        if (!AltiumCast.IsPcb(value, "eComponentObject"))
            yield break;
        var component = (PCB.IPCB_Component)value;
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(component);
        var children = new List<PCB.IPCB_Primitive>();
        try
        {
            for (var child = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); child is not null; child = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                children.Add(child);
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(component, ref owned); }
        foreach (var child in children)
            yield return child;
    }

    static IEnumerable<string> NetNames(PCB.IPCB_Primitive value) =>
        WithChildren(value).Select(NetName).Where(name => !string.IsNullOrEmpty(name)).Select(name => name!);

    /// <summary>The primitive's net name, or null when it has no net (same read as the DFM chamfer path).</summary>
    static string? NetName(PCB.IPCB_Primitive item)
    {
        if (((PCB.IPCB_Primitive)item).Internal_GetState_Net() is { } net)
            return ((PCB.IPCB_Net)net).GetState_Name();
        return null;
    }

    static string? Kind(string path) =>
        path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase) ? "sch" : path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase) ? "pcb" : null;

    static string Folder(JsonElement parameters)
    {
        var folder = ServerConfig.Load().RequireAllowedPath(Required(parameters, "snippet_dir"));
        if (!Directory.Exists(folder))
            throw new ApiException(404, "SNIPPET_FOLDER_NOT_FOUND", folder);
        return folder;
    }

    static IServerDocument Open(IClient client, string kind, string path) =>
        IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, kind == "sch" ? "SCH" : "PCB", path) ?? throw new ApiException(422, "DOCUMENT_OPEN_FAILED", path);

    static void CloseUnmodified(IClient client, string path)
    {
        IClientHelper.GetDocumentByPath(client, path)?.SetModified(false);
        Close(client, path);
    }

    static void Close(IClient client, string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            if (document is null)
                return;
            ForegroundLease.CloseDocument(client, document);
            System.Threading.Thread.Sleep(50);
        }
        throw new ApiException(422, "DOCUMENT_CLOSE_FAILED", path);
    }

    static SCH.ISch_Document SchDocument(string path)
    {
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "");
        return SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
    }

    static PCB.IPCB_Board PcbBoard(string path)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        return PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
    }

    static IEnumerable<SCH.ISch_BasicContainer> SchTopLevel(SCH.ISch_Document document)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(document) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", "");
        var values = new List<SCH.ISch_BasicContainer>();
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                values.Add(value);
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(document, ref owned); }
        return values;
    }

    static IEnumerable<SCH.ISch_Component> SchParts(IEnumerable<SCH.ISch_BasicContainer> values) =>
        values.Where(value => AltiumCast.IsSch(value, "eSchComponent")).Cast<SCH.ISch_Component>();

    static IEnumerable<PCB.IPCB_Component> PcbParts(IEnumerable<PCB.IPCB_Primitive> values) =>
        values.Where(value => AltiumCast.IsPcb(value, "eComponentObject")).Cast<PCB.IPCB_Component>();

    static (int X, int Y) Loc(SCH.ISch_Component value)
    {
        var point = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)value);
        return (point.X, point.Y);
    }

    static string SchDesignator(SCH.ISch_Component value) => SCH.ISch_ComponentHelper.GetState_SchDesignator(value)?.GetState_Text() ?? "";
    static string PcbDesignator(PCB.IPCB_Component value) => PCB.IPCB_ComponentHelper.GetState_Name(value)?.GetState_Text() ?? "";
    static double Mm(int coord) => Math.Round(NativeUnits.CoordToMillimeters(coord), 4);

    static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);

    static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = Path.Combine(root, $"{Path.GetFileName(path)}.{DateTime.UtcNow:yyyyMMddHHmmssfff}.bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        return backup;
    }

    static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    static void RequireHash(string path, string expected)
    {
        var actual = Hash(path);
        if (FileSha256.Bare(expected).Length != 64 || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(FileSha256.Bare(expected)), Encoding.ASCII.GetBytes(FileSha256.Bare(actual))))
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new { expected, actual });
    }
}
