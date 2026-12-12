using System.IO;
using Etch.ProviderData;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// <c>design.show</c>: select and frame one known object in the live editor.
/// The document is shown without hiding the operator's other documents; selection and
/// camera are the purpose of the action and are not restored, but the source bytes and the
/// modified flag must be unchanged. DRC is never run: a <c>pcb.drc</c> row whose objects are gone
/// or moved frames the row's stored bounds and selects nothing (verified live).
/// </summary>
internal static class ShowActions
{
    private const string Schema = "org.etch.design-show";
    private const int RecordCap = 64;
    private static readonly string[] PcbKinds = ShowTargetKinds.Pcb;
    private static readonly string[] SchKinds = ShowTargetKinds.Sch;

    private sealed record Plan(string Strategy, bool IdentityResolved, object? LogicalIdentity, List<PCB.IPCB_Primitive> Select, List<PCB.IPCB_Primitive> Frame,
        int[]? StoredBounds, string? StaleReason, object? Detail);

    internal static object Show(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.show params", "document_path", "target", "selection", "retain_document_path");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(JsonFields.String(parameters, "document_path") is { Length: > 0 } supplied ? supplied : throw new ApiException(400, "FIELD_REQUIRED", "document_path"));
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        if ((JsonFields.String(parameters, "selection") ?? "replace") != "replace")
            throw new ApiException(400, "SHOW_SELECTION_MODE_INVALID", "design.show supports selection \"replace\" only.");
        if (!parameters.TryGetProperty("target", out var target) || target.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "FIELD_REQUIRED", "target");
        JsonFields.Only(target, "design.show target", "kind", "unique_id", "name", "designator", "pad", "owner_unique_id", "violation", "fallback_bounds_mm", "locator", "record");
        var kind = JsonFields.String(target, "kind") ?? throw new ApiException(400, "FIELD_REQUIRED", "target.kind");
        var documentKind = ShowTargetKinds.DocumentKind(path);
        var isPcb = documentKind == "pcb";
        // Libraries: focus the PcbLib/SchLib and make the named footprint/symbol current (the state
        // ipc_footprint.finalize_focused and other focused-library actions start from).
        var library = documentKind is "pcblib" or "schlib" ? documentKind : null;
        // SHOWWIR1: a Harness wiring diagram (.WirDoc, schematic server) is shown and focused as a whole (target kind
        // "document"); it has no selectable target kinds here. Other kinds (LdrDoc, PrjPcb, ...) stay refused.
        var wiring = documentKind == "wir";
        if (documentKind is null)
            throw new ApiException(409, "UNSUPPORTED_DOCUMENT_KIND", path, new { allowed = ShowTargetKinds.Extensions });
        var allowedKinds = ShowTargetKinds.Allowed(documentKind);
        if (!allowedKinds.Contains(kind))
            throw new ApiException(400, "SHOW_TARGET_KIND_INVALID", kind, new { document = documentKind, allowed = allowedKinds });

        // A document etch opens is closed again by the job lifecycle unless retained, which would
        // leave nothing on screen; operator-open documents are inherited and stay as they are.
        // retain_document_path is honoured by the lifecycle for every action: any other path would
        // re-show a different document after this job.
        var retain = JsonFields.String(parameters, "retain_document_path") is { Length: > 0 } retained ? Path.GetFullPath(config.RequireAllowedPath(retained)) : null;
        if (retain is not null && !string.Equals(retain, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "SHOW_RETAIN_PATH_MISMATCH", "retain_document_path must equal document_path.", new { document_path = path, retain_document_path = retain });
        var openedByAction = IClientHelper.GetDocumentByPath(client, path) is null;
        if (openedByAction && retain is null)
            throw new ApiException(409, "SHOW_DOCUMENT_NOT_OPEN", "The document is not open; pass retain_document_path equal to document_path so the shown document stays open.", new { document_path = path });
        AutomationModule.LeaseDocumentPaths([path]);
        var sha = Hash(path);
        var foregroundBefore = Foreground();
        var document = WorkspaceActions.OpenShownDocument(client, library?.ToUpperInvariant() ?? (wiring ? ShowTargetKinds.WiringNativeKind : isPcb ? "PCB" : "SCH"), path, hideOthers: false);
        WorkspaceActions.RequireCurrentView(client, path);
        // Read-only guard (ReadOnlyDocumentGuard): changed bytes fail with SHOW_MUTATED_FILE, a flag set during the call with
        // SHOW_MODIFIED_DOCUMENT; the flag is never reset (it stays set so the operator sees it).
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "design.show", static (message, details) =>
            details is System.Text.Json.Nodes.JsonObject d && d["before"]?.ToString() != d["after"]?.ToString()
                ? new ApiException(500, "SHOW_MUTATED_FILE", message, details)
                : new ApiException(500, "SHOW_MODIFIED_DOCUMENT", message, details));
        var modifiedBefore = guard.InitiallyModified;
        var result = wiring ? ShowWiringDocument(document, target) : library is not null ? ShowLibraryItem(path, library, target) : isPcb ? ShowPcb(client, path, sha, kind, target) : ShowSch(path, sha, kind, target);
        var unchanged = guard.Verify();
        var current = WorkspaceActions.CurrentViewDocumentPath(client);
        // One flat result (§5 item 5): envelope fields first, then the per-document show fields.
        var merged = JsonSerializer.SerializeToNode(new
        {
            schema = Schema,
            version = "1.0.0",
            document_path = path,
            source_sha256 = sha,
            target_kind = kind,
            current_view_document = current,
            current_view_exact = string.Equals(Path.GetFullPath(current ?? ""), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase),
            document_opened_by_action = openedByAction,
            modified_before = modifiedBefore,
            modified_after = document.GetModified(),
            read_only_unchanged = unchanged,
            foreground_before = foregroundBefore,
            foreground_after = Foreground(),
            set_foreground_window_used = false,
            global_input_used = false,
            drc_run = false,
            units = "mm",
            authority = "IClient show without hiding + ForegroundLease; typed IPCB_Primitive selection, IPCBGraphicalViewInterface.ZoomOnRect and PCBLocationToClient readback; typed ISch_GraphicalObject owner selection + ISchDocument.Zoom_Selected; ObjectRecords identities"
        }, JsonOptions.Default)!.AsObject();
        var show = JsonSerializer.SerializeToNode(result, JsonOptions.Default)!.AsObject();
        foreach (var name in show.Select(pair => pair.Key).ToList())
        {
            var value = show[name];
            show.Remove(name);
            merged[name] = value;
        }
        return merged;
    }

    // ---------------------------------------------------------------- libraries

    /// <summary>SHOWWIR1: a wiring diagram is only shown and focused (OpenShownDocument + RequireCurrentView above);
    /// nothing is selected. Target {"kind":"document"} takes no other fields.</summary>
    private static object ShowWiringDocument(IServerDocument document, JsonElement target)
    {
        JsonFields.Only(target, "design.show wiring target", "kind");
        var nativeKind = document.GetKind();
        if (!string.Equals(nativeKind, ShowTargetKinds.WiringNativeKind, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(422, "SHOW_DOCUMENT_KIND_MISMATCH", "The opened document is not a Harness wiring diagram.", new { expected = ShowTargetKinds.WiringNativeKind, actual = nativeKind });
        return new { strategy = "document", identity_resolved = true, native_kind = nativeKind, selected_count = 0 };
    }

    /// <summary>The library is focused; with target.name the footprint (PcbLib) or symbol (SchLib) becomes current.</summary>
    private static object ShowLibraryItem(string path, string library, JsonElement target)
    {
        var name = JsonFields.String(target, "name");
        string? current;
        if (library == "pcblib")
        {
            var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
            var pcbLib = PCB.IPCB_ServerInterfaceHelper.GetPCBLibraryByPath(server, path) ?? throw new ApiException(422, "PCBLIB_NOT_AVAILABLE_BY_PATH", path);
            if (name is { Length: > 0 })
            {
                var component = PCB.IPCB_LibraryHelper.GetComponentByName(pcbLib, name) ?? throw new ApiException(404, "FOOTPRINT_NOT_FOUND", name);
                PCB.IPCB_LibraryHelper.SetState_CurrentComponent(pcbLib, component);
                pcbLib.SetBoardToComponentByName(name);
                pcbLib.RefreshView();
            }
            current = PCB.IPCB_LibraryHelper.GetState_CurrentComponent(pcbLib)?.GetState_Pattern();
        }
        else
        {
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "Schematic server is unavailable.");
            var schLib = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) as SCH.ISch_Lib ?? throw new ApiException(422, "SCHLIB_NOT_AVAILABLE_BY_PATH", path);
            if (name is { Length: > 0 })
            {
                var component = SCH.ISch_LibHelper.GetState_SchComponentByLibRef(schLib, name) ?? throw new ApiException(404, "SYMBOL_NOT_FOUND", name);
                SCH.ISch_LibHelper.SetState_Current_SchComponent(schLib, component);
            }
            current = SCH.ISch_LibHelper.GetState_Current_SchComponent(schLib)?.GetState_LibReference();
        }
        if (name is { Length: > 0 } && !string.Equals(current, name, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(422, "SHOW_LIBRARY_ITEM_NOT_CURRENT", "Altium did not make the named item current.", new { name, current });
        return new { library_kind = library, current_item = current };
    }

    // ---------------------------------------------------------------- PCB

    private static object ShowPcb(IClient client, string path, string sha, string kind, JsonElement target)
    {
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var objects = ObjectRecords.PcbObjects(board);
        var plan = kind switch
        {
            "net" => NetPlan(objects, target),
            "pad" => Direct(board, path, sha, PadTargets(objects, target)),
            "component" => Direct(board, path, sha, ComponentTargets(objects, target)),
            "primitive" => Direct(board, path, sha, Exactly(objects.Where(value => Uid(value) == RequiredString(target, "unique_id")).ToList(), "unique_id")),
            "drc-violation" => ViolationPlan(board, path, sha, objects, target),
            _ => PcbLocatorPlan(board, path, sha, objects, target)
        };
        var graphical = PCB.IPCB_BoardHelper.GetState_MainGraphicalView(board) ?? throw new ApiException(422, "PCB_GRAPHICAL_VIEW_UNAVAILABLE", path);
        GraphicalInterface.IPCBGraphicalViewInterface native;
        try { native = (GraphicalInterface.IPCBGraphicalViewInterface)(object)graphical; }
        catch (InvalidCastException error) { throw new ApiException(422, "PCB_NATIVE_CAMERA_UNAVAILABLE", graphical.GetType().FullName ?? "", new { error = error.Message }); }
        var was3D = graphical.Is3D();
        EnsurePcb2D(client, graphical, native);

        var selected = new HashSet<object>(plan.Select, ReferenceEqualityComparer.Instance);
        foreach (var value in objects)
            value.SetState_Selected(selected.Contains(value));
        foreach (var value in plan.Select)
            value.SetState_Selected(true);

        var bounds = plan.StoredBounds ?? Union(plan.Frame);
        var frame = Frame(native, bounds, 65) ?? Frame(native, bounds, 130)
            ?? throw new ApiException(422, "SHOW_TARGET_NOT_VISIBLE", "The framed target centre is outside the PCB editor client area after one wider retry.", new { bounds_mm = Millimetres(bounds) });
        var nowSelected = objects.Where(value => value.GetState_Selected()).ToList();
        return new
        {
            document = "pcb",
            identity_resolved = plan.IdentityResolved,
            selection_strategy = plan.Strategy,
            stale_reason = plan.StaleReason,
            logical_identity = plan.LogicalIdentity,
            detail = plan.Detail,
            logical_target_selected = plan.Select.Count > 0 && plan.Select.All(value => value.GetState_Selected()),
            selected_count = nowSelected.Count,
            selected_ids = nowSelected.Select(Uid).OfType<string>().Take(RecordCap).ToArray(),
            selected_ids_truncated = nowSelected.Count > RecordCap,
            bounds_mm = Millimetres(bounds),
            bounds_source = plan.StoredBounds is null ? "native BoundingRectangleForSelection union" : "stored bounds (no live identity selected)",
            frame.center_client,
            frame.client_size,
            center_visible = true,
            frame_margin_percent = frame.margin_percent,
            frame_attempts = frame.margin_percent == 65 ? 1 : 2,
            camera = Camera(graphical),
            view_3d = graphical.Is3D(),
            switched_from_3d = was3D
        };
    }

    private static Plan NetPlan(List<PCB.IPCB_Primitive> objects, JsonElement target)
    {
        var name = JsonFields.String(target, "name");
        var uid = JsonFields.String(target, "unique_id");
        if (string.IsNullOrWhiteSpace(name) == string.IsNullOrWhiteSpace(uid))
            throw new ApiException(400, "SHOW_TARGET_SELECTOR_INVALID", "A net target needs exactly one of name or unique_id.");
        var nets = objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eNetObject")).Cast<PCB.IPCB_Net>()
            .Where(value => name is { Length: > 0 } ? string.Equals(value.GetState_Name(), name, StringComparison.OrdinalIgnoreCase) : value.GetState_UniqueId() == uid).ToList();
        var net = Exactly(nets, name is { Length: > 0 } ? "name" : "unique_id")[0];
        var members = new List<PCB.IPCB_Primitive>();
        foreach (var value in objects)
        {
            if (AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) is "eNetObject" or "eRuleObject" or "eViolationObject")
                continue;
            PCB.IPCB_Net? candidate;
            // GetState_Net throws on non-electrical objects (spec §3.5); those are not members.
            try { candidate = PCB.IPCB_PrimitiveHelper.GetState_Net(value); }
            catch (Exception error) when (error is COMException or InvalidCastException) { continue; }
            if (ReferenceEquals(candidate, net))
                members.Add(value);
        }
        if (members.Count == 0)
            throw new ApiException(404, "SHOW_TARGET_NOT_FOUND", "The net has no member objects to frame.", new { net = net.GetState_Name() });
        // Select the members and the net object; frame the members (a net has no bounds).
        return new Plan("direct", true, new { kind = "net", name = net.GetState_Name(), unique_id = Empty(net.GetState_UniqueId()), member_count = members.Count, bounds_mm = (double[]?)null },
            [.. members, net], members, null, null, null);
    }

    private static List<PCB.IPCB_Primitive> PadTargets(List<PCB.IPCB_Primitive> objects, JsonElement target)
    {
        var pads = objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject")).ToList();
        if (JsonFields.String(target, "unique_id") is { Length: > 0 } uid)
            return Exactly(pads.Where(value => Uid(value) == uid).ToList(), "unique_id");
        var designator = RequiredString(target, "designator");
        var pad = RequiredString(target, "pad");
        var owners = ComponentsByDesignator(objects, designator);
        var matches = pads.Where(value => ((PCB.IPCB_Pad)value).GetState_Name() == pad && Owner(value) is { } owner && owners.Any(candidate => SameObject(candidate, owner))).ToList();
        // Several pads may share one number (split exposed pads): showing all of them is the answer.
        return matches.Count > 0 ? matches : throw new ApiException(404, "SHOW_TARGET_NOT_FOUND", "No pad matches the designator and pad number.", new { designator, pad });
    }

    private static List<PCB.IPCB_Primitive> ComponentTargets(List<PCB.IPCB_Primitive> objects, JsonElement target)
    {
        if (JsonFields.String(target, "unique_id") is { Length: > 0 } uid)
            return Exactly(objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject") && Uid(value) == uid).ToList(), "unique_id");
        return Exactly(ComponentsByDesignator(objects, RequiredString(target, "designator")), "designator");
    }

    private static List<PCB.IPCB_Primitive> ComponentsByDesignator(List<PCB.IPCB_Primitive> objects, string designator) => objects
        .Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject") && string.Equals(Designator((PCB.IPCB_Component)value), designator, StringComparison.OrdinalIgnoreCase)).ToList();

    private static Plan Direct(PCB.IPCB_Board board, string path, string sha, List<PCB.IPCB_Primitive> targets) =>
        new("direct", true, Records(board, path, sha, targets), targets, targets, null, null, new { matched_count = targets.Count });

    /// <summary>A <c>pcb.drc</c> row: resolve primitive1/2 by unique_id (a pad without one by owner
    /// designator + pad name). Any unresolved object, or one whose current BoundingRectangle differs
    /// from the row's stored bounds_mm (the same rectangle pcb.drc wrote), makes the row stale.</summary>
    private static Plan ViolationPlan(PCB.IPCB_Board board, string path, string sha, List<PCB.IPCB_Primitive> objects, JsonElement target)
    {
        if (!target.TryGetProperty("violation", out var row) || row.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "FIELD_REQUIRED", "target.violation (a pcb.drc violations[] row)");
        var resolved = new List<PCB.IPCB_Primitive>();
        var stored = new List<int[]>();
        var rows = new List<object>();
        string? stale = null;
        foreach (var field in new[] { "primitive1", "primitive2" })
        {
            if (!row.TryGetProperty(field, out var primitive) || primitive.ValueKind == JsonValueKind.Null)
                continue;
            if (primitive.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "SHOW_VIOLATION_ROW_INVALID", field);
            var storedBounds = BoundsField(primitive, "bounds_mm", "target.violation." + field + ".bounds_mm");
            if (storedBounds is not null)
                stored.Add(storedBounds);
            var (match, status) = ResolveViolationPrimitive(objects, primitive);
            if (match is not null && storedBounds is not null && !SameBounds(match, storedBounds))
                (match, status) = (null, "moved");
            if (match is not null && StoredObjectId(primitive) is int storedId && storedId != match.Internal_GetState_ObjectID())
                (match, status) = (null, "changed");
            if (match is null)
                stale ??= status;
            else
                resolved.Add(match);
            rows.Add(new { field, status, unique_id = JsonFields.String(primitive, "unique_id"), stored_bounds_mm = storedBounds is null ? null : Millimetres(storedBounds) });
        }
        if (rows.Count == 0)
            stale = "no_primitives";
        var detail = new { rule = row.TryGetProperty("rule", out var rule) && rule.ValueKind == JsonValueKind.Object ? JsonFields.String(rule, "name") : null,
            description = JsonFields.String(row, "description"), primitives = rows };
        if (stale is null)
            return new Plan("direct", true, Records(board, path, sha, resolved), resolved, resolved, null, null, detail);
        var fallback = BoundsField(target, "fallback_bounds_mm", "target.fallback_bounds_mm");
        var frame = stored.Count > 0 ? Union(stored) : fallback
            ?? throw new ApiException(404, "SHOW_TARGET_NOT_FOUND", "The violation objects no longer resolve and the row carries no stored bounds.", detail);
        // Frame the stored location, select nothing, never rerun DRC.
        return new Plan("bounds-only", false, null, [], [], frame, stale, detail);
    }

    /// <summary>The object kind of a stored violation primitive, by name: <c>object_kind</c>, else the older
    /// <c>family</c> name when the running Altium knows it, else (files from before names) the <c>object_id</c> number.
    /// A renumbered Altium therefore still matches stored rows.</summary>
    internal static int? StoredObjectId(JsonElement primitive)
    {
        if (primitive.TryGetProperty("object_kind", out var kind) && kind.ValueKind == JsonValueKind.String)
            return (int)AltiumKinds.Read<PCB.TObjectId>(primitive, "object_kind", "object_id");
        if (JsonFields.String(primitive, "family") is { Length: > 0 } family)
        {
            try { return (int)AltiumEnum.ReadKind<PCB.TObjectId>(new AltiumKindInput(family, null, "family")); }
            catch (AltiumKindException) { } // not a member name (older rows): use the number below
        }
        return primitive.TryGetProperty("object_id", out var id) && id.ValueKind == JsonValueKind.Number ? id.GetInt32() : null;
    }

    private static (PCB.IPCB_Primitive? Match, string Status) ResolveViolationPrimitive(List<PCB.IPCB_Primitive> objects, JsonElement primitive)
    {
        var candidates = objects.Where(value => value.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("eViolationObject"));
        List<PCB.IPCB_Primitive> matches;
        if (JsonFields.String(primitive, "unique_id") is { Length: > 0 } uid)
            matches = candidates.Where(value => Uid(value) == uid).ToList();
        else if (StoredObjectId(primitive) == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject")
            && JsonFields.String(primitive, "name") is { Length: > 0 } pad && primitive.TryGetProperty("owner_component", out var owner) && owner.ValueKind == JsonValueKind.Object
            && JsonFields.String(owner, "designator") is { Length: > 0 } designator)
        {
            var components = ComponentsByDesignator(objects, designator);
            matches = candidates.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject") && ((PCB.IPCB_Pad)value).GetState_Name() == pad
                && Owner(value) is { } component && components.Any(candidate => SameObject(candidate, component))).ToList();
        }
        else
            return (null, "no_identity");   // routing primitives often carry no UniqueId (spec §3.1)
        return matches.Count switch { 1 => (matches[0], "resolved"), 0 => (null, "missing"), _ => (null, "ambiguous") };
    }

    private static Plan PcbLocatorPlan(PCB.IPCB_Board board, string path, string sha, List<PCB.IPCB_Primitive> objects, JsonElement target)
    {
        var (locator, fallback) = LocatorField(target, path);
        var identity = JsonFields.String(locator, "identity");
        var fingerprint = JsonFields.String(locator, "fingerprint_sha256");
        var documentShaMatches = JsonFields.String(locator, "document_sha256") == sha;
        List<PCB.IPCB_Primitive> matches;
        var strategy = "direct";
        switch (identity)
        {
            case "unique_id":
                var uid = RequiredString(locator, "unique_id");
                matches = objects.Where(value => Uid(value) == uid).ToList();
                break;
            case "guid":
                var guid = RequiredString(locator, "guid");
                matches = objects.Where(value => string.Equals(Guid(value), guid, StringComparison.OrdinalIgnoreCase)).ToList();
                break;
            case "fingerprint":
                // Free primitives: content fingerprint (no persisted unique id; their GUID regenerates per open).
                var print = RequiredString(locator, "fingerprint_sha256");
                matches = objects.Where(value => ObjectRecords.IsPcbSelectable(value) && string.Equals(ObjectRecords.Pcb(board, value, "", "").locator.fingerprint_sha256, print, StringComparison.OrdinalIgnoreCase)).ToList();
                break;
            case "dimension_parent":
                // Generated dimension tracks/text regenerate their GUIDs; select the owning dimension.
                var parent = RequiredString(locator, "dimension_guid");
                matches = objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eDimensionObject") && string.Equals(Guid(value), parent, StringComparison.OrdinalIgnoreCase)).ToList();
                strategy = "owner";
                break;
            case "fingerprint_only":
                return new Plan("bounds-only", false, null, [], [], fallback ?? throw new ApiException(409, "SHOW_LOCATOR_FINGERPRINT_ONLY",
                    "A fingerprint-only locator cannot be selected; supply the record (or fallback_bounds_mm) to frame its bounds."), "fingerprint_only", new { identity, document_sha256_matches = documentShaMatches });
            default:
                throw new ApiException(400, "SHOW_LOCATOR_IDENTITY_INVALID", identity ?? "");
        }
        if (matches.Count == 0 && fallback is not null)
            return new Plan("bounds-only", false, null, [], [], fallback, "missing", new { identity, document_sha256_matches = documentShaMatches });
        var target1 = Exactly(matches, "locator." + identity);
        var record = ObjectRecords.Pcb(board, target1[0], path, sha);
        return new Plan(strategy, true, record, target1, target1, null, null, new
        {
            identity,
            document_sha256_matches = documentShaMatches,
            fingerprint_matches = strategy == "owner" ? (bool?)null : record.locator.fingerprint_sha256 == fingerprint
        });
    }

    /// <summary>Copy of RenderActions.EnsurePcb2D without ApplyPcbRenderProfile (a render display
    /// profile must not change the operator's view); a board already in 2D is left untouched.</summary>
    private static void EnsurePcb2D(IClient client, PCB.IPCB_GraphicalView graphical, GraphicalInterface.IPCBGraphicalViewInterface native)
    {
        if (!graphical.Is3D())
            return;
        native.PrepareTo2D(0);
        graphical.SetIs3D(false);
        System.Windows.Forms.Application.DoEvents();
        native.PrepareTo2D(1);
        graphical.SetIs3D(false);
        System.Windows.Forms.Application.DoEvents();
        if (graphical.Is3D())
        {
            var api = DXP.GlobalVars.ClientApi ?? throw new ApiException(503, "CLIENT_API_UNAVAILABLE", "Altium's client API is unavailable for zero-duration 2D initialization.");
            var previousSpeed = api.GetPrefAnimationSpeed();
            try
            {
                api.SetPrefAnimationSpeed(0);
                var parameters = string.Empty;
                NativeProcessPolicy.Dispatch(client, "PCB:SwitchTo2D", ref parameters, IClientHelper.GetCurrentView(client));
                for (var attempt = 0; attempt < 200 && graphical.Is3D(); attempt++)
                {
                    System.Windows.Forms.Application.DoEvents();
                    Thread.Sleep(5);
                }
            }
            finally { api.SetPrefAnimationSpeed(previousSpeed); }
        }
        if (graphical.Is3D())
            throw new ApiException(409, "PCB_SHOW_REQUIRES_2D", "Altium rejected typed 2D preparation and PCB:SwitchTo2D.");
    }

    private sealed record Framed(int[] center_client, int[] client_size, int margin_percent);

    /// <summary>B10 framing: minimum 2 mm span, centre ± span·margin/100 (65 = 1.3×), ZoomOnRect,
    /// then the centre must project inside the editor client area.</summary>
    private static Framed? Frame(GraphicalInterface.IPCBGraphicalViewInterface native, int[] bounds, int marginPercent)
    {
        var minimum = (long)NativeUnits.NanometersToCoord(2_000_000);
        var xSpan = Math.Max((long)bounds[2] - bounds[0], minimum);
        var ySpan = Math.Max((long)bounds[3] - bounds[1], minimum);
        var cx = (int)(bounds[0] + ((long)bounds[2] - bounds[0]) / 2);
        var cy = (int)(bounds[1] + ((long)bounds[3] - bounds[1]) / 2);
        native.ZoomOnRect(Clamp(cx - xSpan * marginPercent / 100), Clamp(cy - ySpan * marginPercent / 100), Clamp(cx + xSpan * marginPercent / 100), Clamp(cy + ySpan * marginPercent / 100), false, false);
        System.Windows.Forms.Application.DoEvents();
        native.PCBLocationToClient(cx, cy, out var clientX, out var clientY);
        var width = native.GraphicalViewForm_ClientWidth();
        var height = native.GraphicalViewForm_ClientHeight();
        return clientX >= 0 && clientY >= 0 && clientX < width && clientY < height ? new Framed([clientX, clientY], [width, height], marginPercent) : null;
    }

    private static object Camera(PCB.IPCB_GraphicalView value) => value.GetState_Camera(out var x, out var y, out var z, out var qx, out var qy, out var qz, out var qw, out var zoom)
        ? new { look = new[] { x, y, z }, quaternion = new[] { qx, qy, qz, qw }, zoom }
        : throw new ApiException(422, "PCB_CAMERA_READBACK_FAILED", "IPCB_GraphicalView.GetState_Camera returned false.");

    private static int[] Union(IEnumerable<PCB.IPCB_Primitive> values) => Union(values.Select(value =>
    {
        var rectangle = PCB.IPCB_PrimitiveHelper.BoundingRectangleForSelection(value);
        return new[] { rectangle.X1, rectangle.Y1, rectangle.X2, rectangle.Y2 };
    }));

    private static int[] Union(IEnumerable<int[]> values)
    {
        var list = values.ToList();
        if (list.Count == 0)
            throw new ApiException(422, "SHOW_TARGET_BOUNDS_EMPTY", "No bounds to frame.");
        return [list.Min(value => Math.Min(value[0], value[2])), list.Min(value => Math.Min(value[1], value[3])), list.Max(value => Math.Max(value[0], value[2])), list.Max(value => Math.Max(value[1], value[3]))];
    }

    private static bool SameBounds(PCB.IPCB_Primitive value, int[] stored)
    {
        var rectangle = PCB.IPCB_PrimitiveHelper.BoundingRectangle(value);
        int[] current = [rectangle.X1, rectangle.Y1, rectangle.X2, rectangle.Y2];
        // Both sides went through the same mm conversion; one coordinate step of slack absorbs the round trip.
        return current.Zip(stored).All(pair => Math.Abs((long)pair.First - pair.Second) <= 1);
    }

    private static List<ObjectRecords.Record> Records(PCB.IPCB_Board board, string path, string sha, List<PCB.IPCB_Primitive> values) =>
        values.Take(RecordCap).Select(value => ObjectRecords.Pcb(board, value, path, sha)).ToList();

    private static PCB.IPCB_Component? Owner(PCB.IPCB_Primitive value)
    {
        try { return PCB.IPCB_PrimitiveHelper.GetState_Component(value); }
        catch (Exception error) when (error is COMException or InvalidCastException) { return null; }
    }

    /// <summary>Wrapper identity is stable in practice (B10 net membership); the UniqueId is the fallback.</summary>
    private static bool SameObject(PCB.IPCB_Primitive first, PCB.IPCB_Primitive second) => ReferenceEquals(first, second) || Uid(first) is { } uid && uid == Uid(second);

    private static string? Designator(PCB.IPCB_Component component) => Empty(PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text()) ?? Empty(component.GetState_SourceDesignator());
    private static string? Uid(PCB.IPCB_Primitive value) => Empty(value.GetState_UniqueId());

    private static string? Guid(PCB.IPCB_Primitive value)
    {
        try { return Empty(((PCB.IPCB_Primitive2)value).GetGUID()); }
        catch (Exception error) when (error is COMException or InvalidCastException) { return null; }
    }

    // ---------------------------------------------------------------- schematic

    private static object ShowSch(string path, string sha, string kind, JsonElement target)
    {
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "The schematic server is unavailable after opening the document.");
        var document = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var owners = new Dictionary<object, SCH.ISch_BasicContainer>(ReferenceEqualityComparer.Instance);
        var objects = ObjectRecords.SchObjects(document, owners).Where(ObjectRecords.IsSchSelectable).OfType<SCH.ISch_GraphicalObject>().ToList();
        SCH.ISch_GraphicalObject? Parent(SCH.ISch_GraphicalObject value) => owners.TryGetValue(value, out var parent) && !ReferenceEquals(parent, document) ? parent as SCH.ISch_GraphicalObject : null;
        ObjectRecords.Record Record(SCH.ISch_GraphicalObject value) => ObjectRecords.Sch(value, owners.TryGetValue(value, out var parent) ? parent : null, path, sha);
        var components = objects.Where(value => value.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent")).Cast<SCH.ISch_Component>().ToList();

        SCH.ISch_GraphicalObject? pin = null;
        List<SCH.ISch_GraphicalObject> selected;
        string strategy;
        object? detail = null;
        switch (kind)
        {
            case "schematic-pin":
            {
                var pins = objects.Where(value => value.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("ePin")).Cast<SCH.ISch_Pin>().ToList();
                List<SCH.ISch_Pin> matches;
                if (JsonFields.String(target, "unique_id") is { Length: > 0 } uid)
                    matches = pins.Where(value => SchUid(value) == uid).ToList();
                else
                {
                    var number = RequiredString(target, "pad");
                    var ownerUid = JsonFields.String(target, "owner_unique_id");
                    var designator = ownerUid is { Length: > 0 } ? null : RequiredString(target, "designator");
                    matches = pins.Where(value => value.GetState_Designator() == number && SCH.ISch_PinHelper.OwnerSchComponent(value) is { } owner
                        && (ownerUid is { Length: > 0 } ? SchUid(owner) == ownerUid : string.Equals(SchDesignator(owner), designator, StringComparison.OrdinalIgnoreCase))).ToList();
                    // Multipart parts each carry every pin; prefer the pins drawn by the owner's current part (or common to all parts).
                    var drawn = matches.Where(value => SCH.ISch_PinHelper.OwnerSchComponent(value) is { } owner && value.GetState_OwnerPartId() is var part && (part == 0 || part == owner.GetState_CurrentPartID())).ToList();
                    if (matches.Count > 1 && drawn.Count > 0)
                        matches = drawn;
                }
                var match = Exactly(matches, "pin")[0];
                pin = match;
                var ownerComponent = SCH.ISch_PinHelper.OwnerSchComponent(match) ?? throw new ApiException(422, "SCH_PIN_OWNER_UNAVAILABLE", "The pin has no owning component.");
                selected = [ownerComponent];
                strategy = "owner";
                break;
            }
            case "schematic-component":
            {
                List<SCH.ISch_Component> matches = JsonFields.String(target, "unique_id") is { Length: > 0 } uid
                    ? components.Where(value => SchUid(value) == uid).ToList()
                    : components.Where(value => string.Equals(SchDesignator(value), RequiredString(target, "designator"), StringComparison.OrdinalIgnoreCase)).ToList();
                // A multipart designator matches every placed part: show them all.
                selected = (matches.Count > 0 ? matches : throw new ApiException(404, "SHOW_TARGET_NOT_FOUND", "No schematic component matches the target.")).Cast<SCH.ISch_GraphicalObject>().ToList();
                strategy = "direct";
                detail = new { matched_count = matches.Count };
                break;
            }
            default:
            {
                var (locator, _) = LocatorField(target, path);
                var identity = JsonFields.String(locator, "identity");
                if (identity == "fingerprint_only")
                    throw new ApiException(409, "SHOW_LOCATOR_FINGERPRINT_ONLY", "A fingerprint-only schematic locator cannot be selected, and bounds-only framing is PCB-only.");
                if (identity != "unique_id")
                    throw new ApiException(400, "SHOW_LOCATOR_IDENTITY_INVALID", identity ?? "");
                var uid = RequiredString(locator, "unique_id");
                var match = Exactly(objects.Where(value => SchUid(value) == uid).ToList(), "locator.unique_id")[0];
                var parent = Parent(match);
                if (match.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("ePin"))
                    pin = match;
                selected = [parent ?? match];
                strategy = parent is null ? "direct" : "owner";
                var record = Record(match);
                detail = new { identity, document_sha256_matches = JsonFields.String(locator, "document_sha256") == sha, fingerprint_matches = record.locator.fingerprint_sha256 == JsonFields.String(locator, "fingerprint_sha256") };
                break;
            }
        }

        // Deselect top-level objects, select the owner/targets, invalidate, Zoom_Selected.
        foreach (var value in TopLevel(document))
            try { value.SetState_Selection(false); }
            catch (Exception error) when (error is COMException or InvalidCastException) { }
        foreach (var value in selected)
            value.SetState_Selection(true);
        document.GraphicallyInvalidate();
        ((SCHInterfaces.ISchDocument)(object)document).Zoom_Selected();
        System.Windows.Forms.Application.DoEvents();

        var targets = (pin is null ? selected : [pin]).Take(RecordCap).Select(Record).ToList();
        object? pinResult = null;
        if (pin is not null)
        {
            var location = SCH.ISch_GraphicalObjectHelper.GetState_Location(pin);
            var ownerComponent = selected[0];
            var ownerUid = SchUid(ownerComponent);
            var number = ((SCH.ISch_Pin)pin).GetState_Designator();
            pinResult = new
            {
                record = Record(pin),
                location_mm = new[] { NativeUnits.CoordToMillimeters(location.X), NativeUnits.CoordToMillimeters(location.Y) },
                compiled_unique_id = ownerUid is not null && !string.IsNullOrWhiteSpace(number) ? "\\" + ownerUid + "-" + number : null,
                owner = Record(ownerComponent),
                pin_selected_directly = false,
                owner_selected = Selected(ownerComponent)
            };
        }
        return new
        {
            document = "sch",
            identity_resolved = true,
            selection_strategy = strategy,
            logical_identity = targets,
            pin = pinResult,
            detail,
            logical_target_selected = selected.All(Selected),
            selected_count = TopLevel(document).Count(Selected),
            selected_ids = selected.Select(SchUid).OfType<string>().Take(RecordCap).ToArray(),
            bounds_mm = SchUnion(selected),
            center_visible = (bool?)null,
            visibility_readback = "unavailable: no proven schematic location-to-client readback; Zoom_Selected framed the selected owner(s)",
            zoom_api = "SCHInterfaces.ISchDocument.Zoom_Selected"
        };
    }

    private static double[] SchUnion(IEnumerable<SCH.ISch_GraphicalObject> values) => Millimetres(Union(values.Select(value =>
    {
        var rectangle = SCH.ISch_GraphicalObjectHelper.BoundingRectangle(value);
        return new[] { rectangle.X1, rectangle.Y1, rectangle.X2, rectangle.Y2 };
    })));

    private static IEnumerable<SCH.ISch_GraphicalObject> TopLevel(SCH.ISch_Document document)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(document);
        if (iterator is null)
            yield break;
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                if (value is SCH.ISch_GraphicalObject graphical)
                    yield return graphical;
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(document, ref owned); }
    }

    private static bool Selected(SCH.ISch_GraphicalObject value)
    {
        try { return value.GetState_Selection(); }
        catch (Exception error) when (error is COMException or InvalidCastException) { return false; }
    }

    private static string? SchUid(SCH.ISch_BasicContainer value) => Empty(value.GetState_UniqueId());
    private static string? SchDesignator(SCH.ISch_Component value) => Empty(SCH.ISch_ComponentHelper.GetState_SchDesignator(value)?.GetState_Text());

    // ---------------------------------------------------------------- shared

    /// <summary>The target's ObjectRecords locator (from <c>locator</c>, or <c>record.locator</c>
    /// with the record's bounds_mm as framing fallback). It must address this document.</summary>
    private static (JsonElement Locator, int[]? Fallback) LocatorField(JsonElement target, string path)
    {
        JsonElement locator;
        int[]? fallback = BoundsField(target, "fallback_bounds_mm", "target.fallback_bounds_mm");
        if (target.TryGetProperty("record", out var record) && record.ValueKind == JsonValueKind.Object)
        {
            if (!record.TryGetProperty("locator", out locator) || locator.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "FIELD_REQUIRED", "target.record.locator");
            fallback ??= BoundsField(record, "bounds_mm", "target.record.bounds_mm");
        }
        else if (!target.TryGetProperty("locator", out locator) || locator.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "FIELD_REQUIRED", "target.locator (or target.record)");
        var located = JsonFields.String(locator, "document_path");
        if (string.IsNullOrWhiteSpace(located) || !string.Equals(Path.GetFullPath(located), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "SHOW_LOCATOR_DOCUMENT_MISMATCH", "The locator addresses another document.", new { locator_document_path = located, document_path = path });
        return (locator, fallback);
    }

    /// <summary>Optional <c>[x1,y1,x2,y2]</c> in mm (ObjectRecords convention) → native coordinates.</summary>
    private static int[]? BoundsField(JsonElement value, string name, string context)
    {
        if (!value.TryGetProperty(name, out var item) || item.ValueKind == JsonValueKind.Null)
            return null;
        if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() != 4 || item.EnumerateArray().Any(entry => entry.ValueKind != JsonValueKind.Number || !double.IsFinite(entry.GetDouble())))
            throw new ApiException(400, "SHOW_BOUNDS_INVALID", context + " must be [x1,y1,x2,y2] in mm.");
        var coordinates = item.EnumerateArray().Select(entry => MillimetersToCoord(entry.GetDouble())).ToArray();
        return [Math.Min(coordinates[0], coordinates[2]), Math.Min(coordinates[1], coordinates[3]), Math.Max(coordinates[0], coordinates[2]), Math.Max(coordinates[1], coordinates[3])];
    }

    private static int MillimetersToCoord(double millimeters)
    {
        var nanometers = Math.Round(millimeters * 1_000_000.0, MidpointRounding.AwayFromZero);
        if (nanometers is < long.MinValue or > long.MaxValue)
            throw new ApiException(400, "COORDINATE_OUT_OF_RANGE", "Bounds exceed AD26's signed 32-bit coordinate range.", new { millimeters });
        return NativeUnits.NanometersToCoord((long)nanometers);
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static int Clamp(long value) => (int)Math.Clamp(value, int.MinValue, int.MaxValue);
    private static double[] Millimetres(int[] bounds) => bounds.Select(NativeUnits.CoordToMillimeters).ToArray();

    private static List<T> Exactly<T>(List<T> matches, string selector) => matches.Count switch
    {
        1 => matches,
        0 => throw new ApiException(404, "SHOW_TARGET_NOT_FOUND", "No object matches the target " + selector + "."),
        _ => throw new ApiException(409, "SHOW_TARGET_AMBIGUOUS", "Several objects match the target " + selector + ".", new { match_count = matches.Count })
    };

    private static string RequiredString(JsonElement value, string name) => JsonFields.String(value, name) is { Length: > 0 } result ? result : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string? Empty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static object Foreground()
    {
        var window = GetForegroundWindow();
        _ = GetWindowThreadProcessId(window, out var processId);
        return new { hwnd = window.ToInt64().ToString("x"), process_id = (int)processId };
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
}
