using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>
/// The Altium side of the enclosure (MCAD) loop. <c>pcb.mcad.inspect</c> reads what a mechanical
/// tool needs: board origin and thickness, the outline contour (lines and arcs), board cutouts,
/// every drilled pad (mounting and component holes), component placement with height and bounds,
/// and keepouts. <c>pcb.mcad.apply</c> writes what comes back from the mechanical side: the
/// outline, board cutouts, free-pad mounting holes and keepout regions. Objects written by apply
/// are mcad-owned: a union index in the 0x6D43xxxx range ("mC") plus the exchange id as the
/// object name (native unique ids of regions do not survive save/reopen). A section present in
/// the request replaces exactly the mcad-owned objects of that kind and never touches
/// ECAD-authored ones. All coordinates are
/// native absolute nanometres; the client converts to the exchange frame.
/// </summary>
internal static class McadActions
{
    private const int Tag = 0x6D430000;

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        using var profAction = Prof.Span("mcad.inspect");
        JsonFields.Only(parameters, "pcb.mcad.inspect params", "path", "include_vias");
        var path = OpenPath(client, parameters, "pcb.mcad.inspect");
        var board = Board(path);
        var includeVias = JsonFields.Bool(parameters, "include_vias", false);
        var objects = PcbRuleActions.Objects(board);
        var holes = new List<object>();
        var components = new List<object>();
        var cutouts = new List<object>();
        // Shared with pcb.copper.inspect: a board-cutout-kind region that is one of the board's planning regions is the board shape, not a hole.
        var cutoutNotes = new JsonArray();
        var boardRegions = PcbCopperActions.BoardRegionIdentities(board, cutoutNotes);
        var excludedCutouts = new List<object>();
        var outlineRaw = new Lazy<JsonObject>(() => PcbCopperActions.OutlineRaw(board));
        foreach (var value in objects)
        {
            switch (AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()))
            {
                case "ePadObject":
                    var pad = (PCB.IPCB_Pad)value;
                    if (pad.GetState_HoleSize() <= 0)
                        break;
                    var owner = pad.Internal_GetState_Component() as PCB.IPCB_Component;
                    holes.Add(new
                    {
                        unique_id = ExchangeId(pad, "hole"),
                        owner = IsMcad(pad) ? "mcad" : "ecad",
                        kind = owner is null ? "free-pad" : "component-pad",
                        designator = owner is null ? null : PCB.IPCB_ComponentHelper.GetState_Name(owner)?.GetState_Text(),
                        pad = pad.GetState_Name() ?? "",
                        net = pad.GetState_Net()?.GetState_Name(),
                        at_nm = Point(pad.GetState_XLocation(), pad.GetState_YLocation()),
                        hole_nm = NativeUnits.CoordToNanometers(pad.GetState_HoleSize()),
                        slot_length_nm = (int)pad.Internal_GetState_HoleType() == 2 ? NativeUnits.CoordToNanometers(pad.GetState_HoleWidth()) : (long?)null,
                        hole_rotation_deg = pad.GetState_HoleRotation(),
                        hole_type = (int)pad.Internal_GetState_HoleType(),
                        plated = pad.GetState_Plated(),
                        pad_nm = NativeUnits.CoordToNanometers(Math.Max(pad.GetState_TopXSize(), pad.GetState_TopYSize()))
                    });
                    break;
                case "eViaObject" when includeVias:
                    var via = (PCB.IPCB_Via)value;
                    holes.Add(new
                    {
                        unique_id = via.GetState_UniqueId() ?? "",
                        owner = "ecad",
                        kind = "via",
                        net = RoomActions.NetName(via),
                        at_nm = Point(via.GetState_XLocation(), via.GetState_YLocation()),
                        hole_nm = NativeUnits.CoordToNanometers(via.GetState_HoleSize()),
                        plated = true,
                        pad_nm = NativeUnits.CoordToNanometers(via.GetState_Size())
                    });
                    break;
                case "eComponentObject":
                    var component = (PCB.IPCB_Component)value;
                    var row = PcbMirrorActions.Component(component);
                    var (x1, y1, x2, y2) = FootprintBounds(component);
                    row["footprint"] = component.GetState_Pattern() ?? "";
                    row["height_nm"] = NativeUnits.CoordToNanometers(component.GetState_Height());
                    row["bounds_nm"] = new JsonArray(NativeUnits.CoordToNanometers(x1), NativeUnits.CoordToNanometers(y1),
                        NativeUnits.CoordToNanometers(x2), NativeUnits.CoordToNanometers(y2));
                    components.Add(row);
                    break;
                case "eRegionObject" when PCB.IPCB_RegionHelper.GetState_Kind((PCB.IPCB_Region)value) == AltiumEnum.Value<PCB.TRegionKind>("eRegionKind_BoardCutout"):
                {
                    // Same predicate as pcb.copper.inspect (identity OR outline-sized bbox + >= 99 % area): the board shape is never a cutout.
                    var cutout = new { unique_id = ExchangeId(value, "cutout"), owner = IsMcad(value) ? "mcad" : "ecad", detail = RoomActions.PrimitiveDetail(board, value) };
                    if (PcbCopperActions.PhantomReason(board, (PCB.IPCB_Region)value, boardRegions, outlineRaw.Value) is { } phantom)
                        excludedCutouts.Add(new { cutout.unique_id, cutout.owner, cutout.detail, reason = phantom });
                    else
                        cutouts.Add(cutout);
                    break;
                }
            }
        }
        var keepouts = objects.Where(PcbKeepoutState.IsKeepout).Select(value =>
        {
            var snapshot = PcbKeepoutState.Snapshot(board, value);
            snapshot["owner"] = IsMcad(value) ? "mcad" : "ecad";
            snapshot["unique_id"] = ExchangeId(value, "keepout");
            return snapshot;
        }).ToArray();
        var stackup = JsonSerializer.SerializeToElement(PcbStackupActions.Specs(board), JsonOptions.Default);
        long thickness = 0;
        foreach (var layer in stackup.EnumerateArray())
        {
            if (layer.TryGetProperty("copper_thickness_nm", out var copper) && copper.ValueKind == JsonValueKind.Number)
                thickness += copper.GetInt64();
            if (layer.TryGetProperty("dielectric", out var dielectric) && dielectric.ValueKind == JsonValueKind.Object)
                thickness += dielectric.GetProperty("height_nm").GetInt64();
        }
        return new
        {
            schema = "org.etch.mcad-board-native",
            version = "1.0.0",
            path,
            sha256 = Sha256(path),
            origin_nm = Point(board.GetState_XOrigin(), board.GetState_YOrigin()),
            thickness_nm = thickness,
            outline = PcbMirrorActions.Outline(board),
            height_zones = HeightZones(board),
            cutouts,
            excluded_cutouts = excludedCutouts,
            excluded_cutouts_reason = "board-cutout-kind regions that are the board shape (shared CopperGeometryCore.PhantomCutoutReason, as pcb.copper.inspect): one of the board's planning regions (IPCB_BoardEx.BoardRegionManager, COM identity), or bounding box equal to the outline and >= 99 % of its area; each row states its reason",
            cutout_notes = cutoutNotes,
            holes,
            components,
            keepouts,
            authority = "typed native board outline, regions, pads, components and keepout primitives"
        };
    }

    /// <summary>
    /// <c>pcb.mcad.export_step</c>: run the ExportSTEP outputer of an OutJob attached to the project,
    /// with a per-run configuration override (its own ExportSTEPView record with all pad holes
    /// included; verified 2026-09-27: 487 -> 527 cylindrical faces on NodeMCU) through Altium's own
    /// <c>IWSM_Outputer.DM_Generate_OutputFilesTo</c>. The OutJob file is not changed.
    /// </summary>
    internal static object ExportStep(IClient client, JsonElement parameters)
    {
        using var profAction = Prof.Span("mcad.export_step");
        JsonFields.Only(parameters, "pcb.mcad.export_step params", "project_path", "outjob_path", "output_directory", "overrides");
        var project = WorkspaceActions.ResolveProject(parameters);
        var config = ServerConfig.Load();
        var outjobPath = config.RequireAllowedPath(JsonFields.String(parameters, "outjob_path") ?? throw new ApiException(400, "OUTJOB_PATH_REQUIRED", ""));
        var outputDirectory = config.RequireAllowedPath(JsonFields.String(parameters, "output_directory") ?? throw new ApiException(400, "OUTPUT_DIRECTORY_REQUIRED", ""));
        var requestedOverrides = JsonFields.String(parameters, "overrides");
        // The outputer opens the project's PcbDoc (and may touch its other documents).
        AutomationModule.LeaseDocumentPaths(Enumerable.Range(0, project.DM_LogicalDocumentCount())
            .Select(index => EDP.IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath())
            .Append(project.DM_ProjectFullPath()).Append(outjobPath)
            .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path)).Select(path => path!).ToArray());
        if (IClientHelper.GetDocumentByPath(client, outjobPath) is null && IClientHelper.OpenDocument(client, "OUTPUTJOB", outjobPath) is null)
            throw new ApiException(422, "OUTJOB_OPEN_FAILED", outjobPath);
        var workspace = (EDP.IWorkspace?)(object?)DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", "");
        var model = EDP.IWorkspaceHelper.DM_GetOutputJobDocumentByPath(workspace, outjobPath) ?? throw new ApiException(422, "OUTJOB_MODEL_UNAVAILABLE", outjobPath);
        var outputers = Enumerable.Range(0, model.GetState_OutputerCount()).Select(index => EDP.IWSM_OutputJobDocumentHelper.GetState_Outputer(model, index))
            .Where(value => value is not null).Select(value => (WS_Interfaces.IWSM_Outputer)(object)value!).ToArray();
        var step = outputers.FirstOrDefault(value => string.Equals(value.DM_GeneratorName(), "ExportSTEP", StringComparison.OrdinalIgnoreCase))
            ?? throw new ApiException(422, "OUTJOB_STEP_OUTPUTER_MISSING", outjobPath, new
            {
                generators = outputers.Select(value => value.DM_GeneratorName()).ToArray()
            });
        var configured = Enumerable.Range(0, step.DM_ParameterCount()).Select(index => step.DM_Parameters(index))
            .Where(value => value is not null).Select(value => new { name = value!.DM_Name(), value = value.DM_Value() }).ToArray();
        // The override is the outputer's whole configuration record (a partial "Name=Value" list is
        // ignored): its own record with the three pad-hole flags switched on.
        var record = Etch.ProviderData.OutputerGenerationCore.StepConfigurationRecord(configured.Select(value => value.value))
            ?? throw new ApiException(422, "OUTJOB_STEP_CONFIGURATION_MISSING", outjobPath, new { configured });
        var overrides = requestedOverrides ?? Etch.ProviderData.OutputerGenerationCore.AllPadHolesOverride(record);
        Directory.CreateDirectory(outputDirectory);
        var before = Directory.EnumerateFiles(outputDirectory, "*", SearchOption.AllDirectories).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var request = new System.Text.StringBuilder(overrides);
        bool accepted;
        using (Prof.Span("mcad.step_generate"))
            accepted = OutputerGeneration.DM_Generate_OutputFilesTo(step, outputDirectory, request);
        using var profHash = Prof.Span("mcad.step_hash");
        var files = Directory.EnumerateFiles(outputDirectory, "*", SearchOption.AllDirectories)
            .Where(path => !before.Contains(path) || File.GetLastWriteTimeUtc(path) > DateTime.UtcNow.AddMinutes(-5))
            .Select(path => new { path, bytes = new FileInfo(path).Length, sha256 = Sha256(path) }).ToArray();
        if (!accepted || files.Length == 0)
            throw new ApiException(422, "STEP_GENERATION_REJECTED", outjobPath, new { accepted, overrides, returned = request.ToString(), configured });
        return new
        {
            status = "generated",
            outjob = outjobPath,
            outputer = step.DM_ViewName(),
            configured_parameters = configured,
            overrides,
            returned = request.ToString(),
            files,
            native_member = OutputerGeneration.Route,
            authority = "IWSM_Outputer.DM_Generate_OutputFilesTo with per-run parameter overrides; the OutJob file is unchanged"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        using var profAction = Prof.Span("mcad.apply");
        JsonFields.Only(parameters, "pcb.mcad.apply params", "path", "expected_sha256", "outline", "cutouts", "holes", "keepouts", "height_zones");
        var prior = PcbRuleActions.PriorDocumentState.Capture(client, AllowedPath(parameters, "pcb.mcad.apply"));
        var path = OpenPath(client, parameters, "pcb.mcad.apply");
        var expected = JsonFields.String(parameters, "expected_sha256") ?? throw new ApiException(400, "EXPECTED_SHA256_REQUIRED", "");
        var input = Sha256(path);
        if (!FileSha256.Matches(expected, input))
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new
            {
                expected,
                actual = input
            });
        var document = IClientHelper.GetDocumentByPath(client, path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        DesignPcbStateActions.RequireWritablePcbDoc(client, path);
        if (document.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        JsonElement? Section(string name) => parameters.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value : null;
        var outline = Section("outline");
        var cutouts = Section("cutouts");
        var holes = Section("holes");
        var keepouts = Section("keepouts");
        var heightZones = Section("height_zones");
        if (outline is null && cutouts is null && holes is null && keepouts is null && heightZones is null)
            throw new ApiException(400, "MCAD_SECTIONS_REQUIRED", "Send at least one of outline, cutouts, holes, keepouts, height_zones.");
        if (outline is { } requested && requested.GetArrayLength() < 2)
            throw new ApiException(400, "BOARD_SHAPE_NOT_CLOSED", "An outline needs at least two segments.");
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        // QFAULT2B: height zones run the rule-scope check mid-write (after AddPCBObject); focus + fresh board +
        // expression-manager probe happen here, before the backup and the first write.
        using var focus = heightZones is not null ? PcbBoardLookup.ScopeFocus.Begin(client, path, "pcb.mcad.apply") : null;
        var board = focus?.Board ?? Board(path);
        var backup = Backup(path);
        var counts = new Dictionary<string, object>();
        try
        {
            server.PreProcess();
            try
            {
                if (outline is { } segments)
                {
                    var native = PCB.IPCB_BoardHelper.GetState_BoardOutline(board) ?? throw new ApiException(422, "BOARD_OUTLINE_UNAVAILABLE", path);
                    var rows = segments.EnumerateArray().ToArray();
                    native.SetState_PointCount(rows.Length);
                    for (var index = 0; index < rows.Length; index++)
                        PCB.IPCB_PolygonHelper.SetState_Segments(native, index, Segment(rows[index]));
                    board.UpdateBoardOutline();
                    native.RebuildRegion(false, false, false);
                    counts["outline_segments"] = rows.Length;
                }
                var objects = PcbRuleActions.Objects(board);
                if (cutouts is { } cutoutRows)
                    counts["cutouts"] = Replace(board, server, objects, "cutout", cutoutRows, (id, row) => RoomActions.CreateGeometry(server, board, "region", id,
                        JsonSerializer.SerializeToElement(new
                        {
                            layer = "Multi-Layer",
                            points_nm = Points(row),
                            name = Id(row),
                            region_kind = (int)AltiumEnum.Value<PCB.TRegionKind>("eRegionKind_BoardCutout")
                        }, JsonOptions.Default), []));
                if (keepouts is { } keepoutRows)
                    counts["keepouts"] = Replace(board, server, objects, "keepout", keepoutRows, (id, row) => RoomActions.CreateGeometry(server, board, "keepout", id,
                        JsonSerializer.SerializeToElement(new
                        {
                            layer = JsonFields.String(row, "layer") ?? "Keep-Out Layer",
                            points_nm = Points(row),
                            name = Id(row)
                        }, JsonOptions.Default), []));
                if (holes is { } holeRows)
                    counts["holes"] = Replace(board, server, objects, "hole", holeRows, (id, row) => Hole(server, id, row));
                if (heightZones is { } zoneRows)
                    counts["height_zones"] = ReplaceHeightZones(board, server, zoneRows);
            }
            finally { server.PostProcess(); }
            document.SetModified(true);
            PcbPreSave.Clear(document);
            { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            PcbRuleActions.Close(client, path);
            IClientHelper.OpenDocument(client, "PCB", path);
            if (prior.WasOpen) prior.Settle(client);
            var readback = PcbRuleActions.Objects(Board(path));
            int Owned(string kind) => readback.Count(value => IsMcad(value) && Kind(value) == kind);
            foreach (var (kind, section) in new[] { ("cutout", cutouts), ("keepout", keepouts), ("hole", holes) })
                if (section is { } rows && Owned(kind) != rows.GetArrayLength())
                    throw new ApiException(422, "MCAD_READBACK_MISMATCH", kind, new
                    {
                        expected = rows.GetArrayLength(),
                        actual = Owned(kind)
                    });
            if (heightZones is { } requestedZones)
            {
                var zones = PcbRuleActions.Rules(Board(path)).Count(rule => (rule.GetState_Name() ?? "").StartsWith(ZonePrefix, StringComparison.Ordinal)
                    && PCB.IPCB_RuleHelper.GetState_RuleKind(rule) == AltiumEnum.Value<PCB.TRuleKind>("eRule_ConfinementConstraint"));
                if (zones != requestedZones.GetArrayLength())
                    throw new ApiException(422, "MCAD_READBACK_MISMATCH", "height_zones", new
                    {
                        expected = requestedZones.GetArrayLength(),
                        actual = zones
                    });
            }
            if (outline is { } requestedOutline)
            {
                var actual = PcbMirrorActions.Outline(Board(path));
                if (actual.Count != requestedOutline.GetArrayLength())
                    throw new ApiException(422, "BOARD_SHAPE_READBACK_MISMATCH", "Outline segment count changed after save/reopen.", new
                    {
                        expected = requestedOutline.GetArrayLength(),
                        actual = actual.Count
                    });
            }
            return new
            {
                status = "applied",
                path,
                recovered = focus?.Recovered ?? false,
                recovery = focus?.Recovery?.Kind,
                backup,
                input_sha256 = input,
                output_sha256 = Sha256(path),
                counts,
                authority = "typed native board outline segments, board-cutout/keepout regions and free pads, mcad-owned by unique id, with save/reopen readback"
            };
        }
        catch (Exception error)
        {
            var reloaded = true;   // CLOSEAUDIT4C: rollback_verified in the reply
            var rollbackVerified = true;
            try
            {
                PcbRuleActions.Close(client, path);
                File.Copy(backup, path, true);
                if (Sha256(path) != input)
                    throw new IOException("restored hash mismatch");
                reloaded &= prior.ReloadRestored(client);   // CLOSEAUDIT4 (ROLLBACKVERIFY)
                prior.Settle(client);
                rollbackVerified &= prior.RollbackVerified(client, reloaded);
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "MCAD apply and rollback failed.", new { error = error.Message, rollback = rollback.Message }); }
            var api = error as ApiException;
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup);   // ROLLBACKSITES2
            throw new ApiException(422, "PCB_MCAD_APPLY_ROLLED_BACK", "MCAD apply failed; original restored.", new { backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup), rollback_verified = rollbackVerified, reloaded, error = error.Message, code = api?.Code, details = api?.Details });
        }
    }

    /// <summary>
    /// XY extent of a component's own primitives (pads, bodies, outlines), without its designator
    /// and comment texts, which the native component bounding rectangle includes.
    /// </summary>
    internal static (int X1, int Y1, int X2, int Y2) FootprintBounds(PCB.IPCB_Component component)
    {
        var group = (PCB.IPCB_Group)component;
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group) ?? throw new ApiException(422, "PCB_GROUP_ITERATOR_UNAVAILABLE", "");
        int x1 = int.MaxValue, y1 = int.MaxValue, x2 = int.MinValue, y2 = int.MinValue;
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                if (primitive.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eTextObject"))
                    continue;
                var rectangle = PCB.IPCB_PrimitiveHelper.BoundingRectangle(primitive);
                if (rectangle.X1 > rectangle.X2 || rectangle.Y1 > rectangle.Y2)
                    continue;
                (x1, y1, x2, y2) = (Math.Min(x1, rectangle.X1), Math.Min(y1, rectangle.Y1), Math.Max(x2, rectangle.X2), Math.Max(y2, rectangle.Y2));
            }
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        if (x1 > x2)
        {
            var whole = PCB.IPCB_PrimitiveHelper.BoundingRectangle((PCB.IPCB_Primitive)component);
            return (whole.X1, whole.Y1, whole.X2, whole.Y2);
        }
        return (x1, y1, x2, y2);
    }

    private const string ZonePrefix = "MCAD_H_";

    /// <summary>
    /// Height-restricted zones: a room named <c>MCAD_H_&lt;id&gt;</c> on the zone's side, with its own
    /// DRC off so it confines nothing, plus a max-height rule <c>MCAD_H_&lt;id&gt;_Height</c> scoped
    /// <c>TouchesRoom(...)</c>. New rules land at the top priority of their kind, so the zone limit
    /// overrides the board's general height rule. Rules with the prefix are mcad-owned.
    /// </summary>
    private static int ReplaceHeightZones(PCB.IPCB_Board board, PCB.IPCB_ServerInterface server, JsonElement rows)
    {
        foreach (var stale in PcbRuleActions.Rules(board).Where(rule => (rule.GetState_Name() ?? "").StartsWith(ZonePrefix, StringComparison.Ordinal)))
            board.RemovePCBObject(stale);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows.EnumerateArray())
        {
            JsonFields.Only(row, "height zone", "id", "points_nm", "side", "max_height_nm", "min_height_nm");
            var id = Id(row);
            if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^[A-Za-z0-9_]+$"))
                throw new ApiException(400, "MCAD_ZONE_ID_INVALID", "Height-zone ids become room names: letters, digits and _ only.", new { id });
            if (!ids.Add(id))
                throw new ApiException(400, "MCAD_DUPLICATE_ID", $"height_zone:{id}");
            var side = JsonFields.String(row, "side") ?? "top";
            if (side is not ("top" or "bottom"))
                throw new ApiException(400, "MCAD_ZONE_SIDE_INVALID", side);
            var points = Points(row);
            var room = PCB.IPCB_ServerInterfaceHelper.PCBRuleFactory(server, AltiumEnum.Value<PCB.TRuleKind>("eRule_ConfinementConstraint")) as PCB.IPCB_ConfinementConstraint
                ?? throw new ApiException(422, "ROOM_CREATE_FAILED", id);
            var name = ZonePrefix + id;
            room.SetState_Name(name);
            room.SetState_Scope1Expression("All");
            room.SetState_Scope2Expression("All");
            room.SetState_DRCEnabled(false);
            room.SetState_Comment("mcad height zone");
            PCB.IPCB_ConfinementConstraintHelper.SetState_ConstraintLayer(room, side == "top" ? AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer") : AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer"));
            room.SetState_PointCount(points.Length);
            for (var index = 0; index < points.Length; index++)
                PCB.IPCB_ConfinementConstraintHelper.SetState_Segments(room, index, new PCB.PolySegment
                {
                    Kind = AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine"),
                    Vx = NativeUnits.NanometersToCoord(points[index][0]),
                    Vy = NativeUnits.NanometersToCoord(points[index][1])
                });
            board.AddPCBObject(room);
            var limit = PCB.IPCB_ServerInterfaceHelper.PCBRuleFactory(server, AltiumEnum.Value<PCB.TRuleKind>("eRule_MaxMinHeight"))
                ?? throw new ApiException(422, "RULE_CREATE_FAILED", id);
            var max = row.GetProperty("max_height_nm").GetInt64();
            var min = row.TryGetProperty("min_height_nm", out var minValue) ? minValue.GetInt64() : 0;
            // B17FIX: the same scope check as pcb.rules.apply before the rule is configured.
            PcbRuleActions.Configure(limit, PcbRuleActions.PrepareScopes(board, JsonSerializer.SerializeToElement(new
            {
                name = name + "_Height",
                kind = "max-min-height",
                // Touches, not Within: a part that only overlaps the zone still collides.
                scope1 = $"TouchesRoom('{name}')",
                scope2 = "All",
                enabled = true,
                comment = "mcad height zone",
                properties = new
                {
                    min_nm = min,
                    max_nm = max,
                    preferred_nm = max
                }
            }, JsonOptions.Default)).Spec, "max-min-height", board);
            board.AddPCBObject(limit);
        }
        return ids.Count;
    }

    /// <summary>Rooms that carry a max-height rule (scope <c>WithinRoom</c>/<c>TouchesRoom</c>), mcad-owned or not.</summary>
    private static object[] HeightZones(PCB.IPCB_Board board)
    {
        var rules = PcbRuleActions.Rules(board);
        var result = new List<object>();
        foreach (var room in rules.Where(rule => PCB.IPCB_RuleHelper.GetState_RuleKind(rule) == AltiumEnum.Value<PCB.TRuleKind>("eRule_ConfinementConstraint")).Cast<PCB.IPCB_ConfinementConstraint>())
        {
            var name = room.GetState_Name() ?? "";
            var limit = rules.FirstOrDefault(rule => PCB.IPCB_RuleHelper.GetState_RuleKind(rule) == AltiumEnum.Value<PCB.TRuleKind>("eRule_MaxMinHeight")
                && ((rule.GetState_Scope1Expression() ?? "").Replace(" ", "").Equals($"WithinRoom('{name}')", StringComparison.OrdinalIgnoreCase)
                    || (rule.GetState_Scope1Expression() ?? "").Replace(" ", "").Equals($"TouchesRoom('{name}')", StringComparison.OrdinalIgnoreCase)));
            if (limit is null)
                continue;
            var height = (PCB.IPCB_MaxMinHeightConstraint)limit;
            result.Add(new
            {
                room = name,
                owner = name.StartsWith(ZonePrefix, StringComparison.Ordinal) ? "mcad" : "ecad",
                rule = limit.GetState_Name(),
                side = PCB.IPCB_ConfinementConstraintHelper.GetState_ConstraintLayer(room) == AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer") ? "bottom" : "top",
                points_nm = Enumerable.Range(0, room.GetState_PointCount()).Select(index =>
                {
                    var segment = PCB.IPCB_ConfinementConstraintHelper.GetState_Segments(room, index);
                    return new[] { NativeUnits.CoordToNanometers(segment.Vx), NativeUnits.CoordToNanometers(segment.Vy) };
                }).ToArray(),
                max_height_nm = NativeUnits.CoordToNanometers(height.GetState_MaxHeight()),
                min_height_nm = NativeUnits.CoordToNanometers(height.GetState_MinHeight())
            });
        }
        return [.. result];
    }

    /// <summary>Remove the mcad-owned objects of one kind and create the requested ones (ids "mcad:&lt;kind&gt;:&lt;id&gt;").</summary>
    private static int Replace(PCB.IPCB_Board board, PCB.IPCB_ServerInterface server, PCB.IPCB_Primitive[] objects, string kind, JsonElement rows,
        Func<string, JsonElement, PCB.IPCB_Primitive> create)
    {
        foreach (var stale in objects.Where(value => IsMcad(value) && Kind(value) == kind))
            board.RemovePCBObject(stale);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
        {
            var id = Id(row);
            if (!ids.Add(id))
                throw new ApiException(400, "MCAD_DUPLICATE_ID", $"{kind}:{id}");
            var created = create($"mcad:{kind}:{id}", row);
            created.SetState_UnionIndex(OwnershipIndex(kind, id));
            board.AddPCBObject(created);
        }
        return ids.Count;
    }

    private static PCB.IPCB_Primitive Hole(PCB.IPCB_ServerInterface server, string uniqueId, JsonElement row)
    {
        JsonFields.Only(row, "hole", "id", "at_nm", "hole_nm", "pad_nm", "plated");
        var at = row.GetProperty("at_nm");
        var hole = NativeUnits.NanometersToCoord(row.GetProperty("hole_nm").GetInt64());
        var plated = JsonFields.Bool(row, "plated", false);
        var size = row.TryGetProperty("pad_nm", out var padValue) ? NativeUnits.NanometersToCoord(padValue.GetInt64()) : hole;
        if (size < hole)
            throw new ApiException(400, "MCAD_HOLE_PAD_TOO_SMALL", uniqueId);
        var pad = PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(server, AltiumEnum.Value<PCB.TObjectId>("ePadObject"), AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default")) as PCB.IPCB_Pad
            ?? throw new ApiException(422, "PAD_CREATE_FAILED", uniqueId);
        pad.SetState_Layer((int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MultiLayer"));
        pad.SetState_Name(Id(row));
        pad.SetState_XLocation(NativeUnits.NanometersToCoord(at[0].GetInt64()));
        pad.SetState_YLocation(NativeUnits.NanometersToCoord(at[1].GetInt64()));
        pad.SetState_TopXSize(size);
        pad.SetState_TopYSize(size);
        pad.SetState_MidXSize(size);
        pad.SetState_MidYSize(size);
        pad.SetState_BotXSize(size);
        pad.SetState_BotYSize(size);
        pad.SetState_HoleSize(hole);
        pad.SetState_Plated(plated);
        pad.SetState_UniqueID(uniqueId);
        return pad;
    }

    private static string Id(JsonElement row)
    {
        var id = JsonFields.String(row, "id");
        if (string.IsNullOrWhiteSpace(id) || id.Length > 32)
            throw new ApiException(400, "MCAD_ID_INVALID", "Every cutout/hole/keepout needs an id of 1-32 characters (it becomes the object name).");
        return id;
    }

    internal static int OwnershipIndex(string kind, string id)
    {
        var item = BitConverter.ToUInt16(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"mcad:{kind}:{id}")));
        return Tag | (item == 0 ? 1 : item);
    }

    internal static bool IsMcad(PCB.IPCB_Primitive value) => (value.GetState_UnionIndex() & 0x7FFF0000) == Tag;

    private static string? Kind(PCB.IPCB_Primitive value) => AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) switch
    {
        "ePadObject" => "hole",
        "eRegionObject" when PCB.IPCB_RegionHelper.GetState_Kind((PCB.IPCB_Region)value) == AltiumEnum.Value<PCB.TRegionKind>("eRegionKind_BoardCutout") => "cutout",
        _ when PcbKeepoutState.IsKeepout(value) => "keepout",
        _ => null
    };

    /// <summary>"mcad:&lt;kind&gt;:&lt;name&gt;" for mcad-owned objects, else the native unique id.</summary>
    private static string ExchangeId(PCB.IPCB_Primitive value, string kind) => IsMcad(value)
        ? $"mcad:{kind}:{AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) switch
        {
            "ePadObject" => ((PCB.IPCB_Pad)value).GetState_Name(),
            "eRegionObject" => ((PCB.IPCB_Region)value).GetState_Name(),
            _ => ""
        }}"
        : value.GetState_UniqueId() ?? "";

    private static PCB.PolySegment Segment(JsonElement row)
    {
        JsonFields.Only(row, "outline segment", "kind", "vertex_nm", "center_nm", "radius_nm", "start_angle_udeg", "end_angle_udeg");
        var kind = JsonFields.String(row, "kind") ?? "line";
        var vertex = row.GetProperty("vertex_nm");
        var segment = new PCB.PolySegment
        {
            Kind = kind == "arc" ? AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentArc") : AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine"),
            Vx = NativeUnits.NanometersToCoord(vertex[0].GetInt64()),
            Vy = NativeUnits.NanometersToCoord(vertex[1].GetInt64())
        };
        if (kind == "arc")
        {
            var center = row.GetProperty("center_nm");
            segment.Cx = NativeUnits.NanometersToCoord(center[0].GetInt64());
            segment.Cy = NativeUnits.NanometersToCoord(center[1].GetInt64());
            segment.Radius = NativeUnits.NanometersToCoord(row.GetProperty("radius_nm").GetInt64());
            segment.Angle1 = row.GetProperty("start_angle_udeg").GetInt64() / 1_000_000d;
            segment.Angle2 = row.GetProperty("end_angle_udeg").GetInt64() / 1_000_000d;
        }
        else if (kind != "line")
            throw new ApiException(400, "OUTLINE_SEGMENT_KIND_INVALID", kind);
        return segment;
    }

    private static long[][] Points(JsonElement row)
    {
        var points = row.GetProperty("points_nm").EnumerateArray().Select(point => new[] { point[0].GetInt64(), point[1].GetInt64() }).ToArray();
        if (points.Length < 3)
            throw new ApiException(400, "MCAD_POLYGON_TOO_SMALL", JsonFields.String(row, "id") ?? "");
        return points;
    }

    /// <summary>The allowed params.path, without opening it (so a job can record the open state first).</summary>
    internal static string AllowedPath(JsonElement parameters, string action) =>
        ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path")
            ?? throw new ApiException(400, "PATH_REQUIRED", action + " requires params.path."));

    internal static string OpenPath(IClient client, JsonElement parameters, string action)
    {
        var path = AllowedPath(parameters, action);
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        AutomationModule.LeaseDocumentPaths([path]);
        if (IClientHelper.GetDocumentByPath(client, path) is null && IClientHelper.OpenDocument(client, "PCB", path) is null)
            throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        return path;
    }

    internal static PCB.IPCB_Board Board(string path) => PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path)
        ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);

    private static long[] Point(int x, int y) => [NativeUnits.CoordToNanometers(x), NativeUnits.CoordToNanometers(y)];

    internal static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = Path.Combine(root, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        return backup;
    }

    internal static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
