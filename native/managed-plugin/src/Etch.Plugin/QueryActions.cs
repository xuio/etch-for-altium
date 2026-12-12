using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Altium.Sch.DataModel.Eco;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>
/// <c>pcb.query</c> / <c>sch.query</c>: run Altium's own query language on a PcbDoc or SchDoc and
/// return the matches as shared object records (<see cref="ObjectRecords"/>) plus query-only
/// <c>extra</c> values (lengths, widths, net lengths, schematic line-width enum). Read-only: the
/// source is hashed before and after (ReadOnlyDocumentGuard; a flag set during the call fails it), the PCB selection is restored, nothing
/// is saved. Ported from QueryResearchActions and the parser-prompt proof.
/// </summary>
internal static class QueryActions
{
    internal const string PcbSchema = "org.etch.pcb-query";
    internal const string SchSchema = "org.etch.sch-query";
    internal const string Version = "1.0.0";
    private const int DefaultLimit = 200;
    private const int MaximumLimit = 5000;

    /// <summary>Content-hash alias of the reviewed schematic parser prompt (captured from a live Cancel:
    /// <c>#32770</c> "X2", OK/Cancel plus icon and message statics; structure
    /// <c>sha256:c1aba2eb7cff45473b5c1d554677a99ab3d0b13f4a0c936860ccd96a2ff6f953</c>).</summary>
    /// <summary>AD26's OK-only 'Error' TMessageForm (audited profile in config/dialog-structural-identities.json),
    /// raised by HighlightByExpression on some expressions; declared for pcb.query under H88 (job fbc6aaeb).</summary>
    internal const string PcbErrorBoxAlias = "sha256:f54db8d227ee6ba57473318125200bcc7029bfd5f59762def3d1d6013c90d31c";
    internal const string ParserPromptAlias = "sha256:ab8f16759af342d8ff87f27b245ab9cd503d90f738db583b3f17f70548f37be9";

    // ---------------------------------------------------------------- pcb.query

    internal static object Pcb(IClient client, JsonElement parameters)
    {
        var (path, expression, limit) = Request(parameters, "pcb.query", ".PcbDoc");
        // Lexical pre-check before any Altium call: a provably malformed expression never reaches AD26.
        var failure = PcbQueryPrecheckCore.Check(expression);
        if (failure is not null)
            throw new ApiException(422, "PCB_QUERY_EXPRESSION_INVALID", failure.Message,
                new { expression, reason = failure.Reason, position = failure.Position, token = failure.Token, suggestion = failure.Suggestion });
        AutomationModule.LeaseDocumentPaths([path]);
        // QFAULT2 (QFAULT1 1c3814ce): the expression manager failed with "Catastrophic failure" on a board loaded before a
        // hidden free-document open. Mirror sch.query: show + focus the target (operator tabs kept), require its view to
        // be current, resolve the board fresh by path, and hand the focus back to the operator's view afterwards.
        // Every native fault names its step and HRESULT (PcbBoardLookup.NativeFailed).
        // QFAULT3 (QFAULTDIAG1 try c): a stale board at step 'validate' (0x8000FFFF) on an unmodified document reopens
        // the owning project and retries ONCE (PcbBoardLookup.ProjectReopen); never more than one recovery per job.
        var viewBefore = WorkspaceActions.CurrentViewDocumentPath(client);
        try { return PcbAttempt(client, path, expression, limit, viewBefore, recoverable: true, recovery: null); }
        catch (PcbBoardLookup.StaleBoardFault fault)
        {
            var recovery = PcbBoardLookup.ProjectReopen(client, fault);
            try { return PcbAttempt(client, path, expression, limit, viewBefore, recoverable: false, recovery); }
            catch (Exception retry) { throw PcbBoardLookup.RetryFailed(fault, recovery, retry); }
        }
    }

    /// <summary>One pcb.query attempt (QFAULT3: the retry after a project reopen is a full second attempt, so the
    /// document, guard and board are all re-acquired).</summary>
    private static object PcbAttempt(IClient client, string path, string expression, int limit, string? viewBefore, bool recoverable, PcbBoardLookup.Recovery? recovery)
    {
        var step = "open";
        var loadedBefore = IClientHelper.GetDocumentByPath(client, path);
        // Read the flag before show/focus can touch it; a document opened here starts clean.
        var modified = loadedBefore?.GetModified() ?? false;
        bool? viewRestored = null;
        var restoreTried = false;
        // QFAULT3: view_restored = the focus is back on view_before (compared with view_now after the attempt), not
        // RestoreCurrentView's return (QFAULTDIAG1: false on every free-doc query although X had the focus again).
        void RestoreView()
        {
            if (restoreTried || viewBefore is null)
                return;
            restoreTried = true;
            if (!PcbBoardLookup.SamePath(viewBefore, path))
            {
                try { _ = WorkspaceActions.RestoreCurrentView(client, viewBefore); }
                catch (Exception error) when (error is not ApiException) { }
            }
            viewRestored = PcbBoardLookup.ViewBack(viewBefore, PcbBoardLookup.ViewNow(client));
        }
        object Context()
        {
            RestoreView();
            return new { document_loaded_before = loadedBefore is not null, view_before = viewBefore, view_now = PcbBoardLookup.ViewNow(client), view_restored = viewRestored, modified = PcbBoardLookup.DocumentModified(client, path) };
        }
        try
        {
            var document = WorkspaceActions.OpenShownDocument(client, "PCB", path, hideOthers: false);
            // Read-only guard (ReadOnlyDocumentGuard): a detected change (bytes or modified flag) fails the call; the flag is never reset.
            var guard = ReadOnlyDocumentGuard.Begin(document, path, "pcb.query", static (message, details) => new ApiException(500, "QUERY_MUTATED_FILE", message, details));
            var sha = guard.HashBefore; // one full-file hash per call: the guard's pre-read hash is the source hash
            if (!modified && guard.InitiallyModified)
                throw new ApiException(500, "QUERY_MUTATED_FILE", "Showing the PcbDoc for pcb.query set the document modified flag.", new { path, modified_before = false, modified_after = true });
            step = "focus";
            WorkspaceActions.RequireCurrentView(client, path);
            step = "board_lookup";
            var board = PcbBoardLookup.Resolve(path, "pcb.query");
            step = "expression_manager";
            var raw = (RT_PCB.IPCB_Board)(object)board;
            var manager = ((RT_PCB.IPCB_BoardEx)(object)board).GetExpressionManager()
                ?? throw new ApiException(422, "PCB_EXPRESSION_MANAGER_UNAVAILABLE", path);
            // The native match channel is the selection flag (eHighlight_Select): snapshot every
            // flag, clear, evaluate, read the selected set, and restore the exact snapshot.
            step = "enumerate";
            var objects = ObjectRecords.PcbObjects(board);
            var snapshot = objects.Select(value => value.GetState_Selected()).ToArray();
            PCB.IPCB_Primitive[] matches;
            try
            {
                foreach (var value in objects)
                    value.SetState_Selected(false);
                var methods = new RT_Workspace.THighlightMethodSet(new[] { AltiumEnum.Value<RT_Workspace.THighlightMethod>("eHighlight_Select") });
                ActionDialogPolicy.Event[] events;
                object? invalid = null;
                string? invalidMessage = null;
                var highlighted = false;
                ExceptionDispatchInfo? nativeFailure = null;
                // AD26 can raise its modal 'Error' TMessageForm from the evaluator on expressions the validator
                // accepted (job fbc6aaeb, H88): the only declared answer is that box's OK; anything else fails closed.
                // TXPBitBtn ignores BM_CLICK, so OK is pressed through UI Automation Invoke (job 96359276 left the box
                // open 10 s -> REMAINED_OPEN; same box/button as pcb.stitching.apply's Information box).
                using (var policy = ActionDialogPolicy.Start("pcb.query",
                    [new ActionDialogPolicy.Allow(PcbErrorBoxAlias, "TMessageForm", "Error", "TXPBitBtn", "OK", ActionDialogPolicy.ControlActivation.UiaInvoke)], TimeSpan.FromSeconds(60)))
                {
                    try
                    {
                        // Non-modal native validator: an invalid expression never reaches the evaluator.
                        step = "validate";
                        if (!manager.IsExpressionValid(expression, raw, out var line, out var character, out var message))
                        {
                            invalidMessage = message;
                            invalid = new { expression, line, @char = character, message };
                        }
                        else
                        {
                            step = "evaluate";
                            highlighted = manager.HighlightByExpression(expression, raw, methods);
                        }
                    }
                    catch (Exception error) { nativeFailure = ExceptionDispatchInfo.Capture(error); }
                    // Throws the session failure first (unknown dialog closed, delegation missing).
                    events = policy.Complete(TimeSpan.FromMilliseconds(300));
                }
                var box = events.FirstOrDefault(value => value.Status == "handled" && value.DeclaredIdentityAlias == PcbErrorBoxAlias);
                if (box is not null)
                    throw new ApiException(422, "PCB_QUERY_ALTIUM_ERROR", "AD26 rejected the PCB query with its modal Error box; etch closed it with OK.", new
                    {
                        expression,
                        dialog_class = box.DialogClass,
                        dialog_title = box.DialogTitle,
                        dialog = new { fingerprint_sha256 = box.FingerprintSha256, structural_identity_sha256 = box.StructuralIdentitySha256, control = box.ControlText, action = box.Action }
                    });
                nativeFailure?.Throw();
                if (invalid is not null)
                    throw new ApiException(400, "PCB_QUERY_INVALID", string.IsNullOrWhiteSpace(invalidMessage) ? "Invalid PCB query expression." : invalidMessage, invalid);
                if (!highlighted)
                    throw new ApiException(422, "PCB_QUERY_EVALUATION_FAILED", "AD26 HighlightByExpression returned false.", new { expression });
                step = "iterate";
                matches = objects.Where(value => value.GetState_Selected()).ToArray();
            }
            finally { RestoreSelection(objects, snapshot); }
            step = "records";

            var packageByNet = matches.Any(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eNetObject")) ? PinPackageLengths(objects) : null;
            var shaped = new List<JsonNode>();
            var unresolved = new List<object>();
            foreach (var match in matches.Take(limit))
            {
                ObjectRecords.Record record;
                try { record = ObjectRecords.Pcb(board, match, path, sha); }
                catch (Exception error) when (error is not ApiException)
                {
                    // Query matches can be non-primitive objects (nets, from-tos, classes, rules)
                    // that the shared record reader was not census-proven on; never drop them silently.
                    unresolved.Add(new { object_id = match.Internal_GetState_ObjectID(), object_type = ((PCB.TObjectId)match.Internal_GetState_ObjectID()).ToString(),
                        unique_id = TryString(match.GetState_UniqueId), reason = "record_unavailable", error = error.GetType().Name });
                    continue;
                }
                shaped.Add(Match(NullEmptyBounds(record), PcbExtra(match, packageByNet)));
            }
            step = "restore_view";
            RestoreView();
            step = "seal";
            return guard.Seal(ReplyUnits.WithNm(new
            {
                schema = PcbSchema,
                version = Version,
                record_schema = new { schema = ObjectRecords.Schema, version = ObjectRecords.Version },
                path,
                source_sha256 = sha,
                expression,
                match_count = matches.Length,
                returned = shaped.Count,
                limit,
                truncated = matches.Length > limit,
                matches = shaped,
                unresolved,
                selection_restored = true,
                view_restored = viewRestored,
                recovered = recovery is not null,
                recovery = recovery?.Kind,
                recovery_project = recovery?.Project,
                units = NativeUnits.Contract(),
                read_only = true,
                authority = "RT_PCB.IPCB_BoardEx.GetExpressionManager: IsExpressionValid, HighlightByExpression(eHighlight_Select); selection snapshot restored"
            }, ReplyUnits.BoardUnit(board)));
        }
        catch (Exception error) when (error is not ApiException)
        {
            throw PcbBoardLookup.Fault("pcb.query", step, path, error, Context(), recoverable);
        }
        finally { RestoreView(); }
    }

    /// <summary>Restore every selection flag; a second pass covers parent/child propagation
    /// (selecting a component can change its children). Anything still different fails.</summary>
    private static void RestoreSelection(List<PCB.IPCB_Primitive> objects, bool[] snapshot)
    {
        var mismatched = 0;
        for (var pass = 0; pass < 2; pass++)
        {
            for (var index = 0; index < objects.Count; index++)
                if (objects[index].GetState_Selected() != snapshot[index])
                    objects[index].SetState_Selected(snapshot[index]);
            mismatched = Enumerable.Range(0, objects.Count).Count(index => objects[index].GetState_Selected() != snapshot[index]);
            if (mismatched == 0)
                return;
        }
        throw new ApiException(500, "QUERY_SELECTION_RESTORE_FAILED", "The PCB selection could not be restored exactly after the query.", new { mismatched, objects = objects.Count });
    }

    /// <summary>Sum of the pads' pin-package lengths per net, one pass over the board objects.</summary>
    private static Dictionary<string, double> PinPackageLengths(List<PCB.IPCB_Primitive> objects)
    {
        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var pad in objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject")))
        {
            var net = RoomActions.NetName(pad);
            if (string.IsNullOrEmpty(net))
                continue;
            result[net] = result.GetValueOrDefault(net) + NativeUnits.CoordToMillimeters(((RT_PCB.IPCB_Pad2)(object)pad).GetState_PinPackageLength());
        }
        return result;
    }

    private static object PcbExtra(PCB.IPCB_Primitive value, Dictionary<string, double>? packageByNet)
    {
        var unavailable = new List<string>();
        double? Read(string name, Func<double> read)
        {
            try { return read(); }
            catch (Exception error) when (error is COMException or InvalidCastException) { unavailable.Add(name); return null; }
        }
        double? length = null, width = null, routed = null, package = null;
        switch (AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()))
        {
            case "eTrackObject":
                var track = (PCB.IPCB_Track)value;
                length = Read("length_mm", () => NativeUnits.CoordToMillimeters((long)Math.Round(Math.Sqrt(Math.Pow((long)track.GetState_X2() - track.GetState_X1(), 2) + Math.Pow((long)track.GetState_Y2() - track.GetState_Y1(), 2)))));
                width = Read("width_mm", () => NativeUnits.CoordToMillimeters(track.GetState_Width()));
                break;
            case "eArcObject":
                var arc = (PCB.IPCB_Arc)value;
                length = Read("length_mm", () => NativeUnits.CoordToMillimeters(arc.GetState_Radius()) * Sweep(arc.GetState_StartAngle(), arc.GetState_EndAngle()) * Math.PI / 180.0);
                width = Read("width_mm", () => NativeUnits.CoordToMillimeters(arc.GetState_LineWidth()));
                break;
            case "ePadObject":
                package = Read("pin_package_length_mm", () => NativeUnits.CoordToMillimeters(((RT_PCB.IPCB_Pad2)(object)value).GetState_PinPackageLength()));
                break;
            case "eFromToObject":
                length = routed = Read("routed_length_mm", () => NativeUnits.CoordToMillimeters(((RT_PCB.IPCB_FromTo)(object)value).GetState_RoutedLength()));
                break;
            case "eNetObject":
                var net = (PCB.IPCB_Net)value;
                length = routed = Read("routed_length_mm", () => NativeUnits.CoordToMillimeters(net.GetState_RoutedLength()));
                var name = TryString(net.GetState_Name);
                package = name is null || packageByNet is null ? null : packageByNet.GetValueOrDefault(name);
                break;
        }
        // Net length = native routed length plus the pads' pin-package lengths on that net.
        var netLength = value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eNetObject")
            ? new { routed_length_mm = routed, pin_package_length_mm = package, total_length_mm = routed + (package ?? 0) }
            : null;
        return new { length_mm = length, width_mm = width, pin_package_length_mm = package, net_length = netLength, unavailable_fields = unavailable };
    }

    // ---------------------------------------------------------------- sch.query

    internal static object Sch(IClient client, JsonElement parameters)
    {
        var (path, expression, limit) = Request(parameters, "sch.query", ".SchDoc");
        // Preflight before any native work: the schematic engine has no non-modal validator.
        RequireSchematicDialect(expression);
        AutomationModule.LeaseDocumentPaths([path]);
        var viewBefore = WorkspaceActions.CurrentViewDocumentPath(client);
        // Read the flag before show/focus can touch it; a document opened here starts clean.
        var modified = IClientHelper.GetDocumentByPath(client, path)?.GetModified() ?? false;
        // The current-document filter scope needs the document shown and focused; keep the
        // operator's other tabs (no hiding).
        var document = WorkspaceActions.OpenShownDocument(client, "SCH", path, hideOthers: false);
        // Read-only guard (ReadOnlyDocumentGuard): a detected change (bytes or modified flag) fails the call; the flag is never reset.
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "sch.query", static (message, details) => new ApiException(500, "QUERY_MUTATED_FILE", message, details));
        var sha = guard.HashBefore; // one full-file hash per call: the guard's pre-read hash is the source hash
        if (!modified && guard.InitiallyModified)
            throw new ApiException(500, "QUERY_MUTATED_FILE", "Showing the schematic for sch.query set the document modified flag.", new { path, modified_before = false, modified_after = true });
        {
            WorkspaceActions.RequireCurrentView(client, path);
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
            var sheet = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path)
                ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
            // Scope 1 (current document) is the only proven scope and is not caller-selectable.
            // The expression is assigned inside Evaluate's dialog policy: assigning it already parses
            // it and can raise the parser prompt (live 2026-10-04, before any declaration existed).
            using var results = new SchFilterResultSet(1);
            Evaluate(results, expression);
            var count = results.Count;

            // Filter results are Altium.Sch.DataModel engine objects (SCHInterfaces.*), not the
            // SCH.ISch_* SDK projection the shared record reads; join them by native UniqueId.
            var owners = new Dictionary<object, SCH.ISch_BasicContainer>(ReferenceEqualityComparer.Instance);
            var byUniqueId = ObjectRecords.SchObjects(sheet, owners).Where(ObjectRecords.IsSchSelectable)
                .Select(value => (value, uid: value.GetState_UniqueId())).Where(entry => !string.IsNullOrWhiteSpace(entry.uid))
                .GroupBy(entry => entry.uid!, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Select(entry => entry.value).ToArray(), StringComparer.Ordinal);
            var shaped = new List<JsonNode>();
            var unresolved = new List<object>();
            for (var index = 0; index < Math.Min(count, limit); index++)
            {
                if (results[index] is not SCHInterfaces.IBasicContainer native)
                {
                    unresolved.Add(new { index, object_id = (int?)null, unique_id = (string?)null, identifier = (string?)null, reason = "not_basic_container" });
                    continue;
                }
                var id = (int)native.GetState_ObjectId();
                var uid = native.GetState_UniqueId();
                SCH.ISch_BasicContainer[]? candidates = null;
                var reason = string.IsNullOrWhiteSpace(uid) ? "unique_id_missing"
                    : !byUniqueId.TryGetValue(uid, out candidates) ? "not_found"
                    : candidates.Length != 1 ? "ambiguous"
                    : candidates[0].Internal_GetState_ObjectId() != id ? "object_id_mismatch"
                    : candidates[0] is not SCH.ISch_GraphicalObject ? "not_graphical"
                    : null;
                if (reason is not null)
                {
                    unresolved.Add(new { index, object_id = (int?)id, unique_id = string.IsNullOrWhiteSpace(uid) ? null : uid, identifier = TryString(native.GetState_IdentifierString), reason });
                    continue;
                }
                var legacy = candidates![0];
                var record = ObjectRecords.Sch((SCH.ISch_GraphicalObject)legacy, owners.GetValueOrDefault(legacy), path, sha, null, SchematicNet(legacy, id));
                shaped.Add(Match(record, SchExtra(native)));
            }
            return guard.Seal(new
            {
                schema = SchSchema,
                version = Version,
                record_schema = new { schema = ObjectRecords.Schema, version = ObjectRecords.Version },
                path,
                source_sha256 = sha,
                expression,
                match_count = count,
                returned = shaped.Count,
                limit,
                truncated = count > limit,
                matches = shaped,
                unresolved,
                query_applied_to_document = false,
                current_view_before = viewBefore,
                dialect = new { source = Dialect().Source },
                units = NativeUnits.Contract(),
                read_only = true,
                authority = "Altium.Sch.DataModel.Eco.SchFilterResultSet(1).Refresh(false), joined to SCH.ISch_* objects by native UniqueId"
            });
        }
    }

    /// <summary>
    /// Run the schematic filter without applying it to the document (<c>Refresh(false)</c>), under a
    /// dialog policy whose only declaration is <b>Cancel</b> on the parser prompt.
    /// <para>
    /// An identifier the dialect preflight does not know opens a modal "Undeclared identifier ...
    /// Continue execution?" prompt (<c>#32770</c>, title "X2"). The profile is generic: the title is
    /// the process name and the skeleton is a plain OK/Cancel message box, so it matches any such
    /// X2 prompt, not only the parser's (config audit 2026-10-04). Declaring <b>Cancel only</b> keeps
    /// that fail-safe here: this action is read-only, Cancel never continues or commits anything,
    /// and a cancelled prompt always fails the action (<c>SCH_QUERY_INVALID</c>). OK/Continue is
    /// never declared, so an invalid query is never executed, and any other dialog stays unknown
    /// and is closed with the action failing (owner decision 2026-10-04).
    /// </para>
    /// </summary>
    private static void Evaluate(SchFilterResultSet results, string expression)
    {
        ActionDialogPolicy.Event[] events;
        Exception? refreshFailure = null;
        using (var policy = ActionDialogPolicy.Start("sch.query",
            [new ActionDialogPolicy.Allow(ParserPromptAlias, "#32770", "X2", "Button", "Cancel")], TimeSpan.FromSeconds(60)))
        {
            try
            {
                results.Expression = expression;
                results.Refresh(false);
            }
            catch (Exception error) { refreshFailure = error; }
            // Throws the session failure first (unknown dialog closed, delegation missing).
            events = policy.Complete(TimeSpan.FromMilliseconds(300));
        }
        // After a cancelled prompt Aborted stays false; the handled Cancel is the authority.
        var cancelled = events.FirstOrDefault(value => value.Status == "handled" && value.DeclaredIdentityAlias == ParserPromptAlias);
        if (cancelled is not null)
        {
            var parserMessage = ParserMessage(cancelled);
            throw new ApiException(400, "SCH_QUERY_INVALID", parserMessage ?? "The schematic query parser rejected the expression.", new
            {
                expression,
                parser_message = parserMessage,
                dialog = new { fingerprint_sha256 = cancelled.FingerprintSha256, structural_identity_sha256 = cancelled.StructuralIdentitySha256, control = cancelled.ControlText, action = cancelled.Action }
            });
        }
        if (refreshFailure is not null)
            throw new ApiException(422, "SCH_QUERY_FAILED", refreshFailure.Message, new { expression, error_type = refreshFailure.GetType().FullName });
        if (results.Aborted)
            throw new ApiException(422, "SCH_QUERY_ABORTED", "AD26 schematic expression engine aborted the query.", new { expression });
    }

    /// <summary>The prompt's message static (control id 65535) from the audited content capture.</summary>
    private static string? ParserMessage(ActionDialogPolicy.Event value)
    {
        if (value.ContentFingerprint is null)
            return null;
        var content = JsonSerializer.SerializeToElement(value.ContentFingerprint, JsonOptions.Default);
        if (!content.TryGetProperty("controls", out var controls) || controls.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var control in controls.EnumerateArray())
            if (control.TryGetProperty("controlId", out var id) && id.ValueKind == JsonValueKind.Number && id.GetInt32() == 65535 &&
                control.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(text.GetString()))
                return Regex.Replace(text.GetString()!, @"\s+", " ").Trim();
        return null;
    }

    private static string? SchematicNet(SCH.ISch_BasicContainer value, int id) => AltiumEnum.NameOf((SCH.TObjectId)id) switch
    {
        "eNetLabel" or "ePowerObject" => ((SCH.ISch_GraphicalObject)value).GetState_Text(),
        "ePort" => ((SCH.ISch_Port)value).GetState_Name(),
        _ => null
    };

    private static object SchExtra(SCHInterfaces.IBasicContainer value)
    {
        var unavailable = new List<string>();
        T? Read<T>(string name, Func<T?> read) where T : struct
        {
            try { return read(); }
            catch (Exception error) when (error is COMException or InvalidCastException) { unavailable.Add(name); return null; }
        }
        var length = Read("length_mm", () => value switch
        {
            SCHInterfaces.ISchPin pin => NativeUnits.CoordToMillimeters(pin.GetState_PinLength()),
            SCHInterfaces.IPolygon polygon => PolylineLength(polygon),
            SCHInterfaces.ISchLine line => Distance(line.GetState_Location(), line.GetState_Corner()),
            SCHInterfaces.IArc arc => NativeUnits.CoordToMillimeters(arc.GetState_Radius()) * Sweep(arc.GetState_StartAngle(), arc.GetState_EndAngle()) * Math.PI / 180.0,
            _ => (double?)null
        });
        // Native TSize style enum (0 zero, 1 small, 2 medium, 3 large), never a physical width.
        var lineWidth = Read("line_width_enum", () => value switch
        {
            SCHInterfaces.IPolygon polygon => (int)polygon.GetState_LineWidth(),
            SCHInterfaces.ISchLine line => (int)line.GetState_LineWidth(),
            SCHInterfaces.IArc arc => (int)arc.GetState_LineWidth(),
            _ => (int?)null
        });
        return new { length_mm = length, line_width_enum = lineWidth, identifier = TryString(value.GetState_IdentifierString), unavailable_fields = unavailable };
    }

    /// <summary>Schematic polyline vertices are 1-based (index 0 is not a vertex).</summary>
    private static double PolylineLength(SCHInterfaces.IPolygon value)
    {
        var vertices = Enumerable.Range(1, value.GetState_VerticesCount()).Select(value.GetState_Vertex).ToArray();
        return Enumerable.Range(1, Math.Max(0, vertices.Length - 1)).Sum(index => Distance(vertices[index - 1], vertices[index]));
    }

    private static double Distance(rt_basic.TLocation left, rt_basic.TLocation right)
        => NativeUnits.CoordToMillimeters((long)Math.Round(Math.Sqrt(Math.Pow((long)right.X - left.X, 2) + Math.Pow((long)right.Y - left.Y, 2))));

    // ---------------------------------------------------------------- dialect preflight

    private sealed record DialectTable(string Source, Dictionary<string, string?> Denied);
    private static DialectTable? _dialect;

    /// <summary>PCB-only identifiers (config/sch-query-dialect.json, embedded) that would open the
    /// modal schematic parser prompt; rejected before dispatch with a suggestion.</summary>
    private static DialectTable Dialect()
    {
        if (_dialect is not null)
            return _dialect;
        using var stream = typeof(QueryActions).Assembly.GetManifestResourceStream("Etch.SchQueryDialect.json")
            ?? throw new ApiException(500, "SCH_QUERY_DIALECT_CONFIG_MISSING", "The embedded schematic query dialect table is missing.");
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        if (root.GetProperty("schema").GetString() != "org.etch.sch-query-dialect" || root.GetProperty("version").GetString() != "1.0.0")
            throw new ApiException(500, "SCH_QUERY_DIALECT_CONFIG_INVALID", "Unexpected schematic query dialect table schema.");
        var denied = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in root.GetProperty("denied").EnumerateArray())
            if (!denied.TryAdd(entry.GetProperty("identifier").GetString()!, entry.TryGetProperty("suggestion", out var suggestion) && suggestion.ValueKind == JsonValueKind.String ? suggestion.GetString() : null))
                throw new ApiException(500, "SCH_QUERY_DIALECT_CONFIG_INVALID", "Duplicate identifier in the schematic query dialect table.");
        return _dialect = new(root.GetProperty("source").GetString() ?? "", denied);
    }

    private static readonly Regex QuotedText = new(@"'(?:[^']|'')*'|""(?:[^""]|"""")*""", RegexOptions.CultureInvariant);
    private static readonly Regex Identifier = new(@"[A-Za-z_][A-Za-z0-9_]*", RegexOptions.CultureInvariant);

    /// <summary>Query identifiers are case-insensitive; text inside quotes (net names, designators) is ignored.</summary>
    internal static void RequireSchematicDialect(string expression)
    {
        var table = Dialect();
        var hits = Identifier.Matches(QuotedText.Replace(expression, " ")).Select(match => match.Value)
            .Where(table.Denied.ContainsKey).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(name => new { identifier = name, suggestion = table.Denied[name] }).ToArray();
        if (hits.Length == 0)
            return;
        var first = hits[0];
        throw new ApiException(400, "SCH_QUERY_DIALECT", first.suggestion is null
                ? $"{first.identifier} is a PCB query identifier and is not valid in a schematic query."
                : $"{first.identifier} is a PCB query identifier; use {first.suggestion} in a schematic query.",
            new { expression, identifiers = hits, suggestion = first.suggestion, dialect_source = table.Source });
    }

    // ---------------------------------------------------------------- reuse (render.document highlight)

    /// <summary>The governed <c>Refresh(false)</c> evaluation (Cancel-only parser prompt) for
    /// <c>render.document</c>'s schematic highlight, which enumerates matches before applying.</summary>
    internal static void EvaluateSchematicQuery(SchFilterResultSet results, string expression) => Evaluate(results, expression);

    /// <summary>The exact two-pass PCB selection restore shared with <c>render.document</c>'s highlight.</summary>
    internal static void RestorePcbSelection(List<PCB.IPCB_Primitive> objects, bool[] snapshot) => RestoreSelection(objects, snapshot);

    // ---------------------------------------------------------------- shared

    private static (string Path, string Expression, int Limit) Request(JsonElement parameters, string action, string extension)
    {
        JsonFields.Only(parameters, action + " params", "path", "expression", "limit");
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path")
            ?? throw new ApiException(400, "PATH_REQUIRED", action + " requires params.path."));
        if (!path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "QUERY_DOCUMENT_KIND_UNSUPPORTED", $"{action} requires a {extension} path.", new { path });
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        var expression = JsonFields.String(parameters, "expression");
        if (string.IsNullOrWhiteSpace(expression))
            throw new ApiException(400, "EXPRESSION_REQUIRED", action + " requires a non-empty params.expression.");
        var limit = JsonFields.Int(parameters, "limit", DefaultLimit);
        if (limit is < 1 or > MaximumLimit)
            throw new ApiException(400, "LIMIT_INVALID", $"limit must be 1..{MaximumLimit}.");
        return (path, expression, limit);
    }

    /// <summary>The shared record unchanged, plus the query-only values under <c>extra</c>.</summary>
    private static JsonNode Match(ObjectRecords.Record record, object extra)
    {
        var node = JsonSerializer.SerializeToNode(record, JsonOptions.Default)!.AsObject();
        node["extra"] = JsonSerializer.SerializeToNode(extra, JsonOptions.Default);
        return node;
    }

    /// <summary>Objects without geometry (nets, from-tos) read an all-zero rectangle; the record
    /// convention is null, never zeros.</summary>
    private static ObjectRecords.Record NullEmptyBounds(ObjectRecords.Record record)
        => record.bounds_mm is { } bounds && bounds.All(value => value == 0) ? record with { bounds_mm = null } : record;

    private static double Sweep(double start, double end)
    {
        var sweep = (end - start + 360.0) % 360.0;
        return sweep == 0 ? 360.0 : sweep;
    }

    private static string? TryString(Func<string?> read)
    {
        try { var value = read(); return string.IsNullOrWhiteSpace(value) ? null : value; }
        catch (Exception error) when (error is COMException or InvalidCastException) { return null; }
    }

}
