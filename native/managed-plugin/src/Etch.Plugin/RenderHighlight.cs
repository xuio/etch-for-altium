using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Altium.Sch.DataModel.Eco;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// <c>render.document</c> extensions (C6 §3.3/§3.6): <c>highlight</c> renders a PcbDoc/SchDoc with
/// native query matches emphasised; <c>pcb_region_nm</c> frames an exact PCB region and returns the
/// complete camera token; <c>camera</c> reapplies such a token with no fit (readback must be equal).
/// <para>
/// Read-only like the plain render: the source is hashed before and after
/// (<c>RENDER_MUTATED_FILE</c>), a clean document's modified flag is restored, nothing is saved.
/// A highlight is never claimed as cleaned up: the native highlight/filter state is restored and a
/// fresh capture at the exact pre-highlight camera must equal the baseline capture byte for byte,
/// otherwise the render fails with <c>422 HIGHLIGHT_CLEANUP_UNPROVEN</c>. Ported from
/// HighlightRenderResearchActions (B2, dossier 05) and VisualDiffResearchActions.RenderFixedRegion
/// (B12, dossier 08); no research reflection survives.
/// </para>
/// </summary>
internal static partial class RenderActions
{
    internal const string CameraTokenSchema = "org.etch.pcb-camera";
    internal const string CameraTokenVersion = "1.0.0";
    private const int HighlightIdLimit = 64;
    // N10 (recheck 2026-12-03): yellow/net colour read as "bright red on dark red" on the red top layer; white contrasts with every
    // layer colour and the dark background.
    private const uint DefaultHighlightColorBgr = 0x00FFFFFF; // white (Altium BGR order)
    private static readonly string[] HighlightModes = ["filter", "dim", "dim-thicken", "graph-thicken", "net-color"];

    private sealed record HighlightRequest(string Expression, string Mode, string? NetName, uint? ColorBgr);
    private sealed record RenderFraming(HighlightRequest? Highlight, int[]? RegionInternal, long[]? RegionNm, CameraPose? Camera, string Key, string[]? Layers = null, string RegionFrame = "absolute", long[]? BoardOriginNm = null);

    // ---------------------------------------------------------------- request

    /// <summary>Null when none of <c>highlight</c>, <c>pcb_region_nm</c>, <c>camera</c> is present.
    /// Every incompatibility is rejected here, before the document is opened.</summary>
    private static RenderFraming? ReadFraming(JsonElement parameters, bool pcb, bool sch, bool draftsman, string[] views, string[] layers, string[] selected, int width, int height)
    {
        static bool Present(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind != JsonValueKind.Null;
        var hasHighlight = Present(parameters, "highlight");
        var hasRegion = Present(parameters, "pcb_region_nm");
        var hasCamera = Present(parameters, "camera");
        if (!hasHighlight && !hasRegion && !hasCamera)
            return null;
        if (draftsman)
            throw new ApiException(400, "RENDER_FRAMING_DOCUMENT_UNSUPPORTED", "highlight, pcb_region_nm and camera support PcbDoc and SchDoc (camera/region: PcbDoc only), not PCBDwf.");
        if (selected.Length > 0)
            throw new ApiException(400, hasHighlight ? "HIGHLIGHT_SELECTION_CONFLICT" : "RENDER_FRAMING_CONFLICT",
                "selected_unique_ids frames the selection; it cannot be combined with highlight, pcb_region_nm or camera.");
        // Resource replay would return a cached plain frame for a highlight request: never allowed.
        if (Present(parameters, "resource_type") || Present(parameters, "resource_id") || Present(parameters, "resource_sha256"))
            throw new ApiException(400, "RENDER_FRAMING_CONFLICT", "Resource-bound cached captures cannot be combined with highlight, pcb_region_nm or camera.");
        // pcb_region_nm may frame single-layer captures (one image per layer, no views); highlight
        // and camera stay one plain 2d view.
        // N10 (recheck 2026-12-03): a PcbDoc net highlight may also frame single-layer captures (layers without views).
        var regionLayers = layers.Length > 0 && hasRegion && !hasHighlight && !hasCamera && views.Length == 0;
        var highlightLayers = layers.Length > 0 && hasHighlight && pcb && !hasCamera && views.Length == 0;
        if (!regionLayers && !highlightLayers && (views.Length != 1 || views[0] != "2d" || layers.Length > 0))
            throw new ApiException(400, hasHighlight ? "HIGHLIGHT_VIEW_UNSUPPORTED" : "RENDER_FRAMING_VIEW_UNSUPPORTED",
                "camera renders exactly one 2d view without layers; highlight and pcb_region_nm render one 2d view or (PcbDoc) single-layer captures (layers without views); 3D is unproven.", new { views, layers });
        if ((hasRegion || hasCamera) && !pcb)
            throw new ApiException(400, "RENDER_FRAMING_DOCUMENT_UNSUPPORTED", "pcb_region_nm and camera apply to PcbDoc only; SchDoc always renders Zoom_All.");
        if (hasRegion && hasCamera)
            throw new ApiException(400, "RENDER_FRAMING_CONFLICT", "Pass either pcb_region_nm (fit) or camera (exact token), not both.");
        var highlight = hasHighlight ? ReadHighlight(parameters.GetProperty("highlight"), sch) : null;
        long[]? regionNm = null;
        int[]? regionInternal = null;
        if (hasRegion)
        {
            var region = parameters.GetProperty("pcb_region_nm");
            if (region.ValueKind != JsonValueKind.Array || region.GetArrayLength() != 4)
                throw new ApiException(400, "RENDER_REGION_INVALID", "pcb_region_nm must be [x1, y1, x2, y2] in integer nanometres.");
            regionNm = region.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var nm) ? nm
                : throw new ApiException(400, "RENDER_REGION_INVALID", "pcb_region_nm values must be integer nanometres.")).ToArray();
            regionNm = [Math.Min(regionNm[0], regionNm[2]), Math.Min(regionNm[1], regionNm[3]), Math.Max(regionNm[0], regionNm[2]), Math.Max(regionNm[1], regionNm[3])];
            if (regionNm[0] == regionNm[2] || regionNm[1] == regionNm[3])
                throw new ApiException(400, "RENDER_REGION_INVALID", "pcb_region_nm must have a non-zero width and height.", new { pcb_region_nm = regionNm });
            regionInternal = regionNm.Select(value => NativeUnits.NanometersToCoord(value)).ToArray();
        }
        var camera = hasCamera ? ReadCameraToken(parameters.GetProperty("camera"), width, height) : null;
        // D9 (recheck 2026-12-03): pcb_region_frame "board" = pcb_region_nm relative to the board origin (as copper geometry);
        // RelativeToBoard shifts it once the board is open. Default "absolute" keeps the API contract.
        var frame = parameters.TryGetProperty("pcb_region_frame", out var frameValue) && frameValue.ValueKind != JsonValueKind.Null
            ? frameValue.ValueKind == JsonValueKind.String && frameValue.GetString() is "board" or "absolute" ? frameValue.GetString()!
                : throw new ApiException(400, "RENDER_REGION_FRAME_INVALID", "pcb_region_frame must be \"board\" or \"absolute\".")
            : "absolute";
        if (frame == "board" && !hasRegion)
            throw new ApiException(400, "RENDER_REGION_FRAME_INVALID", "pcb_region_frame applies only with pcb_region_nm.");
        var key = HashText(JsonSerializer.Serialize(new { highlight, regionNm, frame, camera, width, height, layers = regionLayers || hasHighlight ? layers : null }, JsonOptions.Default))[..12];
        return new RenderFraming(highlight, regionInternal, regionNm, camera, key, regionLayers || (hasHighlight && layers.Length > 0) ? layers : null, frame);
    }

    private static HighlightRequest ReadHighlight(JsonElement value, bool sch)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "HIGHLIGHT_INVALID", "highlight must be an object {expression, mode, net_name?, color_bgr?}.");
        JsonFields.Only(value, "render.document highlight", "expression", "mode", "net_name", "color_bgr");
        var mode = (JsonFields.String(value, "mode") ?? "filter").Trim().ToLowerInvariant();
        if (!HighlightModes.Contains(mode))
            throw new ApiException(400, "HIGHLIGHT_MODE_INVALID", "mode must be filter, dim, dim-thicken, graph-thicken or net-color.", new { mode, modes = HighlightModes });
        // The schematic engine has one applied visualisation: the configured Filter-panel display.
        if (sch && mode != "filter")
            throw new ApiException(400, "HIGHLIGHT_MODE_INVALID", "SchDoc supports only mode filter (SchFilterResultSet.Refresh(true)).", new { mode, modes = new[] { "filter" } });
        var netName = JsonFields.String(value, "net_name");
        uint? color = null;
        if (value.TryGetProperty("color_bgr", out var colorValue) && colorValue.ValueKind != JsonValueKind.Null)
            color = colorValue.ValueKind == JsonValueKind.Number && colorValue.TryGetUInt32(out var bgr) && bgr <= 0xFFFFFF ? bgr
                : throw new ApiException(400, "HIGHLIGHT_COLOR_INVALID", "color_bgr must be an integer 0..0xFFFFFF (Altium BGR order).");
        if (mode == "net-color")
        {
            if (string.IsNullOrWhiteSpace(netName))
                throw new ApiException(400, "HIGHLIGHT_NET_REQUIRED", "net-color mode requires highlight.net_name.");
        }
        else if (netName is not null || color is not null)
            throw new ApiException(400, "HIGHLIGHT_MODE_INVALID", "net_name and color_bgr apply only to mode net-color.", new { mode });
        var expression = JsonFields.String(value, "expression");
        if (string.IsNullOrWhiteSpace(expression))
            expression = mode == "net-color" && !netName!.Contains('\'')
                ? $"InNet('{netName}')"
                : throw new ApiException(400, "HIGHLIGHT_EXPRESSION_REQUIRED", "highlight.expression is required (net-color defaults to InNet('<net_name>')).");
        if (sch)
            QueryActions.RequireSchematicDialect(expression);
        else
            QueryActions.RequirePcbQueryFields(expression);
        return new HighlightRequest(expression, mode, netName, mode == "net-color" ? color ?? DefaultHighlightColorBgr : null);
    }

    /// <summary>Parse a camera token returned by an earlier render. The viewport must be identical,
    /// otherwise the same camera frames a different board area.</summary>
    private static CameraPose ReadCameraToken(JsonElement value, int width, int height)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "RENDER_CAMERA_INVALID", "camera must be the camera token object returned by render.document.");
        JsonFields.Only(value, "render.document camera", "schema", "version", "view", "look_at", "quaternion", "zoom", "up_vector", "width", "height", "region_nm", "framing");
        var schema = JsonFields.String(value, "schema");
        if (schema is not null && schema != CameraTokenSchema)
            throw new ApiException(400, "RENDER_CAMERA_INVALID", $"camera.schema must be {CameraTokenSchema}.", new { schema });
        var view = JsonFields.String(value, "view");
        if (view is not null && view != "2d")
            throw new ApiException(400, "RENDER_CAMERA_INVALID", "Only 2d camera tokens are supported.", new { view });
        var tokenWidth = JsonFields.Int(value, "width");
        var tokenHeight = JsonFields.Int(value, "height");
        if (tokenWidth != width || tokenHeight != height)
            throw new ApiException(400, "RENDER_CAMERA_VIEWPORT_MISMATCH", "A camera token must be rendered at its own width and height.", new { token = new { width = tokenWidth, height = tokenHeight }, requested = new { width, height } });
        float[] Floats(string name, int count, bool optional)
        {
            if (!value.TryGetProperty(name, out var array) || array.ValueKind == JsonValueKind.Null)
                return optional ? [] : throw new ApiException(400, "RENDER_CAMERA_INVALID", $"camera.{name} is required.");
            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() != count)
                throw new ApiException(400, "RENDER_CAMERA_INVALID", $"camera.{name} must be {count} numbers.");
            return array.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.Number && item.TryGetSingle(out var number) && float.IsFinite(number) ? number
                : throw new ApiException(400, "RENDER_CAMERA_INVALID", $"camera.{name} must be finite numbers.")).ToArray();
        }
        var look = Floats("look_at", 3, false);
        var quaternion = Floats("quaternion", 4, false);
        var up = Floats("up_vector", 3, true);
        var zoom = value.TryGetProperty("zoom", out var zoomValue) && zoomValue.ValueKind == JsonValueKind.Number && double.IsFinite(zoomValue.GetDouble()) && zoomValue.GetDouble() > 0
            ? zoomValue.GetDouble() : throw new ApiException(400, "RENDER_CAMERA_INVALID", "camera.zoom must be a positive number.");
        return new CameraPose(look[0], look[1], look[2], quaternion[0], quaternion[1], quaternion[2], quaternion[3], zoom,
            up.Length == 3 ? up[0] : 0, up.Length == 3 ? up[1] : 0, up.Length == 3 ? up[2] : 0, up.Length == 3);
    }

    // ---------------------------------------------------------------- dispatch

    private static object RenderFramed(IClient client, string path, string output, string sourceHash, bool pcb, int width, int height, RenderFraming framing, PanelScope panels) =>
        pcb ? RenderFramedPcb(client, path, output, sourceHash, width, height, framing)
            : RenderHighlightedSch(client, path, output, sourceHash, width, height, framing.Highlight!, framing.Key, panels);

    private static object FramedResult(bool pcb, string path, string sourceHash, RenderFraming framing, JsonObject capture, PanelScope? panels, object? pixelMapping = null) => FramedResult(pcb, path, sourceHash, framing, [capture], panels, pixelMapping, null);

    /// <summary>D9: a board-frame region becomes absolute here (once the board is open); the origin is reported either way.</summary>
    private static RenderFraming RelativeToBoard(RenderFraming framing, PCB.IPCB_Board board)
    {
        var origin = RoomActions.BoardOriginNm(board);
        if (framing.RegionFrame != "board" || framing.RegionNm is null)
            return framing with { BoardOriginNm = origin };
        // A board-frame region that misses the board while the same numbers as absolute coordinates hit it is refused, never
        // rendered as the wrong area (outline bounding rectangle; design rule).
        if (PCB.IPCB_BoardHelper.GetState_BoardOutline(board) is { } outline)
        {
            var r = PCB.IPCB_PrimitiveHelper.BoundingRectangle((PCB.IPCB_Primitive)outline);
            long[] bounds = [NativeUnits.CoordToNanometers(r.X1), NativeUnits.CoordToNanometers(r.Y1), NativeUnits.CoordToNanometers(r.X2), NativeUnits.CoordToNanometers(r.Y2)];
            if (ProviderData.RegionFrameCore.LooksAbsolute(framing.RegionNm, origin, bounds))
                throw new ApiException(422, "RENDER_REGION_FRAME_SUSPECT",
                    "pcb_region_nm read from the board origin lies entirely outside the board outline, but the same numbers as absolute coordinates fall on the board; "
                    + "pass --region-absolute (pcb_region_frame \"absolute\") if they are absolute, or give the region relative to the board origin.",
                    new { region_nm = framing.RegionNm, pcb_region_frame = "board", board_origin_nm = origin, board_bounds_nm_absolute = bounds, hint = "--region-absolute" });
        }
        long[] absolute = [framing.RegionNm[0] + origin[0], framing.RegionNm[1] + origin[1], framing.RegionNm[2] + origin[0], framing.RegionNm[3] + origin[1]];
        return framing with { RegionNm = absolute, RegionInternal = absolute.Select(value => NativeUnits.NanometersToCoord(value)).ToArray(), BoardOriginNm = origin };
    }

    private static object FramedResult(bool pcb, string path, string sourceHash, RenderFraming framing, JsonObject[] captures, PanelScope? panels, object? pixelMapping, object[]? layersResolved) => new
    {
        board_origin_nm = framing.BoardOriginNm,
        // D9: returned coordinates (pcb_region_nm_absolute, pixel_mapping) are absolute; pcb_region_frame is how the request was read.
        coordinate_frame = "absolute",
        coordinate_origin_nm = framing.BoardOriginNm,
        pcb_region_frame = framing.RegionNm is null ? null : framing.RegionFrame,
        pcb_region_nm_absolute = framing.RegionNm,
        status = "succeeded",
        kind = pcb ? "PcbDoc" : "SchDoc",
        path,
        source_sha256 = sourceHash,
        focus = framing.Highlight is not null ? "highlight" : framing.RegionNm is not null ? "pcb-region" : "camera",
        selected_unique_ids = Array.Empty<string>(),
        capture_count = captures.Length,
        captures,
        pixel_mapping = pixelMapping,
        layers_resolved = layersResolved,
        panel_suppression = panels is null ? null : new { sdk_panels = panels.HiddenSdkPanels, floating_window_count = panels.HiddenFloatingWindowCount, restored_on_scope_exit = true },
        cache = "disabled",
        read_only = true,
        capture_backend = pcb ? "IPCB_GraphicalView.RenderToDC" : "native editor canvas",
        authority = framing.Highlight is null
            ? "Altium exact-resolution temporary viewport; IPCB_GraphicalView.SetState_Camera/GetState_Camera exact readback"
            : pcb ? "RT_PCB.IPCB_ExpressionManager.HighlightByExpression and typed net highlight state; exact pre-highlight camera; restored frame equals baseline"
                : "Altium.Sch.DataModel.Eco.SchFilterResultSet(1).Refresh(true) under the parser-prompt dialog policy; Zoom_All; restored frame equals baseline"
    };

    private static JsonObject CaptureNode(CaptureResult capture, object? camera, object? highlight)
    {
        var node = JsonSerializer.SerializeToNode(capture, JsonOptions.Default)!.AsObject();
        node["camera"] = camera is null ? null : JsonSerializer.SerializeToNode(camera, JsonOptions.Default);
        node["highlight"] = highlight is null ? null : JsonSerializer.SerializeToNode(highlight, JsonOptions.Default);
        return node;
    }

    // ---------------------------------------------------------------- PCB

    private static object RenderFramedPcb(IClient client, string path, string output, string sourceHash, int width, int height, RenderFraming framing)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var graphical = PCB.IPCB_BoardHelper.GetState_MainGraphicalView(board) ?? throw new ApiException(422, "PCB_GRAPHICAL_VIEW_UNAVAILABLE", path);
        var name = Path.GetFileNameWithoutExtension(path);
        framing = RelativeToBoard(framing, board);
        if (framing.Highlight is null)
        {
            using var display = new FullPcbDisplayScope(board);
            using var viewport = new TemporaryPcbViewport(graphical, width, height);
            DXP.IRect frame = new DXP.Rect { Left = 0, Top = 0, Right = width, Bottom = height };
            if (framing.Layers is { Length: > 0 } layers)
            {
                // One native single-layer capture per layer, each framed on the region; every
                // capture carries its own exact affine (pixel_mapping) taken in its own view state.
                var resolved = ResolveRequestedLayers(board, layers);
                var nodes = resolved.Select(layer => CaptureNode((CaptureResult)CapturePcbLayer(client, path, sourceHash, output, $"{name}--region-{framing.Key}", board, layer, width, height, true, "pcbdoc", region: framing.RegionInternal, regionNm: framing.RegionNm, mapPixels: true), null, null)).ToArray();
                return FramedResult(true, path, sourceHash, framing, nodes, null, null, LayerReport(resolved));
            }
            var pose = FramePcb(client, board, graphical, framing, width, height, out var framingMode);
            var capture = CaptureStablePcb(graphical, frame, frame, path, sourceHash, output, $"{name}--{(framing.RegionNm is null ? "camera" : "region")}-{framing.Key}", "2d", null, width, height);
            var mapping = LegacyPixelMapping(() => PcbAffineMapping(graphical, width, height, framing.RegionNm, framingMode));
            return FramedResult(true, path, sourceHash, framing, CaptureNode(capture with { pixel_mapping = mapping }, CameraToken(pose, width, height, framing.RegionNm, framingMode), null), null, mapping);
        }
        return RenderHighlightedPcb(client, server, board, graphical, path, output, sourceHash, width, height, framing, name);
    }

    /// <summary>Frame the 2d view: region fit, exact camera token (no fit), or the plain board fit.</summary>
    private static CameraPose FramePcb(IClient client, PCB.IPCB_Board board, PCB.IPCB_GraphicalView graphical, RenderFraming framing, int width, int height, out string framingMode)
    {
        if (framing.RegionInternal is { } region)
        {
            EnsurePcb2D(client, board);
            ApplyBoundsFit2D(board, region[0], region[1], region[2], region[3], width, height);
            ZoomRegionToFit(graphical, region, width, height);
            framingMode = "pcb-region-fit";
        }
        else if (framing.Camera is { } camera)
        {
            EnsurePcb2D(client, board);
            ApplyExactCamera(graphical, camera);
            framingMode = "camera-token-exact";
        }
        else
        {
            SetPcbView(client, board, "2d", width, height);
            framingMode = "native-2d-board-fit";
        }
        return ReadCameraPose(graphical, "2d");
    }

    /// <summary>ApplyBoundsFit2D only ever zooms out, and ZoomOnRect has no effect under the
    /// temporary render viewport (host 2026-10-04: a region kept the board-fit zoom), so scale the
    /// camera until the region fills the viewport inside the same 4 % safety margin.</summary>
    private static void ZoomRegionToFit(PCB.IPCB_GraphicalView graphical, int[] region, int width, int height)
    {
        var native = (GraphicalInterface.IPCBGraphicalViewInterface)(object)graphical;
        var marginX = Math.Max(8, width * 4 / 100);
        var marginY = Math.Max(8, height * 4 / 100);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            native.PCBLocationToClient(region[0], region[1], out var x1, out var y1);
            native.PCBLocationToClient(region[2], region[3], out var x2, out var y2);
            var scale = Math.Min((width - 2d * marginX) / Math.Max(1, Math.Abs(x2 - x1)), (height - 2d * marginY) / Math.Max(1, Math.Abs(y2 - y1))) * 0.98;
            if (scale is > 0.97 and < 1.0)
                return;
            var current = ReadCameraPose(graphical, "2d");
            graphical.SetState_Camera((region[0] + region[2]) / 2f, (region[1] + region[3]) / 2f, current.LookZ, current.QuatX, current.QuatY, current.QuatZ, current.QuatW, current.Zoom * scale);
            System.Windows.Forms.Application.DoEvents();
        }
    }

    /// <summary>SetState_Camera (+ up vector) with no fit; the readback must equal the request
    /// exactly (B12: equal camera fields across two revisions).</summary>
    private static void ApplyExactCamera(PCB.IPCB_GraphicalView graphical, CameraPose requested)
    {
        graphical.SetState_Camera(requested.LookX, requested.LookY, requested.LookZ, requested.QuatX, requested.QuatY, requested.QuatZ, requested.QuatW, requested.Zoom);
        if (requested.HasUp)
            graphical.SetState_CameraUpVector(requested.UpX, requested.UpY, requested.UpZ);
        System.Windows.Forms.Application.DoEvents();
        var actual = ReadCameraPose(graphical, "2d");
        var equal = actual.LookX == requested.LookX && actual.LookY == requested.LookY && actual.LookZ == requested.LookZ
            && actual.QuatX == requested.QuatX && actual.QuatY == requested.QuatY && actual.QuatZ == requested.QuatZ && actual.QuatW == requested.QuatW
            && actual.Zoom == requested.Zoom
            && (!requested.HasUp || actual.HasUp && actual.UpX == requested.UpX && actual.UpY == requested.UpY && actual.UpZ == requested.UpZ);
        if (!equal)
            throw new ApiException(422, "RENDER_CAMERA_READBACK_MISMATCH", "Altium did not adopt the exact requested camera.", new
            {
                requested = CameraToken(requested, 0, 0, null, "requested"),
                actual = CameraToken(actual, 0, 0, null, "readback")
            });
    }

    /// <summary>The complete camera token; pass it back as <c>camera</c> with the same width/height.</summary>
    private static object CameraToken(CameraPose pose, int width, int height, long[]? regionNm, string framingMode) => new
    {
        schema = CameraTokenSchema,
        version = CameraTokenVersion,
        view = "2d",
        look_at = new[] { pose.LookX, pose.LookY, pose.LookZ },
        quaternion = new[] { pose.QuatX, pose.QuatY, pose.QuatZ, pose.QuatW },
        zoom = pose.Zoom,
        up_vector = pose.HasUp ? new[] { pose.UpX, pose.UpY, pose.UpZ } : null,
        width,
        height,
        region_nm = regionNm,
        framing = framingMode
    };

    private static object RenderHighlightedPcb(IClient client, PCB.IPCB_ServerInterface server, PCB.IPCB_Board board, PCB.IPCB_GraphicalView graphical, string path, string output, string sourceHash, int width, int height, RenderFraming framing, string name)
    {
        var request = framing.Highlight!;
        var raw = (RT_PCB.IPCB_Board)(object)board;
        var rawEx = (RT_PCB.IPCB_BoardEx)(object)board;
        var manager = rawEx.GetExpressionManager() ?? throw new ApiException(422, "PCB_EXPRESSION_MANAGER_UNAVAILABLE", path);
        if (!manager.IsExpressionValid(request.Expression, raw, out var line, out var character, out var message))
            throw new ApiException(400, "PCB_QUERY_INVALID", string.IsNullOrWhiteSpace(message) ? "Invalid PCB query expression." : message,
                new { expression = request.Expression, line, @char = character, message });
        var options = PCB.IPCB_ServerInterfaceHelper.GetState_SystemOptions(server) ?? throw new ApiException(422, "PCB_SYSTEM_OPTIONS_UNAVAILABLE", "PCB system options are unavailable.");
        var objects = ObjectRecords.PcbObjects(board);
        var snapshot = objects.Select(value => value.GetState_Selected()).ToArray();
        PCB.IPCB_Net? net = null;
        if (request.Mode == "net-color")
            net = objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eNetObject")).Cast<PCB.IPCB_Net>()
                .FirstOrDefault(value => string.Equals(value.GetState_Name(), request.NetName, StringComparison.OrdinalIgnoreCase))
                ?? throw new ApiException(404, "HIGHLIGHT_NET_NOT_FOUND", request.NetName ?? "", new { net_name = request.NetName });

        // 1. Matches through the selection channel (as pcb.query), selection restored immediately.
        PCB.IPCB_Primitive[] matches;
        try
        {
            foreach (var value in objects)
                value.SetState_Selected(false);
            if (!manager.HighlightByExpression(request.Expression, raw, new RT_Workspace.THighlightMethodSet(new[] { AltiumEnum.Value<RT_Workspace.THighlightMethod>("eHighlight_Select") })))
                throw new ApiException(422, "HIGHLIGHT_QUERY_FAILED", "AD26 HighlightByExpression returned false for match enumeration.", new { expression = request.Expression });
            matches = objects.Where(value => value.GetState_Selected()).ToArray();
        }
        finally { QueryActions.RestorePcbSelection(objects, snapshot); }
        if (matches.Length == 0)
            throw new ApiException(404, "HIGHLIGHT_QUERY_EMPTY", "The PCB query matched no objects; nothing to emphasise.", new { expression = request.Expression });

        var useNetColor = options.GetState_UseNetColorForHighlight();
        var highlightFull = options.GetState_HighlightFull();
        var showAll = options.GetState_ShowAllPrimitivesInHighlightedNets();
        var netState = net is null ? ((uint Color, bool Override, bool Highlighted, int Live)?)null
            : (net.GetState_Color(), net.GetState_OverrideColorForDraw(), net.GetState_IsHighlighted(), net.Internal_GetState_LiveHighlightMode());

        // N10: layers resolve before any state is touched (UNKNOWN/AMBIGUOUS_LAYER fail fast).
        var highlightLayers = framing.Layers is { Length: > 0 } requestedLayers ? ResolveRequestedLayers(board, requestedLayers) : null;
        using var display = new FullPcbDisplayScope(board);
        using var viewport = new TemporaryPcbViewport(graphical, width, height);
        DXP.IRect frame = new DXP.Rect { Left = 0, Top = 0, Right = width, Bottom = height };
        JsonObject[] layerNodes = [];
        // 2. Normalise: the cleanup clears every native highlight, so the baseline must too, or a
        // pre-existing operator highlight would make restored != baseline.
        ClearPcbHighlights(board, rawEx, graphical);
        var baselineFrame = FramePcb(client, board, graphical, framing, width, height, out var framingMode);
        var stem = $"{name}--hl-{request.Mode}-{framing.Key}";
        var baseline = CaptureStablePcb(graphical, frame, frame, path, sourceHash, output, stem + "-baseline", "2d", null, width, height);

        // 3. Apply, reapply the exact pre-highlight camera (never refit), capture.
        CaptureResult? highlighted = null;
        string[] applied = [];
        Exception? failure = null;
        try
        {
            if (net is not null)
            {
                net.SetState_Color(request.ColorBgr!.Value);
                net.SetState_OverrideColorForDraw(true);
                net.SetState_IsHighlighted(true);
                net.SetState_LiveHighlightMode((int)AltiumEnum.Value<PCB.TLiveHighlightMode>("eLiveHighlightMode_High"));
                options.SetState_UseNetColorForHighlight(true);
                options.SetState_HighlightFull(true);
                options.SetState_ShowAllPrimitivesInHighlightedNets(true);
                applied = ["IPCB_Net.Color", "IPCB_Net.OverrideColorForDraw", "IPCB_Net.IsHighlighted", "eLiveHighlightMode_High"];
                // N10: dim every non-matching object as well (cleared by the clear_highlights restore step).
                if (manager.HighlightByExpression(request.Expression, raw, new RT_Workspace.THighlightMethodSet(new[] { AltiumEnum.Value<RT_Workspace.THighlightMethod>("eHighlight_Dim") })))
                    applied = [.. applied, "eHighlight_Dim"];
            }
            else
            {
                var methods = request.Mode switch
                {
                    "filter" => new[] { AltiumEnum.Value<RT_Workspace.THighlightMethod>("eHighlight_Filter") },
                    "dim" => new[] { AltiumEnum.Value<RT_Workspace.THighlightMethod>("eHighlight_Dim") },
                    "dim-thicken" => new[] { AltiumEnum.Value<RT_Workspace.THighlightMethod>("eHighlight_Dim"), AltiumEnum.Value<RT_Workspace.THighlightMethod>("eHighlight_Thicken") },
                    _ => new[] { AltiumEnum.Value<RT_Workspace.THighlightMethod>("eHighlight_Graph"), AltiumEnum.Value<RT_Workspace.THighlightMethod>("eHighlight_Thicken") }
                };
                applied = methods.Select(value => value.ToString()).ToArray();
                if (!manager.HighlightByExpression(request.Expression, raw, new RT_Workspace.THighlightMethodSet(methods)))
                    throw new ApiException(422, "HIGHLIGHT_APPLY_FAILED", "AD26 rejected the requested native highlight mode.", new { expression = request.Expression, mode = request.Mode });
            }
            board.Update_PCBGraphicalView(true, true);
            PumpUntilPcbIdle(graphical, 2000);
            ApplyExactCamera(graphical, baselineFrame);
            highlighted = CaptureStablePcb(graphical, frame, frame, path, sourceHash, output, stem + "-highlight", "2d", null, width, height);
            // N10: the same native highlight state, captured once per requested layer in single-layer mode, framed on the region.
            if (highlightLayers is not null)
                layerNodes = highlightLayers.Select(layer => CaptureNode((CaptureResult)CapturePcbLayer(client, path, sourceHash, output, stem + "-highlight", board, layer, width, height, true, "pcbdoc",
                    region: framing.RegionInternal, regionNm: framing.RegionNm, mapPixels: true), null, null)).ToArray();
        }
        catch (Exception error) { failure = error; }

        // 4. Restore every touched state; each step is attempted, every failure is reported.
        var restoreErrors = new List<object>();
        void Step(string step, Action action)
        {
            try { action(); }
            catch (Exception error) { restoreErrors.Add(new { step, error = error.Message, code = (error as ApiException)?.Code }); }
        }
        Step("clear_highlights", () => rawEx.SetState_Navigate_HighlightObjectListEx(new RT_Workspace.THighlightMethodSet(Array.Empty<RT_Workspace.THighlightMethod>()), true, false, true, true));
        if (net is not null && netState is { } state)
            Step("net_state", () =>
            {
                net.SetState_Color(state.Color);
                net.SetState_OverrideColorForDraw(state.Override);
                net.SetState_IsHighlighted(state.Highlighted);
                net.SetState_LiveHighlightMode(state.Live);
            });
        Step("system_options", () =>
        {
            options.SetState_UseNetColorForHighlight(useNetColor);
            options.SetState_HighlightFull(highlightFull);
            options.SetState_ShowAllPrimitivesInHighlightedNets(showAll);
        });
        Step("selection", () => QueryActions.RestorePcbSelection(objects, snapshot));
        Step("update_view", () => { board.Update_PCBGraphicalView(true, true); PumpUntilPcbIdle(graphical, 2000); });
        if (restoreErrors.Count > 0)
            throw new ApiException(422, "HIGHLIGHT_CLEANUP_UNPROVEN", "The native highlight state could not be restored.", new { restore_errors = restoreErrors, cause = failure?.Message });
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();

        // 5. Prove the cleanup: a fresh frame at the same camera must equal the baseline.
        ApplyExactCamera(graphical, baselineFrame);
        var restored = CaptureStablePcb(graphical, frame, frame, path, sourceHash, output, stem + "-restored", "2d", null, width, height);
        RequireCleanupProven(baseline, restored);
        var records = matches.Take(HighlightIdLimit).Select(value =>
        {
            try
            {
                var record = ObjectRecords.Pcb(board, value, path, sourceHash);
                return (object)(record.bounds_mm is { } bounds && bounds.All(item => item == 0) ? record with { bounds_mm = null } : record);
            }
            catch (Exception error) when (error is not ApiException)
            {
                return new { object_id = value.Internal_GetState_ObjectID(), unique_id = value.GetState_UniqueId(), reason = "record_unavailable", error = error.GetType().Name };
            }
        }).ToArray();
        var highlight = HighlightBlock(request, matches.Length, matches.Select(value => value.GetState_UniqueId()), records, applied, baseline, highlighted!, restored);
        // The highlighted frame was taken in this temporary viewport at the exact baselineFrame camera,
        // which ApplyExactCamera re-established for the restored frame: the same native affine applies.
        var mapping = LegacyPixelMapping(() => PcbAffineMapping(graphical, width, height, framing.RegionNm, framingMode + "+highlight"))
            ?? new { error = "PIXEL_MAPPING_UNAVAILABLE", source = "mapping-null", reason = "PcbAffineMapping returned no transform for the highlighted frame (no native 2d PCBLocationToClient affine for this view); a native refusal would carry its own ApiException code instead." };
        var camera = CameraToken(baselineFrame, width, height, framing.RegionNm, framingMode);
        JsonObject[] nodes = [CaptureNode(highlighted! with { pixel_mapping = mapping }, camera, highlight), .. NetComposites(board, matches, request, highlighted!, mapping, camera, layerNodes), .. layerNodes];
        return FramedResult(true, path, sourceHash, framing, nodes, null, mapping, highlightLayers is null ? null : LayerReport(highlightLayers));
    }

    private static void ClearPcbHighlights(PCB.IPCB_Board board, RT_PCB.IPCB_BoardEx rawEx, PCB.IPCB_GraphicalView graphical)
    {
        rawEx.SetState_Navigate_HighlightObjectListEx(new RT_Workspace.THighlightMethodSet(Array.Empty<RT_Workspace.THighlightMethod>()), true, false, true, true);
        board.Update_PCBGraphicalView(true, true);
        PumpUntilPcbIdle(graphical, 2000);
    }

    // ---------------------------------------------------------------- SCH

    private static object RenderHighlightedSch(IClient client, string path, string output, string sourceHash, int width, int height, HighlightRequest request, string key, PanelScope panels)
    {
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var sheet = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        // 1. Matches: the governed Refresh(false) evaluation shared with sch.query (never applied).
        int count;
        var natives = new List<(string? UniqueId, int ObjectId)>();
        using (var results = new SchFilterResultSet(1))
        {
            QueryActions.EvaluateSchematicQuery(results, request.Expression);
            count = results.Count;
            for (var index = 0; index < count && natives.Count < HighlightIdLimit; index++)
                if (results[index] is SCHInterfaces.IBasicContainer native)
                    natives.Add((native.GetState_UniqueId(), (int)native.GetState_ObjectId()));
        }
        if (count == 0)
            throw new ApiException(404, "HIGHLIGHT_QUERY_EMPTY", "The schematic query matched no objects; nothing to emphasise.", new { expression = request.Expression });
        var records = SchematicRecords(sheet, path, sourceHash, natives);

        // 2. Baseline at Zoom_All. Owner D12: the Active Bar is hidden for the three captures and always shown again (finally).
        var name = Path.GetFileNameWithoutExtension(path);
        var stem = $"{name}--hl-filter-{key}";
        var activeBar = ActiveBarScope.Hide(client);
        JsonObject node;
        try
        {
            node = CaptureHighlightedSch(client, path, output, sourceHash, width, height, request, panels, sheet, count, natives, records, stem);
        }
        catch (ApiException error) when (error.Code == "RENDER_CANVAS_OBSCURED")
        {
            activeBar.Restore();
            throw new ApiException(error.HttpStatus, error.Code, error.Message + (activeBar.Hidden ? "" : " Hiding the Active Bar for the capture did not take effect (see active_bar)."),
                new { cause = error.Details, active_bar = activeBar.Receipt });
        }
        finally
        {
            activeBar.Restore();
        }
        if (activeBar.Restored != true)
            throw new ApiException(422, "ACTIVE_BAR_RESTORE_UNPROVEN", "The Active Bar was hidden for the capture but could not be shown again (View menu -> Toolbars -> Active Bar restores it).", new { active_bar = activeBar.Receipt });
        node["active_bar"] = JsonSerializer.SerializeToNode(activeBar.Receipt, JsonOptions.Default);
        return FramedResult(false, path, sourceHash, new RenderFraming(request, null, null, null, key), node, panels);
    }

    private static JsonObject CaptureHighlightedSch(IClient client, string path, string output, string sourceHash, int width, int height, HighlightRequest request, PanelScope panels,
        SCH.ISch_Document sheet, int count, List<(string? UniqueId, int ObjectId)> natives, object[] records, string stem)
    {
        // Baseline: the whole sheet fitted to the settled canvas (panels hidden first, then the fit).
        var baseline = CaptureStable(client, path, sourceHash, output, stem + "-baseline", 0, "2d", null, width, height, true, "schdoc",
            new { canvas_settle = SettleSchCanvas(client, sheet, panels) });

        // 3. Refresh(true) applies the Filter-panel visualisation and zooms to the results.
        CaptureResult? highlighted = null;
        Exception? failure = null;
        try
        {
            using var applied = new SchFilterResultSet(1);
            ApplySchematicFilter(applied, request.Expression);
            sheet.GraphicallyInvalidate();
            Pump(180);
            // Refresh(true) zooms to the results: fit the whole sheet again so all three frames share one camera.
            highlighted = CaptureStable(client, path, sourceHash, output, stem + "-highlight", 0, "2d", null, width, height, true, "schdoc",
                new { canvas_settle = SettleSchCanvas(client, sheet, panels) });
        }
        catch (Exception error) { failure = error; }

        // 4. Disposing the result set clears the filter; Zoom_All restores the review camera.
        try
        {
            ZoomSchematic(sheet, false);
            sheet.GraphicallyInvalidate();
            Pump(180);
        }
        catch (Exception error)
        {
            throw new ApiException(422, "HIGHLIGHT_CLEANUP_UNPROVEN", "The schematic view could not be restored after the filter.", new { restore_errors = new[] { new { step = "zoom_all", error = error.Message } }, cause = failure?.Message });
        }
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
        var restored = CaptureStable(client, path, sourceHash, output, stem + "-restored", 0, "2d", null, width, height, true, "schdoc",
            new { canvas_settle = SettleSchCanvas(client, sheet, panels) });
        RequireCleanupProven(baseline, restored);
        var highlight = HighlightBlock(request, count, natives.Select(value => value.UniqueId), records, ["Altium.Sch.DataModel.Eco.SchFilterResultSet(1).Refresh(true)"], baseline, highlighted!, restored);
        return CaptureNode(highlighted!, null, highlight);
    }

    /// <summary><c>Refresh(true)</c> under the same Cancel-only parser-prompt policy as
    /// <c>sch.query</c>. The expression is assigned inside the scope: assigning parses it.</summary>
    private static void ApplySchematicFilter(SchFilterResultSet results, string expression)
    {
        ActionDialogPolicy.Event[] events;
        Exception? failure = null;
        using (var policy = ActionDialogPolicy.Start("render.document",
            [new ActionDialogPolicy.Allow(QueryActions.ParserPromptAlias, "#32770", "X2", "Button", "Cancel")], TimeSpan.FromSeconds(60)))
        {
            try
            {
                results.Expression = expression;
                results.Refresh(true);
            }
            catch (Exception error) { failure = error; }
            events = policy.Complete(TimeSpan.FromMilliseconds(300));
        }
        if (events.Any(value => value.Status == "handled" && value.DeclaredIdentityAlias == QueryActions.ParserPromptAlias))
            throw new ApiException(400, "SCH_QUERY_INVALID", "The schematic query parser rejected the expression.", new { expression });
        if (failure is not null)
            throw new ApiException(422, "HIGHLIGHT_APPLY_FAILED", failure.Message, new { expression, error_type = failure.GetType().FullName });
        if (results.Aborted)
            throw new ApiException(422, "HIGHLIGHT_APPLY_FAILED", "AD26 aborted the applied schematic filter.", new { expression });
    }

    /// <summary>Shared object records for the first matches, joined to the SDK objects by native
    /// UniqueId as in sch.query; an unresolvable match keeps its id and a reason.</summary>
    private static object[] SchematicRecords(SCH.ISch_Document sheet, string path, string sourceHash, List<(string? UniqueId, int ObjectId)> natives)
    {
        var owners = new Dictionary<object, SCH.ISch_BasicContainer>(ReferenceEqualityComparer.Instance);
        var byUniqueId = ObjectRecords.SchObjects(sheet, owners).Where(ObjectRecords.IsSchSelectable)
            .Select(value => (value, uid: value.GetState_UniqueId())).Where(entry => !string.IsNullOrWhiteSpace(entry.uid))
            .GroupBy(entry => entry.uid!, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Select(entry => entry.value).ToArray(), StringComparer.Ordinal);
        return natives.Select(native =>
        {
            SCH.ISch_BasicContainer[]? candidates = null;
            var reason = string.IsNullOrWhiteSpace(native.UniqueId) ? "unique_id_missing"
                : !byUniqueId.TryGetValue(native.UniqueId, out candidates) ? "not_found"
                : candidates.Length != 1 ? "ambiguous"
                : candidates[0].Internal_GetState_ObjectId() != native.ObjectId ? "object_id_mismatch"
                : candidates[0] is not SCH.ISch_GraphicalObject ? "not_graphical"
                : null;
            return reason is null
                ? ObjectRecords.Sch((SCH.ISch_GraphicalObject)candidates![0], owners.GetValueOrDefault(candidates[0]), path, sourceHash)
                : (object)new { object_id = native.ObjectId, unique_id = native.UniqueId, reason };
        }).ToArray();
    }

    // ---------------------------------------------------------------- proof

    private static void RequireCleanupProven(CaptureResult baseline, CaptureResult restored)
    {
        if (string.Equals(baseline.sha256, restored.sha256, StringComparison.OrdinalIgnoreCase))
            return;
        throw new ApiException(422, "HIGHLIGHT_CLEANUP_UNPROVEN", "The restored capture differs from the baseline; cleanup is not proven.", new
        {
            baseline_sha256 = baseline.sha256,
            baseline_path = baseline.path,
            restored_sha256 = restored.sha256,
            restored_path = restored.path,
            pixel_diff = PixelDiff(baseline.path, restored.path)
        });
    }

    private static object HighlightBlock(HighlightRequest request, int matchCount, IEnumerable<string?> uniqueIds, object[] records, string[] applied, CaptureResult baseline, CaptureResult highlighted, CaptureResult restored) => new
    {
        expression = request.Expression,
        mode = request.Mode,
        net_name = request.NetName,
        color_bgr = request.ColorBgr,
        match_count = matchCount,
        matched_ids = uniqueIds.Where(value => !string.IsNullOrWhiteSpace(value)).Take(HighlightIdLimit).ToArray(),
        matched_records = records,
        record_schema = new { schema = ObjectRecords.Schema, version = ObjectRecords.Version },
        truncated = matchCount > HighlightIdLimit,
        applied_methods = applied,
        baseline_sha256 = baseline.sha256,
        baseline_path = baseline.path,
        restored_sha256 = restored.sha256,
        restored_path = restored.path,
        cleanup_proven = true,
        pre_existing_highlights_cleared = true,
        pixel_diff = PixelDiff(baseline.path, highlighted.path)
    };

    /// <summary>Changed pixels between two captures of the same size (RGB, alpha ignored); bounds
    /// are inclusive pixel coordinates <c>[left, top, right, bottom]</c> or null when equal.</summary>
    private static object PixelDiff(string firstPath, string secondPath)
    {
        RenderOutputWrites.WaitFor(firstPath);
        RenderOutputWrites.WaitFor(secondPath);
        using var first = new Bitmap(firstPath);
        using var second = new Bitmap(secondPath);
        int width = first.Width, height = first.Height;
        if (second.Width != width || second.Height != height)
            throw new ApiException(422, "HIGHLIGHT_PIXEL_DIFF_SIZE", "Highlight captures differ in size.", new { first = new[] { width, height }, second = new[] { second.Width, second.Height } });
        var a = ArgbPixels(first, width, height);
        var b = ArgbPixels(second, width, height);
        int changed = 0, left = width, top = height, right = -1, bottom = -1;
        for (var index = 0; index < a.Length; index++)
        {
            if (((a[index] ^ b[index]) & 0x00FFFFFF) == 0)
                continue;
            changed++;
            int x = index % width, y = index / width;
            left = Math.Min(left, x);
            top = Math.Min(top, y);
            right = Math.Max(right, x);
            bottom = Math.Max(bottom, y);
        }
        return new
        {
            changed_pixels = changed,
            total_pixels = a.Length,
            ratio = a.Length == 0 ? 0d : changed / (double)a.Length,
            bounds = changed == 0 ? null : new[] { left, top, right, bottom }
        };
    }

    /// <summary>LockBits converts any decoded PNG format (the 24-bit editor-canvas captures included) to 32-bit ARGB.</summary>
    private static int[] ArgbPixels(Bitmap bitmap, int width, int height)
    {
        var pixels = new int[checked(width * height)];
        var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (var y = 0; y < height; y++)
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), pixels, y * width, width);
        }
        finally { bitmap.UnlockBits(data); }
        return pixels;
    }
}
