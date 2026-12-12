using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using DXP;
using EDP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Typed AD26 read-back for PCB features whose state is otherwise hidden in dialogs.</summary>
internal static class PcbAdvancedActions
{
    /// <summary>The refusal hint of an id-less gloss selection: etch-placed route copper carries no UniqueId.</summary>
    internal const string GlossHint = "etch-placed route copper has no UniqueId: gloss it with managed_prefix + nets + id here, or pcb.routing.process.apply operation gloss/retrace with managed_prefix + nets (or route_id).";

    internal static object Maintain(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.maintenance.run params", "path", "expected_sha256", "operation", "selected_unique_ids", "managed_prefix", "nets", "id");
        using var profMaintain = Prof.Span("pcb.maintenance");
        JsonFields.Require(parameters, "path", "expected_sha256", "operation");
        var path = ServerConfig.Load().RequireAllowedPath(Required(parameters, "path"));
        var expected = Required(parameters, "expected_sha256");
        var before = Hash(path);
        if (!FileSha256.Matches(expected, before))
            throw new ApiException(409, "NATIVE_STATE_STALE", "PcbDoc file hash changed.", new
            {
                expected,
                actual = before
            });
        var operation = Required(parameters, "operation");
        if (operation == "teardrop-selected-pads")
            throw new ApiException(409, "USE_EXPLICIT_TEARDROP_TOPOLOGY", "AD26's registered teardrop command does not expose durable typed save/reopen state. Use pcb.teardrops.apply with reviewed native copper contours.");
        if (operation is not ("repour-all" or "reanalyze-nets" or "reset-error-markers" or "gloss-selected"))
            throw new ApiException(400, "PCB_MAINTENANCE_OPERATION_INVALID", operation);
        var selected = parameters.TryGetProperty("selected_unique_ids", out _) ? JsonFields.Strings(parameters, "selected_unique_ids") : [];
        if (parameters.TryGetProperty("managed_prefix", out _) || parameters.TryGetProperty("nets", out _) || parameters.TryGetProperty("id", out _))
        {
            // Etch-owned route copper has no UniqueId: gloss it by managed_prefix + nets through the governed router
            // run of pcb.routing.process.apply (candidate roots, ownership check, DRC delta, save/reopen, rollback).
            if (operation != "gloss-selected" || selected.Length > 0)
                throw new ApiException(400, "PCB_MAINTENANCE_OWNED_SCOPE_INVALID", "managed_prefix + nets + id select owned copper for gloss-selected only, never together with selected_unique_ids.");
            JsonFields.Require(parameters, "managed_prefix", "nets", "id");
            var owned = new System.Text.Json.Nodes.JsonObject { ["operation"] = "gloss" };
            foreach (var name in new[] { "path", "expected_sha256", "managed_prefix", "nets", "id" })
                owned[name] = System.Text.Json.Nodes.JsonNode.Parse(parameters.GetProperty(name).GetRawText());
            using var delegated = JsonDocument.Parse(owned.ToJsonString());
            return PcbInteractiveRouteActions.Run(client, delegated.RootElement, null, "pcb.maintenance.run");
        }
        if (operation is not ("repour-all" or "reanalyze-nets" or "reset-error-markers") && selected.Length == 0)
            throw new ApiException(400, "SELECTION_REQUIRED", operation, operation == "gloss-selected" ? new { hint = GlossHint } : null);
        JobProgress.Phase("Opening the PcbDoc");
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, path);   // CLOSEAUDIT1: a rollback reopens/re-shows an operator-open board
        IServerDocument document;
        using (Prof.Span("pcb.maintenance.open"))
        {
            document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
            DesignPcbStateActions.RequireWritablePcbDoc(client, path);
            if (document.GetModified())
                throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
            // BATCH-FIX23 (a), F22: open like pcb.copper.apply (no view). Only gloss runs on the current view;
            // reset-error-markers shows the document itself (PcbActions.ResetErrorMarkers). A view built in this
            // pass and closed by the save/reopen in the same pass faulted ADVPCB (BATCH-FIX18D).
            if (operation == "gloss-selected")
            {
                ForegroundLease.ShowDocument(client, document);
                document.Focus();
            }
        }
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        // Selection is remembered by UniqueId, never by primitive reference: the operation may replace primitives
        // (gloss rewrites tracks, a repour rebuilds polygon pieces) and the save/close/reopen frees the whole board,
        // so references taken before the operation are dangling afterwards. repour-all does not use the selection.
        var originallySelected = new HashSet<string>(StringComparer.Ordinal);
        var selectionChanged = false;
        if (MaintenanceSelection.Needed(operation))
        {
            JobProgress.Phase("Selecting the requested objects");
            HashSet<string> found;
            using (Prof.Span("pcb.maintenance.select"))
                found = SetSelection(board, path, new HashSet<string>(selected, StringComparer.Ordinal), originallySelected);
            selectionChanged = true;
            var missing = MaintenanceSelection.Missing(selected, found);
            if (missing.Length > 0)
            {
                using (Prof.Span("pcb.maintenance.restore_selection"))
                    SetSelection(board, path, originallySelected, null);
                throw new ApiException(404, "PCB_PRIMITIVE_NOT_FOUND", "Selected native UniqueIDs were not found.", new
                {
                    missing,
                    hint = operation == "gloss-selected" ? GlossHint : null
                });
            }
        }
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = Path.Combine(root, $"{Path.GetFileName(path)}.{DateTime.UtcNow:yyyyMMddHHmmssfff}.bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        int? removedViolations = null;
        List<JsonObject>? reanalyzeGeometry = null;
        try
        {
            if (operation == "repour-all")
            {
                JobProgress.Phase("Repouring all polygons");
                using (Prof.Span("pcb.repour_all"))
                    ((RT_PCB.IPCB_BoardEx2)(object)board).RepourAllPolygons();
            }
            else if (operation == "reanalyze-nets")
            {
                // Rebuilds every net's ratsnest connections from the current pads, vias and copper. A board whose
                // components were moved through their X/Y state keeps (and saves) connection lines at the old pad
                // positions until its nets are analysed again. REANALYZE1B: through the same geometry guard as every
                // write (PcbConnectionLines.AnalyzeKeepingGeometry), so re-analysing never moves copper as a side effect.
                JobProgress.Phase("Analysing all nets");
                reanalyzeGeometry = [];
                using (Prof.Span("pcb.reanalyze_nets"))
                    PcbConnectionLines.ReanalyzeAllNets(board, reanalyzeGeometry);
            }
            else if (operation == "reset-error-markers")
            {
                // What Altium's Tools > Reset Error Markers does: the native PCB:ResetAllErrorMarkers removes every
                // violation object itself (one path with DrcRows and PcbPreSave.Clear, SAVEREOPEN1C). An explicit
                // RemovePCBObject before the reset faulted in ADVPCB after a large DRC (SAVEREOPEN1B). The save below
                // is unconditional, so violations saved with the file leave it too; the count is re-read after reopen.
                JobProgress.Phase("Resetting error markers");
                using (Prof.Span("pcb.reset_error_markers"))
                    removedViolations = PcbActions.ResetViolations(client, path);
            }
            else
            {
                JobProgress.Phase("Running the PCB command on the selection");
                var command = "Gloss";
                var record = IClientHelper.GetServerRecordByName(client, "PCB") ?? throw new ApiException(503, "PCB_SERVER_RECORD_UNAVAILABLE", "PCB");
                if (!Enumerable.Range(0, record.GetCommandCount()).Select(index => IServerRecordHelper.GetCommand(record, index)?.GetOriginalId()).Contains(command, StringComparer.Ordinal))
                    throw new ApiException(409, "PCB_COMMAND_NOT_REGISTERED", command);
                var args = "";
                using (Prof.Span("pcb.maintenance.command"))
                    NativeProcessPolicy.Dispatch(client, "PCB:" + command, ref args, IClientHelper.GetCurrentView(client));
            }
            using (Prof.Span("pcb.maintenance.do_events"))
                System.Windows.Forms.Application.DoEvents();
            if (selectionChanged)
            {
                // Restore on the live board, before the save: a fresh walk, so primitives the command replaced are
                // never touched; the saved file keeps the user's own selection.
                JobProgress.Phase("Restoring the selection");
                using (Prof.Span("pcb.maintenance.restore_selection"))
                    SetSelection(board, path, originallySelected, null);
                selectionChanged = false;
            }
            JobProgress.Phase("Saving the PcbDoc");
            using (Prof.Span("pcb.maintenance.save"))
            {
                document.SetModified(true);
                PcbPreSave.Clear(document);
                { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            }
            JobProgress.Phase("Closing and reopening the PcbDoc");
            using (Prof.Span("pcb.maintenance.close"))
                Close(client, path);
            using (Prof.Span("pcb.maintenance.reopen"))
                if (IClientHelper.OpenDocument(client, "PCB", path) is null)
                    throw new ApiException(422, "PCBDOC_REOPEN_FAILED", path);
            var after = Hash(path);
            return new
            {
                status = "applied",
                operation,
                path,
                backup,
                before_sha256 = before,
                after_sha256 = after,
                changed = !before.Equals(after, StringComparison.OrdinalIgnoreCase),
                selected_unique_ids = selected,
                removed_violation_count = removedViolations,
                reanalyze_geometry = reanalyzeGeometry is null ? null : PcbConnectionLines.GeometryJson(reanalyzeGeometry),
                warnings = reanalyzeGeometry is null ? [] : PcbConnectionLines.Warnings(reanalyzeGeometry),
                remaining_violation_count = operation == "reset-error-markers" ? PcbRuleActions.ObjectsOfKind(PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path), AltiumEnum.Value<PCB.TObjectId>("eViolationObject")).Length : (int?)null,
                authority = operation == "reset-error-markers" ? "AD26 PCB:ResetAllErrorMarkers (removes every eViolationObject), safe-save/close/reopen, violation count re-read" : operation == "repour-all" ? "AD26 IPCB_BoardEx2.RepourAllPolygons plus safe-save/close/reopen" : operation == "reanalyze-nets" ? "AD26 IPCB_Board.AnalyzeNet for every net under the copper geometry guard (restore + re-read) plus safe-save/close/reopen" : "installed AD26 PCB server command plus exact native selection and safe-save/close/reopen"
            };
        }
        catch (Exception error) { var reloaded = true; var rollbackVerified = true; /* CLOSEAUDIT6: ROLLBACKVERIFY pattern */ try { Close(client, path); File.Copy(backup, path, true); reloaded &= priorDoc.ReloadRestored(client); priorDoc.Settle(client); rollbackVerified &= priorDoc.RollbackVerified(client, reloaded); } catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "PCB maintenance failed and rollback failed.", new { error = error.Message, rollback = rollback.Message, backup }); } var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup); /* CLOSEAUDIT6D */ throw new ApiException(422, "PCB_MAINTENANCE_ROLLED_BACK", "PCB maintenance failed; original file restored.", new { backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup), rollback_verified = rollbackVerified, reloaded, operation, error = error.Message, backup }); }
    }

    /// <summary>One fresh walk of the live board: selects exactly the objects whose UniqueId is in <paramref name="choose"/>,
    /// records the previously selected UniqueIds in <paramref name="before"/> when given, and returns the chosen ids found.</summary>
    internal static HashSet<string> SetSelection(PCB.IPCB_Board board, string path, IReadOnlySet<string> choose, HashSet<string>? before)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", path);
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                // Route copper often has no UniqueId: an empty id is never recorded or matched, so a restore cannot
                // select every id-less primitive (they end up deselected instead).
                var id = primitive.GetState_UniqueId();
                var hasId = !string.IsNullOrEmpty(id);
                var selectedNow = primitive.GetState_Selected();
                if (before is not null && selectedNow && hasId)
                    before.Add(id);
                var want = hasId && choose.Contains(id);
                if (want)
                    found.Add(id);
                if (want != selectedNow)
                    primitive.SetState_Selected(want);
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return found;
    }
    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.advanced.inspect params", "path", "project_path", "artifact_path", "sample_limit", "net_constraints", "differential_constraints");
        var path = ServerConfig.Load().RequireAllowedPath(Required(parameters, "path"));
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var limit = JsonFields.Int(parameters, "sample_limit", 1000);
        if (limit < 1 || limit > 10000)
            throw new ApiException(400, "SAMPLE_LIMIT_INVALID", "sample_limit must be 1..10000.");
        var pads = new List<object>();
        var vias = new List<object>();
        var polygons = new List<object>();
        var bodies = new List<object>();
        var components = new List<object>();
        var nets = new List<object>();
        var differentialPairs = new List<object>();
        var fromTos = new List<object>();
        var nativeNets = new List<PCB.IPCB_Net>();
        var packageByNet = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var delayByNet = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", path);
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                var type = ((PCB.TObjectId)primitive.Internal_GetState_ObjectID()).ToString();
                counts[type] = counts.GetValueOrDefault(type) + 1;
                var id = primitive.GetState_UniqueId();
                switch (AltiumEnum.NameOf((PCB.TObjectId)primitive.Internal_GetState_ObjectID()))
                {
                    case "ePadObject":
                        var pad = (PCB.IPCB_Pad)primitive;
                        var rawPad = (RT_PCB.IPCB_Pad2)(object)pad;
                        var packageLength = rawPad.GetState_PinPackageLength();
                        var propagationDelay = ((RT_PCB.IPCB_PrimDelay)(object)primitive).GetState_PropagationDelay();
                        var padNet = pad.GetState_Net()?.GetState_Name();
                        if (!string.IsNullOrWhiteSpace(padNet))
                        {
                            packageByNet[padNet] = packageByNet.GetValueOrDefault(padNet) + NativeUnits.CoordToMillimeters(packageLength);
                            delayByNet[padNet] = delayByNet.GetValueOrDefault(padNet) + propagationDelay;
                        }
                        if (pads.Count < limit)
                        {
                            var owner = pad.Internal_GetState_Component() as PCB.IPCB_Component;
                            pads.Add(new
                            {
                                unique_id = id,
                                unique_id_reason = RoomActions.UniqueIdReason(id),
                                ownership_index = primitive.GetState_UnionIndex(),
                                name = pad.GetState_Name(),
                                component_designator = owner?.GetState_SourceDesignator(),
                                net = padNet,
                                rotation_deg = pad.GetState_Rotation(),
                                mode = pad.Internal_GetState_Mode().ToString(),
                                plated = pad.GetState_Plated(),
                                is_pad_stack = pad.IsPadStack(),
                                hole_size_mm = NativeUnits.CoordToMillimeters(pad.GetState_HoleSize()),
                                hole_width_mm = NativeUnits.CoordToMillimeters(pad.GetState_HoleWidth()),
                                hole_rotation_deg = pad.GetState_HoleRotation(),
                                drill_type = pad.Internal_GetState_DrillType().ToString(),
                                hole_type = pad.Internal_GetState_HoleType().ToString(),
                                top_size_mm = new[] { NativeUnits.CoordToMillimeters(pad.GetState_TopXSize()), NativeUnits.CoordToMillimeters(pad.GetState_TopYSize()) },
                                mid_size_mm = new[] { NativeUnits.CoordToMillimeters(pad.GetState_MidXSize()), NativeUnits.CoordToMillimeters(pad.GetState_MidYSize()) },
                                bottom_size_mm = new[] { NativeUnits.CoordToMillimeters(pad.GetState_BotXSize()), NativeUnits.CoordToMillimeters(pad.GetState_BotYSize()) },
                                hole_tolerance_mm = HoleTolerance(pad.GetState_HoleNegativeTolerance(), pad.GetState_HolePositiveTolerance()),
                                hole_tolerance_reason = HoleToleranceReason(pad.GetState_HoleNegativeTolerance(), pad.GetState_HolePositiveTolerance()),
                                pin_package_length_mm = NativeUnits.CoordToMillimeters(packageLength),
                                propagation_delay = propagationDelay
                            });
                        }
                        break;
                    case "eViaObject" when vias.Count < limit:
                        var via = (PCB.IPCB_Via)primitive;
                        vias.Add(new
                        {
                            unique_id = id,
                            unique_id_reason = RoomActions.UniqueIdReason(id),
                            stable_id = RoomActions.StableId(primitive),
                            ownership_index = primitive.GetState_UnionIndex(),
                            diameter_mm = NativeUnits.CoordToMillimeters(via.GetState_Size()),
                            hole_size_mm = NativeUnits.CoordToMillimeters(via.GetState_HoleSize()),
                            height_mm = NativeUnits.CoordToMillimeters(via.GetState_Height()),
                            low_layer = RoomActions.ViaLayerName(board, PCB.IPCB_ViaHelper.GetState_LowLayer(via)),
                            high_layer = RoomActions.ViaLayerName(board, PCB.IPCB_ViaHelper.GetState_HighLayer(via)),
                            hole_tolerance_mm = HoleTolerance(via.GetState_HoleNegativeTolerance(), via.GetState_HolePositiveTolerance()),
                            hole_tolerance_reason = HoleToleranceReason(via.GetState_HoleNegativeTolerance(), via.GetState_HolePositiveTolerance()),
                            counter_hole = via.IsCounterHole()
                        });
                        break;
                    case "ePolyObject" when polygons.Count < limit:
                        var polygon = (PCB.IPCB_Polygon)primitive;
                        polygons.Add(new
                        {
                            unique_id = id,
                            unique_id_reason = RoomActions.UniqueIdReason(id),
                            stable_id = RoomActions.StableId(primitive),
                            ownership_index = primitive.GetState_UnionIndex(),
                            name = polygon.GetState_Name(),
                            pour_index = polygon.GetState_PourIndex(),
                            poured = polygon.GetState_Poured(),
                            copper_invalid = polygon.GetState_CopperPourInvalid(),
                            in_repour = polygon.GetState_InRepour(),
                            area_mm2 = NativeUnits.CoordAreaToSquareMillimeters((long)Math.Round(polygon.GetState_AreaSize())),
                            remove_dead = polygon.GetState_RemoveDead(),
                            priority_authority = "native pour_index"
                        });
                        break;
                    case "eComponentBodyObject" when bodies.Count < limit:
                        var body = (PCB.IPCB_ComponentBody)primitive;
                        bodies.Add(new
                        {
                            unique_id = id,
                            unique_id_reason = RoomActions.UniqueIdReason(id),
                            ownership_index = primitive.GetState_UnionIndex(),
                            unique_name = body.UniqueName(),
                            standoff_height_mm = NativeUnits.CoordToMillimeters(body.GetStandoffHeight()),
                            overall_height_mm = NativeUnits.CoordToMillimeters(body.GetOverallHeight()),
                            projection = body.Internal_GetBodyProjection().ToString(),
                            color_3d = body.GetBodyColor3D(),
                            opacity_3d = body.GetBodyOpacity3D(),
                            model_has_changed = body.GetState_ModelHasChanged(),
                            override_color = body.GetOverrideColor()
                        });
                        break;
                    case "eComponentObject" when components.Count < limit:
                        var component = (PCB.IPCB_Component)primitive;
                        components.Add(new
                        {
                            unique_id = id,
                            unique_id_reason = RoomActions.UniqueIdReason(id),
                            ownership_index = primitive.GetState_UnionIndex(),
                            designator = component.GetState_SourceDesignator(),
                            height_mm = NativeUnits.CoordToMillimeters(component.GetState_Height()),
                            model_hash = component.GetState_ModelHash(),
                            default_model = component.GetState_DefaultPCB3DModel(),
                            flipped = component.GetState_FlippedOnLayer()
                        });
                        break;
                    case "eNetObject" when nativeNets.Count < limit:
                        nativeNets.Add((PCB.IPCB_Net)primitive);
                        break;
                    case "eDifferentialPairObject" when differentialPairs.Count < limit:
                        var pair = (PCB.IPCB_DifferentialPair)primitive;
                        var rawPair = (RT_PCB.IPCB_DifferentialPair)(object)pair;
                        var positive = rawPair.GetState_PositiveNet();
                        var negative = rawPair.GetState_NegativeNet();
                        differentialPairs.Add(new
                        {
                            unique_id = id,
                            unique_id_reason = RoomActions.UniqueIdReason(id),
                            ownership_index = primitive.GetState_UnionIndex(),
                            name = pair.GetState_Name(),
                            positive_net = positive?.GetState_Name(),
                            negative_net = negative?.GetState_Name(),
                            positive_routed_length_mm = positive is null ? null : (double?)NativeUnits.CoordToMillimeters(positive.GetState_RoutedLength()),
                            negative_routed_length_mm = negative is null ? null : (double?)NativeUnits.CoordToMillimeters(negative.GetState_RoutedLength())
                        });
                        break;
                    case "eFromToObject" when fromTos.Count < limit:
                        var fromTo = (RT_PCB.IPCB_FromTo)(object)primitive;
                        var from = fromTo.GetFromPad();
                        var to = fromTo.GetToPad();
                        fromTos.Add(new
                        {
                            unique_id = id,
                            unique_id_reason = RoomActions.UniqueIdReason(id),
                            ownership_index = primitive.GetState_UnionIndex(),
                            net_name = fromTo.GetState_NetName(),
                            from_pad = from?.GetState_Name(),
                            from_pad_unique_id = from?.GetState_UniqueId(),
                            to_pad = to?.GetState_Name(),
                            to_pad_unique_id = to?.GetState_UniqueId(),
                            routed_length_mm = NativeUnits.CoordToMillimeters(fromTo.GetState_RoutedLength())
                        });
                        break;
                }
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        foreach (var net in nativeNets)
        {
            var netName = net.GetState_Name();
            // Live 2026-12-03 (4-layer test board, fresh open): RoutedLength is identical before and after a connectivity refresh
            // (139 nets, 1277.127 mm total both times), so no ConnectivelyValidateNets is needed here.
            var routed = NativeUnits.CoordToMillimeters(net.GetState_RoutedLength());
            nets.Add(new
            {
                unique_id = net.GetState_UniqueId(),
                unique_id_reason = RoomActions.UniqueIdReason(net.GetState_UniqueId()),
                ownership_index = net.GetState_UnionIndex(),
                name = netName,
                routed_length_mm = routed,
                pin_package_length_mm = packageByNet.GetValueOrDefault(netName),
                total_electrical_length_mm = routed + packageByNet.GetValueOrDefault(netName),
                pin_propagation_delay = delayByNet.GetValueOrDefault(netName)
            });
        }
        var xsignalClasses = XSignalClasses(parameters, fromTos);
        var outline = PCB.IPCB_BoardHelper.GetState_BoardOutline(board);
        var options = PCB.IPCB_ServerInterfaceHelper.GetState_SystemOptions(server);
        var findings = RoutingFindings(parameters, nets, differentialPairs);
        var result = new
        {
            schema = "org.etch.pcb-native-advanced",
            version = "2.0.0",
            path,
            sha256 = Hash(path),
            board_origin_nm = RoomActions.BoardOriginNm(board),
            rigid_flex_advanced = (board as PCB.IPCB_BoardEx2)?.GetState_RigidFlexAdvanced(),
            bending_line_count = outline?.GetState_BendingLinesCount() ?? 0,
            drill_layer_pair_count = board.GetState_DrillLayerPairsCount(),
            polygon_repour_mode = options is null ? null : PCB.IPCB_SystemOptionsHelper.GetState_PolygonRepour(options).ToString(),
            object_counts = counts,
            pads,
            vias,
            polygons,
            component_bodies = bodies,
            components,
            nets,
            differential_pairs = differentialPairs,
            from_tos = fromTos,
            xsignal_classes = xsignalClasses,
            routing_findings = findings,
            routing_passed = findings.Length == 0,
            truncated = new
            {
                pads = counts.GetValueOrDefault(AltiumEnum.Value<PCB.TObjectId>("ePadObject").ToString()) > pads.Count,
                vias = counts.GetValueOrDefault(AltiumEnum.Value<PCB.TObjectId>("eViaObject").ToString()) > vias.Count,
                polygons = counts.GetValueOrDefault(AltiumEnum.Value<PCB.TObjectId>("ePolyObject").ToString()) > polygons.Count,
                bodies = counts.GetValueOrDefault(AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject").ToString()) > bodies.Count,
                components = counts.GetValueOrDefault(AltiumEnum.Value<PCB.TObjectId>("eComponentObject").ToString()) > components.Count,
                nets = counts.GetValueOrDefault(AltiumEnum.Value<PCB.TObjectId>("eNetObject").ToString()) > nets.Count,
                differential_pairs = counts.GetValueOrDefault(AltiumEnum.Value<PCB.TObjectId>("eDifferentialPairObject").ToString()) > differentialPairs.Count,
                from_tos = counts.GetValueOrDefault(AltiumEnum.Value<PCB.TObjectId>("eFromToObject").ToString()) > fromTos.Count
            },
            authority = "AD26 typed IPCB board primitives, FromTo topology and compiled IxSignalClass membership; no geometry inference"
        };
        return InspectionArtifacts.Complete(parameters, result);
    }
    /// <summary>AD26 stores an unset hole tolerance as a coordinate sentinel: int.MaxValue is seen live (test-board, 1290 pads/vias);
    /// int.MinValue and -int.MaxValue are the plausible negative-side forms. None is a real (+-5454.6 mm) tolerance.</summary>
    internal const int UnsetHoleTolerance = int.MaxValue;
    internal static bool IsUnsetHoleTolerance(int value) => value is UnsetHoleTolerance or int.MinValue or -int.MaxValue;
    private static double?[] HoleTolerance(int negative, int positive) => [IsUnsetHoleTolerance(negative) ? null : NativeUnits.CoordToMillimeters(negative), IsUnsetHoleTolerance(positive) ? null : NativeUnits.CoordToMillimeters(positive)];
    private static string? HoleToleranceReason(int negative, int positive) => IsUnsetHoleTolerance(negative) || IsUnsetHoleTolerance(positive) ? "unset" : null;
    private static object[] XSignalClasses(JsonElement parameters, List<object> fromTos)
    {
        if (JsonFields.String(parameters, "project_path") is not string projectPath)
            return [];
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        if (project.DM_NeedsCompile())
        {
            project.DM_ClearViolations();
            if (!WorkspaceActions.CompileLeased(project))
                throw new ApiException(422, "PROJECT_COMPILE_FAILED", "Project compilation failed before xSignal inspection.");
        }
        var flattened = IProjectHelper.DM_DocumentFlattened(project) ?? throw new ApiException(422, "FLATTENED_DOCUMENT_UNAVAILABLE", "");
        var document = (RT_Workspace.IDocument)(object)flattened;
        var native = fromTos.Select(v => JsonSerializer.SerializeToElement(v, JsonOptions.Default)).ToArray();
        var result = new List<object>();
        for (var i = 0; i < document.DM_xSignalClassesCount(); i++)
        {
            var cls = document.DM_xSignalClass(i);
            if (cls is null)
                continue;
            var members = Enumerable.Range(0, cls.DM_MemberCount()).Select(index => cls.DM_Members(index)).Where(value => value is not null).Select(value => value!.ToString() ?? "").ToArray();
            var topology = native.Where(item => members.Contains(item.GetProperty("unique_id").GetString() ?? "", StringComparer.OrdinalIgnoreCase) || members.Contains(item.GetProperty("net_name").GetString() ?? "", StringComparer.OrdinalIgnoreCase)).Select(item => item.Clone()).ToArray();
            var matched = topology.SelectMany(item => new[] { item.GetProperty("unique_id").GetString() ?? "", item.GetProperty("net_name").GetString() ?? "" }).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unmatched = members.Where(member => !matched.Contains(member)).OrderBy(v => v, StringComparer.OrdinalIgnoreCase).ToArray();
            result.Add(new
            {
                name = cls.DM_Name(),
                member_count = cls.DM_MemberCount(),
                members,
                from_to_topology = topology,
                topology_match_count = topology.Length,
                unmatched_members = unmatched,
                topology_complete = unmatched.Length == 0,
                match_authority = "exact compiled xSignal member string to native FromTo UniqueID or net name"
            });
        }
        return [.. result];
    }
    private static object[] RoutingFindings(JsonElement parameters, List<object> nets, List<object> pairs)
    {
        var findings = new List<object>();
        var netJson = nets.Select(v => JsonSerializer.SerializeToElement(v, JsonOptions.Default)).ToDictionary(v => v.GetProperty("name").GetString() ?? "", StringComparer.OrdinalIgnoreCase);
        if (parameters.TryGetProperty("net_constraints", out var constraints))
        {
            if (constraints.ValueKind != JsonValueKind.Array)
                throw new ApiException(400, "INVALID_FIELD_TYPE", "net_constraints must be an array.");
            foreach (var rule in constraints.EnumerateArray())
            {
                JsonFields.Only(rule, "net constraint", "name", "min_mm", "max_mm", "target_mm", "tolerance_mm");
                var name = Required(rule, "name");
                if (!netJson.TryGetValue(name, out var net))
                {
                    findings.Add(new
                    {
                        code = "ROUTING_NET_NOT_FOUND",
                        name
                    });
                    continue;
                }
                var length = net.GetProperty("total_electrical_length_mm").GetDouble();
                var min = rule.TryGetProperty("target_mm", out var target) ? target.GetDouble() - JsonFields.Double(rule, "tolerance_mm", 0) : JsonFields.Double(rule, "min_mm", double.NegativeInfinity);
                var max = rule.TryGetProperty("target_mm", out target) ? target.GetDouble() + JsonFields.Double(rule, "tolerance_mm", 0) : JsonFields.Double(rule, "max_mm", double.PositiveInfinity);
                if (length < min || length > max)
                    findings.Add(new
                    {
                        code = "ROUTING_LENGTH_OUT_OF_RANGE",
                        name,
                        length_mm = length,
                        min_mm = min,
                        max_mm = max
                    });
            }
        }
        var pairJson = pairs.Select(v => JsonSerializer.SerializeToElement(v, JsonOptions.Default)).ToDictionary(v => v.GetProperty("name").GetString() ?? "", StringComparer.OrdinalIgnoreCase);
        if (parameters.TryGetProperty("differential_constraints", out var differential))
        {
            if (differential.ValueKind != JsonValueKind.Array)
                throw new ApiException(400, "INVALID_FIELD_TYPE", "differential_constraints must be an array.");
            foreach (var rule in differential.EnumerateArray())
            {
                JsonFields.Only(rule, "differential constraint", "name", "max_skew_mm");
                var name = Required(rule, "name");
                if (!pairJson.TryGetValue(name, out var pair))
                {
                    findings.Add(new
                    {
                        code = "DIFFERENTIAL_PAIR_NOT_FOUND",
                        name
                    });
                    continue;
                }
                var positive = pair.GetProperty("positive_routed_length_mm").GetDouble();
                var negative = pair.GetProperty("negative_routed_length_mm").GetDouble();
                var skew = Math.Abs(positive - negative);
                var max = JsonFields.Double(rule, "max_skew_mm", 0);
                if (skew > max)
                    findings.Add(new
                    {
                        code = "DIFFERENTIAL_SKEW_EXCEEDED",
                        name,
                        skew_mm = skew,
                        max_skew_mm = max
                    });
            }
        }
        return [.. findings];
    }

    internal static object ValidateMechanical(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.mechanical.validate params", "path", "artifact_path", "report_path", "require_models", "require_height_rules", "require_clearance_rules");
        JsonFields.Require(parameters, "path", "report_path");
        var inspectParams = new Dictionary<string, object?> { { "path", Required(parameters, "path") }, { "sample_limit", 10000 } };
        var inspection = Inspect(client, JsonSerializer.SerializeToElement(inspectParams, JsonOptions.Default));
        var data = JsonSerializer.SerializeToElement(inspection, JsonOptions.Default);
        var report = Required(parameters, "report_path");
        var drc = PcbActions.RunDrc(client, JsonSerializer.SerializeToElement(new
        {
            path = Required(parameters, "path"),
            report_path = report
        }, JsonOptions.Default));
        var bodies = data.TryGetProperty("component_bodies", out var bodyValues) ? bodyValues.GetArrayLength() : 0;
        var components = data.TryGetProperty("components", out var componentValues) ? componentValues.GetArrayLength() : 0;
        var rules = PcbActions.Inspect(client, JsonSerializer.SerializeToElement(new
        {
            path = Required(parameters, "path")
        }, JsonOptions.Default));
        var ruleData = JsonSerializer.SerializeToElement(rules, JsonOptions.Default);
        var ruleKinds = ruleData.TryGetProperty("rules", out var rv) ? rv.EnumerateArray().Select(value => value.TryGetProperty("rule_kind", out var kind) && kind.TryGetInt32(out var number) ? number : -1).ToArray() : [];
        var findings = new List<object>();
        if (JsonFields.Bool(parameters, "require_models", true) && bodies < components)
            findings.Add(new
            {
                code = "MISSING_NATIVE_3D_BODIES",
                component_count = components,
                body_count = bodies
            });
        if (JsonFields.Bool(parameters, "require_height_rules", true) && !ruleKinds.Contains((int)AltiumEnum.Value<PCB.TRuleKind>("eRule_MaxMinHeight")))
            findings.Add(new
            {
                code = "MISSING_NATIVE_HEIGHT_RULE"
            });
        if (JsonFields.Bool(parameters, "require_clearance_rules", true) && !ruleKinds.Contains((int)AltiumEnum.Value<PCB.TRuleKind>("eRule_ComponentClearance")))
            findings.Add(new
            {
                code = "MISSING_NATIVE_COMPONENT_CLEARANCE_RULE"
            });
        var drcData = JsonSerializer.SerializeToElement(drc, JsonOptions.Default);
        if (!drcData.TryGetProperty("drc_passed", out var drcPassed) || !drcPassed.GetBoolean())
            findings.Add(new
            {
                code = "NATIVE_DRC_FAILED",
                detail = "See the hash-bound Altium DRC report."
            });
        // C3 §5.4: collision authority comes from the pcb.drc kind-24 pass, never from rule presence.
        var collision = drcData.TryGetProperty("collision", out var collisionValue) && collisionValue.ValueKind == JsonValueKind.Object ? collisionValue : (JsonElement?)null;
        var kindChecked = collision is { } checkedBlock && checkedBlock.TryGetProperty("kind_checked", out var kindValue) && kindValue.ValueKind == JsonValueKind.True;
        if (!kindChecked)
            findings.Add(new
            {
                code = "NATIVE_COLLISION_KIND_NOT_CHECKED",
                reason = collision is { } skipped && skipped.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String ? reason.GetString() : "pcb.drc returned no collision pass",
                detail = "Native batch DRC Component Clearance (kind 24) did not run; no collision verdict exists."
            });
        else
        {
            foreach (var row in collision!.Value.GetProperty("violations").EnumerateArray())
                findings.Add(new
                {
                    code = "NATIVE_COMPONENT_COLLISION",
                    first = row.TryGetProperty("first", out var first) ? first.Clone() : (JsonElement?)null,
                    second = row.TryGetProperty("second", out var second) ? second.Clone() : (JsonElement?)null,
                    rule = row.TryGetProperty("rule", out var rule) ? rule.Clone() : (JsonElement?)null,
                    descriptor = row.TryGetProperty("descriptor", out var descriptor) ? descriptor.GetString() : null
                });
            if (collision.Value.TryGetProperty("truncated", out var truncated) && truncated.ValueKind == JsonValueKind.True)
                findings.Add(new
                {
                    code = "NATIVE_COLLISION_TRUNCATED",
                    max_violations = collision.Value.GetProperty("max_violations").GetInt32()
                });
        }
        var result = new
        {
            status = findings.Count == 0 ? "passed" : "failed",
            passed = findings.Count == 0,
            findings,
            inspection,
            drc,
            required_3d_views = new[] { "top", "front", "right", "isometric" },
            collision_authority = kindChecked
                ? "Altium native batch DRC Component Clearance (kind 24) pass of pcb.drc (dedicated rule set, in-memory options) plus height DRC; multi-view native editor review remains mandatory for STEP alignment and enclosure intent"
                : null
        };
        return InspectionArtifacts.Complete(parameters, result);
    }

    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static void Close(IClient client, string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            if (document is null)
                return;
            ForegroundLease.CloseDocument(client, document);
            Thread.Sleep(50);
        }
        throw new ApiException(422, "PCBDOC_CLOSE_FAILED", path);
    }
    private static object? TryInvoke(object target, string method)
    {
        try
        {
            return target.GetType().InvokeMember(method, System.Reflection.BindingFlags.InvokeMethod, null, target, null);
        }
        catch { return null; }
    }
    private static void InvokeRequired(object target, string method)
    {
        try
        {
            target.GetType().InvokeMember(method, System.Reflection.BindingFlags.InvokeMethod, null, target, null);
        }
        catch (Exception error) { throw new ApiException(422, "AD26_SDK_METHOD_UNAVAILABLE", $"Required native method {method} is unavailable.", new { method, error = error.Message }); }
    }
}

internal static class PcbPadNetExtensions
{
    internal static PCB.IPCB_Net? GetState_Net(this PCB.IPCB_Pad pad) => ((PCB.IPCB_Primitive)pad).Internal_GetState_Net() as PCB.IPCB_Net;
}
