using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>
/// Board arrays / panels through public routes: a panel PcbDoc holds one native embedded board array (IPCB_EmbeddedBoard:
/// source document, row/column count and spacing, rotation, origin mode) inside a panel outline with rails, plus plain
/// board objects: fiducial pads (FIDn), non-plated tooling holes (THn), V-score lines on a mechanical layer or routed
/// board-cutout slots with breakaway tabs. The layout is computed by PanelLayoutCore; plan compares it with the panel
/// document, apply creates the document if needed (pcb.initialize route), converges it and adds it to the project.
/// </summary>
internal static class PanelActions
{
    /// <summary>Nanometre tolerance: Altium stores lengths on its 2.54 nm (1e-7 inch) grid.</summary>
    const long Tolerance = 3;

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.panel.inspect params", "path", "artifact_path");
        var context = PcbTopologyActions.Open(client, parameters);
        var state = Read(context.Board, null);
        // Altium opens each embedded board's source document with the panel; they are this job's documents.
        AutomationModule.LeaseDocumentPaths(state.Boards.Select(value => value.DocumentPath).Where(File.Exists).ToArray());
        return InspectionArtifacts.Complete(parameters, new
        {
            schema = "org.etch.pcb-panel-state",
            version = "1.0.0",
            path = context.Path,
            sha256 = PcbTopologyActions.Hash(context.Path),
            state = state.Json(),
            authority = "AD26 public IPCB_EmbeddedBoard readback (document path, row/column count and spacing, rotation, mirror, origin mode) and free panel objects"
        });
    }

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.panel.plan params", "path", "project_path", "panel");
        var (path, project, layout, parts) = Desired(client, parameters);
        var exists = File.Exists(path);
        State? state = null;
        if (exists)
        {
            var context = PcbTopologyActions.Open(client, parameters);
            state = Read(context.Board, layout.ScoreLayer);
            AutomationModule.LeaseDocumentPaths(state.Boards.Select(value => value.DocumentPath).Where(File.Exists).ToArray());
        }
        var changes = Diff(layout, state, exists);
        var member = project is null ? (bool?)null : IsMember(project, path);
        if (member == false)
            changes.Add(new Change("add", "project_member", project!, []));
        return new
        {
            schema = "org.etch.pcb-panel-plan",
            version = "1.0.0",
            path,
            sha256 = exists ? PcbTopologyActions.Hash(path) : null,
            // What apply takes as expected_sha256: the file hash, or "absent" when apply will create the panel document.
            expected_sha256 = exists ? PcbTopologyActions.Hash(path) : "absent",
            creates_document = !exists,
            project_path = project,
            project_sha256 = project is null ? null : PcbTopologyActions.Hash(project),
            layout = PanelLayoutCore.ToJson(layout),
            changes = changes.Select(change => change.Json()).ToArray(),
            noop = changes.Count == 0,
            // Report only: parts that cross the board outline into a neighbouring board, a rail or out of the panel.
            part_overhang = PanelLayoutCore.OverhangReport(layout, parts),
            authority = "panel layout (PanelLayoutCore) compared with native IPCB_EmbeddedBoard, board outline and free panel object readback"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.panel.apply params", "path", "project_path", "panel", "expected_sha256", "expected_project_sha256");
        var (path, project, layout, _) = Desired(client, parameters);
        var expected = PcbTopologyActions.Required(parameters, "expected_sha256");
        var exists = File.Exists(path);
        if (exists)
            PcbTopologyActions.GuardHash(path, expected);
        else if (expected != "absent")
            throw new ApiException(409, "NATIVE_STATE_STALE", $"{path} does not exist yet: pass expected_sha256 \"absent\" (the plan's expected_sha256) and apply creates the panel document.", new { expected, actual = "absent" });
        if (project is not null)
            PcbTopologyActions.GuardHash(project, PcbTopologyActions.Required(parameters, "expected_project_sha256"));
        var ring = layout.Outline.Ring();
        string? backup = null;
        var steps = new List<object>();
        try
        {
            if (!exists)
            {
                PcbActions.Initialize(client, Element(new { output_path = path, vertices_nm = ring }));
                steps.Add(new { op = "create", target = "document" });
            }
            else
            {
                backup = PcbTopologyActions.Backup(path);
                var current = PcbTopologyActions.Open(client, Element(new { path }), true);
                if (!OutlineMatches(ReadOutline(current.Board), layout.Outline))
                {
                    PcbActions.ApplyBoardShape(client, Element(new
                    {
                        path, expected_native_hash = PcbActions.NativeStateHash(path, current.Board), vertices_nm = ring, allow_content_outside_board = true
                    }));
                    steps.Add(new { op = "set", target = "outline" });
                }
            }
            var context = PcbTopologyActions.Open(client, Element(new { path }), true);
            var before = Read(context.Board, layout.ScoreLayer);
            AutomationModule.LeaseDocumentPaths(before.Boards.Select(value => value.DocumentPath).Where(File.Exists).ToArray());
            var changes = Diff(layout, before, true);
            if (changes.Count > 0)
            {
                context.Server.PreProcess();
                try { Converge(context, layout, before, steps); }
                finally { context.Server.PostProcess(); }
                PcbTopologyActions.SaveReopen(client, context);
            }
            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
            var after = Read(reopened, layout.ScoreLayer);
            var residual = Diff(layout, after, true);
            if (residual.Count > 0)
                throw new ApiException(422, "PANEL_READBACK_MISMATCH", "The panel did not match the layout after save/reopen.", new
                {
                    residual = residual.Select(change => change.Json()).ToArray(), state = after.Json(), steps
                });
            if (project is not null && !IsMember(project, path))
            {
                OutJobActions.AddDocuments(client, Element(new { project_path = project, paths = new[] { path }, expected_project_sha256 = PcbTopologyActions.Hash(project) }));
                steps.Add(new { op = "add", target = "project_member" });
            }
            return new
            {
                status = steps.Count == 0 ? "noop" : "applied",
                path,
                backup,
                input_sha256 = exists ? expected : null,
                output_sha256 = PcbTopologyActions.Hash(path),
                project_path = project,
                steps,
                readback = after.Json(),
                layout = PanelLayoutCore.ToJson(layout),
                authority = "AD26 public PCBObjectFactory(eEmbeddedBoardObject) + IPCB_EmbeddedBoard setters, free pads/tracks/board-cutout regions, pcb.initialize/board_shape routes; save/close/reopen readback"
            };
        }
        catch (Exception error)
        {
            if (backup is not null)
                PcbTopologyActions.Rollback(client, path, backup, error, "PCB_PANEL_ROLLED_BACK");
            if (!exists && File.Exists(path))
            {
                try { PcbActions.ClosePath(client, path); File.Delete(path); }
                catch (Exception cleanup) { throw new ApiException(500, "ROLLBACK_FAILED", "PCB_PANEL_ROLLED_BACK", new { error = error.ToString(), cleanup = cleanup.ToString() }); }
                throw new ApiException(422, "PCB_PANEL_ROLLED_BACK", "Panel creation failed; the new document was removed.", new
                {
                    error = error.ToString(), native_code = (error as ApiException)?.Code, native_details = (error as ApiException)?.Details
                });
            }
            throw;
        }
    }

    /// <summary>Altium opens every embedded board's source document with a panel PcbDoc; lease them for the job so a
    /// render or inspection of a panel is not an unexpected-document lifecycle failure. No-op for other documents.</summary>
    internal static void LeaseEmbeddedSources(IClient client, string path)
    {
        if (!path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            return;
        if ((IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path)) is null)
            return;
        var server = PCB.GlobalVars.PCBServer;
        var board = server is null ? null : PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path);
        if (board is null)
            return;
        var sources = PcbTopologyActions.Objects(board).Where(value => AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) == "eEmbeddedBoardObject")
            .Select(value => ((PCB.IPCB_EmbeddedBoard)value).GetState_DocumentPath() ?? "").Where(File.Exists).ToArray();
        if (sources.Length > 0)
            AutomationModule.LeaseDocumentPaths(sources);
    }

    // ------------------------------------------------------------------ desired state

    static (string Path, string? Project, PanelLayoutCore.Layout Layout, PanelLayoutCore.PartExtent[] Parts) Desired(IClient client, JsonElement parameters)
    {
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(PcbTopologyActions.Required(parameters, "path"));
        if (!path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "INVALID_PCBDOC_EXTENSION", path);
        var projectText = JsonFields.String(parameters, "project_path");
        var project = string.IsNullOrWhiteSpace(projectText) ? null : config.RequireAllowedPath(projectText);
        if (project is not null && !File.Exists(project))
            throw new ApiException(404, "PROJECT_FILE_NOT_FOUND", project);
        if (!parameters.TryGetProperty("panel", out var panelValue) || panelValue.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "FIELD_REQUIRED", "panel");
        var spec = JsonNode.Parse(panelValue.GetRawText())!.AsObject();
        var sourceText = spec["source_path"] is JsonValue sourceValue && sourceValue.TryGetValue<string>(out var text) ? text : throw new ApiException(400, "FIELD_REQUIRED", "panel.source_path");
        var source = config.RequireAllowedPath(sourceText);
        if (!File.Exists(source) || !source.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PANEL_SOURCE_NOT_FOUND", source);
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "PANEL_SOURCE_IS_PANEL", "The panel cannot embed itself.");
        spec["source_path"] = source;
        var (width, height, parts) = SourceGeometry(client, source);
        try { return (path, project, PanelLayoutCore.Compute(spec, width, height), parts); }
        catch (PanelLayoutException error) { throw new ApiException(400, error.Code, error.Message); }
    }

    /// <summary>The source board's outline bounding box (Altium's own BoundingRectangle of the outline, arcs included)
    /// and each part's extent relative to it.</summary>
    static (long Width, long Height, PanelLayoutCore.PartExtent[] Parts) SourceGeometry(IClient client, string source)
    {
        AutomationModule.LeaseDocumentPaths([source]);
        var wasOpen = IClientHelper.GetDocumentByPath(client, source) is not null;
        if (!wasOpen && IClientHelper.OpenDocument(client, "PCB", source) is null)
            throw new ApiException(422, "PCBDOC_OPEN_FAILED", source);
        try
        {
            var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
            var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, source) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", source);
            var outline = PCB.IPCB_BoardHelper.GetState_BoardOutline(board) ?? throw new ApiException(422, "BOARD_OUTLINE_UNAVAILABLE", source);
            var rect = PCB.IPCB_PrimitiveHelper.BoundingRectangle((PCB.IPCB_Primitive)outline);
            var parts = PcbTopologyActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject"))
                .Select(value => PartExtent((PCB.IPCB_Component)value, rect.X1, rect.Y1)).Where(value => value is not null).Select(value => value!).ToArray();
            return (NativeUnits.CoordToNanometers(rect.X2 - rect.X1), NativeUnits.CoordToNanometers(rect.Y2 - rect.Y1), parts);
        }
        finally
        {
            if (!wasOpen)
                PcbActions.ClosePath(client, source);
        }
    }

    /// <summary>A part's physical extent: its 3D bodies, pads and mechanical-layer lines (courtyard, assembly), not its
    /// text or silkscreen. Null when the part has none of these.</summary>
    static PanelLayoutCore.PartExtent? PartExtent(PCB.IPCB_Component component, int originX, int originY)
    {
        var group = (PCB.IPCB_Group)component;
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group);
        if (iterator is null)
            return null;
        long x1 = long.MaxValue, y1 = long.MaxValue, x2 = long.MinValue, y2 = long.MinValue;
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                var kind = AltiumEnum.NameOf((PCB.TObjectId)primitive.Internal_GetState_ObjectID());
                var counts = kind is "eComponentBodyObject" or "ePadObject"
                    || (kind is "eTrackObject" or "eArcObject" or "eRegionObject" or "eFillObject" && RoomActions.LayerKind(primitive) == "mechanical");
                if (!counts)
                    continue;
                var r = PCB.IPCB_PrimitiveHelper.BoundingRectangle(primitive);
                if (r.X1 > r.X2 || r.Y1 > r.Y2)
                    continue;
                (x1, y1, x2, y2) = (Math.Min(x1, r.X1), Math.Min(y1, r.Y1), Math.Max(x2, r.X2), Math.Max(y2, r.Y2));
            }
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        if (x1 > x2)
            return null;
        var designator = PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? component.GetState_SourceDesignator() ?? "";
        long Nm(long coord) => NativeUnits.CoordToNanometers((int)coord);
        return new PanelLayoutCore.PartExtent(designator, Nm(x1 - originX), Nm(y1 - originY), Nm(x2 - originX), Nm(y2 - originY));
    }

    static bool IsMember(string project, string path)
    {
        var text = File.ReadAllText(project);
        var directory = Path.GetDirectoryName(project)!;
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("DocumentPath=", StringComparison.OrdinalIgnoreCase))
                continue;
            var value = trimmed["DocumentPath=".Length..];
            var full = Path.IsPathRooted(value) ? value : Path.GetFullPath(Path.Combine(directory, value));
            if (string.Equals(full, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    // ------------------------------------------------------------------ native readback

    internal sealed record Embedded(PCB.IPCB_EmbeddedBoard? Native, string DocumentPath, int Rows, int Columns, long RowSpacing, long ColumnSpacing,
        long X, long Y, double Rotation, bool Mirror, int OriginMode, long[] Rect, bool ChildLoaded)
    {
        public object Json() => new
        {
            document_path = DocumentPath, rows = Rows, columns = Columns, row_spacing_nm = RowSpacing, column_spacing_nm = ColumnSpacing,
            x_nm = X, y_nm = Y, rotation_deg = Rotation, mirror = Mirror, origin_mode = OriginMode == 1 ? "bottom-left" : "board-origin",
            rect_nm = Rect, child_board_loaded = ChildLoaded
        };
    }

    internal sealed record PanelPad(PCB.IPCB_Pad Native, string Kind, string Name, long X, long Y, long Diameter, long MaskOpening, long Hole, bool Plated, bool Paste = false);
    internal sealed record Owned(PCB.IPCB_Primitive Native, long[] Key);

    internal sealed record State(Embedded[] Boards, long[][] Outline, PanelPad[] Pads, Owned[] ScoreLines, Owned[] Cutouts, int Foreign)
    {
        public object Json() => new
        {
            embedded_boards = Boards.Select(value => value.Json()).ToArray(),
            outline_nm = Outline,
            pads = Pads.Select(pad => new { kind = pad.Kind, name = pad.Name, at_nm = new[] { pad.X, pad.Y }, diameter_nm = pad.Diameter, mask_opening_nm = pad.Kind == "fiducial" ? pad.MaskOpening : (long?)null, hole_nm = pad.Hole, plated = pad.Plated, paste = pad.Paste }).ToArray(),
            score_lines_nm = ScoreLines.Select(value => value.Key).ToArray(),
            cutouts_nm = Cutouts.Select(value => value.Key).ToArray(),
            other_objects = Foreign
        };
    }

    static State Read(PCB.IPCB_Board board, string? scoreLayer)
    {
        var boards = new List<Embedded>();
        var pads = new List<PanelPad>();
        var lines = new List<Owned>();
        var cutouts = new List<Owned>();
        var foreign = 0;
        var outline = PCB.IPCB_BoardHelper.GetState_BoardOutline(board);
        var outlineId = outline is null ? null : ((PCB.IPCB_Primitive)outline).GetState_UniqueId();
        var outlinePoints = ReadOutline(board);
        long[]? outlineBox = outlinePoints.Length == 0 ? null : [outlinePoints.Min(p => p[0]), outlinePoints.Min(p => p[1]), outlinePoints.Max(p => p[0]), outlinePoints.Max(p => p[1])];
        HashSet<nint>? boardRegions = null;
        System.Text.Json.Nodes.JsonObject? outlineRaw = null;
        foreach (var value in PcbTopologyActions.Objects(board))
        {
            var kind = AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID());
            // Design primitives only; nets, classes, rules, connections and the outline are not panel content.
            if (kind is not ("eEmbeddedBoardObject" or "eArcObject" or "eViaObject" or "eTrackObject" or "ePadObject" or "eFillObject" or "eTextObject"
                or "eRegionObject" or "ePolyObject" or "eComponentObject" or "eDimensionObject" or "eComponentBodyObject") || (outlineId is not null && value.GetState_UniqueId() == outlineId))
                continue;
            if (kind == "eEmbeddedBoardObject")
            {
                boards.Add(ReadEmbedded((PCB.IPCB_EmbeddedBoard)value));
                continue;
            }
            if (PCB.IPCB_PrimitiveHelper.GetState_Component(value) is not null)
            {
                foreign++;
                continue;
            }
            if (kind == "ePadObject" && ReadPad((PCB.IPCB_Pad)value) is { } pad)
                pads.Add(pad);
            else if (kind == "eTrackObject" && (scoreLayer is null
                    ? Compact(RoomActions.LayerName(board, value)).StartsWith("Mechanical", StringComparison.OrdinalIgnoreCase)
                    : string.Equals(Compact(RoomActions.LayerName(board, value)), Compact(scoreLayer), StringComparison.OrdinalIgnoreCase)))
            {
                var track = (PCB.IPCB_Track)value;
                lines.Add(new Owned(value, LineKey(NativeUnits.CoordToNanometers(track.GetState_X1()), NativeUnits.CoordToNanometers(track.GetState_Y1()),
                    NativeUnits.CoordToNanometers(track.GetState_X2()), NativeUnits.CoordToNanometers(track.GetState_Y2()), NativeUnits.CoordToNanometers(track.GetState_Width()))));
            }
            else if (kind == "eRegionObject" && ((PCB.IPCB_Region)value).Internal_GetState_Kind() == (int)AltiumEnum.Value<PCB.TRegionKind>("eRegionKind_BoardCutout")
                && PCB.IPCB_RegionHelper.GetMainContour((PCB.IPCB_Region)value) is { } contour)
            {
                var xs = Enumerable.Range(0, contour.GetState_Count()).Select(index => NativeUnits.CoordToNanometers(contour.GetState_PointX(index))).ToArray();
                var ys = Enumerable.Range(0, contour.GetState_Count()).Select(index => NativeUnits.CoordToNanometers(contour.GetState_PointY(index))).ToArray();
                var rectangle = xs.Length == 4 && xs.Distinct().Count() == 2 && ys.Distinct().Count() == 2;
                // A cutout region spanning the whole board shape is Altium's own derived region, not a panel slot. Rectangular
                // boards match by box; any other shape goes through the shared board-region predicate (pcb.copper.inspect,
                // object records), so a non-rectangular board's own region is never reported as a cutout.
                if (rectangle && outlineBox is { } box && Same([xs.Min(), ys.Min(), xs.Max(), ys.Max()], box))
                    continue;
                boardRegions ??= PcbCopperActions.BoardRegionIdentities(board, new System.Text.Json.Nodes.JsonArray());
                outlineRaw ??= PcbCopperActions.OutlineRaw(board);
                if (PcbCopperActions.PhantomReason(board, (PCB.IPCB_Region)value, boardRegions, outlineRaw) is not null)
                    continue;
                cutouts.Add(new Owned(value, rectangle ? [xs.Min(), ys.Min(), xs.Max(), ys.Max()] : [.. xs, .. ys]));
            }
            else
                foreign++;
        }
        return new State([.. boards], outlinePoints, [.. pads], [.. lines], [.. cutouts], foreign);
    }

    static Embedded ReadEmbedded(PCB.IPCB_EmbeddedBoard value)
    {
        var rect = PCB.IPCB_PrimitiveHelper.BoundingRectangle((PCB.IPCB_Primitive)value);
        bool loaded;
        try { loaded = PCB.IPCB_EmbeddedBoardHelper.GetState_ChildBoard(value) is not null; }
        catch (System.Runtime.InteropServices.COMException) { loaded = false; }
        return new Embedded(value, value.GetState_DocumentPath() ?? "", value.GetState_RowCount(), value.GetState_ColCount(),
            NativeUnits.CoordToNanometers(value.GetState_RowSpacing()), NativeUnits.CoordToNanometers(value.GetState_ColSpacing()),
            NativeUnits.CoordToNanometers(value.GetState_XLocation()), NativeUnits.CoordToNanometers(value.GetState_YLocation()),
            value.GetState_Rotation(), value.GetState_Mirror(), value.Internal_GetState_OriginMode(),
            [NativeUnits.CoordToNanometers(rect.X1), NativeUnits.CoordToNanometers(rect.Y1), NativeUnits.CoordToNanometers(rect.X2), NativeUnits.CoordToNanometers(rect.Y2)], loaded);
    }

    /// <summary>Panel pads: FIDn = top-layer pad without a hole, THn = non-plated multi-layer hole. Other free pads are foreign.</summary>
    static PanelPad? ReadPad(PCB.IPCB_Pad pad)
    {
        var name = pad.GetState_Name() ?? "";
        var hole = NativeUnits.CoordToNanometers(pad.GetState_HoleSize());
        var layer = (int)pad.Internal_GetState_Layer();
        var x = NativeUnits.CoordToNanometers(pad.GetState_XLocation());
        var y = NativeUnits.CoordToNanometers(pad.GetState_YLocation());
        if (name.StartsWith("FID", StringComparison.Ordinal) && hole == 0 && layer == (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer"))
        {
            var diameter = NativeUnits.CoordToNanometers(pad.GetState_TopXSize());
            var expansion = NativeUnits.CoordToNanometers(((PCB.IPCB_Primitive2)pad).GetState_SolderMaskExpansion());
            return new PanelPad(pad, "fiducial", name, x, y, diameter, diameter + 2 * expansion, 0, false, HasPaste(pad));
        }
        if (name.StartsWith("TH", StringComparison.Ordinal) && hole > 0 && !pad.GetState_Plated() && layer == (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MultiLayer"))
            return new PanelPad(pad, "tooling_hole", name, x, y, hole, 0, hole, false, HasPaste(pad));
        return null;
    }

    /// <summary>Reported, not converged: on 26.12 neither the cache route nor a shrinking manual expansion persists a
    /// paste-free factory pad. A pad replicated from the library writer's native seed keeps UsePaste=false through
    /// save/reopen, but Altium's Gerber writer still flashes such a free board pad on the paste layer at full size
    /// (live: 3 fiducials + 4 tooling holes), so UsePaste is not evidence of "no paste" here. True unless the pad's
    /// paste is NoMask or a manual expansion that shrinks it to nothing.</summary>
    static bool HasPaste(PCB.IPCB_Pad pad)
    {
        var primitive2 = (PCB.IPCB_Primitive2)pad;
        var mode = PCB.IPCB_Primitive2Helper.GetState_PasteMaskExpansionMode(primitive2);
        if (mode == AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_NoMask"))
            return false;
        return !(mode == AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Manual") && 2L * -primitive2.GetState_PasteMaskExpansion() >= pad.GetState_TopXSize());
    }

    static long[][] ReadOutline(PCB.IPCB_Board board)
    {
        var outline = PCB.IPCB_BoardHelper.GetState_BoardOutline(board);
        if (outline is null)
            return [];
        return Enumerable.Range(0, outline.GetState_PointCount()).Select(index =>
        {
            var segment = PCB.IPCB_PolygonHelper.GetState_Segments(outline, index);
            return new[] { NativeUnits.CoordToNanometers(segment.Vx), NativeUnits.CoordToNanometers(segment.Vy), segment.Kind == AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine") ? 0L : 1L };
        }).ToArray();
    }

    static bool OutlineMatches(long[][] actual, PanelLayoutCore.Rect desired)
    {
        if (actual.Length != 4 || actual.Any(vertex => vertex[2] != 0))
            return false;
        long[][] corners = [[desired.X1, desired.Y1], [desired.X2, desired.Y1], [desired.X2, desired.Y2], [desired.X1, desired.Y2]];
        return corners.All(corner => actual.Any(vertex => Near(vertex[0], corner[0]) && Near(vertex[1], corner[1])));
    }

    static long[] LineKey(long x1, long y1, long x2, long y2, long width) =>
        (x1, y1).CompareTo((x2, y2)) <= 0 ? [x1, y1, x2, y2, width] : [x2, y2, x1, y1, width];

    static bool Near(long a, long b) => Math.Abs(a - b) <= Tolerance;
    static bool Same(long[] a, long[] b) => a.Length == b.Length && a.Zip(b).All(pair => Near(pair.First, pair.Second));
    static string Compact(string? value) => (value ?? "").Replace(" ", "").Replace("-", "");

    // ------------------------------------------------------------------ diff

    internal sealed record Change(string Op, string Target, string Key, string[] Differences)
    {
        public object Json() => new { op = Op, target = Target, key = Key, differences = Differences };
    }

    static List<Change> Diff(PanelLayoutCore.Layout layout, State? state, bool exists)
    {
        var changes = new List<Change>();
        if (!exists || state is null)
        {
            changes.Add(new Change("create", "document", "", []));
            changes.Add(new Change("create", "embedded_board", $"{layout.Columns}x{layout.Rows}", []));
            changes.AddRange(layout.Pads.Select(pad => new Change("create", pad.Kind, pad.Name, [])));
            changes.AddRange(layout.ScoreLines.Select(line => new Change("create", "score_line", string.Join(",", line.X1, line.Y1, line.X2, line.Y2), [])));
            changes.AddRange(layout.Cutouts.Select(rect => new Change("create", "cutout", string.Join(",", rect.X1, rect.Y1, rect.X2, rect.Y2), [])));
            return changes;
        }
        if (!OutlineMatches(state.Outline, layout.Outline))
            changes.Add(new Change("set", "outline", "", ["outline_nm"]));
        if (state.Boards.Length == 0)
            changes.Add(new Change("create", "embedded_board", $"{layout.Columns}x{layout.Rows}", []));
        else
        {
            var differences = EmbeddedDifferences(layout, state.Boards[0]);
            if (differences.Length > 0)
                changes.Add(new Change("update", "embedded_board", $"{layout.Columns}x{layout.Rows}", differences));
            changes.AddRange(state.Boards.Skip(1).Select(extra => new Change("delete", "embedded_board", extra.DocumentPath, [])));
        }
        foreach (var pad in layout.Pads)
        {
            var actual = state.Pads.Where(value => value.Name == pad.Name).ToArray();
            if (actual.Length == 0)
                changes.Add(new Change("create", pad.Kind, pad.Name, []));
            else
            {
                var differences = PadDifferences(pad, actual[0]);
                if (differences.Length > 0)
                    changes.Add(new Change("replace", pad.Kind, pad.Name, differences));
                changes.AddRange(actual.Skip(1).Select(extra => new Change("delete", extra.Kind, extra.Name, ["duplicate"])));
            }
        }
        changes.AddRange(state.Pads.Where(value => layout.Pads.All(pad => pad.Name != value.Name)).Select(extra => new Change("delete", extra.Kind, extra.Name, [])));
        var wantLines = layout.ScoreLines.Select(line => LineKey(line.X1, line.Y1, line.X2, line.Y2, layout.ScoreWidth)).ToList();
        Match(wantLines, state.ScoreLines, "score_line", changes);
        var wantCutouts = layout.Cutouts.Select(rect => new[] { rect.X1, rect.Y1, rect.X2, rect.Y2 }).ToList();
        Match(wantCutouts, state.Cutouts, "cutout", changes);
        return changes;
    }

    static void Match(List<long[]> wanted, Owned[] actual, string target, List<Change> changes)
    {
        var remaining = actual.ToList();
        foreach (var key in wanted)
        {
            var hit = remaining.FirstOrDefault(value => Same(value.Key, key));
            if (hit is null)
                changes.Add(new Change("create", target, string.Join(",", key), []));
            else
                remaining.Remove(hit);
        }
        changes.AddRange(remaining.Select(extra => new Change("delete", target, string.Join(",", extra.Key), [])));
    }

    static string[] EmbeddedDifferences(PanelLayoutCore.Layout layout, Embedded actual)
    {
        var differences = new List<string>();
        if (!string.Equals(Path.GetFullPath(actual.DocumentPath.Length == 0 ? "?" : actual.DocumentPath), Path.GetFullPath(layout.SourcePath), StringComparison.OrdinalIgnoreCase))
            differences.Add("document_path");
        if (actual.Rows != layout.Rows) differences.Add("rows");
        if (actual.Columns != layout.Columns) differences.Add("columns");
        if (!Near(actual.RowSpacing, layout.PitchY)) differences.Add("row_spacing_nm");
        if (!Near(actual.ColumnSpacing, layout.PitchX)) differences.Add("column_spacing_nm");
        if (Math.Abs(actual.Rotation - layout.Rotation) > 0.001) differences.Add("rotation_deg");
        if (actual.Mirror) differences.Add("mirror");
        if (actual.OriginMode != 1) differences.Add("origin_mode");
        if (!Near(actual.X, layout.Array.X1) || !Near(actual.Y, layout.Array.Y1)) differences.Add("location_nm");
        return [.. differences];
    }

    static string[] PadDifferences(PanelLayoutCore.Pad pad, PanelPad actual)
    {
        var differences = new List<string>();
        if (actual.Kind != pad.Kind) differences.Add("kind");
        if (!Near(actual.X, pad.X) || !Near(actual.Y, pad.Y)) differences.Add("at_nm");
        if (!Near(actual.Diameter, pad.Diameter)) differences.Add("diameter_nm");
        if (pad.Kind == "fiducial" && !Near(actual.MaskOpening, pad.MaskOpening)) differences.Add("mask_opening_nm");
        return [.. differences];
    }

    // ------------------------------------------------------------------ converge

    static void Converge(PcbTopologyActions.Context context, PanelLayoutCore.Layout layout, State state, List<object> steps)
    {
        var board = context.Board;
        var server = context.Server;
        // Embedded board array: keep the first, delete extras, then set every property (setters are idempotent).
        foreach (var extra in state.Boards.Skip(1))
        {
            board.RemovePCBObject((PCB.IPCB_Primitive)extra.Native!);
            steps.Add(new { op = "delete", target = "embedded_board", key = extra.DocumentPath });
        }
        var embedded = state.Boards.FirstOrDefault()?.Native;
        var created = embedded is null;
        if (created)
            embedded = PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(server, AltiumEnum.Value<PCB.TObjectId>("eEmbeddedBoardObject"), AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"),
                AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default")) as PCB.IPCB_EmbeddedBoard ?? throw new ApiException(422, "EMBEDDED_BOARD_CREATE_FAILED", layout.SourcePath);
        if (created || EmbeddedDifferences(layout, state.Boards[0]).Length > 0)
        {
            var primitive = (PCB.IPCB_Primitive)embedded!;
            if (!created)
                primitive.BeginModify();
            try
            {
                embedded!.SetState_DocumentPath(layout.SourcePath);
                PCB.IPCB_EmbeddedBoardHelper.SetState_OriginMode(embedded, AltiumEnum.Value<PCB.TEmbeddedBoardOriginMode>("eOriginMode_BottomLeft"));
                embedded.SetState_RowCount(layout.Rows);
                embedded.SetState_ColCount(layout.Columns);
                embedded.SetState_RowSpacing(NativeUnits.NanometersToCoord(layout.PitchY));
                embedded.SetState_ColSpacing(NativeUnits.NanometersToCoord(layout.PitchX));
                embedded.SetState_Mirror(false);
                embedded.SetState_Rotation(layout.Rotation);
                embedded.SetState_XLocation(NativeUnits.NanometersToCoord(layout.Array.X1));
                embedded.SetState_YLocation(NativeUnits.NanometersToCoord(layout.Array.Y1));
            }
            finally
            {
                if (!created)
                    primitive.EndModify();
            }
            if (created)
                board.AddPCBObject(primitive);
            primitive.GraphicallyInvalidate();
            steps.Add(new { op = created ? "create" : "update", target = "embedded_board", key = $"{layout.Columns}x{layout.Rows}" });
        }
        // Pads: replace any that differ, delete extras, create the missing ones.
        foreach (var actual in state.Pads)
        {
            var wanted = layout.Pads.FirstOrDefault(pad => pad.Name == actual.Name);
            var keep = wanted is not null && PadDifferences(wanted, actual).Length == 0 && state.Pads.First(value => value.Name == actual.Name) == actual;
            if (keep)
                continue;
            board.RemovePCBObject(actual.Native);
            steps.Add(new { op = "delete", target = actual.Kind, key = actual.Name });
        }
        foreach (var pad in layout.Pads)
        {
            var kept = state.Pads.FirstOrDefault(value => value.Name == pad.Name);
            if (kept is not null && PadDifferences(pad, kept).Length == 0)
                continue;
            var newPad = CreatePad(server, pad);
            board.AddPCBObject(newPad);
            // Mask and paste go through the pad cache, which a factory pad publishes only once it is on the board.
            LibraryMutationActions.WritePadMaskState((PCB.IPCB_Pad)newPad, MaskState(pad));
            steps.Add(new { op = "create", target = pad.Kind, key = pad.Name });
        }
        // Score lines and cutouts: geometry is the identity.
        var lineChanges = new List<Change>();
        Match(layout.ScoreLines.Select(line => LineKey(line.X1, line.Y1, line.X2, line.Y2, layout.ScoreWidth)).ToList(), state.ScoreLines, "score_line", lineChanges);
        var cutoutChanges = new List<Change>();
        Match(layout.Cutouts.Select(rect => new[] { rect.X1, rect.Y1, rect.X2, rect.Y2 }).ToList(), state.Cutouts, "cutout", cutoutChanges);
        foreach (var change in lineChanges.Concat(cutoutChanges))
        {
            var key = change.Key.Split(',').Select(long.Parse).ToArray();
            if (change.Op == "delete")
            {
                var victim = (change.Target == "score_line" ? state.ScoreLines : state.Cutouts).First(value => Same(value.Key, key));
                board.RemovePCBObject(victim.Native);
            }
            else if (change.Target == "score_line")
                board.AddPCBObject(RoomActions.CreateGeometry(server, board, "track", NewUniqueId(), Element(new
                {
                    layer = layout.ScoreLayer, start_nm = new[] { key[0], key[1] }, end_nm = new[] { key[2], key[3] }, width_nm = key[4]
                }), []));
            else
                board.AddPCBObject(RoomActions.CreateGeometry(server, board, "region", NewUniqueId(), Element(new
                {
                    layer = "Multi-Layer",
                    points_nm = new[] { new[] { key[0], key[1] }, new[] { key[2], key[1] }, new[] { key[2], key[3] }, new[] { key[0], key[3] } },
                    region_kind = (int)AltiumEnum.Value<PCB.TRegionKind>("eRegionKind_BoardCutout")
                }), []));
            steps.Add(new { op = change.Op, target = change.Target, key = change.Key });
        }
    }

    /// <summary>Fiducial: copper dot with a manual solder mask opening of the requested diameter; tooling hole: mask by
    /// rule. Neither gets paste: Altium's factory pad cannot take UsePaste=false without a native seed, so the paste is a
    /// manual expansion of minus the pad radius (a zero-size aperture, which the Gerber writer omits).</summary>
    static JsonElement MaskState(PanelLayoutCore.Pad spec)
    {
        var noPaste = -NativeUnits.NanometersToCoord(spec.Diameter / 2);
        return spec.Kind == "fiducial"
            ? Element(new { paste_mask_expansion_mode = "manual", paste_mask_expansion_internal = noPaste, solder_mask_expansion_mode = "manual", solder_mask_expansion_internal = NativeUnits.NanometersToCoord((spec.MaskOpening - spec.Diameter) / 2) })
            : Element(new { paste_mask_expansion_mode = "manual", paste_mask_expansion_internal = noPaste, solder_mask_expansion_mode = "rule" });
    }

    static PCB.IPCB_Primitive CreatePad(PCB.IPCB_ServerInterface server, PanelLayoutCore.Pad spec)
    {
        var pad = PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(server, AltiumEnum.Value<PCB.TObjectId>("ePadObject"), AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"),
            AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default")) as PCB.IPCB_Pad ?? throw new ApiException(422, "PAD_CREATE_FAILED", spec.Name);
        var fiducial = spec.Kind == "fiducial";
        var size = NativeUnits.NanometersToCoord(spec.Diameter);
        pad.SetState_Layer(fiducial ? (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer") : (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MultiLayer"));
        pad.SetState_Name(spec.Name);
        pad.SetState_XLocation(NativeUnits.NanometersToCoord(spec.X));
        pad.SetState_YLocation(NativeUnits.NanometersToCoord(spec.Y));
        pad.SetState_TopShape((int)AltiumEnum.Value<PCB.TShape>("eRounded"));
        pad.SetState_TopXSize(size);
        pad.SetState_TopYSize(size);
        if (fiducial)
        {
            pad.SetState_HoleSize(0);
        }
        else
        {
            pad.SetState_BotShape((int)AltiumEnum.Value<PCB.TShape>("eRounded"));
            pad.SetState_MidShape((int)AltiumEnum.Value<PCB.TShape>("eRounded"));
            pad.SetState_MidXSize(size);
            pad.SetState_MidYSize(size);
            pad.SetState_BotXSize(size);
            pad.SetState_BotYSize(size);
            pad.SetState_HoleSize(size);
            pad.SetState_Plated(false);
        }
        return pad;
    }

    static string NewUniqueId() => Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    static JsonElement Element(object value) => JsonSerializer.SerializeToElement(value, JsonOptions.Default);
}
