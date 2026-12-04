using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using DXP;
using PCB;
using MBA = RT_MBA;
using MBA2 = RT_MBA2.SDK;

namespace Etch.Plugin;

/// <summary>
/// Etch-side cross-board collision check for <c>multiboard.assembly.validate</c> (C3 §3d, G7b recipe,
/// design rule: this is the primary verdict; native MBA Check Collisions is an optional
/// slow cross-check). Read-only; public typed SDK only; every Boolean runs in the installed OCC
/// kernel (<c>IOccWrapper</c>/<c>IPCB3D_ShapeTool</c>).
/// <para>Bodies (G7b §4): the MBA world STEP (<c>IMBA2_SDK_Document.Export3DStep</c>) is the frame
/// reference and the default component body source. Each PCB part is located in it as the world
/// assembly whose component labels carry that part's SDK component names and whose children, placed
/// with the SDK part matrix, coincide solid for solid with the world STEP solids (distinct-vertex
/// count and bidirectional vertex error within <c>frame_tolerance_mm</c>); world STEP bodies need no
/// extra transform beyond that qualification. The board body is the native PCB BREP label of
/// <c>ExportBoard3DModelToOCCDoc</c> whose bounds equal the PCB outline (exactly one, else fail
/// closed); a component body is replaced by a native PCB BREP label only when exactly one label,
/// placed once with the SDK part matrix (<c>SetValues(m0,m4,m8,m12, m1,m5,m9,m13, m2,m6,m10,m14)</c>,
/// row-vector, translation m12..m14, mm), has the same distinct-vertex count and coincides within the
/// tolerance. No common recentering.</para>
/// <para>Pairs: constituent solids, AABB prefilter, <c>MinDistance</c> and <c>BoolShape_Common</c> on
/// copies; classified overlap (a Common with a solid) &gt; unresolved (a failed operation or only
/// numerically tiny Commons) &gt; contact/below clearance &gt; clear. Volumes are never summed and an
/// empty whole-compound Common is never read as clearance (Booleans run per constituent).</para>
/// <para>Kernel limits versus the OCP research runs: <c>IPCB3D_ShapeTool</c> exposes no
/// <c>BRepCheck_Analyzer</c>/<c>BRepAlgoAPI_Check</c> validity, no volume (<c>BRepGProp</c>), no
/// fuzzy value and no non-destructive flag. Hence an invalid Boolean input is only detected when the
/// kernel reports a failed status; Common size is bounded by its bounding box
/// (<c>common_bounds_mm</c>, an upper bound on volume) and a Common whose box volume is at most
/// <see cref="SuspectCommonVolumeMm3"/> or whose box is at most <see cref="SuspectCommonThicknessMm"/>
/// thin (a sliver between coincident faces) is reported unresolved (<c>MBA_OCC_NUMERIC_SUSPECT</c>),
/// never overlap and never clear; operands are copied (<c>MakeCopy</c>) so a destructive Boolean cannot alter later pairs.</para>
/// </summary>
internal static class MultiBoardBrepCheck
{
    internal sealed record Options(double ClearanceMm, int MaxComponents, double FrameToleranceMm, string? ScratchDirectory);
    internal sealed record Finding(string CollisionId, object Left, object Right, (int Part, int Component) LeftKey, (int Part, int Component) RightKey,
        string Kind, double? DistanceMm, int CommonSolids, object? ClosestPointsMm, string? Code, string LeftSource, string RightSource, object? Detail);
    internal sealed record Outcome(string Status, List<Finding> Findings, List<object> Errors, object Report, Dictionary<((int, int), (int, int)), string> Verdicts);

    private const uint SolidKind = 2, VertexKind = 7;
    private const uint MaxSolidShapeType = 2;          // TopAbs: 0 compound, 1 compsolid, 2 solid
    internal const double SuspectCommonVolumeMm3 = 1e-6; // G7b: rotated Board/U2 Commons <= 1.4e-7 mm^3 are numerically suspect
    internal const double SuspectCommonThicknessMm = 1e-5; // coincident faces: Board/U2 sliver 1.4e-6 mm thick (sessionA coincident run 7272ffe9)
    private const double OutlineToleranceMm = 0.01;      // native PCB board label vs PCB outline
    private const double WorldBoardToleranceMm = 0.05;   // MBA world board is expanded ~0.0105 mm (G7b B1)
    private const double ComponentRectToleranceMm = 0.05; // world STEP child XY vs PCB 3D-body bounds
    private const double PartBroadphaseMarginMm = 1.0;   // MBA part bounds come from MBA geometry, not the bodies checked here
    private sealed record Box(double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ)
    {
        internal bool Overlaps(Box other, double gap) => MinX - gap <= other.MaxX && other.MinX - gap <= MaxX && MinY - gap <= other.MaxY && other.MinY - gap <= MaxY && MinZ - gap <= other.MaxZ && other.MinZ - gap <= MaxZ;
        internal double Volume => Math.Max(0, MaxX - MinX) * Math.Max(0, MaxY - MinY) * Math.Max(0, MaxZ - MinZ);
        internal double Thickness => Math.Min(MaxX - MinX, Math.Min(MaxY - MinY, MaxZ - MinZ));
        internal object Json() => new { min = new[] { MinX, MinY, MinZ }, max = new[] { MaxX, MaxY, MaxZ } };
        internal static Box Union(IEnumerable<Box> boxes) { var all = boxes.ToArray(); return new(all.Min(b => b.MinX), all.Min(b => b.MinY), all.Min(b => b.MinZ), all.Max(b => b.MaxX), all.Max(b => b.MaxY), all.Max(b => b.MaxZ)); }
    }
    private sealed record Solid(IPCB3D_Shape Shape, Box Bounds, (double X, double Y, double Z)[] Vertices)
    {
        /// <summary>Bounds of the same solid in its part's source frame (tight for rotated parts).</summary>
        internal Box? Local { get; init; }
    }
    private sealed class Body
    {
        internal required int PartId; internal required int ComponentId; internal required string Name; internal required string Source;
        internal string? NativeLabel; internal List<Solid> Solids = []; internal Box? Bounds; internal double? FrameErrorMm;
        /// <summary>Inverse part matrix (world → part source frame), for the local-frame distance lower bound.</summary>
        internal double[]? ToLocal;
        internal bool LocalBoundsQualified;
    }
    private sealed class Kernel(IOccWrapper wrapper, IPCB3D_ShapeTool tool)
    {
        internal IOccWrapper Wrapper { get; } = wrapper;
        internal IPCB3D_ShapeTool Tool { get; } = tool;
        internal List<object> Owned { get; } = [];
    }
    private sealed record LabelShape(string Label, string Name, IPCB3D_Shape Shape, List<Solid> Solids, (double X, double Y, double Z)[] Vertices);
    private sealed record NativeExport(List<LabelShape> Labels, Box? OutlineMm, Dictionary<string, Box> ComponentRects, string Options, double ElapsedS);
    private sealed record WorldChild(string Entry, string Name, IPCB3D_Shape Shape, uint ShapeType);
    private sealed record WorldAssembly(string Label, string Name, List<WorldChild> Children);
    private sealed class WorldIndex(List<Solid> solids)
    {
        internal List<Solid> Solids { get; } = solids;
        internal Dictionary<int, Solid[]> ByCount { get; } = solids.GroupBy(s => s.Vertices.Length).ToDictionary(g => g.Key, g => g.ToArray());
        /// <summary>Largest per-solid frame error when every solid coincides with a world solid, else null.</summary>
        internal double? Match(List<Solid> placed, double tolerance)
        {
            if (placed.Count == 0)
                return null;
            var worst = 0.0;
            foreach (var solid in placed)
            {
                if (solid.Vertices.Length == 0 || !ByCount.TryGetValue(solid.Vertices.Length, out var candidates))
                    return null;
                double? best = null;
                foreach (var candidate in candidates)
                    if (candidate.Bounds.Overlaps(solid.Bounds, tolerance) && FrameError(solid.Vertices, candidate.Vertices, tolerance) is double error && (best is null || error < best))
                        best = error;
                if (best is null)
                    return null;
                worst = Math.Max(worst, best.Value);
            }
            return worst;
        }
    }

    internal static Outcome Run(IClient client, string mbaPath, MBA.IMBA_ServerDocument document, MBA2.IMBA2_SDK_Document sdk, Dictionary<(int Part, int Component), object> identities, Options options)
    {
        var timer = Stopwatch.StartNew();
        var errors = new List<object>();
        var root = Path.GetDirectoryName(mbaPath)!;
        var parts = Enumerable.Range(0, sdk.GetPartCount()).Select(sdk.GetPart).ToArray();
        var matrices = parts.ToDictionary(part => part.GetPartId(), part => MatrixArray(part.GetTransform()));
        foreach (var (id, m) in matrices)
            if (m.Any(v => !double.IsFinite(v)) || m[3] != 0 || m[7] != 0 || m[11] != 0 || m[15] != 1)
                throw new ApiException(422, "MBA_OCC_FRAME_UNQUALIFIED", "Part matrix is not a finite homogeneous transform.", new { part_id = id, matrix = m });
        var unsupported = parts.Where(part => PartKind(part) is not ("pcb" or "step")).Select(part => new { part_id = part.GetPartId(), part_type = part.GetPartType().ToString() }).ToArray();
        if (unsupported.Length > 0)
            throw new ApiException(422, "MBA_OCC_GEOMETRY_UNSUPPORTED", "Only PCB and STEP parts are supported by the cross-board check.", new { parts = unsupported });
        // Part broadphase on the native MBA part bounds; same-part pairs are PCB DRC's (kind 24).
        var partBoxes = parts.ToDictionary(part => part.GetPartId(), part => { var b = MultiBoardAssemblyActions.BoundsValues(document, part); return new Box(b.MinX, b.MinY, b.MinZ, b.MaxX, b.MaxY, b.MaxZ); });
        var partPairs = new List<(int A, int B)>();
        for (var i = 0; i < parts.Length; i++)
            for (var j = i + 1; j < parts.Length; j++)
                if (partBoxes[parts[i].GetPartId()].Overlaps(partBoxes[parts[j].GetPartId()], options.ClearanceMm + PartBroadphaseMarginMm))
                    partPairs.Add((parts[i].GetPartId(), parts[j].GetPartId()));
        var involved = parts.Where(part => partPairs.Any(pair => pair.A == part.GetPartId() || pair.B == part.GetPartId())).ToArray();
        var componentCount = involved.Sum(part => part.GetComponents().GetCount());
        if (componentCount > options.MaxComponents)
            throw new ApiException(422, "MBA_OCC_SCOPE_TOO_LARGE", "The cross-board check exceeds max_components.", new { component_count = componentCount, max_components = options.MaxComponents, candidate_part_pairs = partPairs.Select(p => new[] { p.A, p.B }) });
        var sources = involved.ToDictionary(part => part.GetPartId(), part => ResolvePath(root, part.GetDocumentPath()));
        foreach (var (id, source) in sources)
            if (!File.Exists(source))
                throw new ApiException(404, "MBA_PART_SOURCE_NOT_FOUND", source, new { part_id = id });
        AutomationModule.LeaseDocumentPaths(sources.Where(pair => PartKind(parts.Single(p => p.GetPartId() == pair.Key)) == "pcb").Select(pair => pair.Value).ToArray());
        foreach (var (_, source) in sources)
            if (IClientHelper.GetDocumentByPath(client, source) is { } open && open.GetModified())
                throw new ApiException(409, "MBA_INPUT_UNSAVED", "Save or revert the referenced document before validating; the check reads saved geometry only.", new { path = source });
        var inputHashes = sources.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(path => path, MultiBoardAssemblyActions.Hash, StringComparer.OrdinalIgnoreCase);
        var sdkBefore = SdkState(sdk);
        var ownScratch = options.ScratchDirectory is null;
        var scratch = options.ScratchDirectory ?? Path.Combine(Path.GetTempPath(), "etch-mba-brep", Guid.NewGuid().ToString("N"));
        if (Directory.Exists(scratch) || File.Exists(scratch))
            throw new ApiException(409, "MBA_OCC_SCRATCH_NOT_FRESH", scratch);
        Directory.CreateDirectory(scratch);
        var opened = new List<IServerDocument>();
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var wrapper = IPCB_ServerInterfaceHelper.GetOccWrapper(server) ?? throw new ApiException(503, "OCC_WRAPPER_UNAVAILABLE", "");
        IPCB3D_ShapeTool? createdTool;
        if (IOccWrapperHelper.CreateShapeTool(wrapper, out createdTool) != 0 || createdTool is null)
            throw new ApiException(503, "OCC_SHAPE_TOOL_MISSING", "");
        var kernel = new Kernel(wrapper, createdTool);
        kernel.Owned.Add(createdTool);
        var bodies = new List<Body>();
        var partRows = new List<object>();
        var timings = new Dictionary<string, double>(StringComparer.Ordinal);
        try
        {
            // World-frame reference: MBA's own STEP of the assembly (state-neutral, G7b 3b8bc540/f2563e6e).
            var stage = Stopwatch.StartNew();
            var worldPath = Path.Combine(scratch, "mba-world.step");
            sdk.Export3DStep(worldPath, "");
            if (!File.Exists(worldPath))
                throw new ApiException(422, "MBA_OCC_FRAME_UNQUALIFIED", "MBA world STEP export produced no file.", new { path = worldPath });
            timings["world_export_s"] = stage.Elapsed.TotalSeconds;
            stage.Restart();
            var (worldDocument, worldShape) = LoadStepDocument(kernel, worldPath) ?? throw new ApiException(422, "MBA_OCC_FRAME_UNQUALIFIED", "MBA world STEP did not load.", new { path = worldPath });
            var world = new WorldIndex(Solids(kernel, worldShape));
            var assemblies = WorldAssemblies(kernel, worldDocument);
            timings["world_load_s"] = stage.Elapsed.TotalSeconds;
            stage.Restart();
            var natives = new Dictionary<string, NativeExport>(StringComparer.Ordinal);
            var usedAssemblies = new HashSet<string>(StringComparer.Ordinal);
            foreach (var part in involved)
            {
                var id = part.GetPartId();
                if (PartKind(part) == "step")
                {
                    // The whole STEP file is one body, attributed to the part's `$BOARD$` SDK component
                    // (native Check Collisions reports STEP parts as `$BOARD$`, 77551b0d…61df).
                    var stepComponents = StepComponentNames(part);
                    var componentId = PartComponent(part, "$BOARD$", identities);
                    var shape = componentId is null ? null : LoadStep(kernel, sources[id]);
                    if (componentId is null || shape is null)
                    {
                        errors.Add(new { code = "MBA_OCC_GEOMETRY_UNSUPPORTED", part_id = id, path = sources[id], reason = componentId is null ? "STEP part has no unique $BOARD$ SDK component" : "STEP part file has no loadable solid", sdk_components = stepComponents });
                        partRows.Add(new { part_id = id, kind = "step", path = sources[id], sdk_components = stepComponents });
                        continue;
                    }
                    var body = new Body { PartId = id, ComponentId = componentId.Value, Name = Path.GetFileName(sources[id]), Source = "step-part" };
                    Place(kernel, body, shape, matrices[id]);
                    WithLocal(body, Solids(kernel, shape), Inverse(matrices[id]));
                    body.FrameErrorMm = world.Match(body.Solids, options.FrameToleranceMm);
                    if (body.FrameErrorMm is null)
                        errors.Add(new { code = "MBA_OCC_FRAME_UNQUALIFIED", part_id = id, name = body.Name, reason = "placed STEP part solids do not coincide with the MBA world STEP" });
                    else
                        bodies.Add(body);
                    partRows.Add(new { part_id = id, kind = "step", path = sources[id], component_id = componentId, sdk_components = stepComponents, solids = body.Solids.Count, frame_error_mm = body.FrameErrorMm });
                    continue;
                }
                var hash = inputHashes[sources[id]];
                if (!natives.TryGetValue(hash, out var native))
                    natives[hash] = native = Native(client, kernel, sources[id], opened);
                bodies.AddRange(PcbBodies(kernel, part, matrices[id], native, assemblies, usedAssemblies, world, identities, options, errors, partRows));
            }
            timings["bodies_s"] = stage.Elapsed.TotalSeconds;
            stage.Restart();
            if (SdkState(sdk) != sdkBefore)
                throw new ApiException(500, "MBA_VALIDATE_MUTATED_STATE", "The MBA model changed during a read-only check.", new { mba_path = mbaPath });
            var counts = new Dictionary<string, int>(StringComparer.Ordinal) { ["candidate_body_pairs"] = 0, ["checked_solid_pairs"] = 0, ["clear"] = 0, ["aabb_clear"] = 0, ["lower_bound_skipped_solid_pairs"] = 0 };
            var verdicts = new Dictionary<((int, int), (int, int)), string>();
            var opTimes = new Dictionary<string, double>(StringComparer.Ordinal) { ["common_s"] = 0, ["distance_s"] = 0 };
            var findings = Pairs(kernel, bodies, partPairs, identities, options.ClearanceMm, counts, verdicts, opTimes).ToList();
            foreach (var (key, value) in opTimes)
                timings["pairs_" + key] = value;
            timings["pairs_s"] = stage.Elapsed.TotalSeconds;
            foreach (var (path, hash) in inputHashes)
                if (MultiBoardAssemblyActions.Hash(path) != hash)
                    throw new ApiException(500, "MBA_VALIDATE_MUTATED_FILE", path);
            foreach (var path in inputHashes.Keys)
                if (IClientHelper.GetDocumentByPath(client, path) is { } open && open.GetModified())
                    throw new ApiException(500, "MBA_VALIDATE_DIRTIED_INPUT", "A native export dirtied a referenced document.", new { path });
            var frameUnqualified = errors.Any(e => JsonSerializer.SerializeToElement(e).TryGetProperty("code", out var code) && code.GetString() == "MBA_OCC_FRAME_UNQUALIFIED");
            var status = frameUnqualified ? "frame-unqualified" : "ran";
            timer.Stop();
            return new Outcome(status, findings, errors, new
            {
                status,
                kernel = "installed Altium OCC (IOccWrapper / IPCB3D_ShapeTool)",
                kernel_limits = new
                {
                    brep_validity_check = false,
                    boolean_input_check = false,
                    volume = false,
                    fuzzy_value = false,
                    non_destructive_flag = false,
                    overlap_rule = "any constituent Common with >= 1 solid whose bounding box exceeds suspect_common_volume_mm3 and suspect_common_thickness_mm",
                    suspect_common_volume_mm3 = SuspectCommonVolumeMm3,
                    suspect_common_thickness_mm = SuspectCommonThicknessMm,
                    unresolved_rule = "failed MinDistance/Common status, null result, or only suspect Commons; never clear"
                },
                clearance_mm = options.ClearanceMm,
                candidate_part_pairs = partPairs.Select(p => new[] { p.A, p.B }).ToArray(),
                candidate_body_pairs = counts["candidate_body_pairs"],
                checked_solid_pairs = counts["checked_solid_pairs"],
                clear_body_pairs = counts["clear"],
                aabb_clear_body_pairs = counts["aabb_clear"],
                lower_bound_skipped_solid_pairs = counts["lower_bound_skipped_solid_pairs"],
                verdict_counts = verdicts.Values.GroupBy(v => v).ToDictionary(g => g.Key, g => g.Count()),
                frame = new { tolerance_mm = options.FrameToleranceMm, reference = "IMBA2_SDK_Document.Export3DStep world STEP solids", world_solids = world.Solids.Count, world_assemblies = assemblies.Count, qualified = !frameUnqualified,
                    largest_world_assemblies = assemblies.OrderByDescending(a => a.Children.Count).Take(12).Select(a => new { label = a.Label, name = a.Name, children = a.Children.Count, child_names = a.Children.Take(8).Select(c => c.Name + "@" + c.Entry + "/t" + c.ShapeType) }) },
                parts = partRows,
                bodies = bodies.Select(body => new { part_id = body.PartId, component_id = body.ComponentId, name = body.Name, source = body.Source, native_label = body.NativeLabel, solids = body.Solids.Count, frame_error_mm = body.FrameErrorMm, local_bounds = body.LocalBoundsQualified }).ToArray(),
                native_exports = natives.Select(pair => new { source_sha256 = pair.Key, labels = pair.Value.Labels.Count, export_options = pair.Value.Options, outline_mm = pair.Value.OutlineMm?.Json(), elapsed_s = pair.Value.ElapsedS }).ToArray(),
                provenance = new { board_body = "IPCB_Board3DModelExporter.ExportBoard3DModelToOCCDoc label matching the PCB outline", component_bodies = "MBA world STEP component labels, or a uniquely frame-matched native PCB BREP label", world_reference = "IMBA2_SDK_Document.Export3DStep", input_hashes = inputHashes, scratch_directory = ownScratch ? null : scratch },
                timings_s = timings,
                elapsed_s = timer.Elapsed.TotalSeconds
            }, verdicts);
        }
        finally
        {
            foreach (var value in Enumerable.Reverse(kernel.Owned).Distinct(ReferenceEqualityComparer.Instance))
                if (value is not null && Marshal.IsComObject(value))
                    Marshal.ReleaseComObject(value);
            foreach (var doc in opened)
                if (!doc.GetModified())
                    IClientHelper.CloseDocument(client, doc);
            if (ownScratch)
                try { Directory.Delete(scratch, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Native PCB BREP export of one source PCB (closed after use when etch opened it); labels with solids plus the PCB outline bounds.</summary>
    private static NativeExport Native(IClient client, Kernel kernel, string pcbPath, List<IServerDocument> opened)
    {
        var timer = Stopwatch.StartNew();
        if (IClientHelper.GetDocumentByPath(client, pcbPath) is null)
            opened.Add(IClientHelper.OpenDocument(client, "PCB", pcbPath) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", pcbPath));
        var server = PCB.GlobalVars.PCBServer!;
        var board = IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, pcbPath) ?? throw new ApiException(422, "PCB_BOARD_UNAVAILABLE", pcbPath);
        var exporter = IPCB_ServerInterfaceHelper.Board3DModelExporter(server) ?? throw new ApiException(503, "PCB_3D_EXPORTER_UNAVAILABLE", pcbPath);
        string ExportOptions() => string.Join("|", IPCB_Board3DModelExporterHelper.GetState_ExportComponentOptions(exporter), IPCB_Board3DModelExporterHelper.GetState_ExportModelsOption(exporter),
            IPCB_Board3DModelExporterHelper.GetState_ExportHolesOption(exporter), IPCB_Board3DModelExporterHelper.GetState_ExportCopperOption(exporter));
        var optionsBefore = ExportOptions();
        IOCCDocument? nativeDocument;
        if (IOccWrapperHelper.CreateOccDocument(kernel.Wrapper, out nativeDocument) != 0 || nativeDocument is null)
            throw new ApiException(503, "OCC_DOCUMENT_MISSING", pcbPath);
        kernel.Owned.Add(nativeDocument);
        IPCB_Board3DModelExporterHelper.ExportBoard3DModelToOCCDoc(exporter, nativeDocument, board, null!);
        if (ExportOptions() != optionsBefore)
            throw new ApiException(500, "MBA_OCC_EXPORT_OPTIONS_CHANGED", pcbPath, new { before = optionsBefore, after = ExportOptions() });
        var labels = Labels(kernel, nativeDocument);
        Box? outline = null;
        if (IPCB_BoardHelper.GetState_BoardOutline(board) is { } boardOutline)
        {
            var r = IPCB_PrimitiveHelper.BoundingRectangle((IPCB_Primitive)boardOutline);
            double X(int v) => NativeUnits.CoordToMillimeters((long)v - board.GetState_XOrigin());
            double Y(int v) => NativeUnits.CoordToMillimeters((long)v - board.GetState_YOrigin());
            outline = new Box(Math.Min(X(r.X1), X(r.X2)), Math.Min(Y(r.Y1), Y(r.Y2)), 0, Math.Max(X(r.X1), X(r.X2)), Math.Max(Y(r.Y1), Y(r.Y2)), 0);
        }
        return new NativeExport(labels, outline, ComponentRects(board), optionsBefore, timer.Elapsed.TotalSeconds);
    }

    /// <summary>XY bounds (mm, board origin) of each component's 3D bodies; duplicate designators are dropped.</summary>
    private static Dictionary<string, Box> ComponentRects(IPCB_Board board)
    {
        var result = new Dictionary<string, Box>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        double X(int v) => NativeUnits.CoordToMillimeters((long)v - board.GetState_XOrigin());
        double Y(int v) => NativeUnits.CoordToMillimeters((long)v - board.GetState_YOrigin());
        foreach (var component in PcbRuleActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)TObjectId.eComponentObject).Cast<IPCB_Component>())
        {
            var designator = IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? "";
            var boxes = new List<Box>();
            var iterator = IPCB_GroupHelper.GroupIterator_Create((IPCB_Group)component) ?? throw new ApiException(422, "PCB_GROUP_ITERATOR_UNAVAILABLE", designator);
            try
            {
                iterator.SetState_FilterAll();
                for (var primitive = IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                    if (primitive.Internal_GetState_ObjectID() == (int)TObjectId.eComponentBodyObject)
                    {
                        var r = IPCB_PrimitiveHelper.BoundingRectangle(primitive);
                        boxes.Add(new Box(Math.Min(X(r.X1), X(r.X2)), Math.Min(Y(r.Y1), Y(r.Y2)), 0, Math.Max(X(r.X1), X(r.X2)), Math.Max(Y(r.Y1), Y(r.Y2)), 0));
                    }
            }
            finally { var owned = iterator; IPCB_GroupHelper.GroupIterator_Destroy((IPCB_Group)component, ref owned); }
            if (boxes.Count == 0 || designator.Length == 0)
                continue;
            if (!result.TryAdd(designator, Box.Union(boxes)))
                duplicates.Add(designator);
        }
        foreach (var name in duplicates)
            result.Remove(name);
        return result;
    }


    private static List<Body> PcbBodies(Kernel kernel, MBA2.IMBA2_SDK_Part part, double[] matrix, NativeExport native, List<WorldAssembly> assemblies, HashSet<string> used, WorldIndex world,
        Dictionary<(int Part, int Component), object> identities, Options options, List<object> errors, List<object> partRows)
    {
        var id = part.GetPartId();
        var list = part.GetComponents();
        var components = Enumerable.Range(0, list.GetCount()).Select(list.GetItems).OfType<MBA2.IMBA2_SDK_Component>().Select(c => (Id: c.GetComponentId(), Name: c.GetName())).ToArray();
        var names = components.Where(c => c.Name != "$BOARD$").Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        var bodies = new List<Body>();
        // 1. The world assembly of this part: as many component children as SDK components, every
        //    child coinciding solid for solid with the world STEP solids, either as stored (the MBA
        //    STEP bakes non-identity part placements into the assembly) or placed with this part's SDK
        //    matrix (identity placements). MBA STEP component labels carry NAUO numbers, not
        //    designators, so the assembly is chosen by step 2 resolving every child of it.
        var census = new List<object>();
        var inverse = Inverse(matrix);
        var placedLabels = new Dictionary<string, List<Solid>>(StringComparer.Ordinal); // native labels placed once per part
        var identity = matrix.Select((v, i) => Math.Abs(v - (i % 5 == 0 ? 1 : 0)) <= 1e-12).All(ok => ok);
        Resolution? found = null;
        // Prefer an assembly no earlier part used (identical boards share geometry).
        foreach (var assembly in assemblies.Where(a => a.Children.Count == components.Length).OrderBy(a => used.Contains(a.Label)))
            foreach (var stored in identity ? [false] : new[] { true, false })
            {
                var placed = assembly.Children.Select(child => stored ? Solids(kernel, child.Shape) : PlaceSolids(kernel, child.Shape, matrix)).ToList();
                var frame = placed.Select(solids => world.Match(solids, options.FrameToleranceMm)).ToArray();
                var unmatched = frame.Count(e => e is null);
                Resolution? candidate = unmatched > 0 ? null : Resolve(kernel, placedLabels, assembly, placed, stored ? inverse : null, frame.Max(e => e!.Value), stored, native, names, matrix, world, options);
                census.Add(new { label = assembly.Label, name = assembly.Name, children = assembly.Children.Count, frame = stored ? "stored-world" : "sdk-part-matrix", unmatched_children = unmatched, unresolved_children = candidate?.Unresolved });
                if (candidate is not null && (found is null || candidate.Unresolved < found.Unresolved))
                    found = candidate;
                if (found is { Unresolved: 0 })
                    goto located;
            }
        located:
        if (found is null)
        {
            errors.Add(new { code = "MBA_OCC_FRAME_UNQUALIFIED", part_id = id, reason = "no MBA world STEP assembly coincides with the world solids (as stored or under the SDK part matrix)", candidates = census });
            partRows.Add(new { part_id = id, kind = "pcb", world_assembly = (string?)null, candidates = census });
            return bodies;
        }
        used.Add(found.Assembly.Label);
        var rows = found.Rows;
        var resolved = found.Resolved;
        var worldBoards = found.WorldBoards;
        var unresolvedChildren = Enumerable.Range(0, resolved.Length).Where(k => resolved[k].Name is null).Select(k => found.Assembly.Children[k].Entry).ToArray();
        var missing = names.Where(n => !resolved.Any(r => r.Name == n)).ToArray();
        if (unresolvedChildren.Length > 0 || missing.Length > 0)
            errors.Add(new { code = "MBA_OCC_GEOMETRY_UNSUPPORTED", part_id = id, reason = "world STEP children without a unique geometric identity (their pairs are not checked)", children = unresolvedChildren, sdk_components_without_body = missing });
        // 3. Board: the native label whose XY bounds equal the PCB outline and whose Z range equals the
        //    world STEP board child (G7b label 0:1:1:2 "Board"; its unplaced definition 0:1:1:3 sits at
        //    +Z and a component model also carries a "Board" label, so names alone are unsafe).
        var boardCandidates = native.OutlineMm is not { } outline ? [] : native.Labels.Where(label => label.Solids.Count == 1 && Near(label.Solids[0].Bounds, outline, OutlineToleranceMm) &&
            label.Solids[0].Bounds.MaxZ - label.Solids[0].Bounds.MinZ > 0).ToArray();
        var boardSelected = Coincident(boardCandidates.Where(label => worldBoards.Count == 1 && Math.Abs(label.Solids[0].Bounds.MinZ - worldBoards[0].MinZ) <= WorldBoardToleranceMm &&
            Math.Abs(label.Solids[0].Bounds.MaxZ - worldBoards[0].MaxZ) <= WorldBoardToleranceMm).ToArray(), options.FrameToleranceMm);
        var boardComponent = PartComponent(part, "$BOARD$", identities);
        object BoardCandidate(LabelShape l) => new { label = l.Label, name = l.Name, vertices = l.Vertices.Length, bounds_mm = l.Solids[0].Bounds.Json() };
        if (boardSelected.Length != 1 || boardComponent is null)
            errors.Add(new { code = "MBA_OCC_GEOMETRY_UNSUPPORTED", part_id = id, reason = boardComponent is null ? "no unique $BOARD$ SDK component" : $"{boardSelected.Length} distinct native labels match the PCB outline and the world board Z range (exactly one required)",
                outline_mm = native.OutlineMm?.Json(), world_board_mm = worldBoards.Select(b => b.Json()), candidates = boardCandidates.Select(BoardCandidate) });
        else
        {
            var boardBody = new Body { PartId = id, ComponentId = boardComponent.Value, Name = "$BOARD$", Source = "native-pcb-brep", NativeLabel = boardSelected[0].Label };
            Place(kernel, boardBody, boardSelected[0].Shape, matrix);
            WithLocal(boardBody, boardSelected[0].Solids, inverse);
            bodies.Add(boardBody);
        }
        foreach (var (name, solids, label, error, local) in resolved)
        {
            if (name is null || name == "$BOARD$")
                continue;
            var component = components.Single(c => c.Name == name);
            var body = new Body { PartId = id, ComponentId = component.Id, Name = name, Source = label is null ? "mba-world-step" : "native-pcb-brep", NativeLabel = label?.Label, Solids = solids, FrameErrorMm = error };
            WithLocal(body, local, inverse);
            body.Bounds = body.Solids.Count == 0 ? null : Box.Union(body.Solids.Select(s => s.Bounds));
            bodies.Add(body);
        }
        partRows.Add(new { part_id = id, kind = "pcb", board_label = bodies.FirstOrDefault(b => b.Name == "$BOARD$")?.NativeLabel, world_assembly = found.Assembly.Label, world_assembly_name = found.Assembly.Name,
            world_frame = found.Stored ? "stored-world" : "sdk-part-matrix", world_frame_error_mm = found.FrameError, native_replacements = bodies.Count(b => b.Name != "$BOARD$" && b.Source == "native-pcb-brep"), candidates = census, components = rows });
        return bodies;
    }

    private sealed class Resolution
    {
        internal required WorldAssembly Assembly;
        internal required bool Stored;
        internal required double FrameError;
        internal required (string? Name, List<Solid> Solids, LabelShape? Native, double? Error, List<Solid> Local)[] Resolved;
        internal required List<object> Rows;
        internal required List<Box> WorldBoards;
        internal int Unresolved;
    }

    /// <summary>
    /// Identity per world child, by geometry: a uniquely coinciding native PCB label named like an SDK
    /// component (placed with the part matrix), else the unique PCB component whose 3D-body XY bounds
    /// equal the child's in the PCB source frame; both must agree when both exist. The board child
    /// equals the outline. Duplicate claims are dropped.
    /// </summary>
    private static Resolution Resolve(Kernel kernel, Dictionary<string, List<Solid>> placedLabels, WorldAssembly assembly, List<List<Solid>> placedChildren, double[]? toLocal, double frameError, bool stored, NativeExport native,
        HashSet<string> names, double[] matrix, WorldIndex world, Options options)
    {
        var rows = new List<object>();
        var claimed = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var resolved = new (string? Name, List<Solid> Solids, LabelShape? Native, double? Error, List<Solid> Local)[assembly.Children.Count];
        var worldBoards = new List<Box>();
        for (var k = 0; k < assembly.Children.Count; k++)
        {
            var child = assembly.Children[k];
            var placed = placedChildren[k];
            var localSolids = toLocal is null ? Solids(kernel, child.Shape) : PlaceSolids(kernel, child.Shape, toLocal);
            var local = Box.Union(localSolids.Select(s => s.Bounds));
            var reference = placed.SelectMany(s => s.Vertices).Distinct().ToArray();
            var nativeMatches = native.Labels.Where(label => label.Vertices.Length == reference.Length)
                .Select(label => (label, placed: placedLabels.TryGetValue(label.Label, out var cached) ? cached : placedLabels[label.Label] = PlaceSolids(kernel, label.Shape, matrix)))
                .Select(item => (item.label, item.placed, error: FrameError(item.placed.SelectMany(s => s.Vertices).Distinct().ToArray(), reference, options.FrameToleranceMm)))
                .Where(item => item.error is double).ToArray();
            if (nativeMatches.Length > 1 && nativeMatches.Skip(1).All(item => FrameError(item.label.Vertices, nativeMatches[0].label.Vertices, options.FrameToleranceMm) is double))
                nativeMatches = [nativeMatches[0]];
            var nativeNames = nativeMatches.Select(m => m.label.Name).Where(names.Contains).Distinct(StringComparer.Ordinal).ToArray();
            var rectNames = native.ComponentRects.Where(pair => names.Contains(pair.Key) && Near(pair.Value, local, ComponentRectToleranceMm)).Select(pair => pair.Key).ToArray();
            var isBoard = placed.Count == 1 && native.OutlineMm is { } o && Near(local, o, WorldBoardToleranceMm);
            if (isBoard)
                worldBoards.Add(local);
            string? name = isBoard && nativeNames.Length == 0 ? "$BOARD$"
                : nativeNames.Length == 1 && (rectNames.Length == 0 || rectNames.SequenceEqual(nativeNames)) ? nativeNames[0]
                : nativeNames.Length == 0 && rectNames.Length == 1 ? rectNames[0] : null;
            var unique = nativeMatches.Length == 1 && name is not null && name != "$BOARD$" && nativeMatches[0].label.Name == name;
            resolved[k] = (name, unique ? nativeMatches[0].placed : placed, unique ? nativeMatches[0].label : null, unique ? nativeMatches[0].error : world.Match(placed, options.FrameToleranceMm),
                unique ? nativeMatches[0].label.Solids : localSolids);
            if (name is not null)
                (claimed.TryGetValue(name, out var owners) ? owners : claimed[name] = []).Add(k);
            var bestRect = native.ComponentRects.Where(pair => names.Contains(pair.Key)).Select(pair => (pair.Key, delta: Delta(pair.Value, local))).OrderBy(item => item.delta).FirstOrDefault();
            rows.Add(new { child = child.Entry, nauo = child.Name, identity = name, native_names = nativeMatches.Select(m => m.label.Name).ToArray(), native_label_matches = nativeMatches.Length, rect_names = rectNames,
                nearest_rect = bestRect.Key, nearest_rect_delta_mm = bestRect.Key is null ? (double?)null : bestRect.delta, solids = placed.Count, vertices = reference.Length, source = unique ? "native-pcb-brep" : "mba-world-step", native_label = unique ? nativeMatches[0].label.Label : null });
        }
        foreach (var (_, owners) in claimed.Where(pair => pair.Value.Count > 1))
            foreach (var k in owners)
                resolved[k].Name = null;
        var unresolved = resolved.Count(r => r.Name is null) + names.Count(n => !resolved.Any(r => r.Name == n));
        return new Resolution { Assembly = assembly, Stored = stored, FrameError = frameError, Resolved = resolved, Rows = rows, WorldBoards = worldBoards, Unresolved = unresolved };
    }

    /// <summary>Inverse of a row-vector affine matrix (same 16-value layout, translation in m12..m14).</summary>
    private static double[] Inverse(double[] m)
    {
        double a = m[0], b = m[1], c = m[2], d = m[4], e = m[5], f = m[6], g = m[8], h = m[9], i = m[10];
        var det = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
        if (!double.IsFinite(det) || Math.Abs(det) < 1e-12)
            throw new ApiException(422, "MBA_OCC_FRAME_UNQUALIFIED", "Part matrix is singular.", new { matrix = m });
        double[] r =
        [
            (e * i - f * h) / det, (c * h - b * i) / det, (b * f - c * e) / det, 0,
            (f * g - d * i) / det, (a * i - c * g) / det, (c * d - a * f) / det, 0,
            (d * h - e * g) / det, (b * g - a * h) / det, (a * e - b * d) / det, 0,
            0, 0, 0, 1
        ];
        r[12] = -(m[12] * r[0] + m[13] * r[4] + m[14] * r[8]);
        r[13] = -(m[12] * r[1] + m[13] * r[5] + m[14] * r[9]);
        r[14] = -(m[12] * r[2] + m[13] * r[6] + m[14] * r[10]);
        return r;
    }

    /// <summary>XY bounds equal within <paramref name="tolerance"/> (Z is not compared).</summary>
    private static bool Near(Box a, Box b, double tolerance) => Delta(a, b) <= tolerance;
    private static double Delta(Box a, Box b) => new[] { Math.Abs(a.MinX - b.MinX), Math.Abs(a.MaxX - b.MaxX), Math.Abs(a.MinY - b.MinY), Math.Abs(a.MaxY - b.MaxY) }.Max();

    /// <summary>Attaches source-frame bounds when the local solids correspond one to one (same count, same order).</summary>
    private static void WithLocal(Body body, List<Solid> local, double[] toLocal)
    {
        body.ToLocal = toLocal;
        if (local.Count != body.Solids.Count)
            return;
        // Correspondence guard: each local box mapped back to the world must enclose its world solid
        // box (1e-3 mm); otherwise no local bound is used for this body (never a wrong skip).
        var forward = Inverse(toLocal);
        for (var i = 0; i < local.Count; i++)
        {
            var mapped = Transform(local[i].Bounds, forward);
            var world = body.Solids[i].Bounds;
            if (world.MinX < mapped.MinX - 1e-3 || world.MinY < mapped.MinY - 1e-3 || world.MinZ < mapped.MinZ - 1e-3 ||
                world.MaxX > mapped.MaxX + 1e-3 || world.MaxY > mapped.MaxY + 1e-3 || world.MaxZ > mapped.MaxZ + 1e-3)
                return;
        }
        for (var i = 0; i < local.Count; i++)
            body.Solids[i] = body.Solids[i] with { Local = local[i].Bounds };
        body.LocalBoundsQualified = true;
    }

    /// <summary>
    /// Lower bound on the distance between two placed solids: the separation of one solid's
    /// source-frame box from the source-frame box enclosing the other's world box (rigid frames
    /// preserve distance), the larger of both directions; 0 when unknown.
    /// </summary>
    private static double LowerBound(Body leftBody, Solid left, Body rightBody, Solid right)
    {
        var bound = 0.0;
        if (left.Local is { } l && leftBody.ToLocal is { } lm)
            bound = Math.Max(bound, Separation(l, Transform(right.Bounds, lm)));
        if (right.Local is { } r && rightBody.ToLocal is { } rm)
            bound = Math.Max(bound, Separation(r, Transform(left.Bounds, rm)));
        return bound;
    }
    private static double Separation(Box a, Box b)
    {
        var dx = Math.Max(0, Math.Max(a.MinX - b.MaxX, b.MinX - a.MaxX));
        var dy = Math.Max(0, Math.Max(a.MinY - b.MaxY, b.MinY - a.MaxY));
        var dz = Math.Max(0, Math.Max(a.MinZ - b.MaxZ, b.MinZ - a.MaxZ));
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }
    private static double Coverage(Box a, Box b)
    {
        var inter = Math.Max(0, Math.Min(a.MaxX, b.MaxX) - Math.Max(a.MinX, b.MinX)) * Math.Max(0, Math.Min(a.MaxY, b.MaxY) - Math.Max(a.MinY, b.MinY)) * Math.Max(0, Math.Min(a.MaxZ, b.MaxZ) - Math.Max(a.MinZ, b.MinZ));
        var smaller = Math.Min(a.Volume, b.Volume);
        return smaller > 0 ? inter / smaller : 0;
    }
    /// <summary>Axis-aligned box enclosing <paramref name="box"/> mapped by a row-vector affine matrix.</summary>
    private static Box Transform(Box box, double[] m)
    {
        var points = (from x in new[] { box.MinX, box.MaxX } from y in new[] { box.MinY, box.MaxY } from z in new[] { box.MinZ, box.MaxZ }
                      select (X: x * m[0] + y * m[4] + z * m[8] + m[12], Y: x * m[1] + y * m[5] + z * m[9] + m[13], Z: x * m[2] + y * m[6] + z * m[10] + m[14])).ToArray();
        // 1e-6 mm pad absorbs float rounding of the corner mapping.
        return new Box(points.Min(p => p.X) - 1e-6, points.Min(p => p.Y) - 1e-6, points.Min(p => p.Z) - 1e-6, points.Max(p => p.X) + 1e-6, points.Max(p => p.Y) + 1e-6, points.Max(p => p.Z) + 1e-6);
    }

    /// <summary>The candidates when they all coincide with the first (one body listed under several labels), else unchanged.</summary>
    private static LabelShape[] Coincident(LabelShape[] candidates, double tolerance) =>
        candidates.Length > 1 && candidates.Skip(1).All(c => FrameError(c.Vertices, candidates[0].Vertices, tolerance) is double) ? [candidates[0]] : candidates;

    private static IEnumerable<Finding> Pairs(Kernel kernel, List<Body> bodies, List<(int A, int B)> partPairs, Dictionary<(int Part, int Component), object> identities, double clearance,
        Dictionary<string, int> counts, Dictionary<((int, int), (int, int)), string> verdicts, Dictionary<string, double> opTimes)
    {
        var gap = clearance + 1e-6;
        foreach (var (a, b) in partPairs)
            foreach (var left in bodies.Where(body => body.PartId == a))
                foreach (var right in bodies.Where(body => body.PartId == b))
                {
                    var key = PairKey((left.PartId, left.ComponentId), (right.PartId, right.ComponentId));
                    if (left.Bounds is null || right.Bounds is null || !left.Bounds.Overlaps(right.Bounds, gap))
                    {
                        counts["clear"]++;
                        counts["aabb_clear"]++;
                        verdicts[key] = "clear";
                        continue;
                    }
                    counts["candidate_body_pairs"]++;
                    double? minimum = null;
                    object? closest = null;
                    var positives = new List<object>();
                    var suspects = new List<object>();
                    var failures = new List<object>();
                    var common = 0;
                    // Phase 1, Commons: overlap outranks every other verdict, so the first real positive
                    // constituent Common decides the pair (distance 0). Phase 2, only without overlap,
                    // failure or suspect Common (each of which outranks contact): MinDistance over the
                    // AABB-surviving constituent pairs, stopping at an exact 0 (contact).
                    // Constituent candidates: world AABBs within the clearance, minus pairs whose
                    // local-frame box separation (a rigid-frame lower bound on their distance, from
                    // either part's source frame) exceeds the clearance; ordered by AABB overlap
                    // coverage (box intersection over the smaller box) so a touching or penetrating
                    // constituent is usually met first without favouring merely large solids.
                    var candidates = new List<(int I, int J, double Depth)>();
                    for (var i = 0; i < left.Solids.Count; i++)
                        for (var j = 0; j < right.Solids.Count; j++)
                            if (left.Solids[i].Bounds.Overlaps(right.Solids[j].Bounds, gap))
                            {
                                if (LowerBound(left, left.Solids[i], right, right.Solids[j]) > gap)
                                {
                                    counts["lower_bound_skipped_solid_pairs"]++;
                                    continue;
                                }
                                candidates.Add((i, j, Coverage(left.Solids[i].Bounds, right.Solids[j].Bounds)));
                            }
                    candidates = [.. candidates.OrderByDescending(c => c.Depth)]; // stable: ties keep constituent order
                    counts["checked_solid_pairs"] += candidates.Count;
                    foreach (var (i, j, _) in candidates)
                    {
                        var watch = Stopwatch.StartNew();
                        var result = Common(kernel, left.Solids[i].Shape, right.Solids[j].Shape);
                        opTimes["common_s"] += watch.Elapsed.TotalSeconds;
                        if (result.Failure is { } failure)
                            failures.Add(new { solids = new[] { i, j }, operation = failure.Operation, status = failure.Status });
                        else if (result.Solids > 0)
                        {
                            var row = new { solids = new[] { i, j }, common_solids = result.Solids, common_bounds_mm = result.Bounds?.Json(), common_box_volume_mm3 = result.Bounds?.Volume };
                            if (result.Bounds is { } box && (box.Volume <= SuspectCommonVolumeMm3 || box.Thickness <= SuspectCommonThicknessMm))
                                suspects.Add(row);
                            else
                            {
                                positives.Add(row);
                                common += result.Solids;
                                minimum = 0;
                                break;
                            }
                        }
                    }
                    if (common == 0 && failures.Count == 0 && suspects.Count == 0)
                        foreach (var (i, j, _) in candidates)
                        {
                            var watch = Stopwatch.StartNew();
                            GeomPoint3D pa, pb;
                            double distance;
                            var distanceStatus = IPCB3D_ShapeToolHelper.MinDistance(kernel.Tool, left.Solids[i].Shape, right.Solids[j].Shape, out pa, out pb, out distance);
                            opTimes["distance_s"] += watch.Elapsed.TotalSeconds;
                            if (distanceStatus != 0 || !double.IsFinite(distance))
                            {
                                failures.Add(new { solids = new[] { i, j }, operation = "MinDistance", status = distanceStatus });
                                break;
                            }
                            if (minimum is null || distance < minimum)
                            {
                                minimum = distance;
                                closest = new { left = new[] { pa.X, pa.Y, pa.Z }, right = new[] { pb.X, pb.Y, pb.Z } };
                            }
                            if (distance == 0)
                                break;
                        }
                    var kind = common > 0 ? "overlap" : failures.Count > 0 || suspects.Count > 0 ? "unresolved" : minimum is double d && d <= clearance ? (d == 0 ? "contact" : "below-clearance") : "clear";
                    verdicts[key] = kind;
                    if (kind == "clear")
                    {
                        counts["clear"]++;
                        continue;
                    }
                    var code = kind != "unresolved" ? null : failures.Count > 0 ? "MBA_OCC_GEOMETRY_UNSUPPORTED" : "MBA_OCC_NUMERIC_SUSPECT";
                    var leftItem = MultiBoardAssemblyActions.CollisionItemFor(left.PartId, left.ComponentId, identities);
                    var rightItem = MultiBoardAssemblyActions.CollisionItemFor(right.PartId, right.ComponentId, identities);
                    yield return new Finding(MultiBoardAssemblyActions.CollisionId(leftItem, rightItem), leftItem, rightItem, (left.PartId, left.ComponentId), (right.PartId, right.ComponentId),
                        kind, minimum, common, closest, code, left.Source, right.Source, new { positive_constituents = positives, suspect_constituents = suspects, failures, left_label = left.NativeLabel, right_label = right.NativeLabel });
                }
    }

    private sealed record CommonResult(int Solids, Box? Bounds, (string Operation, int Status)? Failure);
    /// <summary>Common of two constituent solids, on copies so a destructive Boolean cannot alter later pairs.</summary>
    private static CommonResult Common(Kernel kernel, IPCB3D_Shape left, IPCB3D_Shape right)
    {
        IPCB3D_Shape? a, b, intersection;
        var status = IPCB3D_ShapeToolHelper.MakeCopy(kernel.Tool, left, out a);
        if (status != 0 || a is null)
            return new(0, null, ("MakeCopy", status));
        kernel.Owned.Add(a);
        status = IPCB3D_ShapeToolHelper.MakeCopy(kernel.Tool, right, out b);
        if (status != 0 || b is null)
            return new(0, null, ("MakeCopy", status));
        kernel.Owned.Add(b);
        status = IPCB3D_ShapeToolHelper.BoolShape_Common(kernel.Tool, a, b, out intersection);
        if (status != 0 || intersection is null)
            return new(0, null, ("BoolShape_Common", status));
        kernel.Owned.Add(intersection);
        if (IsNull(intersection))
            return new(0, null, null);
        var solids = Explore(kernel, intersection, SolidKind);
        if (solids is null)
            return new(0, null, ("explore Common", -1));
        if (solids.Count == 0)
            return new(0, null, null);
        bool empty;
        double x0, y0, z0, x1, y1, z1;
        var boxStatus = IPCB3D_ShapeToolHelper.GetBoundBox(kernel.Tool, intersection, out empty, out x0, out y0, out z0, out x1, out y1, out z1);
        return boxStatus != 0 || empty ? new(solids.Count, null, ("GetBoundBox Common", boxStatus)) : new(solids.Count, new Box(x0, y0, z0, x1, y1, z1), null);
    }

    /// <summary>Top-level native labels that carry solids, with their source-frame distinct vertices.</summary>
    private static List<LabelShape> Labels(Kernel kernel, IOCCDocument document)
    {
        var result = new List<LabelShape>();
        foreach (var label in LabelList(kernel, document, top: true))
        {
            IPCB3D_Shape? shape;
            if (IOCCDocumentHelper.GetShapeByLabel(document, label, out shape) != 0 || shape is null || IsNull(shape))
                continue;
            kernel.Owned.Add(shape);
            var solids = Solids(kernel, shape);
            if (solids.Count == 0)
                continue;
            result.Add(new LabelShape(label, LabelName(document, label), shape, solids, solids.SelectMany(s => s.Vertices).Distinct().ToArray()));
        }
        return result;
    }

    private static string[] LabelList(Kernel kernel, IOCCDocument document, bool top)
    {
        IPCB3D_StringList? list;
        var status = top ? IOCCDocumentHelper.GetTopLevelShapeLabels(document, out list) : IOCCDocumentHelper.GetFreeShapeLabels(document, out list);
        if (status != 0 || list is null)
            throw new ApiException(422, "MBA_OCC_GEOMETRY_UNSUPPORTED", "OCC document has no labels.");
        kernel.Owned.Add(list);
        uint count;
        list.GetCount(out count);
        if (count > 8192)
            throw new ApiException(422, "MBA_OCC_SCOPE_TOO_LARGE", "OCC document label bound exceeded.", new { count });
        var result = new List<string>();
        for (uint index = 0; index < count; index++)
            if (list.GetAt(index, out var label) == 0 && !string.IsNullOrEmpty(label))
                result.Add(label);
        return [.. result];
    }

    private static string LabelName(IOCCDocument document, string label) => document.GetLabelName(label, out var name) == 0 ? name ?? "" : "";

    /// <summary>
    /// Assemblies of the world STEP document: every top-level label with component children
    /// (<c>label:1</c>, <c>label:2</c>, …; XCAF component entries), a child being a solid or compound
    /// that contains solids. Face/edge sub-shape labels are not components and end the probe.
    /// </summary>
    private static List<WorldAssembly> WorldAssemblies(Kernel kernel, IOCCDocument document)
    {
        var result = new List<WorldAssembly>();
        foreach (var label in LabelList(kernel, document, top: true))
        {
            var children = new List<WorldChild>();
            for (var index = 1; index <= 4096; index++)
            {
                var entry = label + ":" + index;
                IPCB3D_Shape? shape;
                if (IOCCDocumentHelper.GetShapeByLabel(document, entry, out shape) != 0 || shape is null)
                    break;
                kernel.Owned.Add(shape);
                if (IsNull(shape) || shape.GetShapeType(out var type) != 0 || type > MaxSolidShapeType || Explore(kernel, shape, SolidKind) is not { Count: > 0 })
                    break;
                children.Add(new WorldChild(entry, LabelName(document, entry), shape, type));
            }
            if (children.Count > 0)
                result.Add(new WorldAssembly(label, LabelName(document, label), children));
        }
        return result;
    }

    private static List<Solid> PlaceSolids(Kernel kernel, IPCB3D_Shape shape, double[] m) => Solids(kernel, Transformed(kernel, shape, m, "placement"));

    private static IPCB3D_Shape Transformed(Kernel kernel, IPCB3D_Shape shape, double[] m, string name)
    {
        object? raw;
        if (kernel.Wrapper.CreateTransformation(out raw) != 0 || raw is not IPCB3D_Transformation transform)
            throw new ApiException(503, "OCC_TRANSFORMATION_UNAVAILABLE", name);
        kernel.Owned.Add(transform);
        if (transform.SetValues(m[0], m[4], m[8], m[12], m[1], m[5], m[9], m[13], m[2], m[6], m[10], m[14]) != 0)
            throw new ApiException(422, "MBA_OCC_FRAME_UNQUALIFIED", "Part matrix rejected by the OCC transformation.", new { name });
        IPCB3D_Shape? placed;
        if (IPCB3D_ShapeToolHelper.TransformShape(kernel.Tool, shape, transform, out placed) != 0 || placed is null || IsNull(placed))
            throw new ApiException(422, "MBA_OCC_GEOMETRY_UNSUPPORTED", "TransformShape failed.", new { name });
        kernel.Owned.Add(placed);
        return placed;
    }

    private static void Place(Kernel kernel, Body body, IPCB3D_Shape shape, double[] m)
    {
        body.Solids = PlaceSolids(kernel, shape, m);
        body.Bounds = body.Solids.Count == 0 ? null : Box.Union(body.Solids.Select(s => s.Bounds));
    }

    private static List<Solid> Solids(Kernel kernel, IPCB3D_Shape shape)
    {
        var result = new List<Solid>();
        foreach (var solid in Explore(kernel, shape, SolidKind) ?? throw new ApiException(422, "MBA_OCC_GEOMETRY_UNSUPPORTED", "Solid exploration failed."))
        {
            bool empty;
            double x0, y0, z0, x1, y1, z1;
            if (IPCB3D_ShapeToolHelper.GetBoundBox(kernel.Tool, solid, out empty, out x0, out y0, out z0, out x1, out y1, out z1) != 0 || empty)
                throw new ApiException(422, "MBA_OCC_GEOMETRY_UNSUPPORTED", "Solid bounding box unavailable.");
            result.Add(new Solid(solid, new Box(x0, y0, z0, x1, y1, z1), Distinct(kernel, solid)));
        }
        return result;
    }

    private static (IOCCDocument Document, IPCB3D_Shape Shape)? LoadStepDocument(Kernel kernel, string path)
    {
        IOCCDocument? document;
        if (IOccWrapperHelper.CreateOccDocument(kernel.Wrapper, out document) != 0 || document is null)
            return null;
        kernel.Owned.Add(document);
        document.LoadFromStep(path);
        IPCB3D_Shape? shape;
        if (IOCCDocumentHelper.GetShape(document, out shape) != 0 || shape is null || IsNull(shape))
            return null;
        kernel.Owned.Add(shape);
        return Explore(kernel, shape, SolidKind) is { Count: > 0 } ? (document, shape) : null;
    }

    private static IPCB3D_Shape? LoadStep(Kernel kernel, string path) => LoadStepDocument(kernel, path)?.Shape;

    private static bool IsNull(IPCB3D_Shape shape)
    {
        bool value;
        return shape.IsNull(out value) != 0 || value;
    }

    private static List<IPCB3D_Shape>? Explore(Kernel kernel, IPCB3D_Shape shape, uint kind)
    {
        IPCB3D_ShapeExplorer? explorer;
        if (IPCB3D_ShapeToolHelper.CreateShapeExplorer(kernel.Tool, out explorer) != 0 || explorer is null || IPCB3D_ShapeExplorerHelper.Init(explorer, shape, kind) != 0)
            return null;
        kernel.Owned.Add(explorer);
        var result = new List<IPCB3D_Shape>();
        while (true)
        {
            bool more;
            if (explorer.More(out more) != 0)
                return null;
            if (!more)
                return result;
            IPCB3D_Shape? current;
            if (IPCB3D_ShapeExplorerHelper.Current(explorer, out current) != 0 || current is null)
                return null;
            kernel.Owned.Add(current);
            result.Add(current);
            if (result.Count > 1_000_000 || explorer.Next() != 0)
                return null;
        }
    }

    /// <summary>Distinct vertex coordinates (mm), deduplicated at 1e-9 mm.</summary>
    private static (double X, double Y, double Z)[] Distinct(Kernel kernel, IPCB3D_Shape shape)
    {
        var seen = new HashSet<(long, long, long)>();
        var result = new List<(double X, double Y, double Z)>();
        foreach (var current in Explore(kernel, shape, VertexKind) ?? throw new ApiException(422, "MBA_OCC_GEOMETRY_UNSUPPORTED", "Vertex exploration failed."))
        {
            IPCB3D_Vertex? vertex;
            if (IPCB3D_ShapeToolHelper.ToVertex(kernel.Tool, current, out vertex) != 0 || vertex is null)
                throw new ApiException(422, "MBA_OCC_GEOMETRY_UNSUPPORTED", "Vertex conversion failed.");
            kernel.Owned.Add(vertex);
            double x, y, z;
            if (vertex.GetXYZ(out x, out y, out z) != 0)
                throw new ApiException(422, "MBA_OCC_GEOMETRY_UNSUPPORTED", "Vertex coordinates unavailable.");
            if (seen.Add(((long)Math.Round(x * 1e9), (long)Math.Round(y * 1e9), (long)Math.Round(z * 1e9))))
                result.Add((x, y, z));
        }
        return [.. result];
    }

    /// <summary>Bidirectional nearest-vertex error, or null when it exceeds <paramref name="tolerance"/> (grid hash, O(n)).</summary>
    internal static double? FrameError((double X, double Y, double Z)[] left, (double X, double Y, double Z)[] right, double tolerance)
    {
        if (left.Length == 0 || left.Length != right.Length)
            return null;
        var forward = Directed(left, right, tolerance);
        if (forward is null)
            return null;
        var backward = Directed(right, left, tolerance);
        return backward is null ? null : Math.Max(forward.Value, backward.Value);
    }
    private static double? Directed((double X, double Y, double Z)[] from, (double X, double Y, double Z)[] to, double tolerance)
    {
        var cell = Math.Max(tolerance, 1e-9);
        (long, long, long) Key((double X, double Y, double Z) p) => ((long)Math.Floor(p.X / cell), (long)Math.Floor(p.Y / cell), (long)Math.Floor(p.Z / cell));
        var grid = new Dictionary<(long, long, long), List<(double X, double Y, double Z)>>();
        foreach (var point in to)
        {
            var key = Key(point);
            if (!grid.TryGetValue(key, out var bucket))
                grid[key] = bucket = [];
            bucket.Add(point);
        }
        var worst = 0.0;
        foreach (var point in from)
        {
            var (kx, ky, kz) = Key(point);
            var best = double.PositiveInfinity;
            for (var dx = -1; dx <= 1; dx++)
                for (var dy = -1; dy <= 1; dy++)
                    for (var dz = -1; dz <= 1; dz++)
                        if (grid.TryGetValue((kx + dx, ky + dy, kz + dz), out var bucket))
                            foreach (var other in bucket)
                                best = Math.Min(best, Math.Sqrt((point.X - other.X) * (point.X - other.X) + (point.Y - other.Y) * (point.Y - other.Y) + (point.Z - other.Z) * (point.Z - other.Z)));
            if (best > tolerance)
                return null;
            worst = Math.Max(worst, best);
        }
        return worst;
    }

    /// <summary>The SDK component of <paramref name="part"/> with exactly this name, or null when absent or ambiguous.</summary>
    private static int? PartComponent(MBA2.IMBA2_SDK_Part part, string name, Dictionary<(int Part, int Component), object> identities)
    {
        var list = part.GetComponents();
        var hits = Enumerable.Range(0, list.GetCount()).Select(list.GetItems).OfType<MBA2.IMBA2_SDK_Component>().Where(c => c.GetName() == name).Select(c => c.GetComponentId()).ToArray();
        if (hits.Length == 1)
            return hits[0];
        if (name != "$BOARD$" || PartKind(part) != "step")
            return null;
        // A STEP part lists its body as `$BOARD$`. AD26 OCC lists two `$BOARD$` components (0, 1) and
        // native Check Collisions attributes the STEP body to the higher one: 77551b0d…61df is
        // Board-A/U1 against STEP component 1 (test machine, 2026-10-05). Any other shape fails closed.
        var all = Enumerable.Range(0, list.GetCount()).Select(list.GetItems).OfType<MBA2.IMBA2_SDK_Component>().ToArray();
        if (all.Length == 1)
            return all[0].GetComponentId();
        if (all.Length == 2 && all.All(c => c.GetName() == "$BOARD$"))
            return all.Max(c => c.GetComponentId());
        return null;
    }

    private static object[] StepComponentNames(MBA2.IMBA2_SDK_Part part)
    {
        var list = part.GetComponents();
        return Enumerable.Range(0, list.GetCount()).Select(list.GetItems).OfType<MBA2.IMBA2_SDK_Component>().Select(c => (object)new { component_id = c.GetComponentId(), name = c.GetName() }).ToArray();
    }

    internal static string PartKind(MBA2.IMBA2_SDK_Part part) => part.GetPartType().ToString() switch
    {
        "ptPCB" => "pcb",
        "ptSTEP" => "step",
        var other => other
    };
    /// <summary>Order-independent pair key shared with the native cross-check comparison.</summary>
    internal static ((int, int), (int, int)) PairKey((int Part, int Component) a, (int Part, int Component) b) => a.CompareTo(b) <= 0 ? (a, b) : (b, a);
    private static string ResolvePath(string root, string value) => Path.IsPathRooted(value) ? Path.GetFullPath(value) : Path.GetFullPath(Path.Combine(root, value));
    private static double[] MatrixArray(MBA2.TMBAMat4 m) => [m.M00, m.M01, m.M02, m.M03, m.M10, m.M11, m.M12, m.M13, m.M20, m.M21, m.M22, m.M23, m.M30, m.M31, m.M32, m.M33];
    private static string SdkState(MBA2.IMBA2_SDK_Document sdk) => JsonSerializer.Serialize(new
    {
        mates = sdk.GetDataModel().GetMates().GetCount(),
        parts = Enumerable.Range(0, sdk.GetPartCount()).Select(sdk.GetPart).Select(part => new { id = part.GetPartId(), path = part.GetDocumentPath(), matrix = MatrixArray(part.GetTransform()), components = part.GetComponents().GetCount() }).ToArray()
    });

    /// <summary>
    /// Read-only enclosure STEP preflight for <c>multiboard.assembly.plan</c> (§3e): installed OCC loads
    /// the file and finds at least one solid (a CSG BLOCK placeholder has none and is rejected).
    /// </summary>
    internal sealed record StepInfo(int solids, double[] min_mm, double[] max_mm, string kernel);
    internal static StepInfo StepPreflight(string path)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var wrapper = IPCB_ServerInterfaceHelper.GetOccWrapper(server) ?? throw new ApiException(503, "OCC_WRAPPER_UNAVAILABLE", "");
        IPCB3D_ShapeTool? tool;
        if (IOccWrapperHelper.CreateShapeTool(wrapper, out tool) != 0 || tool is null)
            throw new ApiException(503, "OCC_SHAPE_TOOL_MISSING", "");
        var kernel = new Kernel(wrapper, tool);
        kernel.Owned.Add(tool);
        try
        {
            var shape = LoadStep(kernel, path) ?? throw new ApiException(422, "ENCLOSURE_STEP_NOT_BREP", "The STEP file has no BREP solid the installed OCC kernel can load.", new { path });
            var solids = Solids(kernel, shape);
            return new StepInfo(solids.Count, [solids.Min(s => s.Bounds.MinX), solids.Min(s => s.Bounds.MinY), solids.Min(s => s.Bounds.MinZ)],
                [solids.Max(s => s.Bounds.MaxX), solids.Max(s => s.Bounds.MaxY), solids.Max(s => s.Bounds.MaxZ)], "installed Altium OCC IOCCDocument.LoadFromStep + solid explorer");
        }
        finally
        {
            foreach (var value in Enumerable.Reverse(kernel.Owned).Distinct(ReferenceEqualityComparer.Instance))
                if (value is not null && Marshal.IsComObject(value))
                    Marshal.ReleaseComObject(value);
        }
    }
}
