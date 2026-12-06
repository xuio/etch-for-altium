using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using PCB;

namespace Etch.Plugin;

internal static class OccProbeActions
{
    private static readonly string[] Probes = ["wrapper", "document", "shape_tool", "transformation", "triangulation", "step_xde_bbox", "non_solid", "explore_transform_distance", "healing_roundtrip", "mesh_iterator"];

    internal static object Probe(JsonElement parameters)
    {
        JsonFields.Only(parameters, "system.occ_probe params", "probe", "step_path", "artifact_path", "scratch_directory");
        var probe = JsonFields.String(parameters, "probe")?.Trim().ToLowerInvariant() ?? throw new ApiException(400, "OCC_PROBE_REQUIRED", "probe is required.");
        if (!Probes.Contains(probe, StringComparer.Ordinal))
            throw new ApiException(400, "OCC_PROBE_UNKNOWN", probe, new
            {
                supported = Probes
            });
        var step = JsonFields.String(parameters, "step_path");
        if (probe is "step_xde_bbox" or "non_solid" or "explore_transform_distance" or "healing_roundtrip" or "mesh_iterator")
        {
            if (string.IsNullOrWhiteSpace(step))
                throw new ApiException(400, "OCC_STEP_PATH_REQUIRED", probe);
            step = ServerConfig.Load().RequireAllowedPath(step);
            if (!File.Exists(step))
                throw new ApiException(404, "OCC_STEP_NOT_FOUND", step);
        }
        var scratch = JsonFields.String(parameters, "scratch_directory");
        if (scratch is not null)
        {
            scratch = ServerConfig.Load().RequireAllowedPath(scratch);
            Directory.CreateDirectory(scratch);
        }
        var timer = Stopwatch.StartNew();
        var server = GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var wrapper = IPCB_ServerInterfaceHelper.GetOccWrapper(server) ?? throw new ApiException(503, "OCC_WRAPPER_UNAVAILABLE", "");
        object details = probe switch
        {
            "wrapper" => new { returned_object = true, returned_type = wrapper.GetType().FullName },
            "document" => CreateDocument(wrapper),
            "shape_tool" => CreateShapeTool(wrapper),
            "transformation" => CreateTransformation(wrapper),
            "triangulation" => CreateTriangulation(wrapper),
            "step_xde_bbox" => StepXdeBbox(wrapper, step!, RequireScratch(scratch, probe)),
            "non_solid" => NonSolid(wrapper, step!),
            "explore_transform_distance" => ExploreTransformDistance(wrapper, step!),
            "healing_roundtrip" => HealingRoundtrip(wrapper, step!),
            "mesh_iterator" => MeshIterator(server, step!),
            _ => throw new InvalidOperationException(probe)
        };
        timer.Stop();
        var fingerprint = BuildFingerprint();
        var payload = new
        {
            schema = "org.etch.occ-cold-probe",
            version = "0.1.0",
            probe,
            process = new
            {
                process_id = Environment.ProcessId,
                started_utc = Process.GetCurrentProcess().StartTime.ToUniversalTime().ToString("O"),
                cold_process_required = true
            },
            fixture = step is null ? null : new
            {
                bytes = new FileInfo(step).Length,
                sha256 = Sha256(step)
            },
            result = details,
            elapsed_ms = timer.Elapsed.TotalMilliseconds,
            healing_profile = new
            {
                id = "installed-native-default",
                explicit_api_settings = Array.Empty<string>(),
                behavior_probe = probe == "healing_roundtrip",
                caveat = "No shape-healing setters exist in the installed managed OCC ABI; measured behavior is bound to module hashes."
            },
            build_fingerprint = fingerprint,
            build_fingerprint_hash = CanonicalJson.Hash(fingerprint),
            authority = "installed typed OCC-family interfaces; every Int32 status is retained and success additionally requires non-null/read-back geometry"
        };
        return InspectionArtifacts.Complete(parameters, payload);
    }

    private static object CreateDocument(IOccWrapper w)
    {
        IOCCDocument? v;
        var s = IOccWrapperHelper.CreateOccDocument(w, out v);
        Require(v, "OCC_DOCUMENT_MISSING");
        return new
        {
            raw_status = s,
            returned_type = v!.GetType().FullName
        };
    }
    private static object CreateShapeTool(IOccWrapper w)
    {
        IPCB3D_ShapeTool? v;
        var s = IOccWrapperHelper.CreateShapeTool(w, out v);
        Require(v, "OCC_SHAPE_TOOL_MISSING");
        return new
        {
            raw_status = s,
            returned_type = v!.GetType().FullName
        };
    }
    private static object CreateTransformation(IOccWrapper w)
    {
        object? v;
        var s = w.CreateTransformation(out v);
        Require(v, "OCC_TRANSFORMATION_MISSING");
        return new
        {
            raw_status = s,
            returned_type = v!.GetType().FullName
        };
    }
    private static object CreateTriangulation(IOccWrapper w)
    {
        object? v;
        var s = w.CreateModelTriangulation(out v);
        Require(v, "OCC_TRIANGULATION_MISSING");
        return new
        {
            raw_status = s,
            returned_type = v!.GetType().FullName
        };
    }

    private static object StepXdeBbox(IOccWrapper w, string step, string scratch)
    {
        var x = Load(w, step);
        var labels = Labels(x.Document);
        var bounds = Bounds(x.Tool, x.Shape);
        var topology = Topology(x.Tool, x.Shape);
        var output = Path.Combine(scratch, "xde-roundtrip.step");
        if (File.Exists(output))
            File.Delete(output);
        var ns = w.NewDocument(true);
        var ts = IOccWrapperHelper.Transfer(w, x.Document);
        try
        {
            w.ExportToStep(output);
        }
        finally { w.CloseDocument(); }
        if (!File.Exists(output) || new FileInfo(output).Length == 0)
            throw new ApiException(422, "OCC_XDE_EXPORT_MISSING", output);
        var sc = CountToken(step, "COLOUR_RGB");
        var ec = CountToken(output, "COLOUR_RGB");
        return new
        {
            load_status = x.LoadStatus,
            document_status = x.DocumentStatus,
            tool_status = x.ToolStatus,
            labels,
            bounds,
            counts = topology.Counts,
            exploration_statuses = topology.Explorers,
            wrapper_new_document_status = ns,
            transfer_status = ts,
            source_colour_rgb_count = sc,
            exported_colour_rgb_count = ec,
            labels_survive = labels.Names.Length > 0,
            colors_observable = false,
            colors_survive = (bool?)null,
            color_caveat = "The installed IOCCDocument ABI has no color getter and the wrapper transfer/export route is not geometry-preserving; color is forbidden as solver evidence.",
            exported_sha256 = Sha256(output)
        };
    }
    private static object NonSolid(IOccWrapper w, string step)
    {
        var x = Load(w, step);
        var t = Topology(x.Tool, x.Shape);
        if (t.Counts.Solids != 0 || t.Counts.Shells == 0)
            throw new ApiException(422, "OCC_NON_SOLID_CLASSIFICATION_FAILED", step, t.Counts);
        return new
        {
            load_status = x.LoadStatus,
            bounds = Bounds(x.Tool, x.Shape),
            counts = t.Counts,
            exploration_statuses = t.Explorers,
            accepted_shell_based_surface_model = true
        };
    }
    private static object ExploreTransformDistance(IOccWrapper w, string step)
    {
        var x = Load(w, step);
        var before = Bounds(x.Tool, x.Shape);
        object? raw;
        var cs = w.CreateTransformation(out raw);
        var t = raw as IPCB3D_Transformation ?? throw new ApiException(422, "OCC_TRANSFORMATION_CAST_FAILED", "");
        var ids = t.SetIdentity();
        var trs = t.Translate(10, 0, 0);
        IPCB3D_Shape? moved;
        var xs = IPCB3D_ShapeToolHelper.TransformShape(x.Tool, x.Shape, t, out moved);
        Require(moved, "OCC_TRANSFORM_SHAPE_MISSING");
        var after = Bounds(x.Tool, moved!);
        GeomPoint3D p1;
        GeomPoint3D p2;
        double d;
        var ds = IPCB3D_ShapeToolHelper.MinDistance(x.Tool, x.Shape, moved!, out p1, out p2, out d);
        var topology = Topology(x.Tool, x.Shape);
        return new
        {
            create_transform_status = cs,
            identity_status = ids,
            translate_status = trs,
            transform_status = xs,
            before,
            after,
            measured_translation_x = after.XMin - before.XMin,
            min_distance_status = ds,
            min_distance = d,
            counts = topology.Counts,
            exploration_statuses = topology.Explorers
        };
    }
    private static object HealingRoundtrip(IOccWrapper w, string step)
    {
        var x = Load(w, step);
        var y = Load(w, step);
        var xt = Topology(x.Tool, x.Shape);
        var yt = Topology(y.Tool, y.Shape);
        var first = new
        {
            bounds = Bounds(x.Tool, x.Shape),
            counts = xt.Counts,
            exploration_statuses = xt.Explorers
        };
        var second = new
        {
            bounds = Bounds(y.Tool, y.Shape),
            counts = yt.Counts,
            exploration_statuses = yt.Explorers
        };
        var stable = CanonicalJson.Hash(first) == CanonicalJson.Hash(second);
        if (!stable)
            throw new ApiException(422, "OCC_HEALING_NONDETERMINISTIC", "Independent native loads produced different healed topology.", new
            {
                first,
                second
            });
        return new
        {
            first,
            second,
            deterministic = true,
            source_sha256 = Sha256(step),
            behavior = "two independent LoadFromStep calls under the same hash-bound installed-native-default healing profile",
            rejected_route = "IOccWrapper.Transfer/ExportToStep re-imported as a void shape and is excluded from geometry authority"
        };
    }
    private static object MeshIterator(IPCB_ServerInterface server, string step)
    {
        var body = IPCB_ServerInterfaceHelper.PCBObjectFactory(server, AltiumEnum.Value<TObjectId>("eComponentBodyObject"), AltiumEnum.Value<TDimensionKind>("eNoDimension"), AltiumEnum.Value<TObjectCreationMode>("eCreate_Default")) as IPCB_ComponentBody ?? throw new ApiException(422, "OCC_MESH_BODY_FACTORY_FAILED", "");
        var model = IPCB_ComponentBodyHelper.ModelFactory_FromFilename(body, step, false) ?? throw new ApiException(422, "OCC_MESH_MODEL_LOAD_FAILED", step);
        var generic = model as IPCB_ModelProperties_Generic ?? throw new ApiException(422, "OCC_MESH_GENERIC_INTERFACE_MISSING", step);
        var iterator = IPCB_ModelProperties_GenericHelper.MeshPartIterator(generic) ?? throw new ApiException(422, "OCC_MESH_ITERATOR_MISSING", step);
        var parts = 0;
        for (var part = IPCB_MeshPartIteratorHelper.FirstPart(iterator); part is not null; part = IPCB_MeshPartIteratorHelper.NextPart(iterator))
        {
            if (++parts > 100000)
                throw new ApiException(422, "OCC_MESH_ITERATOR_UNBOUNDED", step);
        }
        if (parts == 0)
            throw new ApiException(422, "OCC_MESH_EMPTY", step);
        return new
        {
            mesh_part_count = parts,
            iterator_type = iterator.GetType().FullName
        };
    }

    private static Loaded Load(IOccWrapper w, string step)
    {
        IOCCDocument? doc;
        var ds = IOccWrapperHelper.CreateOccDocument(w, out doc);
        Require(doc, "OCC_DOCUMENT_MISSING");
        var ls = doc!.LoadFromStep(step);
        IPCB3D_Shape? shape;
        var ss = IOCCDocumentHelper.GetShape(doc, out shape);
        Require(shape, "OCC_SHAPE_MISSING");
        bool n;
        var ns = shape!.IsNull(out n);
        if (n)
            throw new ApiException(422, "OCC_SHAPE_NULL", step);
        IPCB3D_ShapeTool? tool;
        var ts = IOccWrapperHelper.CreateShapeTool(w, out tool);
        Require(tool, "OCC_SHAPE_TOOL_MISSING");
        return new(doc!, shape!, tool!, ds, ls, ss, ns, ts);
    }
    private static LabelResult Labels(IOCCDocument doc)
    {
        IPCB3D_StringList? list;
        var s = IOCCDocumentHelper.GetTopLevelShapeLabels(doc, out list);
        if (list is null)
            return new(s, 0, []);
        uint count;
        list.GetCount(out count);
        var names = new List<string>();
        for (uint i = 0; i < count; i++)
        {
            string? label;
            list.GetAt(i, out label);
            if (!string.IsNullOrWhiteSpace(label))
            {
                string? name;
                doc.GetLabelName(label, out name);
                if (!string.IsNullOrWhiteSpace(name))
                    names.Add(name!);
            }
        }
        return new(s, count, names.ToArray());
    }
    private static BoundsResult Bounds(IPCB3D_ShapeTool tool, IPCB3D_Shape shape)
    {
        bool empty;
        double xmin, ymin, zmin, xmax, ymax, zmax;
        var s = IPCB3D_ShapeToolHelper.GetBoundBox(tool, shape, out empty, out xmin, out ymin, out zmin, out xmax, out ymax, out zmax);
        if (empty)
            throw new ApiException(422, "OCC_BOUNDING_BOX_VOID", "");
        return new(s, xmin, ymin, zmin, xmax, ymax, zmax);
    }
    private static TopologyResult Topology(IPCB3D_ShapeTool tool, IPCB3D_Shape shape)
    {
        var explorers = new[] { Explore(tool, shape, 2), Explore(tool, shape, 3), Explore(tool, shape, 4), Explore(tool, shape, 7) };
        return new(new(explorers[0].Count, explorers[1].Count, explorers[2].Count, explorers[3].Count), explorers);
    }
    private static ExplorerResult Explore(IPCB3D_ShapeTool tool, IPCB3D_Shape shape, uint kind)
    {
        var statuses = new Dictionary<string, SortedDictionary<int, int>>(StringComparer.Ordinal);
        void Note(string operation, int status)
        {
            if (!statuses.TryGetValue(operation, out var values))
                statuses[operation] = values = new();
            values[status] = values.GetValueOrDefault(status) + 1;
        }
        IPCB3D_ShapeExplorer? explorer;
        var create = IPCB3D_ShapeToolHelper.CreateShapeExplorer(tool, out explorer);
        Note("create", create);
        Require(explorer, "OCC_EXPLORER_MISSING");
        Note("init", IPCB3D_ShapeExplorerHelper.Init(explorer!, shape, kind));
        var count = 0;
        var surfaceTypes = new SortedDictionary<uint, int>();
        var vertices = new List<(double X, double Y, double Z)>();
        bool more;
        Note("more", explorer!.More(out more));
        while (more)
        {
            IPCB3D_Shape? current;
            Note("current", IPCB3D_ShapeExplorerHelper.Current(explorer, out current));
            Require(current, "OCC_EXPLORER_CURRENT_MISSING");
            if (kind == 4)
            {
                IPCB3D_Face? face;
                Note("to_face", IPCB3D_ShapeToolHelper.ToFace(tool, current!, out face));
                Require(face, "OCC_FACE_MISSING");
                uint type;
                Note("face_surface_type", face!.GetFaceSurfaceType(out type));
                surfaceTypes[type] = surfaceTypes.GetValueOrDefault(type) + 1;
                if (type == 0)
                {
                    GeomPlane plane;
                    Note("get_plane", IPCB3D_FaceHelper.GetPlane(face, out plane));
                }
            }
            if (kind == 7)
            {
                IPCB3D_Vertex? vertex;
                Note("to_vertex", IPCB3D_ShapeToolHelper.ToVertex(tool, current!, out vertex));
                Require(vertex, "OCC_VERTEX_MISSING");
                double x, y, z;
                Note("vertex_xyz", vertex!.GetXYZ(out x, out y, out z));
                vertices.Add((x, y, z));
            }
            if (++count > 1000000)
                throw new ApiException(422, "OCC_EXPLORER_UNBOUNDED", "Shape explorer exceeded its safety bound.", new
                {
                    kind
                });
            Note("next", explorer.Next());
            Note("more", explorer.More(out more));
        }
        var buckets = statuses.ToDictionary(pair => pair.Key, pair => pair.Value.Select(value => new StatusBucket(value.Key, value.Value)).ToArray(), StringComparer.Ordinal);
        object? vertexBounds = vertices.Count == 0 ? null : new
        {
            x_min = vertices.Min(value => value.X),
            y_min = vertices.Min(value => value.Y),
            z_min = vertices.Min(value => value.Z),
            x_max = vertices.Max(value => value.X),
            y_max = vertices.Max(value => value.Y),
            z_max = vertices.Max(value => value.Z)
        };
        return new(kind, count, buckets, surfaceTypes, vertexBounds);
    }
    private static string RequireScratch(string? path, string probe) => path ?? throw new ApiException(400, "OCC_SCRATCH_REQUIRED", probe);
    private static void Require(object? value, string code)
    {
        if (value is null)
            throw new ApiException(503, code, code);
    }
    private static int CountToken(string path, string token) => Regex.Matches(File.ReadAllText(path), Regex.Escape(token), RegexOptions.IgnoreCase).Count;
    private static object BuildFingerprint()
    {
        var exe = Environment.ProcessPath ?? "";
        var system = Path.Combine(Path.GetDirectoryName(exe) ?? "", "System");
        var paths = new[] { exe, Path.Combine(system, "Altium.SDK.Interfaces.dll"), Path.Combine(system, "ADVPCB.DLL"), typeof(OccProbeActions).Assembly.Location };
        return new
        {
            modules = paths.Select(path => new { name = Path.GetFileName(path), exists = File.Exists(path), bytes = File.Exists(path) ? new FileInfo(path).Length : 0, sha256 = File.Exists(path) ? Sha256(path) : null }).ToArray(),
            machine = Environment.Is64BitProcess ? "x64" : "x86"
        };
    }
    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private sealed record Loaded(IOCCDocument Document, IPCB3D_Shape Shape, IPCB3D_ShapeTool Tool, int DocumentStatus, int LoadStatus, int ShapeStatus, int NullStatus, int ToolStatus);
    private sealed record LabelResult(int RawStatus, uint Count, string[] Names);
    private sealed record BoundsResult(int RawStatus, double XMin, double YMin, double ZMin, double XMax, double YMax, double ZMax);
    private sealed record CountResult(int Solids, int Shells, int Faces, int Vertices);
    private sealed record StatusBucket(int Status, int Count);
    private sealed record ExplorerResult(uint Kind, int Count, Dictionary<string, StatusBucket[]> Statuses, SortedDictionary<uint, int> SurfaceTypes, object? VertexBounds);
    private sealed record TopologyResult(CountResult Counts, ExplorerResult[] Explorers);
}
