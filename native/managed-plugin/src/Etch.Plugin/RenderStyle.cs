using System.Text.Json;
using System.IO;
using System.Text.Json.Nodes;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// Render options that change how Altium itself draws a capture, set once per render action and read by the shared
/// PCB view code (ApplyDirectCamera, SetPcbView, FullPcbDisplayScope):
/// <list type="bullet">
/// <item><c>projection</c>: Altium's own 3D view projection (IPCBGraphicalViewConfiguration1.IsPerspective); orthographic is the default.</item>
/// <item><c>drc</c>: run Altium's batch DRC first and show its violation display (the DRC Error Markers and DRC Detail
/// Markers system layers, e.g. the Net Antennae marker) in the capture; the transient violations are cleared afterwards.</item>
/// </list>
/// Colours are never chosen here: every capture uses the open document's current Altium view configuration.
/// </summary>
internal static partial class RenderActions
{
    /// <summary><c>CameraFovDeg</c> / <c>CameraDistance</c> (perspective only): Altium's own camera field of view
    /// (IPCB_GraphicalView.SetState_CameraFov), absolute in degrees or as a distance factor relative to Altium's current
    /// camera (fov = 2 atan(tan(fov0 / 2) / distance)); the verified fit then frames the part at that FOV, so a larger
    /// distance is a flatter, less wide-angle view of the same framing.</summary>
    internal sealed record RenderStyle(bool Perspective, bool DrcMarkers, double? CameraFovDeg = null, double? CameraDistance = null)
    {
        public static readonly RenderStyle Default = new(false, false);
        public string Projection => Perspective ? "perspective" : "orthographic";
        public string CameraKey => CameraFovDeg is { } fov ? "fov:" + fov.ToString("R", System.Globalization.CultureInfo.InvariantCulture)
            : CameraDistance is { } distance ? "distance:" + distance.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : "camera:altium";
    }

    [ThreadStatic] private static (PCB.IPCB_GraphicalView View, float Fov)? pendingFovRestore;

    /// <summary>camera_fov_deg (1-120) or camera_distance (0.25-20, relative to Altium's camera); perspective only.</summary>
    internal static (double? Fov, double? Distance) ReadCameraOptions(JsonElement parameters, bool perspective)
    {
        double? Number(string name, double minimum, double maximum)
        {
            if (!parameters.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
                return null;
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number) || number < minimum || number > maximum)
                throw new ApiException(400, "RENDER_CAMERA_OPTION_INVALID", $"{name} must be a number from {minimum} to {maximum}.", new { name });
            return number;
        }
        var fov = Number("camera_fov_deg", 1, 120);
        var distance = Number("camera_distance", 0.25, 20);
        if (fov is not null && distance is not null)
            throw new ApiException(400, "RENDER_CAMERA_OPTION_CONFLICT", "Pass camera_fov_deg or camera_distance, not both.");
        if ((fov is not null || distance is not null) && !perspective)
            throw new ApiException(400, "RENDER_CAMERA_OPTION_NEEDS_PERSPECTIVE", "camera_fov_deg and camera_distance apply to projection perspective.");
        return (fov, distance);
    }

    [ThreadStatic] private static RenderStyle? currentRenderStyle;
    private static RenderStyle Style => currentRenderStyle ?? RenderStyle.Default;

    private sealed class RenderStyleScope : IDisposable
    {
        private readonly RenderStyle? previous;
        public RenderStyleScope(RenderStyle next)
        {
            previous = currentRenderStyle;
            currentRenderStyle = next;
        }
        public void Dispose()
        {
            RestoreCameraFov();
            currentRenderStyle = previous;
        }
    }

    /// <summary>The Altium DRC display layers a <c>drc</c> render shows (system layers, names as Altium's View Configuration lists them).</summary>
    private static readonly string[] DrcMarkerLayerNames = ["DRC Error Markers", "DRC Detail Markers"];

    internal static bool ReadPerspective(JsonElement parameters)
    {
        var value = JsonFields.String(parameters, "projection") ?? "orthographic";
        return value switch
        {
            "orthographic" => false,
            "perspective" => true,
            _ => throw new ApiException(400, "RENDER_PROJECTION_INVALID", "projection must be orthographic or perspective.", new { projection = value })
        };
    }

    /// <summary>Altium TColor (0x00BBGGRR) as #RRGGBB.</summary>
    internal static string AltiumColorHex(uint bgr) => $"#{bgr & 0xFF:X2}{(bgr >> 8) & 0xFF:X2}{(bgr >> 16) & 0xFF:X2}";

    /// <summary>The colours Altium drew a 3D capture with, read back from the live view configuration (evidence, not a choice).</summary>
    private static object? AltiumViewColors(PCB.IPCB_GraphicalView view)
    {
        try
        {
            if (!view.Is3D())
                return null;
            var configuration = ((GraphicalInterface.IPCBGraphicalViewInterface)(object)view).GetState_ViewConfiguration();
            if (configuration is null)
                return null;
            return new
            {
                source = "altium-view-configuration",
                use_system_colors_for_3d = configuration.GetState_UseSysColorsFor3D(),
                workspace_begin = AltiumColorHex(configuration.GetState_WorkspaceBeginColor()),
                workspace_end = AltiumColorHex(configuration.GetState_WorkspaceEndColor()),
                workspace_3d = AltiumColorHex(configuration.GetState_3DWorkspaceColor()),
                copper_3d = AltiumColorHex(configuration.GetState_3DCopperColor()),
                top_solder_mask_3d = AltiumColorHex(configuration.GetState_3DTopSolderMaskColor()),
                bottom_solder_mask_3d = AltiumColorHex(configuration.GetState_3DBotSolderMaskColor()),
                top_silkscreen_3d = AltiumColorHex(configuration.GetState_3DTopSilkScreenColor()),
                board_core_3d = AltiumColorHex(configuration.GetState_3DBoardCoreColor())
            };
        }
        catch (Exception error) { return new { source = "altium-view-configuration", unavailable = error.Message }; }
    }

    /// <summary>Sets Altium's own 3D projection on the view configuration and proves it by readback.</summary>
    private static void ApplyProjection(GraphicalInterface.IPCBGraphicalViewInterface native, string view)
    {
        var configuration = native.GetState_ViewConfiguration() ?? throw new ApiException(422, "PCB_VIEW_CONFIGURATION_UNAVAILABLE", view);
        configuration.SetState_IsPerspective(Style.Perspective);
        native.SetState_ViewConfiguration(configuration);
        if ((native.GetState_ViewConfiguration() ?? throw new ApiException(422, "PCB_VIEW_CONFIGURATION_UNAVAILABLE", view)).GetState_IsPerspective() != Style.Perspective)
            throw new ApiException(422, "PCB_PROJECTION_FAILED", $"Altium did not accept the {Style.Projection} projection.", new { view, projection = Style.Projection });
        if (Style.Perspective && (Style.CameraFovDeg is not null || Style.CameraDistance is not null))
            ApplyCameraFov((PCB.IPCB_GraphicalView)(object)native, view);
    }

    private static void ApplyCameraFov(PCB.IPCB_GraphicalView graphical, string view)
    {
        if (!graphical.GetState_CameraFov(out var current))
            throw new ApiException(422, "PCB_CAMERA_FOV_UNAVAILABLE", "Altium did not report the camera field of view.", new { view });
        // The original is kept once per render and restored when the render's style scope ends.
        pendingFovRestore ??= (graphical, current);
        var original = pendingFovRestore.Value.Fov;
        var target = Style.CameraFovDeg ?? 2 * Math.Atan(Math.Tan(original * Math.PI / 360) / Style.CameraDistance!.Value) * 180 / Math.PI;
        if (!graphical.SetState_CameraFov((float)target) || !graphical.GetState_CameraFov(out var readback) || Math.Abs(readback - target) > 0.01)
            throw new ApiException(422, "PCB_CAMERA_FOV_FAILED", "Altium did not accept the camera field of view.", new { view, requested_deg = target, altium_deg = original });
    }

    private static void RestoreCameraFov()
    {
        if (pendingFovRestore is not { } restore)
            return;
        pendingFovRestore = null;
        try { restore.View.SetState_CameraFov(restore.Fov); }
        catch (Exception error) when (error is InvalidCastException or System.Runtime.InteropServices.COMException) { /* the view closed with its document */ }
    }

    /// <summary>Shows Altium's DRC Error/Detail Markers layers for the capture; returns the restore list.</summary>
    private static List<(PCB.V7_LayerBase Layer, bool Displayed)> ShowDrcMarkerLayers(PCB.IPCB_Board board)
    {
        // Altium's own accessors for its two DRC system layers, checked with Altium's own predicates. A lookup by the
        // View Configuration name (IPCB_LayerUtils.FromString) did not resolve them; IPCB_Board.LayerName gave null.
        var factory = new PCB.V7_Layer();
        var restore = new List<(PCB.V7_LayerBase Layer, bool Displayed)>();
        foreach (var name in DrcMarkerLayerNames)
        {
            var detail = name == DrcMarkerLayerNames[1];
            var layer = detail ? factory.DRCDetailLayer() : factory.DRCErrorLayer();
            if (layer is null || !(detail ? layer.IsDRCDetailLayer() : layer.IsDRCErrorLayer()))
                throw new ApiException(422, "RENDER_DRC_LAYER_UNAVAILABLE", $"Altium did not resolve the {name} layer.", new { layer = name, resolved = layer?.ToString() });
            restore.Add((layer, PCB.IPCB_BoardHelper.GetState_LayerIsDisplayed(board, layer)));
            PCB.IPCB_BoardHelper.SetState_LayerIsDisplayed(board, layer, true);
            if (!PCB.IPCB_BoardHelper.GetState_LayerIsDisplayed(board, layer))
                throw new ApiException(422, "RENDER_DRC_LAYER_HIDDEN", $"Altium kept the {name} layer hidden.", new { layer = name });
        }
        return restore;
    }

    internal static object RenderDocument(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "render.document params", "path", "output_directory", "width", "height", "force", "views", "layers", "selected_unique_ids", "resource_type", "resource_id", "resource_sha256", "highlight", "pcb_region_nm", "pcb_region_frame", "camera", "sch_region_mils", "projection", "drc");
        var style = new RenderStyle(ReadPerspective(parameters), JsonFields.Bool(parameters, "drc", false));
        if (parameters.TryGetProperty("path", out var renderPath) && renderPath.ValueKind == JsonValueKind.String)
            PanelActions.LeaseEmbeddedSources(client, ServerConfig.Load().RequireAllowedPath(renderPath.GetString() ?? ""));
        if (!style.DrcMarkers)
        {
            using var plain = new RenderStyleScope(style);
            return RenderDocumentCore(client, parameters);
        }
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(RequiredString(parameters, "path"));
        var output = config.RequireAllowedPath(RequiredString(parameters, "output_directory"));
        if (!path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "RENDER_DRC_PCBDOC_ONLY", "drc applies to a PcbDoc render.", new { path = Path.GetFileName(path) });
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        Directory.CreateDirectory(output);
        // Altium's own batch DRC (main pass, the board's rules): the board then holds the transient violation
        // objects Altium draws after a DRC. The collision pass is left out: it clears its own markers.
        var report = Path.Combine(output, Path.GetFileNameWithoutExtension(path) + "-render-drc.html");
        var drc = JsonSerializer.SerializeToNode(PcbActions.RunDrc(client, JsonSerializer.SerializeToElement(new { path, report_path = report, collision_check = false })))!.AsObject();
        try
        {
            // Captures must show this DRC: never replay a cached image.
            var forced = JsonNode.Parse(parameters.GetRawText())!.AsObject();
            forced["force"] = true;
            using var scope = new RenderStyleScope(style);
            var result = JsonSerializer.SerializeToNode(RenderDocumentCore(client, JsonSerializer.SerializeToElement(forced)))!.AsObject();
            result["drc"] = new JsonObject
            {
                ["display"] = "altium-violation-markers",
                ["layers"] = new JsonArray(DrcMarkerLayerNames.Select(name => (JsonNode)JsonValue.Create(name)!).ToArray()),
                ["drc_passed"] = drc["drc_passed"]?.DeepClone(),
                ["violation_count"] = drc["native_violation_count"]?.DeepClone(),
                ["violations"] = new JsonArray((drc["violations"]?.AsArray() ?? []).Select(value => (JsonNode?)new JsonObject
                {
                    ["name"] = value?["name"]?.DeepClone(),
                    ["description"] = value?["description"]?.DeepClone(),
                    ["short_descriptor"] = value?["short_descriptor"]?.DeepClone(),
                    ["primitive1"] = value?["primitive1"]?.DeepClone(),
                    ["primitive2"] = value?["primitive2"]?.DeepClone()
                }).ToArray()),
                ["report"] = Path.GetFileName(report),
                ["cleared_after_capture"] = true,
                ["authority"] = "IPCB_Board.RunBatchDesignRuleCheck left Altium's transient violations on the board; the capture shows Altium's DRC Error Markers and DRC Detail Markers layers; the violations and error markers are cleared after the capture"
            };
            return result;
        }
        finally
        {
            try
            {
                // Clearing the transient violations marks the document modified although its bytes are unchanged
                // (as in the component-state capture); keep a clean document clean, or the job lifecycle refuses it.
                var document = IClientHelper.GetDocumentByPath(client, path);
                var modifiedBefore = document?.GetModified() ?? true;
                // Remove-only after this DRC (REMOVE-RESET2E): the native reset after a DRC pass faulted ADVPCB.DLL.
                PcbActions.ClearTransientViolations(path);
                if (!modifiedBefore)
                    document!.SetModified(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                AutomationModule.WriteDiagnostic("render-drc-cleanup-failed", error.ToString());
            }
        }
    }
}
